using System.Collections.Concurrent;

namespace Dsh.Fabric.Runtime.Services;

internal sealed class FabricSessionLease(
    long id,
    string peerEndpointId,
    string capability,
    string exposureKind,
    Func<FabricExposureRecord, bool>? exposureFilter,
    CancellationTokenSource cts) : IDisposable
{
    public long Id => id;
    public string PeerEndpointId => peerEndpointId;
    public string Capability => capability;
    public string ExposureKind => exposureKind;
    public Func<FabricExposureRecord, bool>? ExposureFilter => exposureFilter;
    public bool RevokedByAuthorization { get; private set; }
    public CancellationToken Token => cts.Token;

    public void Revoke()
    {
        RevokedByAuthorization = true;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose() => cts.Dispose();
}

/** Tracks live remote service streams so grant/exposure withdrawal terminates them promptly. */
internal sealed class FabricActiveSessions : IDisposable
{
    private readonly FabricStateStore _state;
    private readonly ConcurrentDictionary<long, FabricSessionLease> _sessions = new();
    private long _nextId;

    public FabricActiveSessions(FabricStateStore state)
    {
        _state = state;
        _state.AuthorizationChanged += HandleAuthorizationChanged;
    }

    public FabricSessionLease Register(
        string peerEndpointId,
        string capability,
        string exposureKind,
        Func<FabricExposureRecord, bool>? exposureFilter,
        CancellationToken hostToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        var lease = new FabricSessionLease(id, peerEndpointId, capability, exposureKind, exposureFilter, cts);
        _sessions[id] = lease;
        return lease;
    }

    public void Unregister(FabricSessionLease lease)
    {
        _sessions.TryRemove(lease.Id, out _);
        lease.Dispose();
    }

    private void HandleAuthorizationChanged()
    {
        _ = Task.Run(async () =>
        {
            foreach (var lease in _sessions.Values)
            {
                var authorized = await _state.IsAuthorizedForServiceAsync(
                    lease.PeerEndpointId,
                    lease.Capability,
                    lease.ExposureKind,
                    lease.ExposureFilter,
                    CancellationToken.None).ConfigureAwait(false);
                if (!authorized)
                    lease.Revoke();
            }
        });
    }

    public void Dispose() => _state.AuthorizationChanged -= HandleAuthorizationChanged;
}
