using System.Text;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Host;

/** Adapts ExternalAgentSessions / AcpAgentSession into the unified 0.5.0 IAgentExecutionBackend contract. */
internal sealed class AcpAgentExecutionBackend(ExternalAgentSessions agents, HostSessionRegistry sessions) : IAgentExecutionBackend
{
    private const string TargetPrefix = "acp:";
    private const string SessionTargetPrefix = "acp:session:";

    public AgentBackendKind Kind => AgentBackendKind.Acp;

    public async Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await ExternalAgentSessions.CatalogAsync(cancellationToken).ConfigureAwait(false);
        List<RemoteExecutionTarget> targets = [];
        foreach (var entry in catalog)
        {
            if (!entry.SupportsAcp)
                continue;
            targets.Add(new RemoteExecutionTarget(
                $"{TargetPrefix}{entry.AgentKind}",
                AgentBackendKind.Acp,
                entry.DisplayName,
                Environment.MachineName,
                entry.AcpPath,
                entry.Available && entry.SupportsAcp,
                entry.SupportsResume ? ["acp", "resume"] : ["acp"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["agentKind"] = entry.AgentKind,
                    ["requiresCommand"] = entry.RequiresCommand ? "true" : "false",
                }));
        }
        foreach (var session in sessions.List())
        {
            if (session.Kind != HostSessionKinds.Acp)
                continue;
            targets.Add(new RemoteExecutionTarget(
                $"{SessionTargetPrefix}{session.SessionId}",
                AgentBackendKind.Acp,
                session.Title ?? session.AgentKind ?? session.SessionId,
                Environment.MachineName,
                session.ProjectPath,
                session.Status != HostSessionStatuses.Exited,
                ["acp", "resume"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sessionId"] = session.SessionId,
                    ["agentKind"] = session.AgentKind ?? AgentKinds.Acp,
                    ["status"] = session.Status,
                }));
        }
        return targets;
    }

    public bool CanHandle(AgentDispatchRequest request)
        => request.PreferredBackend == AgentBackendKind.Acp
            || (request.TargetId is { } targetId && targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
            || (request.SessionId is { } sessionId && agents.IsAcp(sessionId.Value));

    public async Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
    {
        ValidateDispatchConstraints(request);

        if (request.SessionId is { } existing && agents.IsAcp(existing.Value))
            return await DispatchExistingAsync(existing, request.AgentId, request.TargetId, request.Prompt, request.WaitForCompletion, cancellationToken).ConfigureAwait(false);

        if (request.TargetId is { } sessionTarget && sessionTarget.StartsWith(SessionTargetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var id = SessionId.Create(sessionTarget[SessionTargetPrefix.Length..]);
            return await DispatchExistingAsync(id, request.AgentId, sessionTarget, request.Prompt, request.WaitForCompletion, cancellationToken).ConfigureAwait(false);
        }

        var agentKind = ResolveAgentKind(request);
        var cwd = string.IsNullOrWhiteSpace(request.Cwd) ? Environment.CurrentDirectory : request.Cwd;
        var command = ResolveCustomCommand(request);
        var startRequest = new RemoteAgentStartRequest(
            agentKind,
            cwd,
            InitialPrompt: request.Prompt,
            Mode: RemoteAgentModes.Acp,
            Command: command,
            Title: request.Name);
        var started = await agents.StartAsync(startRequest, cancellationToken).ConfigureAwait(false);
        int? submittedTurn = !string.IsNullOrEmpty(request.Prompt) ? 1 : null;
        if (request.WaitForCompletion && !string.IsNullOrEmpty(request.Prompt))
            await WaitTurnWithCancelAsync(agents, started.SessionId, cancellationToken).ConfigureAwait(false);
        var sessionId = SessionId.Create(started.SessionId);
        var agentId = request.AgentId ?? AgentId.FromSession(sessionId);
        return new AcpExecutionHandle(agents, sessions, agentId, sessionId, $"{TargetPrefix}{agentKind}", submittedTurn);
    }

    private static void ValidateDispatchConstraints(AgentDispatchRequest request)
    {
        if (request.EnforceDelegationDepth)
            throw new NotSupportedException("ACP execution backend does not support enforcing delegation depth.");
        if (request.AgentOptions is { } options && (
            !string.IsNullOrWhiteSpace(options.Provider)
            || !string.IsNullOrWhiteSpace(options.Model)
            || options.ReasoningEffort is not null
            || options.MaxTokens is not null))
        {
            throw new NotSupportedException("ACP execution backend does not support explicit AgentOptions overrides.");
        }
    }

    public Task<IAgentExecutionHandle?> AttachAsync(AgentId agentId, string? targetId = null, CancellationToken cancellationToken = default)
    {
        var candidateSessionId = targetId is { } target && target.StartsWith(SessionTargetPrefix, StringComparison.OrdinalIgnoreCase)
            ? target[SessionTargetPrefix.Length..]
            : agentId.Value;
        var summary = sessions.Get(candidateSessionId);
        if (summary is null || summary.Kind != HostSessionKinds.Acp)
            return Task.FromResult<IAgentExecutionHandle?>(null);

        IAgentExecutionHandle handle = new AcpExecutionHandle(
            agents,
            sessions,
            agentId,
            SessionId.Create(summary.SessionId),
            targetId ?? $"{SessionTargetPrefix}{summary.SessionId}");
        return Task.FromResult<IAgentExecutionHandle?>(handle);
    }

    private async Task<IAgentExecutionHandle> DispatchExistingAsync(
        SessionId sessionId,
        AgentId? agentId,
        string? targetId,
        string? prompt,
        bool waitForCompletion,
        CancellationToken cancellationToken)
    {
        var summary = sessions.Get(sessionId.Value) ?? throw new InvalidOperationException($"unknown ACP session: {sessionId.Value}");
        if (summary.Status == HostSessionStatuses.Exited)
            summary = await agents.ResumeAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
        int? submittedTurn = null;
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            if (agents.TryGetSession(summary.SessionId) is { } liveSession)
                submittedTurn = liveSession.Prompt(prompt);
            else
                agents.Prompt(summary.SessionId, prompt);
            if (waitForCompletion)
                await WaitTurnWithCancelAsync(agents, summary.SessionId, cancellationToken).ConfigureAwait(false);
        }
        return new AcpExecutionHandle(
            agents,
            sessions,
            agentId ?? AgentId.FromSession(sessionId),
            sessionId,
            targetId ?? $"{SessionTargetPrefix}{summary.SessionId}",
            submittedTurn);
    }

    private static async Task WaitTurnWithCancelAsync(
        ExternalAgentSessions agents,
        string sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            await agents.WaitTurnAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                await agents.CancelAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    private static string ResolveAgentKind(AgentDispatchRequest request)
    {
        if (request.Metadata is { } metadata && metadata.TryGetValue("agentKind", out var metaKind) && !string.IsNullOrWhiteSpace(metaKind))
            return metaKind;
        if (request.TargetId is { } targetId && targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = targetId[TargetPrefix.Length..];
            if (!string.IsNullOrWhiteSpace(suffix))
                return suffix;
        }
        return !string.IsNullOrWhiteSpace(request.AgentPreset) ? request.AgentPreset : AgentKinds.Acp;
    }

    private static RemoteAgentCommand? ResolveCustomCommand(AgentDispatchRequest request)
    {
        if (request.Metadata is null || !request.Metadata.TryGetValue("executable", out var executable) || string.IsNullOrWhiteSpace(executable))
            return null;
        var arguments = request.Metadata.TryGetValue("arguments", out var rawArgs) && !string.IsNullOrWhiteSpace(rawArgs)
            ? rawArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : [];
        return new RemoteAgentCommand(executable, arguments);
    }

    private sealed class AcpExecutionHandle(
        ExternalAgentSessions agents,
        HostSessionRegistry sessions,
        AgentId agentId,
        SessionId sessionId,
        string targetId,
        int? submittedTurn = null) : IAgentExecutionHandle
    {
        private int _submittedTurn = submittedTurn ?? 0;

        public AgentId AgentId { get; } = agentId;
        public SessionId? SessionId { get; } = sessionId;
        public AgentBackendKind BackendKind => AgentBackendKind.Acp;
        public string TargetId { get; } = targetId;

        public async Task<AgentExecutionSnapshot> SendAsync(
            string message,
            AgentMessageIntent intent = AgentMessageIntent.Task,
            MessagePrincipal? sender = null,
            CancellationToken cancellationToken = default)
        {
            var current = sessions.Get(sessionId.Value) ?? throw new InvalidOperationException($"unknown ACP session: {sessionId.Value}");
            if (current.Status == HostSessionStatuses.Exited)
                await agents.ResumeAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
            if (agents.TryGetSession(sessionId.Value) is { } liveSession)
                Volatile.Write(ref _submittedTurn, liveSession.Prompt(message));
            else
                agents.Prompt(sessionId.Value, message);
            await WaitTurnWithCancelAsync(agents, sessionId.Value, cancellationToken).ConfigureAwait(false);
            return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = sessions.Get(sessionId.Value);
            var isTurnRunning = agents.TryGetSession(sessionId.Value)?.IsTurnRunning ?? false;
            var state = summary?.Status switch
            {
                HostSessionStatuses.Running or HostSessionStatuses.WaitingForUser => AgentLifecycleState.Active,
                HostSessionStatuses.Exited => AgentLifecycleState.Suspended,
                _ when isTurnRunning => AgentLifecycleState.Active,
                _ => AgentLifecycleState.Idle,
            };
            var targetTurn = Volatile.Read(ref _submittedTurn);
            var (completed, output, error, outcome) = ReadLatestTurnOutcome(
                agents.TryReadTranscriptEvents(sessionId.Value),
                summary,
                isTurnRunning,
                targetTurn);
            return Task.FromResult(new AgentExecutionSnapshot(
                AgentId,
                SessionId,
                AgentBackendKind.Acp,
                TargetId,
                state,
                Summary: output ?? error,
                Completed: completed,
                Output: output,
                Error: error,
                UpdatedAt: summary?.LastActivityAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Outcome: outcome));
        }

        private static (bool Completed, string? Output, string? Error, AgentExecutionOutcome? Outcome) ReadLatestTurnOutcome(
            IReadOnlyList<SessionEvent>? events,
            RemoteSessionSummary? summary,
            bool isTurnRunning,
            int targetTurn)
        {
            var exited = summary?.Status == HostSessionStatuses.Exited;
            if (events is null || events.Count == 0)
            {
                if (!exited)
                    return (false, null, null, null);
                return summary?.ExitCode is { } code && code != 0
                    ? (true, null, $"ACP agent exited with code {code}", AgentExecutionOutcome.Failed)
                    : (true, null, null, AgentExecutionOutcome.Completed);
            }

            var turnStartIndex = -1;
            var resolvedTurn = 0;
            for (var i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].Data is TurnStartPayload turnStart
                    && (targetTurn <= 0 || turnStart.Turn == targetTurn))
                {
                    turnStartIndex = i;
                    resolvedTurn = turnStart.Turn;
                    break;
                }
            }
            if (turnStartIndex < 0)
            {
                if (!exited)
                    return (false, null, null, null);
                return summary?.ExitCode is { } code && code != 0
                    ? (true, null, $"ACP agent exited with code {code}", AgentExecutionOutcome.Failed)
                    : (true, null, "ACP session ended before completing turn", AgentExecutionOutcome.Failed);
            }

            var text = new StringBuilder();
            TurnEndReason? endReason = null;
            for (var i = turnStartIndex; i < events.Count; i++)
            {
                switch (events[i].Data)
                {
                    case AssistantMessagePayload assistant when assistant.Turn == resolvedTurn:
                        foreach (var block in assistant.Message.Content.OfType<TextBlock>())
                            text.Append(block.Text);
                        break;
                    case TurnEndPayload turnEnd when turnEnd.Turn == resolvedTurn:
                        endReason = turnEnd.Reason;
                        break;
                }
            }

            if (endReason is null)
            {
                if (!exited)
                    return (false, null, null, null);
                var exitError = summary?.ExitCode is { } exitCode && exitCode != 0
                    ? $"ACP agent exited with code {exitCode}"
                    : "ACP session ended before completing turn";
                return (true, text.Length > 0 ? text.ToString() : null, exitError, AgentExecutionOutcome.Failed);
            }

            if (isTurnRunning && !exited)
                return (false, null, null, null);

            var (outcome, error) = endReason switch
            {
                TurnEndReason.Completed or TurnEndReason.MaxTokens => (AgentExecutionOutcome.Completed, (string?)null),
                TurnEndReason.Interrupted or TurnEndReason.Aborted => (AgentExecutionOutcome.Cancelled, "turn was cancelled"),
                TurnEndReason.Error failure => (AgentExecutionOutcome.Failed, failure.Failure.Message),
                TurnEndReason.Blocked => (AgentExecutionOutcome.Failed, "turn was blocked"),
                _ => (AgentExecutionOutcome.Failed, $"turn ended abnormally ({endReason.Kind})"),
            };

            var output = text.Length > 0
                ? text.ToString()
                : endReason is TurnEndReason.Completed or TurnEndReason.MaxTokens ? "" : null;
            return (true, output, error, outcome);
        }

        public Task CancelAsync(CancellationToken cancellationToken = default)
            => agents.CancelAsync(sessionId.Value, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
