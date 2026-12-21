using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Host;

/** Adapts ExternalAgentSessions / AcpAgentSession into the unified 0.5.0 IAgentExecutionBackend contract. */
internal sealed class AcpAgentExecutionBackend(ExternalAgentSessions agents, HostSessionRegistry sessions) : IAgentExecutionBackend
{
    private const string TargetPrefix = AgentTargetPrefixes.Acp;
    private const string SessionTargetPrefix = $"{AgentTargetPrefixes.Acp}session:";

    public AgentBackendKind Kind => AgentBackendKind.Acp;

    public bool CanHandle(AgentDispatchRequest request)
        => AgentTargetResolver.MatchesBackend(request, AgentBackendKind.Acp, TargetPrefix)
            || (request.SessionId is { } sessionId && agents.IsAcp(sessionId.Value));

    public async Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
    {
        ValidateDispatchConstraints(request);

        var waitTimeout = request.WaitTimeout ?? AgentExecutionHandlePolling.DefaultWaitTimeout;
        SessionId? existingSessionId = request.SessionId is { } existing && agents.IsAcp(existing.Value)
            ? existing
            : request.TargetId is { } sessionTarget && sessionTarget.StartsWith(SessionTargetPrefix, StringComparison.OrdinalIgnoreCase)
                ? SessionId.Create(sessionTarget[SessionTargetPrefix.Length..])
                : null;
        if (existingSessionId is { } resumedId)
            return await DispatchExistingAsync(resumedId, request.AgentId, request.TargetId, request.Prompt, request.WaitForCompletion, waitTimeout, cancellationToken).ConfigureAwait(false);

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
            await WaitTurnWithCancelAsync(agents, started.SessionId, waitTimeout, cancellationToken).ConfigureAwait(false);
        var sessionId = SessionId.Create(started.SessionId);
        var agentId = request.AgentId ?? AgentId.FromSession(sessionId);
        return new AcpExecutionHandle(agents, sessions, agentId, sessionId, $"{TargetPrefix}{agentKind}", waitTimeout, submittedTurn);
    }

    private static void ValidateDispatchConstraints(AgentDispatchRequest request)
    {
        if (request.EnforceDelegationDepth)
            throw new NotSupportedException("ACP execution backend does not support enforcing delegation depth.");
        if (AgentTargetResolver.HasExplicitModelOptions(request.AgentOptions))
            throw new NotSupportedException("ACP execution backend does not support explicit AgentOptions overrides.");
    }

    private async Task<IAgentExecutionHandle> DispatchExistingAsync(
        SessionId sessionId,
        AgentId? agentId,
        string? targetId,
        string? prompt,
        bool waitForCompletion,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        int? submittedTurn = null;
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            submittedTurn = await PromptSessionAsync(agents, sessions, sessionId.Value, prompt, AgentMessageIntent.Task, cancellationToken).ConfigureAwait(false);
            if (waitForCompletion)
                await WaitTurnWithCancelAsync(agents, sessionId.Value, waitTimeout, cancellationToken).ConfigureAwait(false);
        }
        return new AcpExecutionHandle(
            agents,
            sessions,
            agentId ?? AgentId.FromSession(sessionId),
            sessionId,
            targetId ?? $"{SessionTargetPrefix}{sessionId.Value}",
            waitTimeout,
            submittedTurn);
    }

    private static async Task<int?> PromptSessionAsync(
        ExternalAgentSessions agents,
        HostSessionRegistry sessions,
        string sessionId,
        string prompt,
        AgentMessageIntent intent,
        CancellationToken cancellationToken)
    {
        var current = sessions.Get(sessionId) ?? throw new InvalidOperationException($"unknown ACP session: {sessionId}");
        if (current.Status == HostSessionStatuses.Exited)
            await agents.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (agents.TryGetSession(sessionId) is { } liveSession)
        {
            if (intent == AgentMessageIntent.Steer && liveSession.IsTurnRunning)
                throw new NotSupportedException("ACP execution backend does not support steering while a turn is running.");
            return liveSession.Prompt(prompt);
        }
        agents.Prompt(sessionId, prompt);
        return null;
    }

    private static async Task WaitTurnWithCancelAsync(
        ExternalAgentSessions agents,
        string sessionId,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (waitTimeout != Timeout.InfiniteTimeSpan)
            deadlineCts.CancelAfter(waitTimeout);
        try
        {
            await agents.WaitTurnAsync(sessionId, deadlineCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && waitTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new TimeoutException($"Timed out waiting for ACP session \"{sessionId}\" after {waitTimeout}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                await agents.CancelAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best-effort cancellation when caller aborts waiting.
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
        TimeSpan waitTimeout,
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
            if (await PromptSessionAsync(agents, sessions, sessionId.Value, message, intent, cancellationToken).ConfigureAwait(false) is { } startedTurn)
                Volatile.Write(ref _submittedTurn, startedTurn);
            if (intent == AgentMessageIntent.Steer)
                return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            await WaitTurnWithCancelAsync(agents, sessionId.Value, waitTimeout, cancellationToken).ConfigureAwait(false);
            return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var summary = sessions.Get(sessionId.Value);
            var isTurnRunning = agents.TryGetSession(sessionId.Value)?.IsTurnRunning ?? false;
            var state = AgentExecutionSnapshotFactory.MapHostSessionStatus(summary?.Status, isTurnRunning, AgentLifecycleState.Suspended);
            var targetTurn = Volatile.Read(ref _submittedTurn);
            var (completed, output, error, outcome) = AgentTurnOutcomeReader.ReadTranscriptTurnOutcome(
                agents.TryReadTranscriptEvents(sessionId.Value),
                summary?.Status == HostSessionStatuses.Exited,
                summary?.ExitCode,
                isTurnRunning,
                targetTurn,
                "ACP");
            return Task.FromResult(AgentExecutionSnapshotFactory.Create(
                AgentId,
                SessionId,
                AgentBackendKind.Acp,
                TargetId,
                state,
                summary: output ?? error,
                completed: completed,
                output: output,
                error: error,
                updatedAt: summary?.LastActivityAt,
                outcome: outcome));
        }

        public Task CancelAsync(CancellationToken cancellationToken = default)
            => agents.CancelAsync(sessionId.Value, cancellationToken);

        public async Task<AgentExecutionSnapshot> WaitForCompletionAsync(CancellationToken cancellationToken = default)
        {
            var current = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (current.Completed)
                return current;
            await WaitTurnWithCancelAsync(agents, sessionId.Value, waitTimeout, cancellationToken).ConfigureAwait(false);
            return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
