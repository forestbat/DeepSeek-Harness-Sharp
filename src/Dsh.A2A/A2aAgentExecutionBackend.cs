using System.Collections.Concurrent;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.A2A;

public sealed class A2aAgentExecutionBackend : IAgentExecutionBackend
{
    public const string TargetPrefix = "a2a:";
    private const int DefaultTimeoutSeconds = 120;
    private const int MaxTrackedHandles = 256;

    private readonly IReadOnlyDictionary<string, A2aRemoteSettings> _remotes;
    private readonly A2aRemoteClient _client;
    private readonly BoundedCache<AgentId, A2aExecutionHandle> _handles = new(MaxTrackedHandles);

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
        => AgentTargetResolver.MatchesBackend(request, AgentBackendKind.A2a, TargetPrefix);

    public async Task<IAgentExecutionHandle> DispatchAsync(
        AgentDispatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateDispatchRequest(request);
        var (remoteTarget, safeTargetId) = ResolveRemoteTarget(request);
        var contextId = A2aContextMapping.ResolveDispatchContextId(request);
        var prompt = request.Prompt ?? "";
        var result = await _client.SendAsync(
            remoteTarget,
            prompt,
            request.WaitForCompletion,
            DefaultTimeoutSeconds,
            contextId,
            cancellationToken).ConfigureAwait(false);

        var resolvedContextId = A2aContextMapping.PreferReturnedContextId(result.Task?.ContextId, contextId);
        var agentId = request.AgentId ?? AgentId.Create(resolvedContextId ?? result.Task?.Id ?? Guid.NewGuid().ToString("N"));
        var sessionId = resolvedContextId is { Length: > 0 } ? SessionId.Create(resolvedContextId) : (SessionId?)null;
        var handle = new A2aExecutionHandle(_client, remoteTarget, safeTargetId, agentId, sessionId, resolvedContextId, result);
        _handles.Set(agentId, handle, static h => h.IsCompleted);
        return handle;
    }

    public async Task<IAgentExecutionHandle?> AttachAsync(
        AgentId agentId,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        if (_handles.TryGet(agentId) is { } existing)
            return existing;
        if (AgentTargetResolver.ParsePrefixedTarget(targetId, TargetPrefix) is not { } remoteTarget)
            return null;
        var safeTargetId = SanitizeTargetId(targetId!);
        try
        {
            var tasks = await _client.ListAsync(remoteTarget, agentId.Value, 10, cancellationToken).ConfigureAwait(false);
            if (tasks.Tasks is not { Count: > 0 })
                return null;
            var latest = tasks.Tasks[^1];
            var seedResult = new A2aTaskResult(true, latest, latest.Answer, latest.Error);
            var handle = new A2aExecutionHandle(
                _client,
                remoteTarget,
                safeTargetId,
                agentId,
                SessionId.Create(agentId.Value),
                agentId.Value,
                seedResult);
            _handles.Set(agentId, handle, static h => h.IsCompleted);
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
        if (AgentTargetResolver.HasExplicitModelOptions(request.AgentOptions))
            throw new NotSupportedException("A2A execution backend does not support overriding model or provider options.");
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
        internal bool IsCompleted => _latest.Completed;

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

    private sealed class BoundedCache<TKey, TValue>(int maxEntries)
        where TKey : notnull
        where TValue : class
    {
        private readonly int _maxEntries = maxEntries >= 1 ? maxEntries : throw new ArgumentOutOfRangeException(nameof(maxEntries));
        private readonly Lock _gate = new();
        private readonly Dictionary<TKey, TValue> _map = [];
        private readonly Queue<TKey> _order = [];

        public TValue? TryGet(TKey key)
        {
            lock (_gate)
                return _map.GetValueOrDefault(key);
        }

        public void Set(TKey key, TValue value, Func<TValue, bool>? isEvictableFirst = null)
        {
            lock (_gate)
            {
                if (!_map.ContainsKey(key))
                {
                    if (_map.Count >= _maxEntries && isEvictableFirst is not null)
                    {
                        foreach (var (k, v) in _map.ToList())
                        {
                            if (isEvictableFirst(v))
                                _map.Remove(k);
                        }
                    }
                    while (_map.Count >= _maxEntries && _order.Count > 0)
                        _map.Remove(_order.Dequeue());
                    _order.Enqueue(key);
                }
                _map[key] = value;
            }
        }
    }
}
