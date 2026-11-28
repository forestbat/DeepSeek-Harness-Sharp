using System.Collections.Concurrent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.A2A;

public sealed class A2aAgentExecutionBackend : IAgentExecutionBackend
{
    public const string TargetPrefix = "a2a:";
    private const int DefaultTimeoutSeconds = 120;

    private readonly IReadOnlyDictionary<string, A2aRemoteSettings> _remotes;
    private readonly A2aRemoteClient _client;
    private readonly ConcurrentDictionary<AgentId, A2aExecutionHandle> _handles = new();

    public A2aAgentExecutionBackend(
        IReadOnlyDictionary<string, A2aRemoteSettings> remotes,
        OutboundProxy? proxy = null)
        : this(remotes, new A2aRemoteClient(remotes, proxy))
    {
    }

    public A2aAgentExecutionBackend(
        IReadOnlyDictionary<string, A2aRemoteSettings> remotes,
        A2aRemoteClient client)
    {
        _remotes = remotes;
        _client = client;
    }

    public AgentBackendKind Kind => AgentBackendKind.A2a;

    public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targets = _remotes.Select(entry => new RemoteExecutionTarget(
            TargetId: $"{TargetPrefix}{entry.Key}",
            Kind: AgentBackendKind.A2a,
            DisplayName: entry.Key,
            Endpoint: A2aRemoteClient.SanitizeEndpoint(entry.Value.Url),
            Available: !string.IsNullOrWhiteSpace(entry.Value.Url),
            Capabilities: ["a2a"])).ToList();
        return Task.FromResult<IReadOnlyList<RemoteExecutionTarget>>(targets);
    }

    public bool CanHandle(AgentDispatchRequest request)
    {
        if (request.TargetId is { Length: > 0 } targetId)
            return targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase);
        return request.PreferredBackend == AgentBackendKind.A2a;
    }

    public async Task<IAgentExecutionHandle> DispatchAsync(
        AgentDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateDispatchRequest(request);
        var (remoteTarget, safeTargetId) = ResolveRemoteTarget(request);
        var contextId = request.SessionId?.Value ?? request.AgentId?.Value;
        var prompt = request.Prompt ?? "";
        var result = await _client.SendAsync(
            remoteTarget,
            prompt,
            request.WaitForCompletion,
            DefaultTimeoutSeconds,
            contextId,
            cancellationToken).ConfigureAwait(false);

        var resolvedContextId = result.Task?.ContextId is { Length: > 0 } ctxId ? ctxId : contextId;
        var agentId = request.AgentId ?? AgentId.Create(resolvedContextId ?? result.Task?.Id ?? Guid.NewGuid().ToString("N"));
        var sessionId = resolvedContextId is { Length: > 0 } ? SessionId.Create(resolvedContextId) : (SessionId?)null;
        var handle = new A2aExecutionHandle(_client, remoteTarget, safeTargetId, agentId, sessionId, resolvedContextId, result);
        _handles[agentId] = handle;
        return handle;
    }

    public async Task<IAgentExecutionHandle?> AttachAsync(
        AgentId agentId,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        if (_handles.TryGetValue(agentId, out var existing))
            return existing;
        if (string.IsNullOrWhiteSpace(targetId) || !targetId.StartsWith(TargetPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var remoteTarget = targetId[TargetPrefix.Length..];
        if (remoteTarget.Length == 0)
            return null;
        var safeTargetId = SanitizeTargetId(targetId);
        try
        {
            var tasks = await _client.ListAsync(remoteTarget, agentId.Value, 10, cancellationToken).ConfigureAwait(false);
            var latest = tasks.Tasks.LastOrDefault();
            var seedResult = latest is null ? null : new A2aTaskResult(true, latest, latest.Answer, latest.Error);
            var handle = new A2aExecutionHandle(
                _client,
                remoteTarget,
                safeTargetId,
                agentId,
                SessionId.Create(agentId.Value),
                agentId.Value,
                seedResult);
            _handles[agentId] = handle;
            return handle;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return null;
        }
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
        if (request.AgentPreset is { Length: > 0 })
            throw new NotSupportedException($"A2A execution backend does not support agent preset \"{request.AgentPreset}\".");
        if (request.AgentOptions is { } opt
            && (opt.Provider is { Length: > 0 }
                || opt.Model is { Length: > 0 }
                || opt.ReasoningEffort is not null
                || opt.MaxTokens is not null))
        {
            throw new NotSupportedException("A2A execution backend does not support overriding model or provider options.");
        }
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
        var first = _remotes.Keys.FirstOrDefault()
            ?? throw new InvalidOperationException("No A2A remotes are configured.");
        return (first, $"{TargetPrefix}{first}");
    }

    private sealed class A2aExecutionHandle(
        A2aRemoteClient client,
        string remoteTarget,
        string targetId,
        AgentId agentId,
        SessionId? sessionId,
        string? contextId,
        A2aTaskResult? initialResult) : IAgentExecutionHandle
    {
        private string? _contextId = contextId;
        private string? _lastTaskId = initialResult?.Task?.Id;
        private AgentExecutionSnapshot _latest = ToSnapshot(agentId, sessionId, targetId, initialResult);

        public AgentId AgentId { get; } = agentId;
        public SessionId? SessionId { get; private set; } = sessionId;
        public AgentBackendKind BackendKind => AgentBackendKind.A2a;
        public string TargetId { get; } = targetId;

        public async Task<AgentExecutionSnapshot> SendAsync(
            string message,
            AgentMessageIntent intent = AgentMessageIntent.Task,
            MessagePrincipal? sender = null,
            CancellationToken cancellationToken = default)
        {
            var result = await client.SendAsync(
                remoteTarget,
                message,
                wait: true,
                DefaultTimeoutSeconds,
                _contextId,
                cancellationToken).ConfigureAwait(false);
            UpdateFromResult(result);
            return _latest;
        }

        public async Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_lastTaskId))
                return _latest;
            var result = await client.GetAsync(remoteTarget, _lastTaskId, cancellationToken).ConfigureAwait(false);
            UpdateFromResult(result);
            return _latest;
        }

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(_lastTaskId))
                return;
            var result = await client.CancelAsync(remoteTarget, _lastTaskId, cancellationToken).ConfigureAwait(false);
            UpdateFromResult(result);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private void UpdateFromResult(A2aTaskResult result)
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
        }

        private static AgentExecutionSnapshot ToSnapshot(
            AgentId agentId,
            SessionId? sessionId,
            string targetId,
            A2aTaskResult? result)
        {
            if (result is null)
            {
                return new AgentExecutionSnapshot(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    AgentLifecycleState.Idle,
                    UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }

            if (result.Task is not { } task)
            {
                var directFailed = !result.Ok || result.Error is { Length: > 0 };
                var directError = directFailed ? (result.Error ?? "A2A request failed") : null;
                return new AgentExecutionSnapshot(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    AgentLifecycleState.Idle,
                    Summary: directFailed ? directError : result.Answer,
                    Completed: true,
                    Output: directFailed ? null : result.Answer,
                    Error: directError,
                    UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Outcome: directFailed ? AgentExecutionOutcome.Failed : AgentExecutionOutcome.Completed);
            }

            var terminal = task.State is "Completed" or "Failed" or "Canceled" or "Rejected";
            var state = task.State switch
            {
                "Canceled" => AgentLifecycleState.Disposed,
                "Completed" or "Failed" or "Rejected" => AgentLifecycleState.Idle,
                _ => AgentLifecycleState.Active,
            };
            if (task.State == "Canceled")
            {
                var cancelError = task.Error ?? result.Error ?? "A2A task was cancelled";
                return new AgentExecutionSnapshot(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    state,
                    Summary: cancelError,
                    Completed: true,
                    Output: null,
                    Error: cancelError,
                    UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Outcome: AgentExecutionOutcome.Cancelled);
            }
            if (task.State is "Failed" or "Rejected" || !result.Ok)
            {
                var failError = task.Error ?? result.Error ?? $"A2A task ended with state {task.State}";
                return new AgentExecutionSnapshot(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    state,
                    Summary: failError,
                    Completed: terminal || !result.Ok,
                    Output: null,
                    Error: failError,
                    UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Outcome: AgentExecutionOutcome.Failed);
            }
            var output = task.Answer ?? result.Answer;
            if (task.State == "Completed")
            {
                return new AgentExecutionSnapshot(
                    agentId,
                    sessionId,
                    AgentBackendKind.A2a,
                    targetId,
                    state,
                    Summary: output,
                    Completed: true,
                    Output: output,
                    Error: null,
                    UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Outcome: AgentExecutionOutcome.Completed);
            }
            return new AgentExecutionSnapshot(
                agentId,
                sessionId,
                AgentBackendKind.A2a,
                targetId,
                state,
                Summary: output,
                Completed: false,
                Output: output,
                Error: null,
                UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Outcome: null);
        }
    }
}
