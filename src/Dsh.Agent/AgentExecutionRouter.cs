using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Agent;

/** Dispatches and attaches agents across local and registered remote execution backends. */
public sealed class AgentExecutionRouter : Service, IAgentExecutionRouter
{
    private readonly Lock _gate = new();
    private readonly List<IAgentExecutionBackend> _backends = [];

    public AgentExecutionRouter(Context ctx) : base(ctx, IAgentExecutionRouter.ServiceName)
    {
        _ = RegisterBackend(new LocalAgentExecutionBackend(ctx));
    }

    public IDisposable RegisterBackend(IAgentExecutionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        lock (_gate)
            _backends.Add(backend);
        return new CallbackDisposable(() =>
        {
            lock (_gate)
                _backends.Remove(backend);
        });
    }

    public async Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
    {
        var backends = SnapshotBackends();
        var targets = new List<RemoteExecutionTarget>();
        foreach (var backend in backends)
        {
            var batch = await backend.ListTargetsAsync(cancellationToken).ConfigureAwait(false);
            targets.AddRange(batch);
        }
        return targets;
    }

    public async Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Ctx.Get<IAgentDiscoveryService>(IAgentDiscoveryService.ServiceName, false) is { } discovery)
        {
            var trust = discovery.FindTrustForTarget(
                agentId: request.AgentId,
                endpoint: request.TargetId,
                targetId: request.TargetId);
            if (trust is not null
                && (trust.Status is AgentTrustStatus.Revoked or AgentTrustStatus.PendingApproval
                    || (discovery.RequiresExplicitTrust(trust.CardId)
                        && (trust.Status != AgentTrustStatus.Trusted || !trust.Permissions.AllowTaskDelegation))))
            {
                throw new UnauthorizedAccessException($"Target '{trust.CardId}' is not trusted for task delegation ({trust.Status}).");
            }
        }
        var backends = SnapshotBackends();
        for (var index = backends.Count - 1; index >= 0; index--)
        {
            var backend = backends[index];
            if (request.PreferredBackend is { } preferred && backend.Kind != preferred)
                continue;
            if (backend.CanHandle(request))
                return await backend.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        }
        throw new InvalidOperationException("no registered execution backend can handle the agent dispatch request");
    }

    public async Task<IAgentExecutionHandle?> AttachAsync(
        AgentId agentId,
        AgentBackendKind? preferredBackend = null,
        string? targetId = null,
        CancellationToken cancellationToken = default)
    {
        var backends = SnapshotBackends();
        for (var index = backends.Count - 1; index >= 0; index--)
        {
            var backend = backends[index];
            if (preferredBackend is { } preferred && backend.Kind != preferred)
                continue;
            if (await backend.AttachAsync(agentId, targetId, cancellationToken).ConfigureAwait(false) is { } handle)
                return handle;
        }
        return null;
    }

    private List<IAgentExecutionBackend> SnapshotBackends()
    {
        lock (_gate)
            return [.. _backends];
    }

}
