using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Agent;

/** Dispatches agents across local and registered remote execution backends. */
public sealed class AgentExecutionRouter : Service
{
    public const string ServiceName = "agentExecutionRouter";

    private readonly Lock _gate = new();
    private readonly List<IAgentExecutionBackend> _backends = [];

    public AgentExecutionRouter(Context ctx) : base(ctx, ServiceName)
    {
        _ = RegisterBackend(new LocalAgentExecutionBackend(ctx));
    }

    public IDisposable RegisterBackend(IAgentExecutionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        lock (_gate)
        {
            if (_backends.Any(existing => existing.Kind == backend.Kind))
                throw new InvalidOperationException($"execution backend for kind \"{backend.Kind}\" is already registered");
            _backends.Add(backend);
        }
        return new CallbackDisposable(() =>
        {
            lock (_gate)
                _backends.Remove(backend);
        });
    }

    public async Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var backends = SnapshotBackends();
        foreach (var backend in backends)
        {
            if (request.PreferredBackend is { } preferred && backend.Kind != preferred)
                continue;
            if (backend.CanHandle(request))
                return await backend.DispatchAsync(request, cancellationToken).ConfigureAwait(false);
        }
        throw new InvalidOperationException("no registered execution backend can handle the agent dispatch request");
    }

    private List<IAgentExecutionBackend> SnapshotBackends()
    {
        lock (_gate)
            return [.. _backends];
    }

}
