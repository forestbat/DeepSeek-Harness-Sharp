namespace Dsh.Fabric.Runtime.Iroh;

/** Default `IFabricPeerTransportProvider` backed by the optional `iroh-c-ffi` native library. */
internal sealed class IrohPeerTransportProvider : IFabricPeerTransportProvider
{
    public static IrohPeerTransportProvider Instance { get; } = new();

    public bool IsAvailable => IrohNativeLibrary.IsAvailable();

    public async Task<IFabricPeerEndpoint> BindAsync(
        byte[] secretKeySeed,
        IReadOnlyList<string> alpnProtocols,
        bool enableRelay = true,
        FabricPeerDiscoveryMode discovery = FabricPeerDiscoveryMode.All,
        CancellationToken cancellationToken = default)
    {
        var irohDiscovery = discovery switch
        {
            FabricPeerDiscoveryMode.Mdns => IrohDiscoveryConfig.Mdns,
            FabricPeerDiscoveryMode.All => IrohDiscoveryConfig.All,
            _ => throw new ArgumentOutOfRangeException(nameof(discovery), discovery, "Unknown peer discovery mode."),
        };
        return await IrohEndpoint.BindAsync(
            secretKeySeed,
            alpnProtocols,
            enableRelay,
            irohDiscovery,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
