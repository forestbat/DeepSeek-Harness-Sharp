using StreamJsonRpc;
using System.Security.Cryptography;
using System.Text;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Ide;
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

    /** JSON-RPC server-defined error code: the connection's role is not permitted to perform the requested operation. */
    public const int Unauthorized = -32003;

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
        List<string> capabilities =
        [
            HostProtocol.PendingBroadcastCapability,
            HostProtocol.SessionRegistryCapability,
            HostProtocol.MessageCorrelationCapability,
            DecisionProtocol.Capability,
        ];
        if (backend.Session is IRemoteSessionOptionsBackend) capabilities.Add(HostProtocol.SessionOptionsCapability);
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
        if (backend.Session is IRemoteLogSliceBackend) capabilities.Add(HostProtocol.LogSliceCapability);
        if (backend.Session is IRemoteLogChunkBackend) capabilities.Add(HostProtocol.LogChunkCapability);
        if (options.RequestShutdown is not null) capabilities.Add(HostProtocol.LifecycleCapability);
        if (backend.Mesh is { } mesh)
        {
            if (mesh.SupportsMesh) capabilities.Add(MeshProtocol.CapabilityMesh);
            if (mesh.SupportsRooms) capabilities.Add(MeshProtocol.CapabilityRooms);
            if (mesh.SupportsDiscovery) capabilities.Add(MeshProtocol.CapabilityDiscovery);
            if (mesh.SupportsChannels) capabilities.Add(MeshProtocol.CapabilityChannels);
        }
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

    private static readonly HashSet<string> InviteReadCapabilities = new(StringComparer.Ordinal)
    {
        HostProtocol.PendingBroadcastCapability,
        HostProtocol.SessionRegistryCapability,
        HostProtocol.MessageCorrelationCapability,
        DecisionProtocol.Capability,
        HostProtocol.LogSliceCapability,
        MeshProtocol.CapabilityMesh,
        MeshProtocol.CapabilityRooms,
    };

    /** 一条连接的处理与推送状态。 */
    private sealed class Connection(RemoteHostServer server, string id, CancellationToken lifetime, CancellationTokenSource connectionCts) : IHostRpc
    {
        private readonly KeyedPumps _eventPumps = new(lifetime);
        private readonly KeyedPumps _ptyPumps = new(lifetime);
        private readonly List<HostSubscription> _subscriptions = [];
        private string? _clientName;
        private string? _principalId;
        private RoomRole _role = RoomRole.Owner;
        private RoomId? _scopedRoomId;
        private bool _inviteAuthenticated;
        private bool _allowCollaboratorApprovals;
        private bool _hasPushedPendingState;
        private HashSet<string> _lastPendingApprovalIds = new(StringComparer.Ordinal);
        private HashSet<string> _lastPendingQuestionIds = new(StringComparer.Ordinal);

        /** With a host token every method but hello waits for a successful hello; without one the connection is trusted from the start. */
        private volatile bool _authenticated = !server.RequiresToken;
        private HostShareConnectionScope? _shareScope;
        private CancellationTokenRegistration _leaseRevokeReg;
        private bool _stopped;
        private Task? _hostPushes;
        private RoleGuardedNetworkRpc? _network;
        private HostEditorMethods? _editor;
        private HostPaneMethods? _panes;
        private IHostPush? _push;
        private MultiplexedRpcLink? _link;
        private IReadOnlyList<string> _capabilities = server.Capabilities;

        private PendingResolver Resolver => _inviteAuthenticated || _principalId is not null
            ? new(_clientName ?? _principalId ?? id, id, _principalId ?? _clientName, _role)
            : new(_clientName ?? id, id);

        private HostMeshCaller MeshCaller => new(
            id,
            _principalId ?? _clientName ?? id,
            _clientName ?? _principalId,
            _role,
            _scopedRoomId);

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
        public (string Method, Delegate Handler)[] EditorMethods()
        {
            if (_editor is not { } editor)
                return [];
            return
            [
                (EditorProtocol.MethodList, (Func<RemoteEditorList?, CancellationToken, Task<EditorRemoteList>>)((request, ct) => { AuthorizeRole(HostAction.HostRead); return editor.ListAsync(request, ct); })),
                (EditorProtocol.MethodStatus, (Func<RemoteEditorWorkspace, CancellationToken, Task<EditorRemoteStatus>>)((request, ct) => { AuthorizeRole(HostAction.HostRead); return editor.StatusAsync(request, ct); })),
                (EditorProtocol.MethodDoctor, (Func<RemoteEditorWorkspace, CancellationToken, Task<IReadOnlyList<EditorDiagnostic>>>)((request, ct) => { AuthorizeRole(HostAction.HostRead); return editor.DoctorAsync(request, ct); })),
                (EditorProtocol.MethodOpen, (Func<RemoteEditorOpen, CancellationToken, Task<EditorResult>>)((request, ct) => { AuthorizeRole(HostAction.MutateSession); return editor.OpenAsync(request, ct); })),
                (EditorProtocol.MethodCancel, (Func<RemoteEditorCancel, CancellationToken, Task<bool>>)((request, ct) => { AuthorizeRole(HostAction.MutateSession); return editor.CancelAsync(request, ct); })),
                (EditorProtocol.MethodRegister, (Func<RemoteEditorClientRegistration, CancellationToken, Task<bool>>)((request, ct) => { AuthorizeRole(HostAction.MutateSession); return editor.RegisterAsync(request, ct); })),
                (EditorProtocol.MethodSelect, (Func<RemoteEditorSelect, CancellationToken, Task<bool>>)((request, ct) => { AuthorizeRole(HostAction.MutateSession); return editor.SelectAsync(request, ct); })),
                (EditorProtocol.MethodUnregister, (Func<CancellationToken, Task<bool>>)(ct => { AuthorizeRole(HostAction.MutateSession); return editor.UnregisterAsync(ct); })),
            ];
        }

        public IReadOnlyList<JsonRpcTarget> CreateTargets()
        {
            if (server._backend is not { } backend)
                return [];
            List<JsonRpcTarget> targets = [];
            var uploads = Uploads;
            if (backend.Agent is { } agent)
                targets.Add(new(RpcTargetMetadata.FromShape<IAgentRpc>(), new RoleGuardedAgentRpc(new HostAgentMethods(agent, Authorize, SessionCwdFor), AuthorizeRole)));
            if (backend.Pty is { } pty)
                targets.Add(new(RpcTargetMetadata.FromShape<IPtyRpc>(), new RoleGuardedPtyRpc(new HostPtyMethods(pty, Authorize, (subscriptionId, ptyId) => StartPtyPumpAsync(pty, subscriptionId, ptyId), _ptyPumps.Stop, ptyId => _shareScope?.TrackPty(ptyId)), AuthorizeRole)));
            if (backend.Files is { } files)
                targets.Add(new(RpcTargetMetadata.FromShape<IFilesRpc>(), new RoleGuardedFilesRpc(new HostFileMethods(files, uploads, Authorize), AuthorizeRole)));
            if (backend.Git is { } git)
                targets.Add(new(RpcTargetMetadata.FromShape<IGitRpc>(), new RoleGuardedGitRpc(new HostGitMethods(git, Authorize), AuthorizeRole)));
            if (backend.Notifications is { } notifications)
                targets.Add(new(RpcTargetMetadata.FromShape<INotificationsRpc>(), new RoleGuardedNotificationsRpc(new HostNotifyMethods(notifications, Authorize), AuthorizeRole)));
            if (backend.SessionEditing is { } editing)
                targets.Add(new(RpcTargetMetadata.FromShape<ISessionEditingRpc>(), new RoleGuardedSessionEditingRpc(new HostSessionEditingMethods(editing, Authorize, SessionCwdFor), AuthorizeRole)));
            if (backend.Plugins is { } plugins)
                targets.Add(new(RpcTargetMetadata.FromShape<IPluginsRpc>(), new RoleGuardedPluginsRpc(new HostPluginsMethods(plugins, Authorize), AuthorizeRole)));
            if (backend.Repair is { } repair)
                targets.Add(new(RpcTargetMetadata.FromShape<IRepairRpc>(), new HostRepairMethods(repair, Authorize)));
            if (backend.Panes is { } panes)
            {
                _panes = new HostPaneMethods(panes, Authorize);
                targets.Add(new(RpcTargetMetadata.FromShape<IPaneRpc>(), _panes));
            }
            if (backend.Network is { } network)
            {
                _network = new RoleGuardedNetworkRpc(new HostNetworkMethods(network, Authorize, network as IRemoteNetworkReloadBackend, lifetime), AuthorizeRole);
                targets.Add(new(RpcTargetMetadata.FromShape<INetworkRpc>(), _network));
            }
            if (backend.Editor is { } editor)
            {
                _editor = new HostEditorMethods(editor, Authorize, id, lifetime);
            }
            if (backend.Share is { } share)
            {
                targets.Add(new(RpcTargetMetadata.FromShape<IHostShareRpc>(), new HostShareMethods(share, access => { AuthorizeRole(HostAction.Admin); return Authorize(access); }, ScopedShareSpaceDto)));
            }
            if (backend.Mesh is { } mesh)
                targets.Add(new(RpcTargetMetadata.FromShape<IMeshRpc>(), new HostMeshMethods(mesh, AuthorizeRole, Authorize, () => MeshCaller)));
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
            try { if (_editor is not null) await _editor.DisposeAsync().ConfigureAwait(false); }
            finally { if (_network is not null) await _network.DisposeAsync().ConfigureAwait(false); }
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

        private void AuthorizeRole(HostAction action)
        {
            if (!_authenticated)
                throw new LocalRpcException($"call {HostProtocol.MethodHello} with the host token first") { ErrorCode = NotAuthenticated };
            var decision = MeshAuthorization.AuthorizeHostAction(_role, action, _inviteAuthenticated, _allowCollaboratorApprovals);
            if (!decision.Allowed)
                throw new LocalRpcException(decision.Reason ?? $"role {_role} is not authorized to perform this operation") { ErrorCode = Unauthorized };
        }

        private IReadOnlyList<string> EffectiveCapabilities()
            => MeshAuthorization.FilterVisibleCapabilities(
                _capabilities,
                _role,
                _inviteAuthenticated,
                _allowCollaboratorApprovals,
                InviteReadCapabilities);

        private async Task<IReadOnlyList<RemoteSessionSummary>> FilterAccessibleSessionsAsync(
            IReadOnlyList<RemoteSessionSummary> sessions,
            CancellationToken cancellationToken)
        {
            if (!_inviteAuthenticated)
                return sessions;
            if (Backend.Mesh is not { } mesh)
                return [];
            List<RemoteSessionSummary> visible = [];
            foreach (var session in sessions)
            {
                if (await mesh.CanAccessSessionAsync(MeshCaller, session.Id, RoomActions.Read, cancellationToken).ConfigureAwait(false))
                    visible.Add(session);
            }
            return visible;
        }

        private async Task<bool> CanAccessSessionCachedAsync(
            Dictionary<string, bool> cache,
            string sessionId,
            CancellationToken cancellationToken)
        {
            if (cache.TryGetValue(sessionId, out var allowed))
                return allowed;
            allowed = Backend.Mesh is { } mesh
                && await mesh.CanAccessSessionAsync(MeshCaller, sessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            cache[sessionId] = allowed;
            return allowed;
        }

        private async Task<RemotePendingList> FilterPendingAsync(
            RemotePendingList pending,
            Dictionary<string, bool>? cache,
            CancellationToken cancellationToken)
        {
            if (!_inviteAuthenticated)
                return pending;
            cache ??= new Dictionary<string, bool>(StringComparer.Ordinal);
            List<RemoteApprovalRequest> approvals = [];
            foreach (var approval in pending.Approvals)
            {
                if (await CanAccessSessionCachedAsync(cache, approval.SessionId, cancellationToken).ConfigureAwait(false))
                    approvals.Add(approval);
            }
            List<RemoteQuestionRequest> questions = [];
            foreach (var question in pending.Questions)
            {
                if (await CanAccessSessionCachedAsync(cache, question.SessionId, cancellationToken).ConfigureAwait(false))
                    questions.Add(question);
            }
            return new RemotePendingList(approvals, questions);
        }

        private async Task AuthorizeSessionAccessAsync(string sessionId, string requiredRoomAction, CancellationToken cancellationToken)
        {
            if (!_inviteAuthenticated)
                return;
            if (Backend.Mesh is not { } mesh
                || !await mesh.CanAccessSessionAsync(MeshCaller, sessionId, requiredRoomAction, cancellationToken).ConfigureAwait(false))
            {
                throw new LocalRpcException($"invite-scoped role {_role} is not authorized to access session '{sessionId}'") { ErrorCode = Unauthorized };
            }
        }

        private async Task<(bool Restricted, string? AllowedSessionId)> AuthorizePendingSessionAsync(string requestId, string kind, CancellationToken cancellationToken)
        {
            if (!_inviteAuthenticated)
                return (false, null);
            var sessionId = Backend.Pending.GetSessionId(requestId, kind);
            if (sessionId is null)
                return (true, null);
            await AuthorizeSessionAccessAsync(sessionId, RoomActions.Approve, cancellationToken).ConfigureAwait(false);
            return (true, sessionId);
        }

        public async Task<HostHelloResponse> HelloAsync(HostHelloRequest request, CancellationToken cancellationToken)
        {
            var versionOk = request.ProtocolVersion == HostProtocol.Version;
            if (!versionOk)
                return new HostHelloResponse(false, HostProtocol.Version, HostProtocol.ReleaseVersion, $"protocol version mismatch: client {request.ProtocolVersion}, host {HostProtocol.Version}", _capabilities, id);
            if (request.ShareAuth is { } shareAuth)
            {
                var shareMismatch = TryAuthenticateShareScope(shareAuth, request.ClientName);
                return new HostHelloResponse(shareMismatch is null, HostProtocol.Version, HostProtocol.ReleaseVersion, shareMismatch, _capabilities, id,
                    ShareScoped: shareMismatch is null);
            }
            var token = server.Token;
            var hasInvite = !string.IsNullOrWhiteSpace(request.InviteToken);
            var explicitTokenValid = request.Token is { } presented
                && token is not null
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(token));
            HostConnectionIdentity? invited = null;
            string? mismatch = null;

            if (token is not null && request.Token is not null && !explicitTokenValid)
                mismatch = "invalid token";
            else if (hasInvite)
            {
                invited = server._backend?.Mesh is { } mesh
                    ? await mesh.ResolveInviteAsync(request.InviteToken!, request.PrincipalId, request.ClientName, cancellationToken).ConfigureAwait(false)
                    : null;
                if (invited is null)
                    mismatch = "invalid invite token";
            }
            else if (token is not null && !explicitTokenValid)
                mismatch = "invalid token";

            if (mismatch is null)
            {
                await AuthenticateAsync(request.ClientName, request.PrincipalId, invited).ConfigureAwait(false);
                return new HostHelloResponse(true, HostProtocol.Version, HostProtocol.ReleaseVersion, null, EffectiveCapabilities(), id, _role.ToString());
            }
            return new HostHelloResponse(false, HostProtocol.Version, HostProtocol.ReleaseVersion, mismatch, _capabilities, id);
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
                _inviteAuthenticated = false;
                _principalId = null;
                _role = RoomRole.Owner;
                _scopedRoomId = null;
                _allowCollaboratorApprovals = false;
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

        private async Task AuthenticateAsync(string? clientName, string? principalId, HostConnectionIdentity? invited)
        {
            _clientName = string.IsNullOrWhiteSpace(clientName) ? null : clientName;
            if (invited is not null)
            {
                _inviteAuthenticated = true;
                _principalId = invited.PrincipalId;
                _role = invited.Role;
                _scopedRoomId = invited.RoomId;
                _allowCollaboratorApprovals = invited.AllowCollaboratorApprovals;
            }
            else
            {
                _inviteAuthenticated = false;
                _principalId = string.IsNullOrWhiteSpace(principalId) ? null : principalId;
                _role = RoomRole.Owner;
                _scopedRoomId = null;
                _allowCollaboratorApprovals = false;
            }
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
        {
            var info = server._backend is { } backend
                ? (await backend.InfoAsync(cancellationToken).ConfigureAwait(false)) with { Capabilities = EffectiveCapabilities() }
                : server.StaticInfo() with { Capabilities = EffectiveCapabilities() };
            return _inviteAuthenticated ? info with { HomeRoot = "" } : info;
        }

        public async Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent));
            AuthorizeRole(HostAction.Read);
            var sessions = await Backend.Session.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var scoped = grant.IsScoped && _shareScope is { } scope ? [.. sessions.Where(s => scope.IsPathAllowed(s.Cwd))] : sessions;
            return await FilterAccessibleSessionsAsync(scoped, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent, Path: request.Cwd, Intent: "write"));
            AuthorizeRole(HostAction.MutateSession);
            var effectiveRequest = grant.ResolvedPath is { } resolved ? request with { Cwd = resolved } : request;
            if (Backend.Session is IRemoteSessionOptionsBackend optionsBackend)
                return await optionsBackend.CreateSessionAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.CreateSessionAsync(effectiveRequest.Cwd, effectiveRequest.Route, effectiveRequest.Provider, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSessionSummary> ResumeSessionAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            AuthorizeRole(HostAction.MutateSession);
            return await Backend.Session.ResumeSessionAsync(request.SessionId, request.Route, request.Provider, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSubscriptionRef> SubscribeAsync(RemoteSubscribeRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            AuthorizeRole(HostAction.Read);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            var backend = Backend;
            await _eventPumps.StartAsync(request.SubscriptionId,
                token => backend.Session.SubscribeAsync(request.SessionId, request.FromSeq, token),
                (events, token) => PumpEventsAsync(request.SubscriptionId, events, token)).ConfigureAwait(false);
            return new RemoteSubscriptionRef(request.SubscriptionId);
        }

        public Task<bool> UnsubscribeAsync(RemoteSubscriptionRef request, CancellationToken cancellationToken)
        {
            _ = Authorize(new(HostShareCapabilities.Agent));
            AuthorizeRole(HostAction.Read);
            _eventPumps.Stop(request.SubscriptionId);
            return Task.FromResult(true);
        }

        public async Task<bool> SendMessageAsync(RemoteMessageRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            AuthorizeRole(HostAction.SendMessage);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
            MessageAttribution? attribution = _inviteAuthenticated
                ? new MessageAttribution(
                    new MessagePrincipal(
                        PrincipalKind.RemoteUser,
                        _principalId ?? id,
                        _clientName ?? _principalId ?? id,
                        ChannelId: _scopedRoomId?.Value),
                    MessageTrustLevel.DelegatedHuman,
                    AgentMessageIntent.Task)
                : null;
            await Backend.Session.SendMessageAsync(
                request.SessionId,
                request.Text,
                request.Images ?? [],
                attribution,
                request.MessageId,
                cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> InterruptAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            AuthorizeRole(HostAction.SendMessage);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
            await Backend.Session.InterruptAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(RemoteSessionSnapshotRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            AuthorizeRole(HostAction.Read);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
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
            AuthorizeRole(HostAction.Read);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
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
            AuthorizeRole(HostAction.Read);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            if (Backend.Session is not IRemoteLogSliceBackend slices)
                throw new InvalidOperationException($"session history is not served as bytes: {request.SessionId}");
            return await slices.GetSessionLogSliceAsync(request.SessionId, request.FromEvent, request.MaxEvents, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<string>> ListToolsAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            AuthorizeRole(HostAction.Read);
            await AuthorizeSessionAccessAsync(request.SessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.ListToolsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<RemoteSessionSummary>> ListRegistryAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent));
            AuthorizeRole(HostAction.Read);
            var list = Backend.Sessions.List();
            IReadOnlyList<RemoteSessionSummary> scoped = grant.IsScoped && _shareScope is { } scope ? [.. list.Where(s => scope.IsPathAllowed(s.Cwd))] : list;
            return await FilterAccessibleSessionsAsync(scoped, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent));
            AuthorizeRole(HostAction.Read);
            var pending = Backend.Pending.List();
            var scoped = grant.IsScoped && _shareScope is { } scope
                ? new RemotePendingList(
                    [.. pending.Approvals.Where(a => scope.IsPathAllowed(SessionCwdFor(a.SessionId)))],
                    [.. pending.Questions.Where(q => scope.IsPathAllowed(SessionCwdFor(q.SessionId)))])
                : pending;
            return await FilterPendingAsync(scoped, cache: null, cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> RespondApprovalAsync(RemoteApprovalResponse request, CancellationToken cancellationToken)
        {
            string sessionId;
            if (_shareScope is not null)
            {
                sessionId = Backend.Pending.GetSessionId(request.RequestId, PendingKinds.Approval) ?? "";
                _ = await AuthorizeSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = Authorize(new(HostShareCapabilities.Agent));
                sessionId = Backend.Pending.GetSessionId(request.RequestId, PendingKinds.Approval) ?? "";
            }
            AuthorizeRole(HostAction.Approve);
            var (restricted, allowedSessionId) = await AuthorizePendingSessionAsync(request.RequestId, PendingKinds.Approval, cancellationToken).ConfigureAwait(false);
            return Backend.Pending.RespondApproval(
                request,
                ResolverFor(request.ActorSessionId, sessionId),
                restricted ? sid => allowedSessionId is not null && string.Equals(sid, allowedSessionId, StringComparison.Ordinal) : null);
        }

        public async Task<bool> RespondQuestionAsync(RemoteQuestionResponse request, CancellationToken cancellationToken)
        {
            string sessionId;
            if (_shareScope is not null)
            {
                sessionId = Backend.Pending.GetSessionId(request.RequestId, PendingKinds.Question) ?? "";
                _ = await AuthorizeSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _ = Authorize(new(HostShareCapabilities.Agent));
                sessionId = Backend.Pending.GetSessionId(request.RequestId, PendingKinds.Question) ?? "";
            }
            AuthorizeRole(HostAction.Approve);
            var (restricted, allowedSessionId) = await AuthorizePendingSessionAsync(request.RequestId, PendingKinds.Question, cancellationToken).ConfigureAwait(false);
            return Backend.Pending.RespondQuestion(
                request,
                ResolverFor(null, sessionId),
                restricted ? sid => allowedSessionId is not null && string.Equals(sid, allowedSessionId, StringComparison.Ordinal) : null);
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
                if (!_inviteAuthenticated && backend.Notifications is { } notifications)
                    subscriptions.Add(await notifications.SubscribeAsync(lifetime).ConfigureAwait(false));
                if (backend.Mesh is { } mesh)
                    subscriptions.Add(await mesh.SubscribeAsync(MeshCaller, lifetime).ConfigureAwait(false));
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
        private async Task PushAsync(HostNotification notification)
        {
            if (_push is not { } push)
                return;
            switch (notification.Method)
            {
                case HostProtocol.NotificationPendingChanged:
                    await PushPendingChangedAsync(push, Deserialize(notification, HostProtocolJsonContext.Default.RemotePendingChange)).ConfigureAwait(false);
                    break;
                case HostProtocol.NotificationSessionsChanged:
                    await PushSessionsChangedAsync(push, Deserialize(notification, HostProtocolJsonContext.Default.RemoteSessionChange)).ConfigureAwait(false);
                    break;
                case HostProtocol.NotificationSubagentsChanged:
                    if (!_inviteAuthenticated)
                        await push.SubagentsChangedAsync(Deserialize(notification, HostProtocolJsonContext.Default.RemoteSubagentChange)).ConfigureAwait(false);
                    break;
                case NotificationsProtocol.NotificationNotifyChanged:
                    if (!_inviteAuthenticated)
                        await push.NotifyChangedAsync(Deserialize(notification, NotificationsProtocolJsonContext.Default.RemoteNotificationChange)).ConfigureAwait(false);
                    break;
                case MeshProtocol.NotificationMeshChanged:
                    await PushMeshChangedSafelyAsync(push, Deserialize(notification, MeshProtocolJsonContext.Default.RemoteMeshChange)).ConfigureAwait(false);
                    break;
            }
        }

        private async Task PushPendingChangedAsync(IHostPush push, RemotePendingChange change)
        {
            if (!_inviteAuthenticated)
            {
                await push.PendingChangedAsync(change).ConfigureAwait(false);
                return;
            }

            var cache = new Dictionary<string, bool>(StringComparer.Ordinal);
            var filteredPending = await FilterPendingAsync(change.Pending, cache, lifetime).ConfigureAwait(false);
            RemotePendingResolved? filteredResolution = null;
            if (change.Resolution is { } resolution
                && await CanAccessSessionCachedAsync(cache, resolution.SessionId, lifetime).ConfigureAwait(false))
            {
                filteredResolution = resolution;
            }

            var approvalIds = new HashSet<string>(filteredPending.Approvals.Select(item => item.RequestId), StringComparer.Ordinal);
            var questionIds = new HashSet<string>(filteredPending.Questions.Select(item => item.RequestId), StringComparer.Ordinal);
            if (_hasPushedPendingState
                && filteredResolution is null
                && approvalIds.SetEquals(_lastPendingApprovalIds)
                && questionIds.SetEquals(_lastPendingQuestionIds))
            {
                return;
            }

            _hasPushedPendingState = true;
            _lastPendingApprovalIds = approvalIds;
            _lastPendingQuestionIds = questionIds;
            await push.PendingChangedAsync(new RemotePendingChange(filteredPending, filteredResolution)).ConfigureAwait(false);
        }

        private async Task PushSessionsChangedAsync(IHostPush push, RemoteSessionChange change)
        {
            if (!_inviteAuthenticated)
            {
                await push.SessionsChangedAsync(change).ConfigureAwait(false);
                return;
            }

            if (change.Snapshot is { } snapshot)
            {
                var filtered = await FilterAccessibleSessionsAsync(snapshot, lifetime).ConfigureAwait(false);
                await push.SessionsChangedAsync(new RemoteSessionChange(Snapshot: filtered)).ConfigureAwait(false);
                return;
            }

            if (change.Session is { } session
                && Backend.Mesh is { } mesh
                && await mesh.CanAccessSessionAsync(MeshCaller, session.Id, RoomActions.Read, lifetime).ConfigureAwait(false))
            {
                await push.SessionsChangedAsync(change).ConfigureAwait(false);
            }
        }

        private static async Task PushMeshChangedSafelyAsync(IHostPush push, RemoteMeshChange change)
        {
            try
            {
                await push.MeshChangedAsync(change).ConfigureAwait(false);
            }
            catch (RemoteInvocationException)
            {
                // Older clients do not implement host.mesh.changed; ignore method-not-found safely.
            }
        }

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

    private sealed class HostMeshMethods(
        IRemoteMeshBackend backend,
        Action<HostAction> authorize,
        Func<HostShareAccessRequest, HostShareAccessGrant> authorizeShare,
        Func<HostMeshCaller> caller) : IMeshRpc
    {
        public Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.Read);
            return backend.ListAgentsAsync(caller(), cancellationToken);
        }

        public Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.MutateSession);
            return backend.CreateAgentAsync(request, caller(), cancellationToken);
        }

        public Task<AgentProfile> WakeAgentAsync(RemoteMeshAgentRef request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.MutateSession);
            return backend.WakeAgentAsync(request.AgentId, caller(), cancellationToken);
        }

        public Task<bool> SuspendAgentAsync(RemoteMeshAgentRef request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.MutateSession);
            return backend.SuspendAgentAsync(request.AgentId, caller(), cancellationToken);
        }

        public async Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.SendMessage);
            var currentCaller = caller();
            if (currentCaller.IsInviteScoped && !string.IsNullOrWhiteSpace(request.TargetSessionId)
                && !await backend.CanAccessSessionAsync(currentCaller, request.TargetSessionId, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false))
            {
                throw new LocalRpcException($"invite-scoped role {currentCaller.Role} is not authorized to prompt session '{request.TargetSessionId}'") { ErrorCode = Unauthorized };
            }
            return await backend.SendToAgentAsync(request, currentCaller, cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.ListTargetsAsync(cancellationToken);
        }

        public Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.Read);
            return backend.ListRoomsAsync(caller(), cancellationToken);
        }

        public Task<CollaborationRoom> CreateRoomAsync(RemoteRoomCreateRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.MutateSession);
            return backend.CreateRoomAsync(request, caller(), cancellationToken);
        }

        public Task<RoomInvite> CreateInviteAsync(RemoteRoomInviteRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.CreateInviteAsync(request, caller(), cancellationToken);
        }

        public Task<CollaborationRoom> JoinRoomAsync(RemoteRoomJoinRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.MutateSession);
            return backend.JoinRoomAsync(request, caller(), cancellationToken);
        }

        public Task<RoomMessage> PostRoomMessageAsync(RemoteRoomPostRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.SendMessage);
            return backend.PostRoomMessageAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(RemoteRoomMessagesRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent));
            authorize(HostAction.Read);
            return backend.ReadRoomMessagesAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAgentsAsync(RemoteDiscoveryQuery? request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.DiscoverAgentsAsync(request, cancellationToken);
        }

        public Task<AgentTrustRecord> GrantTrustAsync(RemoteTrustGrantRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.GrantTrustAsync(request, caller(), cancellationToken);
        }

        public Task<AgentTrustRecord> RevokeTrustAsync(RemoteTrustRevokeRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.RevokeTrustAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<AgentTrustRecord>> ListTrustAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.ListTrustAsync(cancellationToken);
        }

        public Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.ListChannelsAsync(cancellationToken);
        }

        public Task<ChannelBinding> BindChannelAsync(ChannelBinding request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.BindChannelAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            authorize(HostAction.Admin);
            return backend.ListTriggersAsync(cancellationToken);
        }
    }

    private sealed class RoleGuardedAgentRpc(IAgentRpc inner, Action<HostAction> authorize) : IAgentRpc
    {
        public Task<IReadOnlyList<RemoteAgentCatalogEntry>> CatalogAsync(CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.CatalogAsync(cancellationToken);
        }

        public Task<RemoteSessionSummary> StartAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.StartAsync(request, cancellationToken);
        }

        public Task<bool> PromptAsync(RemoteAgentPrompt request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.PromptAsync(request, cancellationToken);
        }

        public Task<bool> CancelAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.CancelAsync(request, cancellationToken);
        }

        public Task<bool> StopAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.StopAsync(request, cancellationToken);
        }

        public Task<RemoteSessionSummary> ResumeAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.ResumeAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedPtyRpc(IPtyRpc inner, Action<HostAction> authorize) : IPtyRpc
    {
        public Task<RemotePtyRef> StartAsync(RemotePtyStartRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.StartAsync(request, cancellationToken);
        }

        public Task<bool> WriteAsync(RemotePtyInput request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.WriteAsync(request, cancellationToken);
        }

        public Task<bool> StopAsync(RemotePtyRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.StopAsync(request, cancellationToken);
        }

        public Task<bool> AttachAsync(RemotePtyAttachRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.AttachAsync(request, cancellationToken);
        }

        public Task<bool> DetachAsync(RemoteSubscriptionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.DetachAsync(request, cancellationToken);
        }

        public Task<bool> ResizeAsync(RemotePtyResize request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.ResizeAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedFilesRpc(IFilesRpc inner, Action<HostAction> authorize) : IFilesRpc
    {
        public Task<RemoteFileContent> ReadFileAsync(RemoteFilePath request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ReadFileAsync(request, cancellationToken);
        }

        public Task<bool> WriteFileAsync(RemoteFileContent request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.WriteFileAsync(request, cancellationToken);
        }

        public Task<RemoteDirectoryListing> ListDirectoryAsync(RemoteFilePath request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ListDirectoryAsync(request, cancellationToken);
        }

        public Task<RemoteFileStat> StatAsync(RemoteFilePath request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.StatAsync(request, cancellationToken);
        }

        public Task<bool> CreateDirectoryAsync(RemoteFilePath request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.CreateDirectoryAsync(request, cancellationToken);
        }

        public Task<bool> RenameAsync(RemoteFsRename request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.RenameAsync(request, cancellationToken);
        }

        public Task<bool> DeleteAsync(RemoteFsDelete request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.DeleteAsync(request, cancellationToken);
        }

        public Task<RemoteUploadRef> BeginUploadAsync(RemoteUploadBegin request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.BeginUploadAsync(request, cancellationToken);
        }

        public Task<long> UploadChunkAsync(RemoteUploadChunk request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.UploadChunkAsync(request, cancellationToken);
        }

        public Task<RemoteFileStat> CommitUploadAsync(RemoteUploadCommit request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.CommitUploadAsync(request, cancellationToken);
        }

        public Task<bool> AbortUploadAsync(RemoteUploadRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.AbortUploadAsync(request, cancellationToken);
        }

        public Task<RemoteFileChunk> DownloadAsync(RemoteDownloadRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.DownloadAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedGitRpc(IGitRpc inner, Action<HostAction> authorize) : IGitRpc
    {
        public Task<GitStatus> StatusAsync(RemoteGitRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.StatusAsync(request, cancellationToken);
        }

        public Task<GitDiff> DiffAsync(RemoteGitDiffRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.DiffAsync(request, cancellationToken);
        }

        public Task<IReadOnlyList<GitCommitSummary>> LogAsync(RemoteGitLogRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.LogAsync(request, cancellationToken);
        }

        public Task<IReadOnlyList<GitWorktree>> ListWorktreesAsync(RemoteGitRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ListWorktreesAsync(request, cancellationToken);
        }

        public Task<GitWorktree> AddWorktreeAsync(RemoteGitWorktreeAdd request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.AddWorktreeAsync(request, cancellationToken);
        }

        public Task<bool> RemoveWorktreeAsync(RemoteGitWorktreeRemove request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.RemoveWorktreeAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedNotificationsRpc(INotificationsRpc inner, Action<HostAction> authorize) : INotificationsRpc
    {
        public Task<RemoteNotifyPage> ListAsync(RemoteNotifyQuery? request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ListAsync(request, cancellationToken);
        }

        public Task<int> MarkReadAsync(RemoteNotifyMarkRead request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.MarkReadAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedSessionEditingRpc(ISessionEditingRpc inner, Action<HostAction> authorize) : ISessionEditingRpc
    {
        public Task<RemoteCommandResult> ExecuteCommandAsync(RemoteCommandRequest request, CancellationToken cancellationToken)
        {
            var trimmed = request.Line.TrimStart();
            authorize(IsAdminSlashCommand(trimmed) ? HostAction.Admin : HostAction.MutateSession);
            return inner.ExecuteCommandAsync(request, cancellationToken);
        }

        private static bool IsAdminSlashCommand(string trimmed)
        {
            if (!trimmed.StartsWith('/'))
                return false;
            var space = trimmed.IndexOf(' ');
            var command = space > 1 ? trimmed[..space] : trimmed;
            return command.Equals("/discover", StringComparison.OrdinalIgnoreCase)
                || command.Equals("/room", StringComparison.OrdinalIgnoreCase)
                || command.Equals("/channel", StringComparison.OrdinalIgnoreCase)
                || command.Equals("/plugins", StringComparison.OrdinalIgnoreCase)
                || command.Equals("/safety", StringComparison.OrdinalIgnoreCase)
                || command.Equals("/sandbox", StringComparison.OrdinalIgnoreCase);
        }

        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListCommandsAsync(RemoteCommandRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ListCommandsAsync(request, cancellationToken);
        }

        public Task<bool> RenameAsync(RemoteSessionRenameRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.RenameAsync(request, cancellationToken);
        }

        public Task<bool> DeleteAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            return inner.DeleteAsync(request, cancellationToken);
        }

        public Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.SessionTimelineAsync(request, cancellationToken);
        }

        public Task<bool> SetApprovalPolicyAsync(RemoteSessionPolicyRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.MutateSession);
            authorize(HostAction.Approve);
            return inner.SetApprovalPolicyAsync(request, cancellationToken);
        }

        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ListSubagentsAsync(request, cancellationToken);
        }

        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(RemoteSessionSearchRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.SearchSessionsAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedPluginsRpc(IPluginsRpc inner, Action<HostAction> authorize) : IPluginsRpc
    {
        public Task<IReadOnlyList<RemotePluginInfo>> ListAsync(CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ListAsync(cancellationToken);
        }

        public Task<string> SetPermissionAsync(RemotePluginPermissionRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.Admin);
            return inner.SetPermissionAsync(request, cancellationToken);
        }
    }

    private sealed class RoleGuardedNetworkRpc(HostNetworkMethods inner, Action<HostAction> authorize) : INetworkRpc, IAsyncDisposable
    {
        public Task<RemoteOutboundProxyState> GetOutboundAsync(CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.GetOutboundAsync(cancellationToken);
        }

        public Task<RemoteOutboundProxyState> SetOutboundAsync(RemoteOutboundProxySetRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.Admin);
            return inner.SetOutboundAsync(request, cancellationToken);
        }

        public Task<RemoteOutboundProxyProbeResult> ProbeAsync(RemoteOutboundProxyProbeRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.ProbeAsync(request, cancellationToken);
        }

        public Task<bool> CancelProbeAsync(RemoteOutboundProxyProbeCancelRequest request, CancellationToken cancellationToken)
        {
            authorize(HostAction.HostRead);
            return inner.CancelProbeAsync(request, cancellationToken);
        }

        public Task<bool> ReloadAsync(CancellationToken cancellationToken)
        {
            authorize(HostAction.Admin);
            return inner.ReloadAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}




