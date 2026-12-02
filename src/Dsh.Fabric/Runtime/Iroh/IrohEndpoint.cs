namespace Dsh.Fabric.Runtime.Iroh;

/** Managed owner of a bound `iroh::Endpoint` handle, its ALPN listeners, and outbound peer connections. */
internal sealed class IrohEndpoint : IAsyncDisposable
{
    private const ulong OnlineTimeoutMilliseconds = 10_000;
    private readonly IrohNativeBindings _native;
    private nint _endpoint;
    private int _disposed;

    private IrohEndpoint(IrohNativeBindings native, nint endpoint, byte[] publicKeyBytes)
    {
        _native = native;
        _endpoint = endpoint;
        PublicKeyBytes = publicKeyBytes;
        EndpointId = Convert.ToHexStringLower(publicKeyBytes);
    }

    public byte[] PublicKeyBytes { get; }
    public string EndpointId { get; }

    public static async Task<IrohEndpoint> BindAsync(
        byte[] secretKeySeed,
        IReadOnlyList<string> alpnProtocols,
        bool enableRelay = true,
        IrohDiscoveryConfig discovery = IrohDiscoveryConfig.All,
        string? libraryPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secretKeySeed);
        if (secretKeySeed.Length != 32)
            throw new ArgumentException("Iroh secret keys require a 32-byte Ed25519 seed.", nameof(secretKeySeed));
        cancellationToken.ThrowIfCancellationRequested();

        var native = IrohNativeBindings.Load(libraryPath);
        var (ep, pubKey) = await Task.Factory.StartNew(
            () => native.BindEndpoint(secretKeySeed, alpnProtocols, enableRelay, discovery, OnlineTimeoutMilliseconds),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
        return new IrohEndpoint(native, ep, pubKey);
    }

    public async Task<string> GetTicketAsync(IReadOnlyList<string>? extraRelayUrls = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var ep = Volatile.Read(ref _endpoint);
        return await Task.Run(() => _native.GetEndpointTicket(ep, extraRelayUrls), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IrohConnection> ConnectAsync(string targetEndpointIdOrTicket, string alpn, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var ep = Volatile.Read(ref _endpoint);
        var (conn, remoteId) = await Task.Factory.StartNew(
            () => _native.ConnectEndpoint(ep, targetEndpointIdOrTicket, alpn),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
        return new IrohConnection(_native, conn, remoteId);
    }

    public async Task<(string Alpn, IrohConnection Connection)?> AcceptAnyAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;
        var ep = Volatile.Read(ref _endpoint);
        if (ep == 0)
            return null;
        var (status, alpn, conn, remoteId) = await Task.Factory.StartNew(
            () => _native.AcceptAnyConnection(ep),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
        if (status == IrohEndpointResult.IncomingError || (status == IrohEndpointResult.AcceptFailed && Volatile.Read(ref _disposed) == 0))
            return ("", new IrohConnection(_native, 0, ""));
        if (status != IrohEndpointResult.Ok)
            return Volatile.Read(ref _disposed) != 0
                ? null
                : throw new IOException($"Failed to accept iroh connection: {status}");
        return (alpn, new IrohConnection(_native, conn, remoteId));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var ep = Interlocked.Exchange(ref _endpoint, 0);
        if (ep == 0)
            return;
        await Task.Run(() => _native.CloseEndpoint(ep)).ConfigureAwait(false);
    }
}
