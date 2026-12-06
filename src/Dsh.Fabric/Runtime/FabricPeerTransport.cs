namespace Dsh.Fabric.Runtime;

/** Transport-neutral bidirectional peer stream supporting half-close signaling on its outbound side. */
internal abstract class FabricPeerStream : Stream
{
    public abstract Task FinishSendAsync(CancellationToken cancellationToken = default);
}

/** Authenticated bidirectional peer connection capable of opening and accepting peer streams. */
internal interface IFabricPeerConnection : IAsyncDisposable
{
    string RemoteEndpointId { get; }
    bool IsValid { get; }
    Task<FabricPeerStream> OpenBiAsync(CancellationToken cancellationToken = default);
    Task<FabricPeerStream?> AcceptBiAsync(CancellationToken cancellationToken = default);
}

/** Bound local peer transport endpoint supporting peer dialing, incoming accepts, and address tickets. */
internal interface IFabricPeerEndpoint : IAsyncDisposable
{
    byte[] PublicKeyBytes { get; }
    string EndpointId { get; }
    IReadOnlyList<string> ListenAddresses { get; }
    Task<string> GetTicketAsync(IReadOnlyList<string>? extraRelayUrls = null, CancellationToken cancellationToken = default);
    Task<IFabricPeerConnection> ConnectAsync(string targetEndpointIdOrTicket, string alpn, CancellationToken cancellationToken = default);
    Task<(string Alpn, IFabricPeerConnection Connection)?> AcceptAnyAsync(CancellationToken cancellationToken = default);
}

/** Peer discovery mode requested when binding a peer transport endpoint. */
internal enum FabricPeerDiscoveryMode
{
    Mdns,
    All,
}

/** Transport provider binding peer endpoints when the backing transport is available. */
internal interface IFabricPeerTransportProvider
{
    bool IsAvailable { get; }
    Task<IFabricPeerEndpoint> BindAsync(
        byte[] secretKeySeed,
        IReadOnlyList<string> alpnProtocols,
        bool enableRelay = true,
        FabricPeerDiscoveryMode discovery = FabricPeerDiscoveryMode.All,
        CancellationToken cancellationToken = default);
}
