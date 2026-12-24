using Dsh.Host;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 真实的远端 host: 真实插件组合的 harness 后端 + RemoteHostServer + loopback 监听。
 * PTY 由 host 进程自己持有(见 plans/会话库与宿主拓扑-2026-12-08.md §4.2)。
 * 客户端经 RemoteHostListener.ConnectAsync 连入(与 stdio 桥接到常驻 host 是同一条路径)。
 */
internal sealed class HarnessHostFixture : IAsyncDisposable
{
    private readonly List<RemoteHostClient> _clients = [];
    private HarnessRemoteHostBackend? _backend;
    private readonly Func<IRemoteHostBackend, IRemoteHostBackend>? _decorateBackend;

    /** 已实现但暂不通告的能力: 用它把客户端逼到"事件快照"那条老路上(滚动升级期间的真实形态)。 */
    private readonly string[]? _hiddenCapabilities;
    private CancellationTokenSource? _serving;
    private Task? _listener;

    private HarnessHostFixture(string root, GuiTestEnvironment environment,
        Func<IRemoteHostBackend, IRemoteHostBackend>? decorateBackend, string[]? hiddenCapabilities)
    {
        Root = root;
        Environment = environment;
        _decorateBackend = decorateBackend;
        _hiddenCapabilities = hiddenCapabilities;
    }

    /** host.sock 在这个浅目录下(套接字路径有 108 字符上限)。 */
    public string Root { get; }

    public GuiTestEnvironment Environment { get; private set; }

    public HarnessRemoteHostBackend Backend => _backend ?? throw new InvalidOperationException("host is not running");

    public static async Task<HarnessHostFixture> CreateAsync(string prefix, CancellationToken cancellationToken,
        Func<IRemoteHostBackend, IRemoteHostBackend>? decorateBackend = null, string? homeSettings = null,
        string[]? hiddenCapabilities = null)
    {
        var root = TempTree.CreateSocketDirectory(prefix);
        var environment = homeSettings is null
            ? await GuiTestEnvironment.CreateIsolatedAsync()
            : await GuiTestEnvironment.CreateIsolatedAsync(homeSettings);
        var fixture = new HarnessHostFixture(root, environment, decorateBackend, hiddenCapabilities);
        await fixture.StartHostAsync(cancellationToken);
        return fixture;
    }

    public async Task<RemoteHostClient> ConnectAsync(string clientName, CancellationToken cancellationToken)
    {
        var stream = await RemoteHostConnector.ConnectAsync(Root, cancellationToken);
        var client = await RemoteHostClient.ConnectAsync(stream, null, clientName, cancellationToken);
        _clients.Add(client);
        return client;
    }

    /**
     * host.file.* and host.git.* reach only the home directories and session projects (HostPathPolicy).
     * Starts a shell in Project, as a session there would, so that a test directory outside the user's home (the Windows CI checkout on D:) is reachable.
     */
    public static async Task OpenProjectAsync(IWorkspaceHost client, string project, CancellationToken cancellationToken)
    {
        var (fileName, arguments) = RemoteHostMultiClientTests.Shell;
        await client.Pty.StartPtyAsync(new RemotePtyStartRequest(fileName, arguments, Cwd: project), cancellationToken);
    }

    /** 模拟 host 进程重启: 停监听、释放后端, 应用按同一个 home 重新组合后再起 host。 */
    public async Task RestartHostAsync(CancellationToken cancellationToken)
    {
        await StopHostAsync();
        Environment = await Environment.RestartAsync();
        await StartHostAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
            await client.DisposeAsync();
        await StopHostAsync();
        await Environment.DisposeAsync();
        TempTree.Delete(Root);
    }

    /** Starts the host on the current application (after StopHostAsync, the same live sessions are served again). */
    public async Task StartHostAsync(CancellationToken cancellationToken)
    {
        _backend = await HarnessRemoteHostBackend.CreateAsync(Environment.App, cancellationToken);
        var server = new RemoteHostServer(
            new RemoteHostServerOptions(HiddenCapabilities: _hiddenCapabilities),
            _decorateBackend?.Invoke(_backend) ?? _backend);
        _serving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var serving = _serving.Token;
        _listener = Task.Run(() => RemoteHostListener.ServeLoopbackAsync(server, Root, serving), cancellationToken);
    }

    /** Stops the listener and the backend; connected clients lose their connection while the application and its sessions stay alive. */
    public async Task StopHostAsync()
    {
        if (_serving is null || _listener is null || _backend is null)
            return;
        await _serving.CancelAsync();
        try
        {
            await _listener;
        }
        catch (OperationCanceledException)
        {
        }
        await _backend.DisposeAsync();
        _serving.Dispose();
        (_serving, _listener, _backend) = (null, null, null);
    }
}

internal abstract class DelegatingRemoteHostBackend(IRemoteHostBackend inner) : IRemoteHostBackend
{
    protected IRemoteHostBackend Inner { get; } = inner;

    public virtual HostPendingDecisions Pending => Inner.Pending;
    public virtual HostSessionRegistry Sessions => Inner.Sessions;
    public virtual IRemoteSessionBackend Session => Inner.Session;
    public virtual Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => Inner.InfoAsync(cancellationToken);
    public virtual IRemoteAgentBackend? Agent => Inner.Agent;
    public virtual IRemotePtyBackend? Pty => Inner.Pty;
    public virtual HostFileSystem? Files => Inner.Files;
    public virtual HostGitService? Git => Inner.Git;
    public virtual HostNotificationCenter? Notifications => Inner.Notifications;
    public virtual IRemoteSessionEditingBackend? SessionEditing => Inner.SessionEditing;
    public virtual IRemotePluginsBackend? Plugins => Inner.Plugins;
    public virtual IRepairBackend? Repair => Inner.Repair;
    public virtual IRemoteNetworkBackend? Network => Inner.Network;
    public virtual IRemoteEditorBackend? Editor => Inner.Editor;
    public virtual IRemotePaneBackend? Panes => Inner.Panes;
    public virtual IRemoteShareBackend? Share => Inner.Share;
    public virtual IRemoteSoftwareBackend? Software => Inner.Software;
    public virtual IRemoteMeshBackend? Mesh => Inner.Mesh;
}
