using System.Text;
using Dsh.Fabric.Runtime.Iroh;
using Dsh.Fabric.Runtime.Services;

namespace Dsh.Fabric.Runtime;

/** Coordinates the Host-embedded peer endpoint, Control protocol, remote service dispatchers, and local IPC server. */
public sealed class FabricRuntimeHost : IAsyncDisposable
{
    private const int MaximumUnixSocketPathBytes = 104;
    private readonly FabricStateStore _state;
    private readonly IFabricPeerTransportProvider _transportProvider;
    private readonly IFabricPeerEndpoint _endpoint;
    private readonly FabricControlProtocol _control;
    private readonly FabricActiveSessions _sessions;
    private readonly FabricProcessManager _processManager;
    private readonly FabricAgentManager _agentManager;
    private readonly FabricHostedServiceManager _hostedServiceManager;
    private readonly FabricServiceDispatcher _serviceDispatcher;
    private readonly FabricLocalServer _localServer;
    private readonly TaskCompletionSource _shutdownTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    private FabricRuntimeHost(
        FabricStateStore state,
        IFabricPeerTransportProvider transportProvider,
        IFabricPeerEndpoint endpoint)
    {
        _state = state;
        _transportProvider = transportProvider;
        _endpoint = endpoint;
        _control = new FabricControlProtocol(endpoint, state);
        _sessions = new FabricActiveSessions(state);
        _processManager = new FabricProcessManager();
        _agentManager = new FabricAgentManager(state, _processManager);
        _hostedServiceManager = new FabricHostedServiceManager(state);
        var filesService = new FabricFilesService(state);
        _serviceDispatcher = new FabricServiceDispatcher(
            state, _sessions, filesService, _processManager, _agentManager, _hostedServiceManager);
        _localServer = new FabricLocalServer(
            state, endpoint, _control, _processManager, _agentManager, _hostedServiceManager, RequestShutdown);
    }

    public static bool IsNativeTransportAvailable => IrohPeerTransportProvider.Instance.IsAvailable;
    internal IFabricPeerTransportProvider TransportProvider => _transportProvider;
    public string StateDirectory => _state.StateDirectory;
    public string EndpointId => _endpoint.EndpointId;
    public Task ShutdownTask => _shutdownTcs.Task;

    /** Starts an embedded Fabric node inside a Host, returning null when the optional native transport is unavailable or the Unix socket path exceeds OS bounds. */
    public static Task<FabricRuntimeHost?> TryStartAsync(string stateDirectory, CancellationToken cancellationToken = default)
        => TryStartAsync(stateDirectory, IrohPeerTransportProvider.Instance, cancellationToken);

    internal static async Task<FabricRuntimeHost?> TryStartAsync(
        string stateDirectory,
        IFabricPeerTransportProvider? transportProvider,
        CancellationToken cancellationToken = default)
    {
        var provider = transportProvider ?? IrohPeerTransportProvider.Instance;
        if (!provider.IsAvailable)
            return null;
        var fullStateDir = Path.GetFullPath(stateDirectory);
        if (!OperatingSystem.IsWindows()
            && Encoding.UTF8.GetByteCount(Path.Combine(fullStateDir, "run-v1", "control.sock")) >= MaximumUnixSocketPathBytes)
            return null;
        return await StartAsync(fullStateDir, provider, cancellationToken).ConfigureAwait(false);
    }

    public static Task<FabricRuntimeHost> StartAsync(string stateDirectory, CancellationToken cancellationToken = default)
        => StartAsync(stateDirectory, IrohPeerTransportProvider.Instance, cancellationToken);

    internal static async Task<FabricRuntimeHost> StartAsync(
        string stateDirectory,
        IFabricPeerTransportProvider? transportProvider,
        CancellationToken cancellationToken = default)
    {
        var provider = transportProvider ?? IrohPeerTransportProvider.Instance;
        var fullStateDir = Path.GetFullPath(stateDirectory);
        var identity = FabricIdentity.LoadOrCreate(fullStateDir);
        var state = FabricStateStore.Load(fullStateDir, identity);
        var hasRelay = state.HasPublicRelayConfigured;
        var endpoint = await provider.BindAsync(
            identity.Seed.ToArray(),
            [FabricProtocolConstants.ControlAlpn, FabricProtocolConstants.ServiceAlpn],
            enableRelay: hasRelay,
            discovery: hasRelay ? FabricPeerDiscoveryMode.All : FabricPeerDiscoveryMode.Mdns,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var host = new FabricRuntimeHost(state, provider, endpoint);
        try
        {
            var runDir = Path.Combine(fullStateDir, "run-v1");
            Directory.CreateDirectory(runDir);
            host._acceptLoop = Task.Run(() => host.RunAcceptLoopAsync(host._cts.Token), CancellationToken.None);
            await host.ReconnectKnownPeersAsync(cancellationToken).ConfigureAwait(false);
            host._localServer.Start(host._cts.Token);
            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReconnectKnownPeersAsync(CancellationToken cancellationToken)
    {
        var peers = await _state.GetActivePeerEndpointIdsAsync(cancellationToken).ConfigureAwait(false);
        if (peers.Count == 0)
            return;

        using var syncCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        syncCts.CancelAfter(TimeSpan.FromSeconds(3));
        await Task.WhenAll(peers.Select(async peerId =>
        {
            try { _ = await _control.SyncWithPeerAsync(peerId, syncCts.Token).WaitAsync(syncCts.Token).ConfigureAwait(false); }
            catch { }
        })).ConfigureAwait(false);
    }

    public void RequestShutdown() => _shutdownTcs.TrySetResult();

    private async Task RunAcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            (string Alpn, IFabricPeerConnection Connection)? accepted;
            try
            {
                accepted = await _endpoint.AcceptAnyAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                continue;
            }

            if (accepted is null)
                break;

            var (alpn, connection) = accepted.Value;
            if (!connection.IsValid || string.IsNullOrEmpty(alpn))
                continue;

            _ = Task.Run(async () =>
            {
                await using (connection)
                {
                    if (alpn == FabricProtocolConstants.ControlAlpn)
                        await _control.HandleConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
                    else if (alpn == FabricProtocolConstants.ServiceAlpn)
                        await _serviceDispatcher.HandleConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        await _localServer.DisposeAsync().ConfigureAwait(false);
        _hostedServiceManager.Dispose();
        _agentManager.Dispose();
        _processManager.Dispose();
        _sessions.Dispose();
        await _endpoint.DisposeAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
