using System.Text;
using Dsh.Fabric.Runtime.Iroh;
using Dsh.Fabric.Runtime.Services;
using Dsh.Runtime;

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
        IFabricPeerEndpoint endpoint,
        FabricStartupDiagnostics diagnostics,
        PermissionRules? safetyRules)
    {
        _state = state;
        _state.TransportDiagnostics = diagnostics;
        _transportProvider = transportProvider;
        _endpoint = endpoint;
        Diagnostics = diagnostics;
        var securityGuard = new FabricSecurityGuard(safetyRules);
        _control = new FabricControlProtocol(endpoint, state);
        _sessions = new FabricActiveSessions(state);
        _processManager = new FabricProcessManager(securityGuard);
        _agentManager = new FabricAgentManager(state, _processManager);
        _hostedServiceManager = new FabricHostedServiceManager(state);
        var filesService = new FabricFilesService(state, securityGuard);
        _serviceDispatcher = new FabricServiceDispatcher(
            state, _sessions, filesService, _processManager, _agentManager, _hostedServiceManager, securityGuard);
        _localServer = new FabricLocalServer(
            state, endpoint, _control, _processManager, _agentManager, _hostedServiceManager, RequestShutdown);
    }

    public static bool IsNativeTransportAvailable => IrohPeerTransportProvider.Instance.IsAvailable;
    public static bool IsTransportAvailable => FabricTransportSelector.IsAnyTransportAvailable;
    internal IFabricPeerTransportProvider TransportProvider => _transportProvider;
    public FabricStartupDiagnostics Diagnostics { get; }
    public string TransportMode => Diagnostics.Mode;
    public string StateDirectory => _state.StateDirectory;
    public string EndpointId => _endpoint.EndpointId;
    public Task ShutdownTask => _shutdownTcs.Task;

    /** Starts an embedded Fabric node and returns structured diagnostics without throwing on startup failure. */
    public static Task<(FabricRuntimeHost? Host, FabricStartupDiagnostics Diagnostics)> TryStartWithStatusAsync(
        string stateDirectory,
        CancellationToken cancellationToken = default)
        => TryStartWithStatusAsync(stateDirectory, safetyRules: null, cancellationToken);

    /** Starts an embedded Fabric node with optional host safety rules and returns structured diagnostics. */
    public static async Task<(FabricRuntimeHost? Host, FabricStartupDiagnostics Diagnostics)> TryStartWithStatusAsync(
        string stateDirectory,
        PermissionRules? safetyRules,
        CancellationToken cancellationToken = default)
    {
        var fullStateDir = Path.GetFullPath(stateDirectory);
        var (provider, selectedMode, directAvailable, irohAvailable) = FabricTransportSelector.SelectProvider();

        if (!OperatingSystem.IsWindows())
        {
            var sockPath = Path.Combine(fullStateDir, "run-v1", "control.sock");
            if (Encoding.UTF8.GetByteCount(sockPath) >= MaximumUnixSocketPathBytes)
            {
                return (
                    null,
                    new FabricStartupDiagnostics(
                        Succeeded: false,
                        Mode: selectedMode,
                        EndpointId: null,
                        DirectAvailable: directAvailable,
                        IrohAvailable: irohAvailable,
                        ListenAddresses: [],
                        Error: $"Unix domain socket path '{sockPath}' exceeds {MaximumUnixSocketPathBytes - 1} UTF-8 bytes.",
                        Remediation: "Choose a shorter Fabric state directory path so run-v1/control.sock fits within OS socket bounds."));
            }
        }

        FabricIdentity identity;
        FabricStateStore state;
        try
        {
            identity = FabricIdentity.LoadOrCreate(fullStateDir);
            state = FabricStateStore.Load(fullStateDir, identity);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (
                null,
                new FabricStartupDiagnostics(
                    Succeeded: false,
                    Mode: selectedMode,
                    EndpointId: null,
                    DirectAvailable: directAvailable,
                    IrohAvailable: irohAvailable,
                    ListenAddresses: [],
                    Error: ex.Message,
                    Remediation: "Verify Fabric state directory permissions and ensure identity/state files are valid."));
        }

        var hasRelay = state.HasPublicRelayConfigured;
        var (endpoint, bindDiagnostics) = await FabricTransportSelector.TryBindAsync(
            identity,
            [FabricProtocolConstants.ControlAlpn, FabricProtocolConstants.ServiceAlpn],
            enableRelay: hasRelay,
            discovery: hasRelay ? FabricPeerDiscoveryMode.All : FabricPeerDiscoveryMode.Mdns,
            cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
            return (null, bindDiagnostics);

        var host = new FabricRuntimeHost(state, provider, endpoint, bindDiagnostics, safetyRules);
        try
        {
            var runDir = Path.Combine(fullStateDir, "run-v1");
            Directory.CreateDirectory(runDir);
            host._acceptLoop = Task.Run(() => host.RunAcceptLoopAsync(host._cts.Token), CancellationToken.None);
            await host.ReconnectKnownPeersAsync(cancellationToken).ConfigureAwait(false);
            host._localServer.Start(host._cts.Token);
            return (host, bindDiagnostics);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await host.DisposeAsync().ConfigureAwait(false);
            return (
                null,
                new FabricStartupDiagnostics(
                    Succeeded: false,
                    Mode: bindDiagnostics.Mode,
                    EndpointId: identity.EndpointId,
                    DirectAvailable: directAvailable,
                    IrohAvailable: irohAvailable,
                    ListenAddresses: [],
                    Error: ex.Message,
                    Remediation: "Verify local IPC socket permissions and verify the Fabric state directory is writable."));
        }
    }

    /** Starts an embedded Fabric node inside a Host, returning null if startup fails or the Unix socket path exceeds OS bounds. */
    public static Task<FabricRuntimeHost?> TryStartAsync(string stateDirectory, CancellationToken cancellationToken = default)
        => TryStartAsync(stateDirectory, transportProvider: null, safetyRules: null, cancellationToken);

    /** Starts an embedded Fabric node inside a Host using supplied host safety rules, returning null if startup fails. */
    public static Task<FabricRuntimeHost?> TryStartAsync(
        string stateDirectory,
        PermissionRules? safetyRules,
        CancellationToken cancellationToken = default)
        => TryStartAsync(stateDirectory, transportProvider: null, safetyRules, cancellationToken);

    internal static async Task<FabricRuntimeHost?> TryStartAsync(
        string stateDirectory,
        IFabricPeerTransportProvider? transportProvider,
        CancellationToken cancellationToken = default)
        => await TryStartAsync(stateDirectory, transportProvider, safetyRules: null, cancellationToken).ConfigureAwait(false);

    internal static async Task<FabricRuntimeHost?> TryStartAsync(
        string stateDirectory,
        IFabricPeerTransportProvider? transportProvider,
        PermissionRules? safetyRules,
        CancellationToken cancellationToken = default)
    {
        if (transportProvider is null)
        {
            var (host, _) = await TryStartWithStatusAsync(stateDirectory, safetyRules, cancellationToken).ConfigureAwait(false);
            return host;
        }

        if (!transportProvider.IsAvailable)
            return null;
        var fullStateDir = Path.GetFullPath(stateDirectory);
        if (!OperatingSystem.IsWindows()
            && Encoding.UTF8.GetByteCount(Path.Combine(fullStateDir, "run-v1", "control.sock")) >= MaximumUnixSocketPathBytes)
            return null;
        return await StartAsync(fullStateDir, transportProvider, safetyRules, cancellationToken).ConfigureAwait(false);
    }

    public static Task<FabricRuntimeHost> StartAsync(string stateDirectory, CancellationToken cancellationToken = default)
        => StartAsync(stateDirectory, transportProvider: null, safetyRules: null, cancellationToken);

    public static Task<FabricRuntimeHost> StartAsync(
        string stateDirectory,
        PermissionRules? safetyRules,
        CancellationToken cancellationToken = default)
        => StartAsync(stateDirectory, transportProvider: null, safetyRules, cancellationToken);

    internal static async Task<FabricRuntimeHost> StartAsync(
        string stateDirectory,
        IFabricPeerTransportProvider? transportProvider,
        CancellationToken cancellationToken = default)
        => await StartAsync(stateDirectory, transportProvider, safetyRules: null, cancellationToken).ConfigureAwait(false);

    internal static async Task<FabricRuntimeHost> StartAsync(
        string stateDirectory,
        IFabricPeerTransportProvider? transportProvider,
        PermissionRules? safetyRules,
        CancellationToken cancellationToken = default)
    {
        var selection = FabricTransportSelector.SelectProvider();
        var provider = transportProvider ?? selection.Provider;
        var mode = transportProvider is IrohPeerTransportProvider ? FabricTransportSelector.IrohMode
            : transportProvider is Direct.DirectTcpFabricTransportProvider ? FabricTransportSelector.DirectMode
            : selection.Mode;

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

        var diagnostics = new FabricStartupDiagnostics(
            Succeeded: true,
            Mode: mode,
            EndpointId: endpoint.EndpointId,
            DirectAvailable: selection.DirectAvailable,
            IrohAvailable: selection.IrohAvailable,
            ListenAddresses: endpoint.ListenAddresses,
            Error: null,
            Remediation: null);

        var host = new FabricRuntimeHost(state, provider, endpoint, diagnostics, safetyRules);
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
