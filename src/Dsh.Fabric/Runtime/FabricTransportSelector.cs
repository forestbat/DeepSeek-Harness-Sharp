using Dsh.Fabric.Runtime.Direct;
using Dsh.Fabric.Runtime.Iroh;

namespace Dsh.Fabric.Runtime;

/** Structured startup result describing selected peer transport mode, listen endpoints, and remediation hints. */
public sealed record FabricStartupDiagnostics(
    bool Succeeded,
    string Mode,
    string? EndpointId,
    bool DirectAvailable,
    bool IrohAvailable,
    IReadOnlyList<string> ListenAddresses,
    string? Error,
    string? Remediation);

/** Selects optional native Iroh P2P when present and otherwise defaults to the built-in direct TCP peer transport. */
internal static class FabricTransportSelector
{
    public const string DirectMode = "direct-tcp";
    public const string IrohMode = "iroh-p2p";

    public static bool IsAnyTransportAvailable
        => DirectTcpFabricTransportProvider.Instance.IsAvailable || IrohPeerTransportProvider.Instance.IsAvailable;

    public static (IFabricPeerTransportProvider Provider, string Mode, bool DirectAvailable, bool IrohAvailable) SelectProvider()
    {
        var irohAvailable = IrohNativeLibrary.IsAvailable();
        var directAvailable = DirectTcpFabricTransportProvider.Instance.IsAvailable;
        return irohAvailable
            ? (IrohPeerTransportProvider.Instance, IrohMode, directAvailable, true)
            : (DirectTcpFabricTransportProvider.Instance, DirectMode, directAvailable, false);
    }

    public static async Task<(IFabricPeerEndpoint? Endpoint, FabricStartupDiagnostics Diagnostics)> TryBindAsync(
        FabricIdentity identity,
        IReadOnlyList<string> alpnProtocols,
        bool enableRelay,
        FabricPeerDiscoveryMode discovery,
        CancellationToken cancellationToken)
    {
        var (provider, mode, directAvailable, irohAvailable) = SelectProvider();
        try
        {
            var endpoint = await provider.BindAsync(
                identity.Seed.ToArray(),
                alpnProtocols,
                enableRelay,
                discovery,
                cancellationToken).ConfigureAwait(false);
            return (
                endpoint,
                new FabricStartupDiagnostics(
                    Succeeded: true,
                    Mode: mode,
                    EndpointId: endpoint.EndpointId,
                    DirectAvailable: directAvailable,
                    IrohAvailable: irohAvailable,
                    ListenAddresses: endpoint.ListenAddresses,
                    Error: null,
                    Remediation: null));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var remediation = irohAvailable
                ? "Verify network permissions or inspect optional Iroh native runtime configuration."
                : "Verify loopback/local TCP socket permissions and local Fabric state directory access.";
            return (
                null,
                new FabricStartupDiagnostics(
                    Succeeded: false,
                    Mode: mode,
                    EndpointId: identity.EndpointId,
                    DirectAvailable: directAvailable,
                    IrohAvailable: irohAvailable,
                    ListenAddresses: [],
                    Error: ex.Message,
                    Remediation: remediation));
        }
    }
}
