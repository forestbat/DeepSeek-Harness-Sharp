using System.Collections.Concurrent;
using System.Text;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Fleet;

public sealed class FleetAgentExecutionBackend : IAgentExecutionBackend, IDisposable
{
    public const string TargetPrefix = "fleet:";
    private const string LocalMachineName = MachineSpec.LocalName;
    private const string TerminalPresetKind = "terminal";

    private readonly IMachineCatalog _catalog;
    private readonly Func<IWorkspaceClient> _connect;
    private readonly string? _defaultCwd;
    private readonly Lock _clientGate = new();
    private readonly ConcurrentDictionary<AgentId, FleetExecutionHandle> _handles = new();
    private IWorkspaceClient? _client;
    private bool _disposed;

    public FleetAgentExecutionBackend(FleetService fleet)
        : this(
            fleet.Store,
            () => fleet.CreateClient(new FleetOptions { ClientName = "dsh-fleet-backend" }),
            fleet.Home.Root)
    {
    }

    public FleetAgentExecutionBackend(IMachineCatalog catalog, Func<IWorkspaceClient> connect, string? defaultCwd = null)
    {
        _catalog = catalog;
        _connect = connect;
        _defaultCwd = defaultCwd;
    }

    public AgentBackendKind Kind => AgentBackendKind.Fleet;

    public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = _catalog.Load();
        IWorkspaceClient? activeClient;
        lock (_clientGate)
            activeClient = _client;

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
    {
        if (request.TargetId is { Length: > 0 } targetId)
            return targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase);
        return request.PreferredBackend == AgentBackendKind.Fleet;
    }

    public async Task<IAgentExecutionHandle> DispatchAsync(
        AgentDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var machineName = ResolveMachineName(request);
        var targetId = $"{TargetPrefix}{machineName}";
        var client = await GetOrStartClientAsync(cancellationToken).ConfigureAwait(false);
        var machine = client.Find(machineName)
            ?? throw new InvalidOperationException($"Fleet machine \"{machineName}\" is not configured.");
        var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
        var supportsMessageCorrelation = lease.Client.Supports(HostProtocol.MessageCorrelationCapability);
        var (sessionId, fromSeq, isExternalAgent, initialSent, isSessionRunning) = await StartOrResumeSessionAsync(
            machine, lease.Client, request, cancellationToken).ConfigureAwait(false);
        var agentId = request.AgentId ?? AgentId.Create(sessionId);
        var hasPrompt = request.Prompt is { Length: > 0 };
        var messageId = !initialSent && hasPrompt ? Guid.NewGuid().ToString("N") : null;
        var requiresTurnStart = !supportsMessageCorrelation && fromSeq > 0 && isSessionRunning;
        var handle = new FleetExecutionHandle(
            machine,
            agentId,
            SessionId.Create(sessionId),
            targetId,
            isExternalAgent,
            supportsMessageCorrelation,
            fromSeq,
            hasPrompt,
            messageId,
            requiresTurnStart);
        _handles[agentId] = handle;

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
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handles.TryGetValue(agentId, out var existing))
            return existing;

        var client = await GetOrStartClientAsync(cancellationToken).ConfigureAwait(false);
        var candidates = SelectCandidateMachines(client, targetId);
        foreach (var machine in candidates)
        {
            var matched = await TryAttachOnMachineAsync(machine, agentId, cancellationToken).ConfigureAwait(false);
            if (matched is not null)
            {
                _handles[agentId] = matched;
                return matched;
            }
        }
        return null;
    }

    public void Dispose()
    {
        IWorkspaceClient? client;
        lock (_clientGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            client = _client;
            _client = null;
        }
        _handles.Clear();
        if (client is not null)
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private string ResolveMachineName(AgentDispatchRequest request)
    {
        if (request.TargetId is { Length: > 0 } targetId)
        {
            if (!targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Invalid Fleet target id \"{targetId}\".", nameof(request));
            var name = targetId[TargetPrefix.Length..];
            if (name.Length == 0)
                throw new ArgumentException("Fleet target id must include a machine name.", nameof(request));
            return name;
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
            if (string.Equals(preset, TerminalPresetKind, StringComparison.OrdinalIgnoreCase))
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
                summary = await host.ResumeSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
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
                    Provider: opt?.Provider,
                    Model: opt?.Model,
                    ReasoningEffort: opt?.ReasoningEffort?.Value,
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

        var created = host.Supports(HostProtocol.SessionOptionsCapability)
            ? await host.CreateSessionAsync(
                new RemoteSessionCreateRequest(
                    cwd,
                    opt?.Provider,
                    opt?.Model,
                    opt?.ReasoningEffort?.Value,
                    request.DelegationDepth),
                cancellationToken).ConfigureAwait(false)
            : await host.CreateSessionAsync(cwd, cancellationToken).ConfigureAwait(false);
        return (created.SessionId, 0, false, false, false);
    }

    private static bool HasExplicitModelOptions(AgentOptions? options)
        => options is not null
            && (options.Provider is { Length: > 0 }
                || options.Model is { Length: > 0 }
                || options.ReasoningEffort is not null
                || options.MaxTokens is not null);

    private static bool IsActiveStatus(string? status)
        => status is HostSessionStatuses.Running or HostSessionStatuses.WaitingForUser;

    private IReadOnlyList<IWorkspaceMachine> SelectCandidateMachines(IWorkspaceClient client, string? targetId)
    {
        if (targetId is { Length: > 0 } && targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var name = targetId[TargetPrefix.Length..];
            return client.Find(name) is { } found ? [found] : [];
        }
        return [.. client.Machines.Where(machine => !string.Equals(machine.Machine.Name, LocalMachineName, StringComparison.Ordinal))];
    }

    private async Task<FleetExecutionHandle?> TryAttachOnMachineAsync(
        IWorkspaceMachine machine,
        AgentId agentId,
        CancellationToken cancellationToken)
    {
        try
        {
            var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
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

    private async Task<IWorkspaceClient> GetOrStartClientAsync(CancellationToken cancellationToken)
    {
        IWorkspaceClient client;
        lock (_clientGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is null)
            {
                client = _connect();
                client.Start();
                _client = client;
            }
            else
            {
                client = _client;
            }
        }
        await client.WaitSettledAsync(cancellationToken).ConfigureAwait(false);
        return client;
    }

    private sealed class FleetExecutionHandle(
        IWorkspaceMachine machine,
        AgentId agentId,
        SessionId sessionId,
        string targetId,
        bool isExternalAgent,
        bool supportsMessageCorrelation,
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

        public async Task<AgentExecutionSnapshot> SendAsync(
            string message,
            AgentMessageIntent intent = AgentMessageIntent.Task,
            MessagePrincipal? sender = null,
            CancellationToken cancellationToken = default)
        {
            var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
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
            var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
            var sessions = await lease.Client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var summary = sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId.Value, StringComparison.Ordinal));
            await SyncEventsFromSnapshotAsync(lease.Client, cancellationToken).ConfigureAwait(false);
            if (summary is null && !_turnSettled)
                return _latest;

            var state = summary?.Status switch
            {
                HostSessionStatuses.Running or HostSessionStatuses.WaitingForUser => AgentLifecycleState.Active,
                HostSessionStatuses.Exited => AgentLifecycleState.Disposed,
                _ => AgentLifecycleState.Idle,
            };

            if (_awaitingTurn && !_turnSettled)
            {
                if (state == AgentLifecycleState.Disposed)
                {
                    _awaitingTurn = false;
                    _turnSettled = true;
                    _turnError ??= "remote session exited before completing turn";
                    _latest = new AgentExecutionSnapshot(
                        AgentId,
                        SessionId,
                        AgentBackendKind.Fleet,
                        TargetId,
                        AgentLifecycleState.Disposed,
                        Summary: _turnError,
                        Completed: true,
                        Output: null,
                        Error: _turnError,
                        UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Outcome: AgentExecutionOutcome.Failed);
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
            var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
            if (isExternalAgent && lease.Client.Supports(AgentProtocol.Capability))
                await lease.Client.Agent.CancelAgentAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
            else
                await lease.Client.InterruptAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal async Task<AgentExecutionSnapshot> WaitForTurnCompletionAsync(
            long fromSeq,
            string? turnExpectedMessageId,
            bool turnRequiresStart,
            CancellationToken cancellationToken)
        {
            ResetTurnState(fromSeq, awaitingTurn: true, turnExpectedMessageId, turnRequiresStart);
            try
            {
                await foreach (var item in machine.SubscribeAsync(sessionId.Value, fromSeq, cancellationToken).ConfigureAwait(false))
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
            catch (OperationCanceledException)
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
                while (!_turnSettled)
                {
                    var previousSeq = _lastSeq;
                    var snapshot = await host.GetSessionSnapshotFromAsync(sessionId.Value, previousSeq, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (var sessionEvent in snapshot.Events)
                    {
                        if (sessionEvent.Seq < _lastSeq)
                            continue;
                        ConsumeTurnEvent(sessionEvent);
                        if (_turnSettled)
                            break;
                    }
                    if (_turnSettled || _lastSeq == previousSeq || _lastSeq >= snapshot.TotalEventCount)
                        break;
                }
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
                    {
                        foreach (var block in assistant.Message.Content.OfType<TextBlock>())
                            _turnOutput.Append(block.Text);
                    }
                    break;
                case TurnEndPayload turnEnd:
                    if (_activeTurn == turnEnd.Turn)
                        _activeTurn = null;
                    if (!ShouldSettleTurn(turnEnd.Turn))
                        break;
                    var text = _turnOutput.ToString();
                    var (outcome, error) = ClassifyTurnEnd(turnEnd.Reason);
                    _turnError = error;
                    _awaitingTurn = false;
                    _turnSettled = true;
                    _latest = new AgentExecutionSnapshot(
                        AgentId,
                        SessionId,
                        AgentBackendKind.Fleet,
                        TargetId,
                        AgentLifecycleState.Idle,
                        Summary: outcome == AgentExecutionOutcome.Completed
                            ? (text.Length > 0 ? text : null)
                            : (error ?? (text.Length > 0 ? text : null)),
                        Completed: true,
                        Output: outcome == AgentExecutionOutcome.Completed ? text : null,
                        Error: error,
                        UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Outcome: outcome);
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
            }
            return (fromSeq, isRunning);
        }

        private static (AgentExecutionOutcome Outcome, string? Error) ClassifyTurnEnd(TurnEndReason reason) => reason switch
        {
            TurnEndReason.Completed or TurnEndReason.MaxTokens => (AgentExecutionOutcome.Completed, null),
            TurnEndReason.Interrupted or TurnEndReason.Aborted => (AgentExecutionOutcome.Cancelled, "turn was cancelled"),
            TurnEndReason.Error failure => (AgentExecutionOutcome.Failed, failure.Failure.Message),
            TurnEndReason.Blocked => (AgentExecutionOutcome.Failed, "turn was blocked"),
            _ => (AgentExecutionOutcome.Failed, $"turn ended abnormally ({reason.Kind})"),
        };
    }
}
