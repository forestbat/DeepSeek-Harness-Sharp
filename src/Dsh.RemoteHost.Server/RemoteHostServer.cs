using StreamJsonRpc;
using System.Security.Cryptography;
using System.Text;
using Dsh.Ide.Bridge;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;

namespace Dsh.RemoteHost;

/**
 * 服务端选项。
 * HiddenCapabilities 用于"能力已实现但暂不通告"的场景(滚动升级期间的老客户端兼容), 方法本身照常可用。
 *
 * SnapshotPageBytes 是**宿主**给事件快照页设的字节上限(为 null 表示不按字节切, 由请求自己声明):
 * 一页装不下就截断, 由客户端按序号续页。它不是协议常量而是宿主策略, 因此可以按部署/传输方式调小
 * (例如走浏览器的中继), 也便于用例在很小的数据上复现"一页被截断"。按字节取日志的那条路
 * (`LogChunkCapability`)不受它约束: 段的大小由客户端当场算。
 */
public sealed record RemoteHostServerOptions(
    string? Token = null,
    IReadOnlyList<string>? HiddenCapabilities = null,
    int? SnapshotPageBytes = null,
    // 让客户端请求宿主退出(重启宿主用); 为 null 表示这个宿主不提供该动作。
    Action? RequestShutdown = null);

/**
 * 在一条双向流上服务一个客户端: 处理握手/探活/信息与全部能力方法, 并把会话事件/审批/会话变化/PTY 输出推给客户端。
 * 同一个实例可同时服务多条连接: 每条连接独立订阅, 审批与会话变化广播到所有连接; 连接断开即返回(会话生命周期由宿主进程决定)。
 */
public sealed class RemoteHostServer(
    RemoteHostServerOptions options,
    IRemoteHostBackend? backend = null)
{
    /** JSON-RPC server-defined error code: a method other than hello was called before a successful hello. */
    private const int NotAuthenticated = -32001;

    /** JSON-RPC server-defined error code: the scoped HostShare lease rejected this operation. */
    private const int NotAuthorized = -32050;

    private readonly IRemoteHostBackend? _backend = backend;
    private readonly RemoteHostServerOptions _options = options;
    private long _connectionSequence;

    private string? Token => _options.Token;

    private bool RequiresToken => Token is not null;

    /** 非回环监听必须先有 token; 监听器用它拒绝"裸端口直接暴露全部能力"。 */
    public bool HasToken => Token is { Length: > 0 };

    /**
     * 一页事件快照的字节预算: 请求声明的优先, 宿主选项只是部署侧的兜底上限; 两者都没有就不按字节切。
     * 只有事件快照这条路需要它 —— 按字节取日志时"一段多大"由客户端按总字节与并行度算, 不经过宿主。
     */
    private int PageBudget(int requested)
    {
        var host = _options.SnapshotPageBytes is > 0 and var limit ? limit : 0;
        if (requested <= 0)
            return host;
        return host > 0 ? Math.Min(requested, host) : requested;
    }

    private static IReadOnlyList<string> Hidden(IReadOnlyList<string> capabilities, IReadOnlyList<string>? hidden)
        => hidden is not { Count: > 0 } ? capabilities : [.. capabilities.Where(capability => !hidden.Contains(capability, StringComparer.Ordinal))];

    private IReadOnlyList<string> Capabilities => field ??= Hidden(CapabilitiesOf(_backend, _options), _options.HiddenCapabilities);

    private static IReadOnlyList<string> CapabilitiesOf(IRemoteHostBackend? backend, RemoteHostServerOptions options)
    {
        if (backend is null)
            return [];
        List<string> capabilities = [HostProtocol.PendingBroadcastCapability, HostProtocol.SessionRegistryCapability, DecisionProtocol.Capability];
        if (backend.Agent is not null) capabilities.Add(AgentProtocol.Capability);
        if (backend.Pty is not null) capabilities.AddRange([PtyProtocol.Capability, PtyProtocol.ResizeCapability]);
        if (backend.Files is not null) capabilities.Add(FilesProtocol.Capability);
        if (backend.Git is not null) capabilities.Add(GitProtocol.Capability);
        if (backend.Notifications is not null) capabilities.Add(NotificationsProtocol.Capability);
        if (backend.SessionEditing is not null) capabilities.Add(SessionEditingProtocol.Capability);
        if (backend.Plugins is not null) capabilities.Add(PluginsProtocol.Capability);
        if (backend.Network is not null) capabilities.AddRange([NetworkProtocol.Capability, NetworkProtocol.CancellableProbeCapability]);
        if (backend.Network is IRemoteNetworkReloadBackend) capabilities.Add(NetworkProtocol.ReloadCapability);
        if (backend.Editor is not null) capabilities.Add(EditorProtocol.Capability);
        if (backend.Repair is not null) capabilities.Add(RepairProtocol.Capability);
        if (backend.Panes is not null) capabilities.Add(PaneProtocol.Capability);
        if (backend.Editor?.Clients is not null) capabilities.Add(EditorProtocol.ClientCapability);
        if (backend.Share is not null) capabilities.Add(HostShareProtocol.Capability);
        if (backend.Software is not null) capabilities.Add(SoftwareProtocol.Capability);
        if (backend.Session is IRemoteLogSliceBackend) capabilities.Add(HostProtocol.LogSliceCapability);
        if (backend.Session is IRemoteLogChunkBackend) capabilities.Add(HostProtocol.LogChunkCapability);
        if (options.RequestShutdown is not null) capabilities.Add(HostProtocol.LifecycleCapability);
        return capabilities;
    }

    public async Task ServeAsync(Stream duplex, CancellationToken cancellationToken = default)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var pumps = CancellationTokenSource.CreateLinkedTokenSource(connectionCts.Token);
        var connection = new Connection(this, $"c{Interlocked.Increment(ref _connectionSequence)}", pumps.Token, connectionCts);
        try
        {
            await using (var link = await MultiplexedRpcLink.AcceptAsync(duplex, HostRpcFormatter.CreateJson(EditorProtocolJsonContext.Default),
                contracts: [new(RpcTargetMetadata.FromShape<IHostRpc>(), connection), ..connection.CreateTargets()], methods: connection.EditorMethods(), cancellationToken)
                .ConfigureAwait(false))
            {
                var channel = link.Channel;
                connection.AttachLink(link);
                connection.AttachPush(channel.AttachGenerated<IHostPush>());
                connection.AttachEditorChannel(channel);
                // 注册路由后立刻开始服务, 会话快照等自己的域慢慢取, 不占住读循环。
                await connection.StartIfTrustedAsync().ConfigureAwait(false);
                using var registration = connectionCts.Token.Register(() => connection.StopAll());
                try
                {
                    // 等待这条连接自己结束, 同时让宿主的取消或 HostShare 吊销也能立即结束它。
                    await channel.Completion.WaitAsync(connectionCts.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is ConnectionLostException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    // 对端断开就是这条连接的正常结束: 连接死了由调用方各自的重连逻辑处理, 不从这里往上报。
                }
            }
        }
        finally
        {
            connection.DisposeScope();
            try
            {
                await pumps.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    connection.StopAll();
                }
                finally
                {
                    try
                    {
                        await connection.DisposeDomainsAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        await connection.Uploads.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private HostInfo StaticInfo() => new(
        HostProtocol.Version,
                HostProtocol.ReleaseVersion,
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        RemoteHostEndpoint.DefaultRoot(),
        Capabilities);

    /** 一条连接的处理与推送状态。 */
    private sealed class Connection(RemoteHostServer server, string id, CancellationToken lifetime, CancellationTokenSource connectionCts) : IHostRpc
    {
        private readonly KeyedPumps _eventPumps = new(lifetime);
        private readonly KeyedPumps _ptyPumps = new(lifetime);
        private readonly List<HostSubscription> _subscriptions = [];
        private string? _clientName;

        /** With a host token every method but hello waits for a successful hello; without one the connection is trusted from the start. */
        private volatile bool _authenticated = !server.RequiresToken;
        private HostShareConnectionScope? _shareScope;
        private CancellationTokenRegistration _leaseRevokeReg;
        private bool _stopped;
        private Task? _hostPushes;
        private HostNetworkMethods? _network;
        private HostSoftwareMethods? _software;
        private HostEditorMethods? _editor;
        private HostPaneMethods? _panes;
        private IHostPush? _push;
        private MultiplexedRpcLink? _link;
        private IReadOnlyList<string> _capabilities = server.Capabilities;

        private PendingResolver Resolver => new(_clientName ?? id, id);

        /** Chunked uploads started on this connection; discarded when it ends. */
        public HostUploads Uploads { get; } = new();

        public void AttachPush(IHostPush push) => _push = push;

        /**
         * 这条连接立在多路复用流上时, 才通告"字节走通道"的能力 —— 走过浏览器中继的连接转的是 JSON-RPC 文本帧, 没有通道。
         */
        public void AttachLink(MultiplexedRpcLink link)
        {
            _link = link;
            _capabilities = [.. server.Capabilities, HostProtocol.LogChunkChannelCapability];
        }

        /** 反向调用的代理要等连接建好才能取, 所以域在第一次真正用到时才去读它。 */
        public void AttachEditorChannel(JsonRpcChannel channel) => _editor?.AttachChannel(channel);


        /** 各域自己的 RPC 目标; 只有 backend 提供了该域时才注册, 客户端据此走能力协商。 */
        /** 编辑器域的方法名委托; 域没有编辑器后端时为空。 */
    public (string Method, Delegate Handler)[] EditorMethods() => _editor?.Methods() ?? [];

    public IReadOnlyList<JsonRpcTarget> CreateTargets()
        {
            if (server._backend is not { } backend)
                return [];
            List<JsonRpcTarget> targets = [];
            var uploads = Uploads;
            if (backend.Agent is { } agent) targets.Add(new(RpcTargetMetadata.FromShape<IAgentRpc>(), new HostAgentMethods(agent, Authorize, SessionCwdFor)));
            if (backend.Pty is { } pty)
                targets.Add(new(RpcTargetMetadata.FromShape<IPtyRpc>(), new HostPtyMethods(pty, Authorize, (subscriptionId, ptyId) => StartPtyPumpAsync(pty, subscriptionId, ptyId), _ptyPumps.Stop, ptyId => _shareScope?.TrackPty(ptyId))));
            if (backend.Files is { } files) targets.Add(new(RpcTargetMetadata.FromShape<IFilesRpc>(), new HostFileMethods(files, uploads, Authorize)));
            if (backend.Git is { } git) targets.Add(new(RpcTargetMetadata.FromShape<IGitRpc>(), new HostGitMethods(git, Authorize)));
            if (backend.Notifications is { } notifications) targets.Add(new(RpcTargetMetadata.FromShape<INotificationsRpc>(), new HostNotifyMethods(notifications, Authorize)));
            if (backend.SessionEditing is { } editing) targets.Add(new(RpcTargetMetadata.FromShape<ISessionEditingRpc>(), new HostSessionEditingMethods(editing, Authorize, SessionCwdFor)));
            if (backend.Plugins is { } plugins) targets.Add(new(RpcTargetMetadata.FromShape<IPluginsRpc>(), new HostPluginsMethods(plugins, Authorize)));
            if (backend.Repair is { } repair) targets.Add(new(RpcTargetMetadata.FromShape<IRepairRpc>(), new HostRepairMethods(repair, Authorize)));
            if (backend.Panes is { } panes)
            {
                _panes = new HostPaneMethods(panes, Authorize);
                targets.Add(new(RpcTargetMetadata.FromShape<IPaneRpc>(), _panes));
            }
            if (backend.Network is { } network)
            {
                _network = new HostNetworkMethods(network, Authorize, network as IRemoteNetworkReloadBackend, lifetime);
                targets.Add(new(RpcTargetMetadata.FromShape<INetworkRpc>(), _network));
            }
            if (backend.Software is { } software)
            {
                _software = new HostSoftwareMethods(software, Authorize, () => _push, lifetime);
                targets.Add(new(RpcTargetMetadata.FromShape<ISoftwareRpc>(), _software));
            }
            if (backend.Editor is { } editor)
            {
                _editor = new HostEditorMethods(editor, Authorize, id, lifetime);
            }
            if (backend.Share is { } share)
            {
                targets.Add(new(RpcTargetMetadata.FromShape<IHostShareRpc>(), new HostShareMethods(share, Authorize, ScopedShareSpaceDto)));
            }
            return targets;
        }

        /** 无 token 的 host 从连接建立起就推送; 有 token 的等 hello 通过后再推, 未认证的连接收不到任何请求内容。 */
        public async Task StartIfTrustedAsync()
        {
            if (_authenticated && _shareScope is null)
                await StartHostPushesAsync().ConfigureAwait(false);
        }

        public void StopAll()
        {
            _eventPumps.StopAll();
            _ptyPumps.StopAll();
            lock (_subscriptions)
            {
                _stopped = true;
                foreach (var subscription in _subscriptions)
                    subscription.Dispose();
                _subscriptions.Clear();
            }
        }

        public void DisposeScope()
        {
            _leaseRevokeReg.Dispose();
            if (_shareScope is not { } scope) return;
            _shareScope = null;
            scope.Lease.Dispose();
        }

        public async ValueTask DisposeDomainsAsync()
        {
            // 窗格目录属于发布它的连接: 连接一结束就撤掉, 免得宿主记着一个再也不会更新的窗口。
            _panes?.Dispose();
            try
            {
                if (_editor is not null)
                    await _editor.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (_network is not null)
                        await _network.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (_software is not null)
                        await _software.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        private IRemoteHostBackend Backend => server._backend ?? throw new LocalRpcException("this host serves no backend") { ErrorCode = JsonRpcException.InvalidParams };

        /** Single connection-level authorization entrypoint enforcing auth and HostShare lease/capability/path bounds. */
        private HostShareAccessGrant Authorize(HostShareAccessRequest access)
        {
            if (!_authenticated)
                throw new LocalRpcException($"call {HostProtocol.MethodHello} with the host token first") { ErrorCode = NotAuthenticated };
            if (_shareScope is not { } scope)
                return HostShareAccessGrant.Unscoped;
            try
            {
                return scope.Authorize(access);
            }
            catch (UnauthorizedAccessException error)
            {
                throw new LocalRpcException(error.Message) { ErrorCode = NotAuthorized };
            }
        }

        public async Task<HostHelloResponse> HelloAsync(HostHelloRequest request, CancellationToken cancellationToken)
        {
            var versionOk = request.ProtocolVersion == HostProtocol.Version;
            if (!versionOk)
                return new HostHelloResponse(false, HostProtocol.Version, HostProtocol.ReleaseVersion, $"protocol version mismatch: client {request.ProtocolVersion}, host {HostProtocol.Version}", _capabilities, id);
            if (request.ShareAuth is { } shareAuth)
            {
                var mismatch = TryAuthenticateShareScope(shareAuth, request.ClientName);
                return new HostHelloResponse(mismatch is null, HostProtocol.Version, HostProtocol.ReleaseVersion, mismatch, _capabilities, id,
                    ShareScoped: mismatch is null);
            }
            var token = server.Token;
            var tokenOk = token is null
                || (request.Token is { } presented
                    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(token)));
            if (tokenOk)
                await AuthenticateAsync(request.ClientName).ConfigureAwait(false);
            return new HostHelloResponse(tokenOk, HostProtocol.Version, HostProtocol.ReleaseVersion, tokenOk ? null : "invalid token", _capabilities, id);
        }

        private string? TryAuthenticateShareScope(HostShareHelloAuth auth, string? clientName)
        {
            var share = server._backend?.Share;
            var runtime = share?.Control?.Current;
            if (runtime is null)
                return "HostShare is disabled or stopped; enable with `dsharp host share enable` or set `host_share.enabled: true`.";
            try
            {
                var authorized = runtime.AuthenticateHello(auth, clientName, lifetime);
                var guard = new HostShareGuard(runtime.Store, () => share!.ReadPermissionRules() ?? new());
                _shareScope = new(runtime, guard, authorized);
                _leaseRevokeReg = authorized.Lease.Token.Register(OnShareLeaseRevoked);
                _clientName = string.IsNullOrWhiteSpace(clientName) ? authorized.Member.NodeId[..12] : clientName;
                _authenticated = true;
                return null;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or FormatException or ArgumentException or KeyNotFoundException or InvalidOperationException)
            {
                return error.Message;
            }
        }

        private void OnShareLeaseRevoked()
        {
            StopAll();
            if (_shareScope is { } scope && server._backend?.Pty is { } pty)
            {
                foreach (var ptyId in scope.TrackedPtyIds())
                    _ = pty.StopPtyAsync(ptyId, CancellationToken.None);
            }
            try { _ = connectionCts.CancelAsync(); } catch (ObjectDisposedException) { }
        }

        private async Task AuthenticateAsync(string? clientName)
        {
            _clientName = string.IsNullOrWhiteSpace(clientName) ? null : clientName;
            if (_authenticated)
                return;
            await StartHostPushesAsync().ConfigureAwait(false);
            _authenticated = true;
        }

        private string? SessionCwdFor(string sessionId)
            => server._backend?.Sessions.Get(sessionId)?.Cwd;

        private HostShareSpaceDto? ScopedShareSpaceDto()
        {
            if (_shareScope is not { } scope) return null;
            var space = server._backend?.Share?.Control?.Store.GetSpace(scope.Space.SpaceId) ?? scope.Space;
            return new(
                space.SpaceId, space.Name, space.OwnerNodeId, space.Generation, space.ChainHash,
                [.. space.Members.Select(m => new HostShareMemberDto(m.NodeId, m.Capabilities.ToString(), m.ExposedRoots, m.ExpiresAtUtc))],
                space.PrevChainHash, space.OwnerSignature);
        }

        private async Task<HostShareAccessGrant> AuthorizeSessionAsync(string sessionId, CancellationToken cancellationToken)
        {
            if (_shareScope is null)
                return Authorize(new(HostShareCapabilities.Agent));
            var cwd = SessionCwdFor(sessionId);
            if (cwd is null)
            {
                var sessions = await Backend.Session.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
                cwd = sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal))?.Cwd;
            }
            return Authorize(new(HostShareCapabilities.Agent, SessionCwd: cwd ?? ""));
        }

        public Task<long> PingAsync(CancellationToken cancellationToken)
            => Task.FromResult(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        /** 请求宿主退出: 真正的收尾在宿主进程里(监听循环的取消), 这里只负责把请求递过去。 */
        public Task<bool> ShutdownAsync(CancellationToken cancellationToken)
        {
            if (server._options.RequestShutdown is not { } shutdown)
                return Task.FromResult(false);
            shutdown();
            return Task.FromResult(true);
        }

        public async Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
            => server._backend is { } backend
                // 用**本连接**的能力: 有的能力只在特定传输上有(字节走多路复用通道), Hello 报的就是它;
                // 这里若回服务端的通用能力, 同一连接问两次会得到两个答案。
                ? (await backend.InfoAsync(cancellationToken).ConfigureAwait(false)) with { Capabilities = _capabilities }
                : server.StaticInfo() with { Capabilities = _capabilities };

        public async Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent));
            var list = await Backend.Session.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            return grant.IsScoped && _shareScope is { } scope ? [.. list.Where(s => scope.IsPathAllowed(s.Cwd))] : list;
        }

        public async Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent, Path: request.Cwd, Intent: "write"));
            return await Backend.Session.CreateSessionAsync(grant.ResolvedPath ?? request.Cwd, request.Route, request.Provider, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSessionSummary> ResumeSessionAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.ResumeSessionAsync(request.SessionId, request.Route, request.Provider, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSubscriptionRef> SubscribeAsync(RemoteSubscribeRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            var backend = Backend;
            await _eventPumps.StartAsync(request.SubscriptionId,
                token => backend.Session.SubscribeAsync(request.SessionId, request.FromSeq, token),
                (events, token) => PumpEventsAsync(request.SubscriptionId, events, token)).ConfigureAwait(false);
            return new RemoteSubscriptionRef(request.SubscriptionId);
        }

        public Task<bool> UnsubscribeAsync(RemoteSubscriptionRef request, CancellationToken cancellationToken)
        {
            _ = Authorize(new(HostShareCapabilities.Agent));
            _eventPumps.Stop(request.SubscriptionId);
            return Task.FromResult(true);
        }

        public async Task<bool> SendMessageAsync(RemoteMessageRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            await Backend.Session.SendMessageAsync(request.SessionId, request.Text, request.Images ?? [], cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> InterruptAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            await Backend.Session.InterruptAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(RemoteSessionSnapshotRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            var backend = Backend;
            var snapshot = await backend.Session
                .GetSessionSnapshotAsync(request.SessionId, request.FromEvent, request.MaxEvents, cancellationToken)
                .ConfigureAwait(false);
            return RemoteSnapshotPage.Slice(
                snapshot,
                request.FromEvent,
                server.PageBudget(request.MaxBytes),
                request.MaxEvents);
        }

        /** 日志字节区间: 只是把字节偏移交给后端按帧切, 不做任何物化/序列化。 */
        public async Task<RemoteLogChunk> GetSessionLogChunkAsync(RemoteLogChunkRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            if (Backend.Session is not IRemoteLogChunkBackend chunks)
                throw new InvalidOperationException($"session history is not served as byte ranges: {request.SessionId}");
            var chunk = await chunks.GetSessionLogChunkAsync(request.SessionId, request.FromByte, request.MaxBytes, cancellationToken).ConfigureAwait(false);
            return _link is { } link && request.ChannelName is { Length: > 0 } name
                ? HandoffToChannel(link, name, chunk)
                : chunk;
        }

        /**
         * 把字节改道到二进制通道: 应答里只留元数据, 字节由后台任务写进同名通道。
         * 写不能在应答之前完成 —— 客户端要等应答拿到通道名才去接受通道, 同步写会把双方一起卡住。
         */
        private RemoteLogChunk HandoffToChannel(MultiplexedRpcLink link, string name, RemoteLogChunk chunk)
        {
            var bytes = chunk.Bytes;
            _ = Task.Run(async () =>
            {
                try
                {
                    var channel = await link.OfferDataChannelAsync(name, lifetime).ConfigureAwait(false);
                    await channel.Output.WriteAsync(bytes, lifetime).ConfigureAwait(false);
                    await channel.Output.CompleteAsync().ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // 对端不再读这条通道(会话关了/请求被取消): 字节没人要, 不是错误。
                    _ = error;
                }
            }, lifetime);
            return chunk with { Bytes = [], ChannelName = name };
        }

        /** 日志字节切片: 只是把范围交给后端按帧切字节, 不做任何物化/序列化。 */
        public async Task<RemoteLogSlice> GetSessionLogSliceAsync(RemoteLogSliceRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            if (Backend.Session is not IRemoteLogSliceBackend slices)
                throw new InvalidOperationException($"session history is not served as bytes: {request.SessionId}");
            return await slices.GetSessionLogSliceAsync(request.SessionId, request.FromEvent, request.MaxEvents, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<string>> ListToolsAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.ListToolsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<RemoteSessionSummary>> ListRegistryAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent));
            var list = Backend.Sessions.List();
            return Task.FromResult<IReadOnlyList<RemoteSessionSummary>>(grant.IsScoped && _shareScope is { } scope ? [.. list.Where(s => scope.IsPathAllowed(s.Cwd))] : list);
        }

        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent));
            var pending = Backend.Pending.List();
            if (!grant.IsScoped || _shareScope is not { } scope)
                return Task.FromResult(pending);
            return Task.FromResult(new RemotePendingList(
                [.. pending.Approvals.Where(a => scope.IsPathAllowed(SessionCwdFor(a.SessionId)))],
                [.. pending.Questions.Where(q => scope.IsPathAllowed(SessionCwdFor(q.SessionId)))]));
        }

        public async Task<bool> RespondApprovalAsync(RemoteApprovalResponse request, CancellationToken cancellationToken)
        {
            string sessionId;
            if (_shareScope is not null)
            {
                sessionId = Backend.Pending.List().Approvals.FirstOrDefault(a => string.Equals(a.RequestId, request.RequestId, StringComparison.Ordinal))?.SessionId ?? "";
                _ = await AuthorizeSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = Authorize(new(HostShareCapabilities.Agent));
                sessionId = Backend.Pending.List().Approvals.FirstOrDefault(a => string.Equals(a.RequestId, request.RequestId, StringComparison.Ordinal))?.SessionId ?? "";
            }
            return Backend.Pending.RespondApproval(request, ResolverFor(request.ActorSessionId, sessionId));
        }

        public async Task<bool> RespondQuestionAsync(RemoteQuestionResponse request, CancellationToken cancellationToken)
        {
            string sessionId;
            if (_shareScope is not null)
            {
                sessionId = Backend.Pending.List().Questions.FirstOrDefault(q => string.Equals(q.RequestId, request.RequestId, StringComparison.Ordinal))?.SessionId ?? "";
                _ = await AuthorizeSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = Authorize(new(HostShareCapabilities.Agent));
                sessionId = Backend.Pending.List().Questions.FirstOrDefault(q => string.Equals(q.RequestId, request.RequestId, StringComparison.Ordinal))?.SessionId ?? "";
            }
            return Backend.Pending.RespondQuestion(request, ResolverFor(null, sessionId));
        }

        /** 答复者: 连接是谁(owner/peer)记在 Kind, 代答的 agent 会话记在 SessionId; 二者都进 pending 的结局投影。 */
        private PendingResolver ResolverFor(string? actorSessionId, string targetSessionId)
            => Resolver with
            {
                Kind = _shareScope is null ? PendingActorKinds.Owner : PendingActorKinds.Peer,
                SessionId = actorSessionId is { Length: > 0 } ? actorSessionId : targetSessionId,
            };

        private Task StartPtyPumpAsync(IRemotePtyBackend backend, string subscriptionId, string ptyId)
            => _ptyPumps.StartAsync(subscriptionId, token => backend.AttachPtyAsync(ptyId, token),
                (output, token) => PumpPtyAsync(subscriptionId, output, token));

        private Task StartHostPushesAsync()
        {
            lock (_subscriptions)
                return _hostPushes ??= SubscribeHostPushesAsync();
        }

        private async Task SubscribeHostPushesAsync()
        {
            if (server._backend is not { } backend)
                return;
            List<HostSubscription> subscriptions = [];
            try
            {
                subscriptions.Add(backend.Pending.Subscribe());
                subscriptions.Add(backend.Sessions.Subscribe());
                if (backend.Notifications is { } notifications)
                    subscriptions.Add(await notifications.SubscribeAsync(lifetime).ConfigureAwait(false));
                lock (_subscriptions)
                {
                    if (_stopped)
                        throw new OperationCanceledException(lifetime);
                    _subscriptions.AddRange(subscriptions);
                }
            }
            catch
            {
                foreach (var subscription in subscriptions)
                    subscription.Dispose();
                throw;
            }
            foreach (var subscription in subscriptions)
                _ = PumpNotificationsAsync(subscription);
        }

        private async Task PumpNotificationsAsync(HostSubscription subscription)
        {
            try
            {
                await foreach (var notification in subscription.Reader.ReadAllAsync(lifetime).ConfigureAwait(false))
                    await PushAsync(notification).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        /** 广播通知按方法名落到推送契约的对应方法上。 */
        private Task PushAsync(HostNotification notification)
            => (notification.Method, _push) switch
            {
                (HostProtocol.NotificationPendingChanged, { } push) => push.PendingChangedAsync(Deserialize(notification, HostProtocolJsonContext.Default.RemotePendingChange)),
                (HostProtocol.NotificationSessionsChanged, { } push) => push.SessionsChangedAsync(Deserialize(notification, HostProtocolJsonContext.Default.RemoteSessionChange)),
                (HostProtocol.NotificationSubagentsChanged, { } push) => push.SubagentsChangedAsync(Deserialize(notification, HostProtocolJsonContext.Default.RemoteSubagentChange)),
                (NotificationsProtocol.NotificationNotifyChanged, { } push) => push.NotifyChangedAsync(Deserialize(notification, NotificationsProtocolJsonContext.Default.RemoteNotificationChange)),
                _ => Task.CompletedTask,
            };

        private static T Deserialize<T>(HostNotification notification, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
            => notification.Params is { } payload
                ? System.Text.Json.JsonSerializer.Deserialize(payload, info)
                    ?? throw new IOException($"empty {notification.Method} notification payload")
                : throw new IOException($"empty {notification.Method} notification payload");

        private async Task PumpPtyAsync(string subscriptionId, IAsyncEnumerable<RemotePtyOutput> output, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var item in output.WithCancellation(cancellationToken).ConfigureAwait(false))
                    if (_push is { } push)
                        await push.PtyOutputAsync(new RemotePtyFrame(subscriptionId, item), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        private async Task PumpEventsAsync(string subscriptionId, IAsyncEnumerable<RemoteSessionEvent> events, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var item in events.WithCancellation(cancellationToken).ConfigureAwait(false))
                    if (_push is { } push)
                        await push.EventAsync(new RemoteEventFrame(subscriptionId, item), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        /** 编辑器域的广播通知按方法名落到推送契约的对应方法上; 编辑器域目前没有独立推送帧。 */
        private Task PushToAsync(string method, System.Text.Json.JsonElement payload, CancellationToken cancellationToken)
            => PushAsync(new HostNotification(method, payload)).WaitAsync(cancellationToken);
    }

    /** 推送泵归属于订阅读者，释放一个读者不会影响同一会话或 PTY 的其他视图。 */
    private sealed class KeyedPumps(CancellationToken lifetime)
    {
        private readonly Dictionary<string, CancellationTokenSource> _pumps = new(StringComparer.Ordinal);
        private bool _stopped;

        /** Register before acquisition: detach owns cancellation even while the backend is awaiting its reader. */
        public async Task StartAsync<T>(string key,
            Func<CancellationToken, Task<RemoteHostStream<T>>> initialize,
            Func<IAsyncEnumerable<T>, CancellationToken, Task> pump)
        {
            CancellationTokenSource source;
            lock (_pumps)
            {
                if (_stopped)
                    throw new OperationCanceledException(lifetime);
                if (_pumps.Remove(key, out var existing))
                    existing.Cancel();
                source = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                _pumps[key] = source;
            }
            // Registration is synchronous; backend acquisition must not occupy the frame reader.
            await Task.Yield();
            RemoteHostStream<T>? stream = null;
            var handedOff = false;
            try
            {
                source.Token.ThrowIfCancellationRequested();
                stream = await initialize(source.Token).ConfigureAwait(false);
                source.Token.ThrowIfCancellationRequested();
                handedOff = true;
                _ = RunAsync(key, source, stream, pump);
            }
            finally
            {
                if (!handedOff)
                {
                    try
                    {
                        if (stream is not null)
                            await stream.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        Complete(key, source);
                    }
                }
            }
        }

        private async Task RunAsync<T>(string key, CancellationTokenSource source, RemoteHostStream<T> stream,
            Func<IAsyncEnumerable<T>, CancellationToken, Task> pump)
        {
            try
            {
                await using (((IAsyncDisposable)stream).ConfigureAwait(false))
                    await pump(stream, source.Token).ConfigureAwait(false);
            }
            finally
            {
                Complete(key, source);
            }
        }

        private void Complete(string key, CancellationTokenSource source)
        {
            lock (_pumps)
            {
                if (_pumps.TryGetValue(key, out var current) && ReferenceEquals(current, source))
                    _pumps.Remove(key);
                source.Dispose();
            }
        }

        public void Stop(string key)
        {
            lock (_pumps)
                if (_pumps.Remove(key, out var source))
                    source.Cancel();
        }

        public void StopAll()
        {
            lock (_pumps)
            {
                _stopped = true;
                var sources = _pumps.Values.ToArray();
                _pumps.Clear();
                foreach (var source in sources)
                    source.Cancel();
            }
        }
    }
}




