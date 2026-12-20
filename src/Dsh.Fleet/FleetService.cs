using Dsh.Boot;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Fleet;

/** Plugin-lifetime owner of frontend clients and this Context's outbound route, never target Host sessions. */
public sealed class FleetService : IDisposable, IWorkspaceProvider
{
    public const string ServiceName = "fleet";

    public static IFleetIrohSetup? IrohSetup { get; set; }

    private readonly object _sync = new();
    private readonly List<FleetClient> _clients = [];
    private readonly Context? _context;
    private readonly ISshTransportAdapter? _adapter;
    private readonly Task<IAsyncDisposable>? _runtimeLease;
    private readonly bool _ownsProxy;
    /** 连接生命周期写到宿主日志: 掉线原因与重试次数只有落在日志里才查得清。 */
    private readonly Logger? _log;
    /** 组合根给的本机宿主拉起函数; 工具那条客户端也用它, 否则本机在没有宿主进程时报"不可用"。 */
    private Func<string, CancellationToken, Task>? _startLocalHost;
    private bool _disposed;

    public FleetService(HarnessHome home, Context? context = null, ISshTransportAdapter? adapter = null)
    {
        Home = home;
        Store = new MachineStore(home);
        _context = context;
        _log = context?.LoggerFor("fleet");
        _ownsProxy = context?.GetProp(OutboundProxy.PropName) is not OutboundProxy;
        var proxy = _ownsProxy ? new OutboundProxy() : OutboundProxy.FromContext(context!);
        _adapter = adapter;
        OutboundRoute = new BorrowedOutboundRoute(home, proxy, adapter);
        if (context is not null)
        {
            _runtimeLease = OutboundRoute.AcquireAsync().AsTask();
            // Initial acquisition only reads configuration; fail startup explicitly for an invalid saved selection.
            _runtimeLease.GetAwaiter().GetResult();
        }
    }

    public HarnessHome Home { get; }
    public MachineStore Store { get; }
    internal IInferenceCredentials? Credentials => _context?.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false);
    public BorrowedOutboundRoute OutboundRoute { get; }
    public static ISshTransportAdapter? DefaultSshTransportAdapter { get; set; }

    public ISshTransportAdapter? SshTransportAdapter => _adapter ?? DefaultSshTransportAdapter;

    public IWorkspaceServices Create(HarnessHome home, string clientName, Func<string, CancellationToken, Task>? startLocalHost = null)
    {
        _startLocalHost ??= startLocalHost;
        var options = new FleetOptions
        {
            ClientName = clientName,
            Log = _log,
            LocalHome = Home,
            LocalProxy = OutboundRoute.Proxy,
            AcquireOutboundRoute = OutboundRoute.AcquireAsync,
            SshTransportAdapter = SshTransportAdapter,
            StartLocalHost = startLocalHost is null ? null : (machine, token) => startLocalHost(machine.HarnessHome ?? home.Root, token),
        };
        return new FleetWorkspaceServices(Store, options, () => CreateClient(options), OutboundRoute);
    }

    public FleetClient CreateClient(FleetOptions options)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var config = Store.Load();
            var client = new FleetClient([MachineSpec.Local(Home.Root), .. config.Machines], options with
            {
                Deploy = config.Deploy,
                ReconnectMaxAttempts = config.Reconnect?.MaxAttempts ?? ReconnectSettings.DefaultMaxAttempts,
                ReconnectProbeInterval = config.Reconnect?.ProbeInterval ?? ReconnectSettings.DefaultProbeInterval,
                Timeout = config.Timeout ?? options.Timeout,
                LocalHome = Home,
                LocalProxy = OutboundRoute.Proxy,
                AcquireOutboundRoute = OutboundRoute.AcquireAsync,
                SshTransportAdapter = options.SshTransportAdapter ?? this.SshTransportAdapter,
                StartLocalHost = options.StartLocalHost ?? (_startLocalHost is { } start
                    ? (machine, token) => start(machine.HarnessHome ?? Home.Root, token)
                    : null),
            });
            client.Disposed += RemoveClient;
            _clients.Add(client);
            return client;
        }
    }

    private void RemoveClient(FleetClient client)
    {
        client.Disposed -= RemoveClient;
        lock (_sync)
            _clients.Remove(client);
    }

    public void Dispose()
    {
        FleetClient[] clients;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            clients = [.. _clients];
            _clients.Clear();
        }
        // Cancel an in-flight selection before waiting for client/runtime leases that share its gate.
        var routeDisposal = OutboundRoute.DisposeAsync().AsTask();
        List<Exception>? errors = null;
        foreach (var client in clients)
        {
            try
            {
                client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }
        try
        {
            if (_runtimeLease is not null)
                _runtimeLease.GetAwaiter().GetResult().DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            try
            {
                routeDisposal.GetAwaiter().GetResult();
            }
            finally
            {
                if (_ownsProxy)
                    OutboundRoute.Proxy.Dispose();
            }
        }
        if (errors is not null)
            throw new AggregateException(errors);
    }
}
