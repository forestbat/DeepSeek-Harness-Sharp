using System.Collections.Concurrent;

namespace Dsh.Ma2a.Runtime.Services;

internal sealed class Ma2aSessionLease(
    long id,
    string peerEndpointId,
    string capability,
    string exposureKind,
    Func<Ma2aExposureRecord, bool>? exposureFilter,
    CancellationTokenSource cts) : IDisposable
{
    public long Id => id;
    public string PeerEndpointId => peerEndpointId;
    public string Capability => capability;
    public string ExposureKind => exposureKind;
    public Func<Ma2aExposureRecord, bool>? ExposureFilter => exposureFilter;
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
internal sealed class Ma2aActiveSessions : IDisposable
{
    private readonly Ma2aStateStore _state;
    private readonly ConcurrentDictionary<long, Ma2aSessionLease> _sessions = new();
    private long _nextId;

    public Ma2aActiveSessions(Ma2aStateStore state)
    {
        _state = state;
        _state.AuthorizationChanged += HandleAuthorizationChanged;
    }

    public Ma2aSessionLease Register(
        string peerEndpointId,
        string capability,
        string exposureKind,
        Func<Ma2aExposureRecord, bool>? exposureFilter,
        CancellationToken hostToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        var lease = new Ma2aSessionLease(id, peerEndpointId, capability, exposureKind, exposureFilter, cts);
        _sessions[id] = lease;
        return lease;
    }

    public void Unregister(Ma2aSessionLease lease)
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
