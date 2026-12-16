using System.Text;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Fleet;

public sealed class FleetAgentExecutionBackend : IAgentExecutionBackend, IDisposable
{
    public const string TargetPrefix = "fleet:";
    private const string LocalMachineName = MachineSpec.LocalName;
    private const int MaxTrackedHandles = 256;

    private readonly IMachineCatalog _catalog;
    private readonly FleetClientLease _clientLease;
    private readonly HarnessHome? _home;
    private readonly string? _defaultCwd;
    private readonly TimeSpan _connectWait;
    private readonly BoundedCache<AgentId, FleetExecutionHandle> _handles = new(MaxTrackedHandles);

    public FleetAgentExecutionBackend(FleetService fleet, SessionToolSettings? settings = null)
        : this(
            fleet.Store,
            () => fleet.CreateClient(new FleetOptions { ClientName = "dsh-fleet-backend" }),
            fleet.Home.Root,
            settings?.ConnectWait,
            fleet.Home)
    {
    }

    public FleetAgentExecutionBackend(
        IMachineCatalog catalog,
        Func<IWorkspaceClient> connect,
        string? defaultCwd = null,
        TimeSpan? connectWait = null,
        HarnessHome? home = null)
    {
        _catalog = catalog;
        _connectWait = connectWait ?? SessionToolSettings.DefaultConnectWait;
        _clientLease = new FleetClientLease(connect, _connectWait);
        _defaultCwd = defaultCwd;
        _home = home;
    }

    public AgentBackendKind Kind => AgentBackendKind.Fleet;

    public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = _catalog.Load();
        var activeClient = _clientLease.Current;

        var targets = new List<RemoteExecutionTarget>(config.Machines.Count);
        foreach (var machine in config.Machines)
        {
            var connection = activeClient?.Find(machine.Name);
            var available = connection is null || connection.State != MachineConnectionState.Offline;
            targets.Add(new RemoteExecutionTarget(
                TargetId: $"{TargetPrefix}{machine.Name}",
                Kind: AgentBackendKind.Fleet,
                DisplayName: machine.Name,
                MachineName: machine.Name,
                Endpoint: machine.Target,
                Available: available,
                Capabilities: ["fleet", machine.Kind],
                Metadata: new Dictionary<string, string>
                {
                    ["kind"] = machine.Kind,
                    ["target"] = machine.Target,
                }));
        }
        return Task.FromResult<IReadOnlyList<RemoteExecutionTarget>>(targets);
    }

    public bool CanHandle(AgentDispatchRequest request)
        => AgentTargetResolver.MatchesBackend(request, AgentBackendKind.Fleet, TargetPrefix);

    public async Task<IAgentExecutionHandle> DispatchAsync(
        AgentDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        _clientLease.ThrowIfDisposed(this);
        var machineName = ResolveMachineName(request);
        var targetId = $"{TargetPrefix}{machineName}";
        var client = await _clientLease.GetOrStartAsync(cancellationToken, _connectWait).ConfigureAwait(false);
        var machine = client.Find(machineName)
            ?? throw new InvalidOperationException($"Fleet machine \"{machineName}\" is not configured.");
        var lease = await FleetSessionDriver.RequireLeaseAsync(machine, _connectWait, cancellationToken).ConfigureAwait(false);
        var supportsMessageCorrelation = lease.Client.Supports(HostProtocol.MessageCorrelationCapability);
        var (sessionId, fromSeq, isExternalAgent, initialSent, isSessionRunning) = await StartOrResumeSessionAsync(
            machine, lease.Client, request, cancellationToken).ConfigureAwait(false);
        var agentId = request.AgentId ?? AgentId.Create(sessionId);
        var hasPrompt = request.Prompt is { Length: > 0 };
        var messageId = !initialSent && hasPrompt ? Guid.NewGuid().ToString("N") : null;
        var requiresTurnStart = !supportsMessageCorrelation && fromSeq > 0 && isSessionRunning;
        var waitTimeout = request.WaitTimeout ?? AgentExecutionHandlePolling.DefaultWaitTimeout;
        var handle = new FleetExecutionHandle(
            machine,
            agentId,
            SessionId.Create(sessionId),
            targetId,
            isExternalAgent,
            supportsMessageCorrelation,
            _connectWait,
            waitTimeout,
            fromSeq,
            hasPrompt,
            messageId,
            requiresTurnStart);
        _handles.Set(agentId, handle, static h => h.IsCompleted);

        if (!initialSent && request.Prompt is { Length: > 0 } prompt)
        {
            if (isExternalAgent)
                await lease.Client.Agent.PromptAgentAsync(sessionId, prompt, messageId, cancellationToken).ConfigureAwait(false);
            else
                await lease.Client.SendMessageAsync(sessionId, prompt, [], messageId, cancellationToken).ConfigureAwait(false);
        }

        if (request.WaitForCompletion && hasPrompt)
            await handle.WaitForTurnCompletionAsync(fromSeq, messageId, requiresTurnStart, cancellationToken).ConfigureAwait(false);

        return handle;
    }

    public async Task<IAgentExecutionHandle?> AttachAsync(
        AgentId agentId,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        _clientLease.ThrowIfDisposed(this);
        if (_handles.TryGet(agentId) is { } existing)
            return existing;

        var client = await _clientLease.GetOrStartAsync(cancellationToken, _connectWait).ConfigureAwait(false);
        var candidates = SelectCandidateMachines(client, targetId);
        foreach (var machine in candidates)
        {
            var matched = await TryAttachOnMachineAsync(machine, agentId, cancellationToken).ConfigureAwait(false);
            if (matched is not null)
            {
                _handles.Set(agentId, matched, static h => h.IsCompleted);
                return matched;
            }
        }
        return null;
    }

    public void Dispose()
    {
        _handles.Clear();
        _clientLease.Dispose();
    }

    private string ResolveMachineName(AgentDispatchRequest request)
    {
        if (request.TargetId is { Length: > 0 } targetId)
        {
            return AgentTargetResolver.ParsePrefixedTarget(targetId, TargetPrefix)
                ?? throw new ArgumentException($"Invalid Fleet target id \"{targetId}\".", nameof(request));
        }
        var machines = _catalog.Load().Machines;
        return machines.FirstOrDefault()?.Name
            ?? throw new InvalidOperationException("No remote machines are configured in Fleet.");
    }

    private async Task<(string SessionId, long FromSeq, bool IsExternalAgent, bool InitialSent, bool IsSessionRunning)> StartOrResumeSessionAsync(
        IWorkspaceMachine machine,
        IWorkspaceHost host,
        AgentDispatchRequest request,
        CancellationToken cancellationToken)
    {
        var hasPreset = request.AgentPreset is { Length: > 0 };
        var isDsharpPreset = hasPreset && string.Equals(request.AgentPreset, HostAgentKinds.Dsharp, StringComparison.Ordinal);
        if (hasPreset)
        {
            var preset = request.AgentPreset!;
            if (string.Equals(preset, AgentKinds.Terminal, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException($"Fleet execution does not support terminal-only preset \"{preset}\".");
            if (!isDsharpPreset)
            {
                if (!host.Supports(AgentProtocol.Capability))
                    throw new NotSupportedException($"Fleet host does not support external agent preset \"{preset}\".");
                if (request.EnforceDelegationDepth)
                    throw new NotSupportedException($"Fleet external agent preset \"{preset}\" cannot enforce delegation depth.");
                if (HasExplicitModelOptions(request.AgentOptions))
                    throw new NotSupportedException($"Fleet external agent preset \"{preset}\" does not support explicit model options.");
            }
        }

        var (route, provider) = FleetSessionDriver.ResolveModelSpecs(_home, request.AgentOptions);
        if (request.SessionId is { } existingSession)
        {
            if (request.EnforceDelegationDepth || HasExplicitModelOptions(request.AgentOptions))
            {
                throw new NotSupportedException(
                    "Fleet execution cannot enforce delegation depth or override model options on an existing session.");
            }
            var sessionId = existingSession.Value;
            RemoteSessionSummary? summary = null;
            try
            {
                summary = await FleetSessionDriver.ResumeOrThrowAsync(host, sessionId, route, provider, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Already live sessions do not need resume; query snapshot next to validate existence.
            }
            if (summary is null)
            {
                var sessions = await host.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
                summary = sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal));
            }
            var snapshot = await host.GetSessionSnapshotAsync(sessionId, cancellationToken).ConfigureAwait(false);
            return (sessionId, snapshot.TotalEventCount, false, false, IsActiveStatus(summary?.Status));
        }

        var opt = request.AgentOptions;
        if (request.EnforceDelegationDepth || HasExplicitModelOptions(opt))
        {
            if (!host.Supports(HostProtocol.SessionOptionsCapability))
                throw new NotSupportedException("Fleet host does not support session options or delegation depth.");
            if (opt?.MaxTokens is not null)
                throw new NotSupportedException("Fleet host does not support overriding max_tokens.");
        }

        var cwd = request.Cwd ?? machine.Info?.HomeRoot ?? _defaultCwd ?? "";
        if (request.AgentPreset is { Length: > 0 } agentPreset && host.Supports(AgentProtocol.Capability))
        {
            var started = await host.Agent.StartAgentAsync(
                new RemoteAgentStartRequest(
                    agentPreset,
                    cwd,
                    InitialPrompt: isDsharpPreset ? null : request.Prompt,
                    Mode: isDsharpPreset ? null : RemoteAgentModes.Acp,
                    Title: request.Name,
                    Route: route,
                    DelegationDepth: request.DelegationDepth),
                cancellationToken).ConfigureAwait(false);
            var isExternal = !string.Equals(started.AgentKind, HostAgentKinds.Dsharp, StringComparison.Ordinal);
            if (isExternal && started.Kind != HostSessionKinds.Acp)
            {
                if (started.Kind == HostSessionKinds.External)
                {
                    try
                    {
                        await host.Agent.StopAgentAsync(started.SessionId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
                throw new NotSupportedException(
                    $"Fleet execution requires ACP mode for external preset \"{agentPreset}\", got \"{started.Kind}\".");
            }
            return (started.SessionId, 0, isExternal, !isDsharpPreset && request.Prompt is { Length: > 0 }, false);
        }

        var created = await FleetSessionDriver.CreateSessionAsync(
            host,
            cwd,
            route,
            provider,
            request.DelegationDepth,
            cancellationToken).ConfigureAwait(false);
        return (created.SessionId, 0, false, false, false);
    }

    private static bool HasExplicitModelOptions(AgentOptions? options)
        => AgentTargetResolver.HasExplicitModelOptions(options);

    private static bool IsActiveStatus(string? status)
        => status is HostSessionStatuses.Running or HostSessionStatuses.WaitingForUser;

    private IReadOnlyList<IWorkspaceMachine> SelectCandidateMachines(IWorkspaceClient client, string? targetId)
    {
        if (AgentTargetResolver.ParsePrefixedTarget(targetId, TargetPrefix) is { } name)
            return client.Find(name) is { } found ? [found] : [];
        return [.. client.Machines.Where(machine => !string.Equals(machine.Machine.Name, LocalMachineName, StringComparison.Ordinal))];
    }

    private async Task<FleetExecutionHandle?> TryAttachOnMachineAsync(
        IWorkspaceMachine machine,
        AgentId agentId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await FleetSessionDriver.TryLeaseAsync(machine, _connectWait, cancellationToken).ConfigureAwait(false) is not { } lease)
                return null;
            var sessions = await lease.Client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var match = sessions.FirstOrDefault(summary =>
                (string.Equals(summary.SessionId, agentId.Value, StringComparison.Ordinal)
                    || summary.Header.AgentId == agentId)
                && summary.Kind != HostSessionKinds.External
                && summary.Kind != HostSessionKinds.Terminal);
            if (match is null)
                return null;
            var isExternal = match.AgentKind is { Length: > 0 } kind
                && !string.Equals(kind, HostAgentKinds.Dsharp, StringComparison.Ordinal);
            var snapshot = await lease.Client.GetSessionSnapshotAsync(match.SessionId, cancellationToken).ConfigureAwait(false);
            return new FleetExecutionHandle(
                machine,
                agentId,
                SessionId.Create(match.SessionId),
                $"{TargetPrefix}{machine.Machine.Name}",
                isExternal,
                lease.Client.Supports(HostProtocol.MessageCorrelationCapability),
                _connectWait,
                AgentExecutionHandlePolling.DefaultWaitTimeout,
                snapshot.TotalEventCount,
                awaitingTurn: false,
                expectedMessageId: null,
                requiresTurnStart: false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return null;
        }
    }

    private sealed class FleetExecutionHandle(
        IWorkspaceMachine machine,
        AgentId agentId,
        SessionId sessionId,
        string targetId,
        bool isExternalAgent,
        bool supportsMessageCorrelation,
        TimeSpan connectWait,
        TimeSpan waitTimeout,
        long initialSeq,
        bool awaitingTurn,
        string? expectedMessageId,
        bool requiresTurnStart) : IAgentExecutionHandle
    {
        private readonly StringBuilder _turnOutput = new();
        private long _lastSeq = initialSeq;
        private bool _awaitingTurn = awaitingTurn;
        private bool _turnSettled;
        private string? _turnError;
        private string? _expectedMessageId = expectedMessageId;
        private bool _requiresTurnStart = requiresTurnStart;
        private int? _activeTurn;
        private int? _claimedTurn;
        private AgentExecutionSnapshot _latest = new(
            agentId,
            sessionId,
            AgentBackendKind.Fleet,
            targetId,
            awaitingTurn ? AgentLifecycleState.Active : AgentLifecycleState.Idle,
            Completed: !awaitingTurn,
            UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Outcome: awaitingTurn ? null : AgentExecutionOutcome.Completed);

        public AgentId AgentId { get; } = agentId;
        public SessionId? SessionId { get; } = sessionId;
        public AgentBackendKind BackendKind => AgentBackendKind.Fleet;
        public string TargetId { get; } = targetId;
        internal bool IsCompleted => _latest.Completed;

        public async Task<AgentExecutionSnapshot> SendAsync(
            string message,
            AgentMessageIntent intent = AgentMessageIntent.Task,
            MessagePrincipal? sender = null,
            CancellationToken cancellationToken = default)
        {
            var lease = await FleetSessionDriver.RequireLeaseAsync(machine, connectWait, cancellationToken).ConfigureAwait(false);
            var (fromSeq, isRunning) = await ResolveFromSeqAsync(lease.Client, cancellationToken).ConfigureAwait(false);
            var messageId = Guid.NewGuid().ToString("N");
            var turnRequiresStart = !supportsMessageCorrelation && fromSeq > 0 && isRunning;
            ResetTurnState(fromSeq, awaitingTurn: true, messageId, turnRequiresStart);
            if (isExternalAgent)
                await lease.Client.Agent.PromptAgentAsync(sessionId.Value, message, messageId, cancellationToken).ConfigureAwait(false);
            else
                await lease.Client.SendMessageAsync(sessionId.Value, message, [], messageId, cancellationToken).ConfigureAwait(false);
            return await WaitForTurnCompletionAsync(fromSeq, messageId, turnRequiresStart, cancellationToken).ConfigureAwait(false);
        }

        public async Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            var lease = await FleetSessionDriver.RequireLeaseAsync(machine, connectWait, cancellationToken).ConfigureAwait(false);
            var sessions = await lease.Client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var summary = sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId.Value, StringComparison.Ordinal));
            await SyncEventsFromSnapshotAsync(lease.Client, cancellationToken).ConfigureAwait(false);
            if (summary is null && !_turnSettled)
                return _latest;

            var state = AgentExecutionSnapshotFactory.MapHostSessionStatus(summary?.Status);

            if (_awaitingTurn && !_turnSettled)
            {
                if (state == AgentLifecycleState.Disposed)
                {
                    _awaitingTurn = false;
                    _turnSettled = true;
                    _turnError ??= "remote session exited before completing turn";
                    _latest = AgentExecutionSnapshotFactory.Create(
                        AgentId,
                        SessionId,
                        AgentBackendKind.Fleet,
                        TargetId,
                        AgentLifecycleState.Disposed,
                        summary: _turnError,
                        completed: true,
                        error: _turnError,
                        outcome: AgentExecutionOutcome.Failed);
                    return _latest;
                }

                _latest = _latest with
                {
                    State = AgentLifecycleState.Active,
                    Completed = false,
                    Outcome = null,
                    UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                return _latest;
            }

            if (_turnSettled)
            {
                _latest = _latest with
                {
                    State = state,
                    Completed = true,
                    UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };
                return _latest;
            }

            var completed = state != AgentLifecycleState.Active;
            _latest = _latest with
            {
                State = state,
                Summary = summary?.Summary ?? _latest.Summary,
                Completed = completed,
                Outcome = completed ? (_latest.Outcome ?? AgentExecutionOutcome.Completed) : null,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            return _latest;
        }

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            var lease = await FleetSessionDriver.RequireLeaseAsync(machine, connectWait, cancellationToken).ConfigureAwait(false);
            if (isExternalAgent && lease.Client.Supports(AgentProtocol.Capability))
                await lease.Client.Agent.CancelAgentAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
            else
                await lease.Client.InterruptAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
        }

        public async Task<AgentExecutionSnapshot> WaitForCompletionAsync(CancellationToken cancellationToken = default)
        {
            if (_turnSettled || _latest.Completed)
                return _latest;
            return await SubscribeUntilTurnSettledAsync(_lastSeq, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal Task<AgentExecutionSnapshot> WaitForTurnCompletionAsync(
            long fromSeq,
            string? turnExpectedMessageId,
            bool turnRequiresStart,
            CancellationToken cancellationToken)
        {
            ResetTurnState(fromSeq, awaitingTurn: true, turnExpectedMessageId, turnRequiresStart);
            return SubscribeUntilTurnSettledAsync(fromSeq, cancellationToken);
        }

        private async Task<AgentExecutionSnapshot> SubscribeUntilTurnSettledAsync(
            long fromSeq,
            CancellationToken cancellationToken)
        {
            using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (waitTimeout != Timeout.InfiniteTimeSpan)
                deadlineCts.CancelAfter(waitTimeout);
            try
            {
                await foreach (var item in machine.SubscribeAsync(sessionId.Value, fromSeq, deadlineCts.Token).ConfigureAwait(false))
                {
                    if (item.Reset)
                    {
                        _turnOutput.Clear();
                        _activeTurn = null;
                        _claimedTurn = null;
                        continue;
                    }
                    if (item.Event is not { } sessionEvent)
                        continue;
                    ConsumeTurnEvent(sessionEvent);
                    if (_turnSettled)
                        return _latest;
                }
                return _latest;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && waitTimeout != Timeout.InfiniteTimeSpan)
            {
                throw new TimeoutException($"Timed out waiting for Fleet execution {AgentId.Value} (target {TargetId}) after {waitTimeout}.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await CancelAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                throw;
            }
        }

        private async Task SyncEventsFromSnapshotAsync(IWorkspaceHost host, CancellationToken cancellationToken)
        {
            try
            {
                if (_turnSettled)
                    return;
                await FleetSessionDriver.ReadIncrementalEventsAsync(
                    host,
                    sessionId.Value,
                    _lastSeq,
                    sessionEvent =>
                    {
                        ConsumeTurnEvent(sessionEvent);
                        return !_turnSettled;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
            }
        }

        private void ConsumeTurnEvent(SessionEvent sessionEvent)
        {
            _lastSeq = Math.Max(_lastSeq, sessionEvent.Seq + 1);
            switch (sessionEvent.Data)
            {
                case TurnStartPayload turnStart:
                    _activeTurn = turnStart.Turn;
                    if (!supportsMessageCorrelation || _expectedMessageId is null)
                        _claimedTurn ??= turnStart.Turn;
                    break;
                case UserMessagePayload userMessage
                    when supportsMessageCorrelation
                        && _expectedMessageId is { Length: > 0 } expectedId
                        && string.Equals(userMessage.Message.Id.Value, expectedId, StringComparison.Ordinal):
                    if (_activeTurn is { } turn)
                        _claimedTurn ??= turn;
                    break;
                case AssistantMessagePayload assistant:
                    if (ShouldConsumeTurn(assistant.Turn))
                        AgentTurnOutcomeReader.AppendAssistantText(assistant.Message, _turnOutput);
                    break;
                case TurnEndPayload turnEnd:
                    if (_activeTurn == turnEnd.Turn)
                        _activeTurn = null;
                    if (!ShouldSettleTurn(turnEnd.Turn))
                        break;
                    var text = _turnOutput.ToString();
                    var (outcome, error) = AgentTurnOutcomeReader.ClassifyTurnEnd(turnEnd.Reason);
                    _turnError = error;
                    _awaitingTurn = false;
                    _turnSettled = true;
                    _latest = AgentExecutionSnapshotFactory.Create(
                        AgentId,
                        SessionId,
                        AgentBackendKind.Fleet,
                        TargetId,
                        AgentLifecycleState.Idle,
                        summary: outcome == AgentExecutionOutcome.Completed
                            ? (text.Length > 0 ? text : null)
                            : (error ?? (text.Length > 0 ? text : null)),
                        completed: true,
                        output: outcome == AgentExecutionOutcome.Completed ? text : null,
                        error: error,
                        outcome: outcome);
                    break;
            }
        }

        private bool ShouldConsumeTurn(int turn)
        {
            if (supportsMessageCorrelation && _expectedMessageId is { Length: > 0 })
                return _claimedTurn is { } claimed && claimed == turn;
            if (_requiresTurnStart)
                return _claimedTurn is { } claimed && claimed == turn;
            return _claimedTurn is null || _claimedTurn == turn;
        }

        private bool ShouldSettleTurn(int turn) => ShouldConsumeTurn(turn);

        private void ResetTurnState(long fromSeq, bool awaitingTurn, string? expectedId, bool turnRequiresStart)
        {
            _lastSeq = fromSeq;
            _turnOutput.Clear();
            _turnSettled = false;
            _turnError = null;
            _awaitingTurn = awaitingTurn;
            _expectedMessageId = expectedId;
            _requiresTurnStart = turnRequiresStart;
            _activeTurn = null;
            _claimedTurn = null;
        }

        private async Task<(long FromSeq, bool IsRunning)> ResolveFromSeqAsync(IWorkspaceHost host, CancellationToken cancellationToken)
        {
            var fromSeq = _lastSeq;
            var isRunning = false;
            try
            {
                var sessions = await host.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
                var summary = sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId.Value, StringComparison.Ordinal));
                isRunning = IsActiveStatus(summary?.Status);
                var snapshot = await host.GetSessionSnapshotAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
                fromSeq = snapshot.TotalEventCount;
                _lastSeq = fromSeq;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Preserved turn cursor updated via _lastSeq below on completion/poll.
            }
            return (fromSeq, isRunning);
        }
    }
}
