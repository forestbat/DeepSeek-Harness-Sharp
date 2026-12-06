namespace Dsh.Fabric.Runtime.Iroh;

/** Managed owner of a bound `iroh::Endpoint` handle, its ALPN listeners, and outbound peer connections. */
internal sealed class IrohEndpoint : IFabricPeerEndpoint
{
    private const ulong OnlineTimeoutMilliseconds = 10_000;
    private readonly IrohNativeBindings _native;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private nint _endpoint;
    private int _disposed;
    private int _activeCalls;

    private IrohEndpoint(IrohNativeBindings native, nint endpoint, byte[] publicKeyBytes)
    {
        _native = native;
        _endpoint = endpoint;
        PublicKeyBytes = publicKeyBytes;
        EndpointId = Convert.ToHexStringLower(publicKeyBytes);
    }

    public byte[] PublicKeyBytes { get; }
    public string EndpointId { get; }
    public IReadOnlyList<string> ListenAddresses => [];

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

    private nint TryEnterCall()
    {
        Interlocked.Increment(ref _activeCalls);
        var ep = Volatile.Read(ref _endpoint);
        if (Volatile.Read(ref _disposed) != 0 || ep == 0)
        {
            ExitCall();
            return 0;
        }
        return ep;
    }

    private void ExitCall()
    {
        if (Interlocked.Decrement(ref _activeCalls) == 0 && Volatile.Read(ref _disposed) != 0)
            _drained.TrySetResult();
    }

    public async Task<string> GetTicketAsync(IReadOnlyList<string>? extraRelayUrls = null, CancellationToken cancellationToken = default)
    {
        var ep = TryEnterCall();
        if (ep == 0)
            throw new ObjectDisposedException(nameof(IrohEndpoint));
        try
        {
            return await Task.Run(() => _native.GetEndpointTicket(ep, extraRelayUrls), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ExitCall();
        }
    }

    public async Task<IFabricPeerConnection> ConnectAsync(string targetEndpointIdOrTicket, string alpn, CancellationToken cancellationToken = default)
    {
        var ep = TryEnterCall();
        if (ep == 0)
            throw new ObjectDisposedException(nameof(IrohEndpoint));
        try
        {
            var (conn, remoteId) = await Task.Factory.StartNew(
                () => _native.ConnectEndpoint(ep, targetEndpointIdOrTicket, alpn),
                cancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
            return new IrohConnection(_native, conn, remoteId);
        }
        finally
        {
            ExitCall();
        }
    }

    public async Task<(string Alpn, IFabricPeerConnection Connection)?> AcceptAnyAsync(CancellationToken cancellationToken = default)
    {
        var ep = TryEnterCall();
        if (ep == 0)
            return null;
        try
        {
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
        finally
        {
            ExitCall();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        var ep = Volatile.Read(ref _endpoint);
        if (ep == 0)
            return;
        // Close the underlying iroh endpoint first so any in-flight AcceptAnyConnection/ConnectEndpoint unwinds cleanly,
        // then wait until no call borrows the FFI handle before freeing Box<Endpoint>.
        await Task.Run(() => _native.ShutdownEndpoint(ep)).ConfigureAwait(false);
        if (Volatile.Read(ref _activeCalls) > 0)
            await _drained.Task.ConfigureAwait(false);
        var handle = Interlocked.Exchange(ref _endpoint, 0);
        if (handle != 0)
            await Task.Run(() => _native.FreeEndpoint(handle)).ConfigureAwait(false);
    }
}
