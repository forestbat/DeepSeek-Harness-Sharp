using System.Threading.Channels;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Host;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;
using Dsh.Transport;

namespace Dsh.Tests;

/** 宿主终端域在替身里的行为: 不提供、把输入回显到输出、或只记录 scoped 启动与停止(分享守卫用例)。 */
internal enum TestPtyBehaviour
{
    Absent,
    Echo,
    Recorded,
}

/** 替身后端按需打开的可选域。 */
internal sealed record TestRemoteHostBackendOptions
{
    /** 替身使用的目录(会话登记表、通知历史与文件/Git 域都落在这里); 省略时新建临时目录并在析构时删除。 */
    public string? Root { get; init; }

    /** 打开 host.file.* / host.git.* / host.notify.*: 三者都是真实实现, 且只触达 Root。 */
    public bool FileSystemDomains { get; init; }

    /** 终端域的行为; 缺省不提供。 */
    public TestPtyBehaviour Pty { get; init; }

    /** 提供 host.share.* 控制面: 状态与空间列表读自它, 分享变更不实现。 */
    public HostShareControl? Share { get; init; }
}

/**
 * 远端宿主后端的替身: 待决策、会话登记表用真实实现, 可选域(终端/文件/Git/通知/分享)按配置打开。
 * 会话与事件是内存里的录制/回放: 建会话即开事件通道, 订阅从 0 号重放, 与真实会话日志的订阅语义一致。
 */
internal class TestRemoteHostBackend : IRemoteHostBackend, IRemoteSessionBackend, IRemotePtyBackend, IRemoteShareBackend, IAsyncDisposable
{
    private readonly string _directory;
    private readonly bool _ownsDirectory;
    private readonly bool _fileDomains;
    private readonly TestPtyBehaviour _pty;
    private readonly HostShareControl? _share;
    private readonly HostNotificationCenter? _notifications;
    private readonly Dictionary<string, RemoteSessionSummary> _sessions = [];
    private readonly Dictionary<string, Channel<RemoteSessionEvent>> _events = [];
    private readonly Dictionary<string, long> _sequences = [];
    private readonly Dictionary<string, Channel<RemotePtyOutput>> _ptyChannels = [];

    /** 替身打开的真实实现: 目录(新建或给定)、待决策、登记表, 以及开启文件域时的通知历史。 */
    protected sealed record Opened(string Directory, bool OwnsDirectory, HostPendingDecisions Pending, HostSessionRegistry Sessions, HostNotificationCenter? Notifications);

    protected TestRemoteHostBackend(TestRemoteHostBackendOptions options, Opened opened)
    {
        _directory = opened.Directory;
        _ownsDirectory = opened.OwnsDirectory;
        _fileDomains = options.FileSystemDomains;
        _pty = options.Pty;
        _share = options.Share;
        _notifications = opened.Notifications;
        Pending = opened.Pending;
        Sessions = opened.Sessions;
        Files = new HostFileSystem(new HostPathPolicy([opened.Directory], () => []));
        Git = new HostGitService(Files.Policy, new GitService());
    }

    /** 能力/编辑器/网桥用例用的全套替身配置: 真实文件、Git、通知域, 终端把输入回显到输出。 */
    public static TestRemoteHostBackendOptions FullOptions => new() { FileSystemDomains = true, Pty = TestPtyBehaviour.Echo };

    /** 全套替身: 真实文件、Git、通知域, 终端把输入回显到输出。 */
    public static Task<TestRemoteHostBackend> CreateAsync(CancellationToken cancellationToken)
        => CreateAsync(FullOptions, cancellationToken);

    public static async Task<TestRemoteHostBackend> CreateAsync(TestRemoteHostBackendOptions options, CancellationToken cancellationToken)
        => new(options, await OpenAsync(options, cancellationToken));

    protected static async Task<Opened> OpenAsync(TestRemoteHostBackendOptions options, CancellationToken cancellationToken)
    {
        var directory = options.Root ?? TempTree.CreateDirectory("rh-fake");
        var pending = new HostPendingDecisions();
        var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(directory, "sessions.json"), pending, cancellationToken);
        var notifications = options.FileSystemDomains
            ? await HostNotificationCenter.OpenAsync(Path.Combine(directory, HostNotificationCenter.FileName), sessions, pending, cancellationToken)
            : null;
        return new Opened(directory, options.Root is null, pending, sessions, notifications);
    }

    /** 替身的文件/Git 域允许触达的唯一目录。 */
    public string Root => _directory;

    public HostPendingDecisions Pending { get; }

    public HostSessionRegistry Sessions { get; }

    public HostFileSystem Files { get; }

    public HostGitService Git { get; }

    /** 后端完成订阅(挂好事件通道)时置位。 */
    public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /** Every live host connection holds one pending-decision subscription, so this counts open host connections. */
    public int OpenConnections => Pending.SubscriberCount;

    /** Recorded 终端模式下每次 scoped 启动的参数; 其余模式为空。 */
    public List<StartedPty> StartedPtys { get; } = [];

    /** Recorded 终端模式下每次停止的终端 id; 其余模式为空。 */
    public List<string> StoppedPtys { get; } = [];

    public TaskCompletionSource PtyStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public record StartedPty(string Id, string WorkingDirectory, IReadOnlyDictionary<string, string?> Environment);

    public IRemoteSessionBackend Session => this;

    public IRemotePtyBackend? Pty => _pty == TestPtyBehaviour.Absent ? null : this;

    public IRemoteAgentBackend? Agent => null;

    public IRemoteSessionEditingBackend? SessionEditing => null;

    public IRemotePluginsBackend? Plugins => null;

    public IRemoteNetworkBackend? Network => null;

    public IRemoteShareBackend? Share => _share is null ? null : this;

    HostFileSystem? IRemoteHostBackend.Files => _fileDomains ? Files : null;

    HostGitService? IRemoteHostBackend.Git => _fileDomains ? Git : null;

    HostNotificationCenter? IRemoteHostBackend.Notifications => _fileDomains ? _notifications : null;

    HostShareControl? IRemoteShareBackend.Control => _share;

    private HostShareControl ShareControl => _share ?? throw new NotSupportedException("this backend was created without a HostShare control");

    public Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
        => Task.FromResult(new HostInfo(HostProtocol.Version, "fake", "test", "/home"));

    public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([.. _sessions.Values]);

    public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
    {
        var session = new RemoteSessionSummary($"session-{_sessions.Count + 1}", cwd, "Idle", 0, null, null, 0);
        _sessions[session.Id] = session;
        // Events are kept from creation on, like a real session log that a subscription from seq 0 replays.
        _events[session.Id] = Channel.CreateUnbounded<RemoteSessionEvent>();
        return Task.FromResult(session);
    }

    public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
        => Task.FromResult(_sessions.TryGetValue(sessionId, out var session) ? session : throw new KeyNotFoundException(sessionId));

    public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
    {
        var seq = _sequences.GetValueOrDefault(sessionId);
        _sequences[sessionId] = seq + 1;
        var item = new SessionEvent
        {
            Type = SessionEventTypes.UserMessage,
            Seq = seq,
            Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Data = new UserMessagePayload(MessageFactory.CreateUserText(text)),
            SurfaceOp = new SurfaceOp.Append(),
        };
        _events[sessionId].Writer.TryWrite(new RemoteSessionEvent(sessionId, item));
        return Task.CompletedTask;
    }

    public Task InterruptAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<string>>(["read", "write"]);

    public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
    {
        var channel = _events.TryGetValue(sessionId, out var existing)
            ? existing
            : _events[sessionId] = Channel.CreateUnbounded<RemoteSessionEvent>();
        Subscribed.TrySetResult();
        return Task.FromResult(new RemoteHostStream<RemoteSessionEvent>(channel.Reader.ReadAllAsync(cancellationToken)));
    }

    public Task<string> StartPtyAsync(RemotePtyStartRequest request, CancellationToken cancellationToken)
    {
        if (_pty != TestPtyBehaviour.Echo)
            throw new NotSupportedException();
        var id = $"pty-{Guid.NewGuid():N}";
        _ptyChannels[id] = Channel.CreateUnbounded<RemotePtyOutput>();
        return Task.FromResult(id);
    }

    public Task<string> StartScopedPtyAsync(
        RemotePtyStartRequest request,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken)
    {
        if (_pty != TestPtyBehaviour.Recorded)
            return StartPtyAsync(request with { Cwd = workingDirectory }, cancellationToken);
        var id = $"pty-{StartedPtys.Count + 1}";
        StartedPtys.Add(new(id, workingDirectory, environmentOverrides));
        return Task.FromResult(id);
    }

    public Task WritePtyAsync(string ptyId, byte[] data, CancellationToken cancellationToken)
    {
        if (_pty == TestPtyBehaviour.Echo && _ptyChannels.TryGetValue(ptyId, out var channel))
            channel.Writer.TryWrite(new RemotePtyOutput(ptyId, Convert.ToBase64String(data), false));
        return Task.CompletedTask;
    }

    public Task ResizePtyAsync(string ptyId, int columns, int rows, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopPtyAsync(string ptyId, CancellationToken cancellationToken)
    {
        if (_pty == TestPtyBehaviour.Recorded)
        {
            StoppedPtys.Add(ptyId);
            PtyStopped.TrySetResult();
        }
        else if (_pty == TestPtyBehaviour.Echo && _ptyChannels.Remove(ptyId, out var channel))
            channel.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public Task<RemoteHostStream<RemotePtyOutput>> AttachPtyAsync(string ptyId, CancellationToken cancellationToken)
    {
        if (_pty != TestPtyBehaviour.Echo)
            throw new NotSupportedException();
        return _ptyChannels.TryGetValue(ptyId, out var channel)
            ? Task.FromResult(new RemoteHostStream<RemotePtyOutput>(channel.Reader.ReadAllAsync(cancellationToken)))
            : throw new InvalidOperationException($"PTY session not found: {ptyId}");
    }

    public Task<HostShareStatusDto> StatusAsync(CancellationToken cancellationToken)
        => Task.FromResult(new HostShareStatusDto(ShareControl.Current is not null, ShareControl.State, ShareControl.Identity.NodeId, "loopback", [],
            ShareControl.Store.SpaceCount, ShareControl.Store.PeerCount, ShareControl.Leases.ActiveLeaseCount));

    public Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<HostShareStatusDto> DisableAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<HostShareSpaceDto>>([.. ShareControl.Store.ListSpaces().Select(space =>
            new HostShareSpaceDto(space.SpaceId, space.Name, space.OwnerNodeId, space.Generation, space.ChainHash, [], space.PrevChainHash, space.OwnerSignature))]);

    public Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

    public async ValueTask DisposeAsync()
    {
        if (_notifications is not null)
            await _notifications.DisposeAsync();
        Pending.Dispose();
        await Sessions.DisposeAsync();
        if (_ownsDirectory)
            TempTree.Delete(_directory);
    }
}
