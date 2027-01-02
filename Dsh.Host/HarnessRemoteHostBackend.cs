using Dsh.Boot;
using Dsh.Core;
using Dsh.Ide.Bridge;
using Dsh.Plugins;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Sdk;
using Dsh.Software;
using Dsh.Transport;
using Dsh.Ide;

namespace Dsh.Host;

/** Composes remote domains and owns their shared harness/daemon lifecycle. */
public sealed class HarnessRemoteHostBackend : IRemoteHostBackend, IAsyncDisposable
{
    private const string RegistryFileName = "sessions.json";

    private readonly HostInfo _info;
    private readonly HarnessRemoteRuntime _runtime;
    private readonly HostPtySessions _ptys;
    private readonly ExternalAgentSessions _agents;
    private readonly HarnessDecisionBridge _decisions;
    private readonly HarnessSessionTracker _tracker;
    private readonly LanPeerDiscovery _lanDiscovery;
    private readonly HostAgentDiscoveryService _discovery;
    private readonly HostOrchestratorMcpServer? _mcpServer;
    private readonly HarnessRemoteMeshBackend _mesh;
    private readonly Func<SoftwareService?> _resolveSoftware;
    private readonly HarnessRemoteSoftwareBackend _softwareBackend;
    private readonly IDisposable _paneTools;
    private readonly IDisposable _meshTools;
    private readonly EffectHandle _spaceAuthorityHandle;

    private HarnessRemoteHostBackend(HarnessApp app, AcpSessionServices services, HostPtySessions ptys, ExternalAgentSessions agents)
    {
        app.Ctx.SetOwn("hostBackendInProcess", true);
        Pending = services.Pending;
        Sessions = services.Registry;
        Notifications = services.Notifications;
        Files = new HostFileSystem(HostPathPolicy.ForHome(Sessions, app.Home.Root));
        Git = app.Ctx.Get<IGitService>(IGitService.ServiceName, false) is { } git
            ? new HostGitService(Files.Policy, git)
            : null;
        _ptys = ptys;
        _agents = agents;
        _decisions = new HarnessDecisionBridge(app.Ctx, Pending);
        _tracker = new HarnessSessionTracker(app.Ctx, Sessions, Pending);
        _runtime = new HarnessRemoteRuntime(app, Sessions, Pending, _tracker);
        _runtime.RegisterAcpExecutionBackend(agents);
        var shareStateDirectory = app.Ctx.GetProp("hostShareStateDirectory") as string ?? Path.Combine(app.Home.HostPath, "share");
        ShareControl = new HostShareControl(shareStateDirectory);
        app.Ctx.SetOwn(HostShareControl.PropName, ShareControl);
        var shareBackend = new HarnessRemoteShareBackend(app.Home, ShareControl,
            () => ReadShareSettings(app),
            () => ReadSafetyRules(app));
        Share = shareBackend;
        _spaceAuthorityHandle = app.Ctx.Provide(IHostShareRoomSpaceAuthority.ServiceName, shareBackend);
        var meshSettings = ReadMeshSettings(app);
        _lanDiscovery = new LanPeerDiscovery(
            ShareControl.TryGetNodeId() ?? Environment.MachineName,
            meshSettings?.LanDiscoveryPort ?? MeshSettings.DefaultLanDiscoveryPort,
            () => (
                ShareControl.TryGetNodeId() ?? Environment.MachineName,
                Environment.MachineName,
                ShareControl.LastDiagnostics.ListenAddresses.FirstOrDefault() ?? "",
                meshSettings?.LanDiscoveryPort ?? MeshSettings.DefaultLanDiscoveryPort,
                "agents.mesh,agents.discovery"));
        _discovery = new HostAgentDiscoveryService(app, Sessions, ptys, agents, ShareControl, _lanDiscovery);
        if (meshSettings?.AutoInjectMcp != false)
        {
            _mcpServer = HostOrchestratorMcpServer.Start(new HostInteropToolSurface(app.Ctx, _discovery));
            app.Ctx.SetOwn(HostOrchestratorMcpServer.PropName, _mcpServer);
        }
        _mesh = new HarnessRemoteMeshBackend(
            app.Ctx,
            _discovery,
            id => Sessions.Get(id)?.Cwd,
            () => (app.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, strict: false) as Dsh.Collab.CollaborationRoomService)?.ListAll());
        Session = new HarnessRemoteSessionBackend(_runtime, agents);
        Agent = new HarnessRemoteAgentBackend(_runtime, Session, ptys, agents);
        Pty = new HarnessRemotePtyBackend(ptys);
        SessionEditing = new HarnessRemoteSessionEditingBackend(_runtime, Agent, ptys);
        Repair = new HarnessRemoteRepairBackend(app);
        // 窗格工具跑在宿主里(会话在这一侧), 数据来自连上来的 UI 窗口发布上来的窗格快照。
        Panes = new HostPaneWindows();
        _paneTools = HostPaneTools.Register(_runtime, Panes);
        _meshTools = HostMeshTools.Register(_runtime, _discovery);
        if (app.Ctx.Get<HarnessPluginManager>("pluginManager", false) is { } plugins)
            Plugins = new HarnessRemotePluginsBackend(app, plugins);
        if (app.Ctx.GetProp(OutboundProxy.PropName) is OutboundProxy proxy)
            Network = new HarnessRemoteNetworkBackend(app.Home, proxy, app.Ctx.Get<IOutboundRouteController>(IOutboundRouteController.ServiceName, false));
        _resolveSoftware = () => app.Ctx.Get<SoftwareService>(SoftwareService.ServiceName, false);
        _softwareBackend = new HarnessRemoteSoftwareBackend(_resolveSoftware);
        if (app.Ctx.Get<EditorExecutionContext>(EditorExecutionContext.ServiceName, false) is { } editorContext)
            editorContext.IsRemoteHost = true;
        if (app.Ctx.Get<IEditorService>(IEditorService.ServiceName, false) is { } editor)
            Editor = new HarnessRemoteEditorBackend(editor, app.Ctx.Get<EditorClientDispatcher>(EditorClientDispatcher.ServiceName, false), Files.Policy);
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        _info = new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, platform, app.Home.Root);
    }

    /** Restore the registry and reconcile the terminals before exposing any domain. */
    public static async Task<HarnessRemoteHostBackend> CreateAsync(HarnessApp app, CancellationToken cancellationToken = default)
    {
        var pending = new HostPendingDecisions();
        var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(app.Home.HostPath, RegistryFileName), pending, cancellationToken).ConfigureAwait(false);
        var notifications = await HostNotificationCenter.OpenAsync(Path.Combine(app.Home.HostPath, HostNotificationCenter.FileName), sessions, pending, cancellationToken).ConfigureAwait(false);
        var services = new AcpSessionServices(sessions, pending, notifications);
        var ptys = new HostPtySessions(sessions, app.Home.Root);
        await ptys.RestoreAsync(cancellationToken).ConfigureAwait(false);
        var agents = new ExternalAgentSessions(app.Ctx, services, ptys);
        var backend = new HarnessRemoteHostBackend(app, services, ptys, agents);
        // 子代理树的变化推给客户端: 界面不必每秒问一次"有没有新的子代理 / 还在跑吗"。
        // 订阅登记在宿主 ctx 上, 退出时随 ctx 一起释放。
        app.Ctx.On<SubagentTreeChangedNotification>(notification =>
        {
            sessions.PublishSubagentsChanged(new RemoteSubagentChange(
                notification.ParentSession.Value, notification.ChildSession.Value, notification.Live));
        }, new EventOptions { Global = true });
        var shareSettings = ReadShareSettings(app);
        if (shareSettings?.Enabled == true)
        {
            await backend.ShareControl.StartAsync(new HostShareStartOptions(
                BindAllInterfaces: string.Equals(shareSettings.ListenScope, HostShareSettings.LanScope, StringComparison.OrdinalIgnoreCase),
                ListenScope: shareSettings.ListenScope), cancellationToken).ConfigureAwait(false);
        }
        if (ReadMeshSettings(app)?.LanDiscovery == true)
            backend._lanDiscovery.Start();
        // 后台把各会话的日志收拾一遍(碎帧合并成粗帧)不在这里做: 它会与"刚启动后的第一次打开"抢库与盘,
        // 而那时用户正等着看内容。收拾由打开会话(空闲时)与会话关闭触发。
        return backend;
    }

    private static HostShareSettings? ReadShareSettings(HarnessApp app)
        => app.Ctx.Get<SafetyPolicySource>(SafetyPolicySource.ServiceName, false)?.Read().HostShare
            ?? (File.Exists(app.Home.SettingsFile) ? HarnessSettings.Load(app.Home).HostShare : null);

    private static MeshSettings? ReadMeshSettings(HarnessApp app)
        => app.Ctx.Get<SafetyPolicySource>(SafetyPolicySource.ServiceName, false)?.Read().Mesh
            ?? (File.Exists(app.Home.SettingsFile) ? HarnessSettings.Load(app.Home).Mesh : null);

    private static PermissionRules ReadSafetyRules(HarnessApp app)
        => app.Ctx.Get<SafetyPolicySource>(SafetyPolicySource.ServiceName, false)?.Read().Safety
            ?? (File.Exists(app.Home.SettingsFile) ? HarnessSettings.Load(app.Home).Safety : null)
            ?? new SafetySettings();

    public HostPendingDecisions Pending { get; }
    public HostSessionRegistry Sessions { get; }
    public IRemoteSessionBackend Session { get; }
    public IRemoteAgentBackend Agent { get; }
    public IRemotePtyBackend Pty { get; }

    /** 本 host 持有的 PTY 会话(测试用它核对尺寸/存活, 生产路径只经 host.pty.* 暴露)。 */
    public HostPtySessions Ptys => _ptys;
    public HostFileSystem Files { get; }
    public HostGitService? Git { get; }
    public HostNotificationCenter Notifications { get; }
    public IRemoteSessionEditingBackend SessionEditing { get; }
    public IRemotePluginsBackend? Plugins { get; }

    /** 会话库修复: 这个进程持有库, 所以导入/导出在这里执行。 */
    public IRepairBackend? Repair { get; }

    /** UI 发布上来的窗格目录: 宿主据此回答 pane_list/pane_read, 并把 pane_send 的输入排队回 UI。 */
    internal HostPaneWindows Panes { get; }
    IRemotePaneBackend? IRemoteHostBackend.Panes => Panes;
    public IRemoteNetworkBackend? Network { get; }
    public IRemoteSoftwareBackend? Software => _resolveSoftware() is not null ? _softwareBackend : null;
    public IRemoteEditorBackend? Editor { get; }
    public HostShareControl ShareControl { get; }
    public IRemoteShareBackend? Share { get; }
    public IRemoteMeshBackend Mesh => _mesh;
    internal HostAgentDiscoveryService Discovery => _discovery;
    internal HostOrchestratorMcpServer? OrchestratorMcp => _mcpServer;

    public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => Task.FromResult(_info);

    /** Stop notifications first; release decisions before agents; persist the registry after daemon owners detach. */
    public async ValueTask DisposeAsync()
    {
        _mesh.Dispose();
        _meshTools.Dispose();
        if (_mcpServer is not null)
            await _mcpServer.DisposeAsync().ConfigureAwait(false);
        _discovery.Dispose();
        _lanDiscovery.Dispose();
        await _spaceAuthorityHandle.DisposeAsync().ConfigureAwait(false);
        await ShareControl.DisposeAsync().ConfigureAwait(false);
        await Notifications.DisposeAsync().ConfigureAwait(false);
        _decisions.Dispose();
        Pending.Dispose();
        _tracker.Dispose();
        _runtime.DisposeHandles();
        _paneTools.Dispose();
        await _agents.DisposeAsync().ConfigureAwait(false);
        await _ptys.DisposeAsync().ConfigureAwait(false);
        await Sessions.DisposeAsync().ConfigureAwait(false);
    }
}



