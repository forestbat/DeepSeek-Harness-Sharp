namespace Dsh.Fabric.Runtime.Iroh;

/** Managed owner of an authenticated `iroh::Connection` handle supporting bidirectional QUIC streams. */
internal sealed class IrohConnection(IrohNativeBindings native, nint connection, string remoteEndpointId) : IFabricPeerConnection
{
    private nint _connection = connection;
    private int _disposed;

    public string RemoteEndpointId => remoteEndpointId;
    public bool IsValid => Volatile.Read(ref _connection) != 0;

    public async Task<FabricPeerStream> OpenBiAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var conn = Volatile.Read(ref _connection);
        var (send, recv) = await Task.Factory.StartNew(
            () => native.OpenBiStream(conn),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
        return new IrohBiStream(native, send, recv);
    }

    public async Task<FabricPeerStream?> AcceptBiAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;
        var conn = Volatile.Read(ref _connection);
        if (conn == 0)
            return null;
        var (ok, send, recv) = await Task.Factory.StartNew(
            () => native.AcceptBiStream(conn),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
        return ok ? new IrohBiStream(native, send, recv) : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var conn = Interlocked.Exchange(ref _connection, 0);
        if (conn == 0)
            return;
        await Task.Run(() => native.CloseConnection(conn)).ConfigureAwait(false);
    }
}
