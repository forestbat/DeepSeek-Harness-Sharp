using System.Globalization;
using Dsh.Ma2a.Runtime.Iroh;
using Dsh.Ma2a.Runtime.Services;
using Dsh.Transport;

namespace Dsh.Ma2a.Runtime;

/** Coordinates the bound Iroh endpoint, Control protocol, all 7 remote service dispatchers, and the local IPC server. */
internal sealed class Ma2aRuntimeHost : IAsyncDisposable
{
    private readonly Ma2aStateStore _state;
    private readonly IrohEndpoint _endpoint;
    private readonly Ma2aControlProtocol _control;
    private readonly Ma2aActiveSessions _sessions;
    private readonly Ma2aProcessManager _processManager;
    private readonly Ma2aAgentManager _agentManager;
    private readonly Ma2aHostedServiceManager _hostedServiceManager;
    private readonly Ma2aServiceDispatcher _serviceDispatcher;
    private readonly Ma2aLocalServer _localServer;
    private readonly TaskCompletionSource _shutdownTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly string _pidPath;
    private Task? _acceptLoop;

    private Ma2aRuntimeHost(
        Ma2aStateStore state,
        IrohEndpoint endpoint)
    {
        _state = state;
        _endpoint = endpoint;
        _control = new Ma2aControlProtocol(endpoint, state);
        _sessions = new Ma2aActiveSessions(state);
        _processManager = new Ma2aProcessManager();
        _agentManager = new Ma2aAgentManager(state, _processManager);
        _hostedServiceManager = new Ma2aHostedServiceManager(state);
        var filesService = new Ma2aFilesService(state);
        _serviceDispatcher = new Ma2aServiceDispatcher(
            state, _sessions, filesService, _processManager, _agentManager, _hostedServiceManager);
        _localServer = new Ma2aLocalServer(
            state, endpoint, _control, _processManager, _agentManager, _hostedServiceManager, RequestShutdown);
        _pidPath = Path.Combine(state.StateDirectory, "run-v1", "runtime.pid");
    }

    public Task ShutdownTask => _shutdownTcs.Task;

    public static async Task<Ma2aRuntimeHost> StartAsync(string stateDirectory, CancellationToken cancellationToken)
    {
        var fullStateDir = Path.GetFullPath(stateDirectory);
        var identity = Ma2aIdentity.LoadOrCreate(fullStateDir);
        var state = Ma2aStateStore.Load(fullStateDir, identity);
        var hasRelay = state.HasPublicRelayConfigured;
        var endpoint = await IrohEndpoint.BindAsync(
            identity.Seed.ToArray(),
            [Ma2aProtocolConstants.ControlAlpn, Ma2aProtocolConstants.ServiceAlpn],
            enableRelay: hasRelay,
            discovery: hasRelay ? IrohDiscoveryConfig.All : IrohDiscoveryConfig.Mdns,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var host = new Ma2aRuntimeHost(state, endpoint);
        try
        {
            var runDir = Path.Combine(fullStateDir, "run-v1");
            Directory.CreateDirectory(runDir);
            OwnerOnlyFiles.Write(host._pidPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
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
            (string Alpn, IrohConnection Connection)? accepted;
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
                    if (alpn == Ma2aProtocolConstants.ControlAlpn)
                        await _control.HandleConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
                    else if (alpn == Ma2aProtocolConstants.ServiceAlpn)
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
        if (File.Exists(_pidPath))
            try { File.Delete(_pidPath); } catch { }
        _cts.Dispose();
    }
}
