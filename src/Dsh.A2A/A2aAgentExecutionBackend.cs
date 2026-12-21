using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.A2A;

public sealed class A2aAgentExecutionBackend(
    IReadOnlyDictionary<string, A2aRemoteSettings> remotes,
    A2aRemoteClient client) : IAgentExecutionBackend
{
    public const string TargetPrefix = AgentTargetPrefixes.A2a;

    public AgentBackendKind Kind => AgentBackendKind.A2a;

    public bool CanHandle(AgentDispatchRequest request)
        => AgentTargetResolver.MatchesBackend(request, AgentBackendKind.A2a, TargetPrefix);

    public async Task<IAgentExecutionHandle> DispatchAsync(
        AgentDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateDispatchRequest(request);
        var (remoteTarget, safeTargetId) = ResolveRemoteTarget(request);
        var contextId = A2aContextMapping.ResolveDispatchContextId(request);
        var waitTimeout = request.WaitTimeout ?? AgentExecutionHandlePolling.DefaultWaitTimeout;
        var prompt = request.Prompt ?? "";
        var result = await client.SendAsync(
            remoteTarget,
            prompt,
            wait: false,
            waitTimeout,
            contextId,
            cancellationToken).ConfigureAwait(false);

        var resolvedContextId = A2aContextMapping.PreferReturnedContextId(result.Task?.ContextId, contextId);
        var agentId = request.AgentId ?? AgentId.Create(resolvedContextId ?? result.Task?.Id ?? Guid.NewGuid().ToString("N"));
        var sessionId = resolvedContextId is { Length: > 0 } ? SessionId.Create(resolvedContextId) : (SessionId?)null;
        var handle = new A2aExecutionHandle(client, remoteTarget, safeTargetId, agentId, sessionId, resolvedContextId, result, waitTimeout);
        if (request.WaitForCompletion && !handle.IsCompleted)
            await handle.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);
        return handle;
    }

    internal static string SanitizeTargetId(string targetId)
    {
        if (!targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
            return A2aRemoteClient.SanitizeEndpoint(targetId) ?? targetId;
        var remote = targetId[TargetPrefix.Length..];
        var sanitized = A2aRemoteClient.SanitizeEndpoint(remote) ?? remote;
        return $"{TargetPrefix}{sanitized}";
    }

    private static void ValidateDispatchRequest(AgentDispatchRequest request)
    {
        if (request.EnforceDelegationDepth)
            throw new NotSupportedException("A2A execution backend does not support enforcing delegation depth.");
        if (AgentTargetResolver.FindUnsupportedRemoteOptionError(request.TargetId, AgentBackendKind.A2a, request.AgentOptions, request.AgentPreset) is { } error)
            throw new NotSupportedException(error);
    }

    private (string RemoteTarget, string TargetId) ResolveRemoteTarget(AgentDispatchRequest request)
    {
        if (request.TargetId is { Length: > 0 } targetId)
        {
            if (!targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Invalid A2A target id \"{SanitizeTargetId(targetId)}\".", nameof(request));
            var remote = targetId[TargetPrefix.Length..];
            if (remote.Length == 0)
                throw new ArgumentException("A2A target id must specify a remote name or URL.", nameof(request));
            return (remote, SanitizeTargetId(targetId));
        }
        var available = remotes.Count == 0
            ? "none configured"
            : string.Join(", ", remotes.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => $"{TargetPrefix}{k}"));
        throw new ArgumentException($"A2A execution requires an explicit target (available: {available}).", nameof(request));
    }

    private sealed class A2aExecutionHandle(
        A2aRemoteClient client,
        string remoteTarget,
        string targetId,
        AgentId agentId,
        SessionId? sessionId,
        string? contextId,
        A2aTaskResult? initialResult,
        TimeSpan waitTimeout) : IAgentExecutionHandle
    {
        private readonly Lock _stateGate = new();
        private string? _contextId = contextId;
        private string? _lastTaskId = initialResult?.Task?.Id;
        private long _taskGeneration;
        private AgentExecutionSnapshot _latest = ToSnapshot(agentId, sessionId, targetId, initialResult);

        public AgentId AgentId { get; } = agentId;
        public SessionId? SessionId
        {
            get
            {
                lock (_stateGate)
                    return field;
            }
            private set
            {
                lock (_stateGate)
                    field = value;
            }
        } = sessionId;
        public AgentBackendKind BackendKind => AgentBackendKind.A2a;
        public string TargetId { get; } = targetId;
        internal bool IsCompleted
        {
            get
            {
                lock (_stateGate)
                    return _latest.Completed;
            }
        }

        /// <summary>Sends a message over A2A; steering dispatches non-blocking, control intents are rejected, and caller identity follows transport auth.</summary>
        public async Task<AgentExecutionSnapshot> SendAsync(
            string message,
            AgentMessageIntent intent = AgentMessageIntent.Task,
            MessagePrincipal? sender = null,
            CancellationToken cancellationToken = default)
        {
            if (intent == AgentMessageIntent.Control)
                throw new NotSupportedException("A2A execution handles do not support Control messages.");
            string? contextIdSnapshot;
            lock (_stateGate)
                contextIdSnapshot = _contextId;
            var result = await client.SendAsync(
                remoteTarget,
                message,
                wait: false,
                waitTimeout,
                contextIdSnapshot,
                cancellationToken).ConfigureAwait(false);
            AgentExecutionSnapshot snapshot;
            lock (_stateGate)
            {
                _taskGeneration++;
                snapshot = UpdateFromResultLocked(result);
            }
            if (intent == AgentMessageIntent.Steer || snapshot.Completed)
                return snapshot;
            return await WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<AgentExecutionSnapshot> WaitForCompletionAsync(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                string? lastTaskId;
                long expectedGeneration;
                lock (_stateGate)
                {
                    if (_latest.Completed || string.IsNullOrEmpty(_lastTaskId))
                        return _latest;
                    lastTaskId = _lastTaskId;
                    expectedGeneration = _taskGeneration;
                }
                var result = await client.PollTaskAsync(
                    remoteTarget,
                    lastTaskId,
                    waitTimeout,
                    AgentId,
                    TargetId,
                    cancellationToken).ConfigureAwait(false);
                lock (_stateGate)
                {
                    if (_taskGeneration != expectedGeneration || !string.Equals(_lastTaskId, lastTaskId, StringComparison.Ordinal))
                    {
                        if (_latest.Completed || string.IsNullOrEmpty(_lastTaskId))
                            return _latest;
                        continue;
                    }
                    return UpdateFromResultLocked(result);
                }
            }
        }

        public async Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            string? lastTaskId;
            long expectedGeneration;
            lock (_stateGate)
            {
                if (string.IsNullOrEmpty(_lastTaskId))
                    return _latest;
                lastTaskId = _lastTaskId;
                expectedGeneration = _taskGeneration;
            }
            var result = await client.GetAsync(remoteTarget, lastTaskId, cancellationToken).ConfigureAwait(false);
            lock (_stateGate)
            {
                return _taskGeneration == expectedGeneration && string.Equals(_lastTaskId, lastTaskId, StringComparison.Ordinal)
                    ? UpdateFromResultLocked(result)
                    : _latest;
            }
        }

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            string? lastTaskId;
            long expectedGeneration;
            lock (_stateGate)
            {
                if (string.IsNullOrEmpty(_lastTaskId))
                    return;
                lastTaskId = _lastTaskId;
                expectedGeneration = _taskGeneration;
            }
            var result = await client.CancelAsync(remoteTarget, lastTaskId, cancellationToken).ConfigureAwait(false);
            lock (_stateGate)
            {
                if (_taskGeneration == expectedGeneration && string.Equals(_lastTaskId, lastTaskId, StringComparison.Ordinal))
                    UpdateFromResultLocked(result);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private AgentExecutionSnapshot UpdateFromResultLocked(A2aTaskResult result)
        {
            if (result.Task is { } task)
            {
                _lastTaskId = task.Id;
                if (!string.IsNullOrEmpty(task.ContextId))
                {
                    _contextId = task.ContextId;
                    SessionId ??= Dsh.Llm.SessionId.Create(task.ContextId);
                }
            }
            _latest = ToSnapshot(AgentId, SessionId, TargetId, result);
            return _latest;
        }

        private static AgentExecutionSnapshot ToSnapshot(
            AgentId agentId,
            SessionId? sessionId,
            string targetId,
            A2aTaskResult? result)
        {
            if (result is null)
            {
                return AgentExecutionSnapshotFactory.Create(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    AgentLifecycleState.Idle);
            }

            if (result.Task is not { } task)
            {
                return AgentExecutionSnapshotFactory.FromRemoteTaskState(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    result.Ok ? "completed" : "failed",
                    result.Answer,
                    result.Error,
                    result.Ok,
                    "A2A");
            }

            return AgentExecutionSnapshotFactory.FromRemoteTaskState(
                agentId,
                sessionId,
                AgentBackendKind.A2a,
                targetId,
                task.State,
                task.Answer ?? result.Answer,
                task.Error ?? result.Error,
                result.Ok,
                "A2A");
        }
    }
}
