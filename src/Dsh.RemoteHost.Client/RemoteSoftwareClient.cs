using System.Collections.Concurrent;
using Dsh.RemoteHost.Rpc;
using Dsh.Workspace;

namespace Dsh.RemoteHost;

public sealed class RemoteSoftwareClient : IWorkspaceSoftware
{
    private readonly ISoftwareRpc _rpc;
    private readonly ConcurrentDictionary<string, Action<RemoteSoftwareEvent>> _listeners = new(StringComparer.Ordinal);

    internal RemoteSoftwareClient(RemoteHostClient owner, ISoftwareRpc rpc)
    {
        _ = owner;
        _rpc = rpc;
    }

    public Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing = true, CancellationToken cancellationToken = default)
        => _rpc.EnsureAsync(new RemoteSoftwareEnsureRequest(installIfMissing), cancellationToken);

    public Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest = false, CancellationToken cancellationToken = default)
        => _rpc.StatusAsync(new RemoteSoftwareStatusRequest(refreshLatest), cancellationToken);

    public Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
        => _rpc.PlanAsync(new RemoteSoftwarePlanRequest(operation, items), cancellationToken);

    public async Task<RemoteSoftwareRunResult> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force = false,
        Action<RemoteSoftwareEvent>? onEvent = null,
        string? planId = null,
        CancellationToken cancellationToken = default)
    {
        if (onEvent is not null)
            _listeners[runId] = onEvent;
        try
        {
            return await _rpc.RunAsync(new RemoteSoftwareRunRequest(runId, operation, items, force, planId), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _listeners.TryRemove(runId, out _);
        }
    }

    public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
        => _rpc.CancelAsync(new RemoteSoftwareCancelRequest(runId), cancellationToken);

    public Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
        => _rpc.ExplainAsync(new RemoteSoftwareExplainRequest(itemId), cancellationToken);

    internal Task OnEventAsync(RemoteSoftwareEvent frame)
    {
        if (_listeners.TryGetValue(frame.RunId, out var listener))
            listener(frame);
        return Task.CompletedTask;
    }
}
