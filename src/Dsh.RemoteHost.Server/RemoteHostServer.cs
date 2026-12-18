using StreamJsonRpc;
using System.Security.Cryptography;
using System.Text;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Ide;
using Dsh.Ide.Bridge;
using Dsh.Llm;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;

namespace Dsh.RemoteHost;

/**
 * 服务端选项。
 * HiddenCapabilities 用于"能力已实现但暂不通告"的场景(滚动升级期间的老客户端兼容), 方法本身照常可用。
 */
public sealed record RemoteHostServerOptions(
    string? Token = null,
    IReadOnlyList<string>? HiddenCapabilities = null,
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
            if (mesh.SupportsDiscovery) capabilities.Add(MeshProtocol.CapabilityDiscovery);
            if (mesh.SupportsRooms) capabilities.Add(MeshProtocol.CapabilityRooms);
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

    /** 一条连接的处理与推送状态。 */
    private sealed class Connection(RemoteHostServer server, string id, CancellationToken lifetime, CancellationTokenSource connectionCts) : IHostRpc
    {
        private readonly KeyedPumps _eventPumps = new(lifetime);
        private readonly KeyedPumps _ptyPumps = new(lifetime);
        private readonly List<HostSubscription> _subscriptions = [];
        private string? _clientName;
        private bool _hasPushedPendingState;
        private HashSet<string> _lastPendingApprovalIds = new(StringComparer.Ordinal);
        private HashSet<string> _lastPendingQuestionIds = new(StringComparer.Ordinal);

        /** With a host token every method but hello waits for a successful hello; without one the connection is trusted from the start. */
        private volatile bool _authenticated = !server.RequiresToken;
        private HostShareConnectionScope? _shareScope;
        private CancellationTokenRegistration _leaseRevokeReg;
        private bool _stopped;
        private Task? _hostPushes;
        private HostNetworkMethods? _network;
        private HostEditorMethods? _editor;
        private HostPaneMethods? _panes;
        private IHostPush? _push;
        private MultiplexedRpcLink? _link;
        private IReadOnlyList<string> _capabilities = server.Capabilities;

        private HostMeshCaller MeshCaller => _shareScope is { } scope
            ? new(id, scope.PeerNodeId, _clientName ?? scope.PeerNodeId, null, scope.Space.SpaceId)
            : new(id, _clientName ?? id, _clientName, RoomRole.Owner);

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
            if (backend.Agent is { } agent)
            {
                targets.Add(new(RpcTargetMetadata.FromShape<IAgentRpc>(), new HostAgentMethods(
                    agent,
                    Authorize,
                    SessionCwdFor,
                    AuthorizeScopedSessionActionAsync,
                    (sessionId, ct) => BuildScopedAttributionAsync(sessionId, RoomActions.PromptAgent, ct))));
            }
            if (backend.Pty is { } pty)
                targets.Add(new(RpcTargetMetadata.FromShape<IPtyRpc>(), new HostPtyMethods(pty, Authorize, (subscriptionId, ptyId) => StartPtyPumpAsync(pty, subscriptionId, ptyId), _ptyPumps.Stop, ptyId => _shareScope?.TrackPty(ptyId))));
            if (backend.Files is { } files)
                targets.Add(new(RpcTargetMetadata.FromShape<IFilesRpc>(), new HostFileMethods(files, uploads, Authorize)));
            if (backend.Git is { } git)
                targets.Add(new(RpcTargetMetadata.FromShape<IGitRpc>(), new HostGitMethods(git, Authorize)));
            if (backend.Notifications is { } notifications)
                targets.Add(new(RpcTargetMetadata.FromShape<INotificationsRpc>(), new HostNotifyMethods(notifications, Authorize)));
            if (backend.SessionEditing is { } editing)
                targets.Add(new(RpcTargetMetadata.FromShape<ISessionEditingRpc>(), new HostSessionEditingMethods(editing, Authorize, SessionCwdFor, AuthorizeScopedSessionActionAsync)));
            if (backend.Plugins is { } plugins)
                targets.Add(new(RpcTargetMetadata.FromShape<IPluginsRpc>(), new HostPluginsMethods(plugins, Authorize)));
            if (backend.Repair is { } repair)
                targets.Add(new(RpcTargetMetadata.FromShape<IRepairRpc>(), new HostRepairMethods(repair, Authorize)));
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
            if (backend.Editor is { } editor)
                _editor = new HostEditorMethods(editor, Authorize, id, lifetime);
            if (backend.Share is { } share)
                targets.Add(new(RpcTargetMetadata.FromShape<IHostShareRpc>(), new HostShareMethods(share, Authorize, ScopedShareSpaceDto)));
            if (backend.Mesh is { } mesh)
                targets.Add(new(RpcTargetMetadata.FromShape<IMeshRpc>(), new HostMeshMethods(mesh, Authorize, AuthorizeScopedSessionActionAsync, () => MeshCaller)));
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

        private IReadOnlyList<string> EffectiveCapabilities()
        {
            if (_shareScope is not { } scope)
                return _capabilities;
            var caps = scope.TryGetCurrentCapabilities();
            return [.. _capabilities.Where(cap => IsCapabilityAllowedForScope(cap, caps))];
        }

        private static bool IsCapabilityAllowedForScope(string capability, HostShareCapabilities caps) => capability switch
        {
            HostShareProtocol.Capability => true,
            FilesProtocol.Capability or GitProtocol.Capability => caps.HasFlag(HostShareCapabilities.FilesRead) || caps.HasFlag(HostShareCapabilities.FilesWrite),
            PtyProtocol.Capability or PtyProtocol.ResizeCapability => caps.HasFlag(HostShareCapabilities.Shell),
            HostProtocol.PendingBroadcastCapability or HostProtocol.SessionRegistryCapability or DecisionProtocol.Capability
                or AgentProtocol.Capability or SessionEditingProtocol.Capability
                or HostProtocol.LogSliceCapability or HostProtocol.LogChunkCapability or HostProtocol.LogChunkChannelCapability
                or MeshProtocol.CapabilityMesh or MeshProtocol.CapabilityDiscovery or MeshProtocol.CapabilityRooms => caps.HasFlag(HostShareCapabilities.Agent),
            _ => false,
        };

        private async Task<IReadOnlyList<RemoteSessionSummary>> FilterAccessibleSessionsAsync(
            IReadOnlyList<RemoteSessionSummary> sessions,
            CancellationToken cancellationToken)
        {
            if (_shareScope is not { } scope)
                return sessions;
            var roomGate = Backend.Mesh is { SupportsRooms: true } mesh ? mesh : null;
            List<RemoteSessionSummary> visible = [];
            foreach (var session in sessions)
            {
                if (!scope.IsPathAllowed(session.Cwd))
                    continue;
                if (roomGate is null || await roomGate.CanAccessSessionAsync(MeshCaller, session.Id, RoomActions.Read, cancellationToken).ConfigureAwait(false))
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
            if (_shareScope is not { } scope)
            {
                cache[sessionId] = true;
                return true;
            }
            var cwd = await ResolveSessionCwdAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (!scope.IsPathAllowed(cwd))
            {
                cache[sessionId] = false;
                return false;
            }
            allowed = Backend.Mesh is not { SupportsRooms: true } mesh
                || await mesh.CanAccessSessionAsync(MeshCaller, sessionId, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            cache[sessionId] = allowed;
            return allowed;
        }

        private async Task<RemotePendingList> FilterPendingAsync(
            RemotePendingList pending,
            Dictionary<string, bool>? cache,
            CancellationToken cancellationToken)
        {
            if (_shareScope is null)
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

        private Task AuthorizeScopedSessionActionAsync(string sessionId, HostAction action, CancellationToken cancellationToken)
        {
            if (_shareScope is null)
            {
                _ = Authorize(new(HostShareCapabilities.Agent, Action: action));
                return Task.CompletedTask;
            }
            var roomAction = action switch
            {
                HostAction.SendMessage => RoomActions.PromptAgent,
                HostAction.Approve => RoomActions.Approve,
                HostAction.Read => RoomActions.Read,
                _ => throw new LocalRpcException("scoped connections cannot perform owner session mutations") { ErrorCode = NotAuthorized },
            };
            return AuthorizeSessionAsync(sessionId, action, roomAction, cancellationToken);
        }

        private Task<RoomRole?> ResolveScopedSessionRoleAsync(string sessionId, string requiredRoomAction, CancellationToken cancellationToken)
            => Backend.Mesh is { SupportsRooms: true } mesh
                ? mesh.ResolveSessionRoleAsync(MeshCaller, sessionId, requiredRoomAction, cancellationToken)
                // Without collab rooms, HostShare guard already authorized the scoped peer's path and capability.
                : Task.FromResult<RoomRole?>(_shareScope is not null ? RoomRole.Collaborator : null);

        private async Task<MessageAttribution?> BuildScopedAttributionAsync(
            string sessionId,
            string requiredRoomAction,
            CancellationToken cancellationToken)
        {
            if (_shareScope is not { } scope)
                return null;
            var role = await ResolveScopedSessionRoleAsync(sessionId, requiredRoomAction, cancellationToken).ConfigureAwait(false)
                ?? throw new LocalRpcException($"peer {scope.PeerNodeId} has no room role for session '{sessionId}'") { ErrorCode = Unauthorized };
            var principal = AgentEnvelopeFactory.PrincipalForHostCaller(
                scope.PeerNodeId, _clientName ?? scope.PeerNodeId, role, isScoped: true, spaceId: scope.Space.SpaceId);
            var trustLevel = AgentEnvelopeFactory.ResolveRoomTrust(role, isDelegatedMember: true, PrincipalKind.RemoteUser);
            return new MessageAttribution(principal, trustLevel, AgentMessageIntent.Task);
        }

        public async Task<HostHelloResponse> HelloAsync(HostHelloRequest request, CancellationToken cancellationToken)
        {
            if (request.ProtocolVersion != HostProtocol.Version)
                return new(false, HostProtocol.Version, HostProtocol.ReleaseVersion, $"protocol version mismatch: client {request.ProtocolVersion}, host {HostProtocol.Version}", [], id);
            if (request.ShareAuth is { } shareAuth)
            {
                var shareMismatch = TryAuthenticateShareScope(shareAuth, request.ClientName);
                if (shareMismatch is not null)
                    return new(false, HostProtocol.Version, HostProtocol.ReleaseVersion, shareMismatch, [], id);
                await RestartHostPushesAsync().ConfigureAwait(false);
                return new(true, HostProtocol.Version, HostProtocol.ReleaseVersion, null, EffectiveCapabilities(), id, ShareScoped: true);
            }
            if (_shareScope is not null)
                return new(false, HostProtocol.Version, HostProtocol.ReleaseVersion, "scoped share connection cannot re-authenticate as owner", [], id, ShareScoped: true);
            var token = server.Token;
            var explicitTokenValid = request.Token is { } presented
                && token is not null
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(token));
            if (token is not null && !explicitTokenValid)
                return new(false, HostProtocol.Version, HostProtocol.ReleaseVersion, "invalid token", [], id);
            await AuthenticateOwnerAsync(request.ClientName).ConfigureAwait(false);
            return new(true, HostProtocol.Version, HostProtocol.ReleaseVersion, null, EffectiveCapabilities(), id);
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
                DisposeScope();
                var guard = new HostShareGuard(runtime.Store, () => share!.ReadPermissionRules() ?? new());
                _shareScope = new(runtime, guard, authorized);
                _leaseRevokeReg = authorized.Lease.Token.Register(OnShareLeaseRevoked);
                var fallbackName = authorized.Member.NodeId.Length > 12 ? authorized.Member.NodeId[..12] : authorized.Member.NodeId;
                _clientName = string.IsNullOrWhiteSpace(clientName) ? fallbackName : clientName;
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

        private async Task AuthenticateOwnerAsync(string? clientName)
        {
            if (_shareScope is not null)
                throw new LocalRpcException("scoped share connection cannot elevate to owner") { ErrorCode = Unauthorized };
            _clientName = string.IsNullOrWhiteSpace(clientName) ? null : clientName;
            if (_authenticated)
                return;
            await StartHostPushesAsync().ConfigureAwait(false);
            _authenticated = true;
        }

        private async Task RestartHostPushesAsync()
        {
            Task? inflight;
            lock (_subscriptions) inflight = _hostPushes;
            if (inflight is not null)
                try { await inflight.ConfigureAwait(false); } catch (OperationCanceledException) { }
            HostSubscription[] previous;
            lock (_subscriptions)
            {
                previous = [.. _subscriptions];
                _subscriptions.Clear();
                _hostPushes = null;
            }
            foreach (var subscription in previous)
                subscription.Dispose();
            await StartHostPushesAsync().ConfigureAwait(false);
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

        private async Task<string?> ResolveSessionCwdAsync(string sessionId, CancellationToken cancellationToken)
        {
            var cwd = SessionCwdFor(sessionId);
            if (cwd is not null)
                return cwd;
            var sessions = await Backend.Session.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            return sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal))?.Cwd;
        }

        private async Task<HostShareAccessGrant> AuthorizeSessionAsync(
            string sessionId,
            HostAction action,
            string requiredRoomAction,
            CancellationToken cancellationToken)
        {
            if (_shareScope is not { } scope)
                return Authorize(new(HostShareCapabilities.Agent, Action: action));
            var cwd = await ResolveSessionCwdAsync(sessionId, cancellationToken).ConfigureAwait(false);
            var grant = Authorize(new(HostShareCapabilities.Agent, SessionCwd: cwd ?? "", Action: action));
            if (Backend.Mesh is { SupportsRooms: true } mesh
                && !await mesh.CanAccessSessionAsync(MeshCaller, sessionId, requiredRoomAction, cancellationToken).ConfigureAwait(false))
            {
                throw new LocalRpcException($"peer {scope.PeerNodeId} is not authorized for {requiredRoomAction} on session '{sessionId}'") { ErrorCode = Unauthorized };
            }
            return grant;
        }

        public Task<long> PingAsync(CancellationToken cancellationToken)
            => Task.FromResult(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        /** 请求宿主退出: 真正的收尾在宿主进程里(监听循环的取消), 这里只负责把请求递过去。 */
        public Task<bool> ShutdownAsync(CancellationToken cancellationToken)
        {
            _ = Authorize(HostShareAccessRequest.OwnerRequired);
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
            return _shareScope is not null ? info with { HomeRoot = "" } : info;
        }

        public async Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            var sessions = await Backend.Session.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var scoped = grant.IsScoped && _shareScope is { } scope ? [.. sessions.Where(s => scope.IsPathAllowed(s.Cwd))] : sessions;
            return await FilterAccessibleSessionsAsync(scoped, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent, Path: request.Cwd, Intent: "write", Action: HostAction.MutateSession));
            var effectiveRequest = grant.ResolvedPath is { } resolved ? request with { Cwd = resolved } : request;
            if (Backend.Session is IRemoteSessionOptionsBackend optionsBackend)
                return await optionsBackend.CreateSessionAsync(effectiveRequest, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.CreateSessionAsync(effectiveRequest.Cwd, effectiveRequest.Route, effectiveRequest.Provider, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSessionSummary> ResumeSessionAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.ResumeSessionAsync(request.SessionId, request.Route, request.Provider, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemoteSubscriptionRef> SubscribeAsync(RemoteSubscribeRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.Read, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            var backend = Backend;
            await _eventPumps.StartAsync(request.SubscriptionId,
                token => backend.Session.SubscribeAsync(request.SessionId, request.FromSeq, token),
                (events, token) => PumpEventsAsync(request.SubscriptionId, events, token)).ConfigureAwait(false);
            return new RemoteSubscriptionRef(request.SubscriptionId);
        }

        public Task<bool> UnsubscribeAsync(RemoteSubscriptionRef request, CancellationToken cancellationToken)
        {
            _ = Authorize(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            _eventPumps.Stop(request.SubscriptionId);
            return Task.FromResult(true);
        }

        public async Task<bool> SendMessageAsync(RemoteMessageRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.SendMessage, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
            var attribution = await BuildScopedAttributionAsync(request.SessionId, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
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
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.SendMessage, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
            await Backend.Session.InterruptAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
            return true;
        }

        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(RemoteSessionSnapshotRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.Read, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            var backend = Backend;
            var snapshot = await backend.Session
                .GetSessionSnapshotAsync(request.SessionId, request.FromEvent, request.MaxEvents, cancellationToken)
                .ConfigureAwait(false);
            return RemoteSnapshotPage.Slice(
                snapshot,
                request.FromEvent,
                request.MaxBytes,
                request.MaxEvents);
        }

        /** 日志字节区间: 只是把字节偏移交给后端按帧切, 不做任何物化/序列化。 */
        public async Task<RemoteLogChunk> GetSessionLogChunkAsync(RemoteLogChunkRequest request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.Read, RoomActions.Read, cancellationToken).ConfigureAwait(false);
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
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.Read, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            if (Backend.Session is not IRemoteLogSliceBackend slices)
                throw new InvalidOperationException($"session history is not served as bytes: {request.SessionId}");
            return await slices.GetSessionLogSliceAsync(request.SessionId, request.FromEvent, request.MaxEvents, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<string>> ListToolsAsync(RemoteSessionRef request, CancellationToken cancellationToken)
        {
            _ = await AuthorizeSessionAsync(request.SessionId, HostAction.Read, RoomActions.Read, cancellationToken).ConfigureAwait(false);
            return await Backend.Session.ListToolsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<RemoteSessionSummary>> ListRegistryAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            var list = Backend.Sessions.List();
            IReadOnlyList<RemoteSessionSummary> scoped = grant.IsScoped && _shareScope is { } scope ? [.. list.Where(s => scope.IsPathAllowed(s.Cwd))] : list;
            return await FilterAccessibleSessionsAsync(scoped, cancellationToken).ConfigureAwait(false);
        }

        public async Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken)
        {
            var grant = Authorize(new(HostShareCapabilities.Agent, Action: HostAction.Read));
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
            var (restricted, allowedSessionId, sessionId, role) = await AuthorizePendingResponseAsync(request.RequestId, PendingKinds.Approval, cancellationToken).ConfigureAwait(false);
            return Backend.Pending.RespondApproval(
                request,
                ResolverFor(request.ActorSessionId, sessionId, role),
                restricted ? sid => allowedSessionId is not null && string.Equals(sid, allowedSessionId, StringComparison.Ordinal) : null);
        }

        public async Task<bool> RespondQuestionAsync(RemoteQuestionResponse request, CancellationToken cancellationToken)
        {
            var (restricted, allowedSessionId, sessionId, role) = await AuthorizePendingResponseAsync(request.RequestId, PendingKinds.Question, cancellationToken).ConfigureAwait(false);
            return Backend.Pending.RespondQuestion(
                request,
                ResolverFor(null, sessionId, role),
                restricted ? sid => allowedSessionId is not null && string.Equals(sid, allowedSessionId, StringComparison.Ordinal) : null);
        }

        private async Task<(bool Restricted, string? AllowedSessionId, string TargetSessionId, RoomRole Role)> AuthorizePendingResponseAsync(
            string requestId, string kind, CancellationToken cancellationToken)
        {
            if (_shareScope is not { } scope)
            {
                _ = Authorize(new(HostShareCapabilities.Agent, Action: HostAction.Approve));
                return (false, null, Backend.Pending.GetSessionId(requestId, kind) ?? "", RoomRole.Owner);
            }
            var sessionId = Backend.Pending.GetSessionId(requestId, kind);
            if (string.IsNullOrEmpty(sessionId))
            {
                _ = Authorize(new(HostShareCapabilities.Agent, Action: HostAction.Approve));
                return (true, null, "", RoomRole.Observer);
            }
            _ = await AuthorizeSessionAsync(sessionId, HostAction.Approve, RoomActions.Approve, cancellationToken).ConfigureAwait(false);
            var role = await ResolveScopedSessionRoleAsync(sessionId, RoomActions.Approve, cancellationToken).ConfigureAwait(false)
                ?? throw new LocalRpcException($"peer {scope.PeerNodeId} has no room role for session '{sessionId}'") { ErrorCode = Unauthorized };
            return (true, sessionId, sessionId, role);
        }

        /** 答复者: 连接是谁(owner/peer)记在 Kind, 代答的 agent 会话记在 SessionId; 二者都进 pending 的结局投影。 */
        private PendingResolver ResolverFor(string? actorSessionId, string targetSessionId, RoomRole role)
            => new(
                _clientName ?? _shareScope?.PeerNodeId ?? id,
                id,
                _shareScope?.PeerNodeId,
                _shareScope is null ? null : role,
                _shareScope is null ? PendingActorKinds.Owner : PendingActorKinds.Peer,
                actorSessionId is { Length: > 0 } ? actorSessionId : targetSessionId);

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
                if (_shareScope is null && backend.Notifications is { } notifications)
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
                    if (_shareScope is null)
                        await push.SubagentsChangedAsync(Deserialize(notification, HostProtocolJsonContext.Default.RemoteSubagentChange)).ConfigureAwait(false);
                    break;
                case NotificationsProtocol.NotificationNotifyChanged:
                    if (_shareScope is null)
                        await push.NotifyChangedAsync(Deserialize(notification, NotificationsProtocolJsonContext.Default.RemoteNotificationChange)).ConfigureAwait(false);
                    break;
                case MeshProtocol.NotificationMeshChanged:
                    await PushMeshChangedSafelyAsync(push, Deserialize(notification, MeshProtocolJsonContext.Default.RemoteMeshChange)).ConfigureAwait(false);
                    break;
            }
        }

        private async Task PushPendingChangedAsync(IHostPush push, RemotePendingChange change)
        {
            if (_shareScope is null)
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
            if (_shareScope is null)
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
                && _shareScope.IsPathAllowed(session.Cwd)
                && (Backend.Mesh is not { SupportsRooms: true } mesh
                    || await mesh.CanAccessSessionAsync(MeshCaller, session.Id, RoomActions.Read, lifetime).ConfigureAwait(false)))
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
        Func<HostShareAccessRequest, HostShareAccessGrant> authorizeShare,
        Func<string, HostAction, CancellationToken, Task> authorizeSessionAction,
        Func<HostMeshCaller> caller) : IMeshRpc
    {
        public Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.ListAgentsAsync(caller(), cancellationToken);
        }

        public Task<IReadOnlyList<AgentDiscoveryEntry>> DiscoverAgentsAsync(AgentDiscoveryQuery request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.DiscoverAgentsAsync(request, caller(), cancellationToken);
        }

        public Task<AgentExecutionSnapshot> DispatchAgentAsync(RemoteMeshDispatchRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Path: string.IsNullOrWhiteSpace(request.Cwd) ? null : request.Cwd, Intent: "write", Action: HostAction.MutateSession));
            return backend.DispatchAgentAsync(request, caller(), cancellationToken);
        }

        public Task<AgentOutputSnapshot> ReadAgentOutputAsync(RemoteMeshReadRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.ReadAgentOutputAsync(request, caller(), cancellationToken);
        }

        public Task<AgentExecutionSnapshot> WaitAgentAsync(RemoteMeshWaitRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.WaitAgentAsync(request, caller(), cancellationToken);
        }

        public Task<bool> CancelAgentAsync(RemoteMeshAgentRef request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.MutateSession));
            return backend.CancelAgentAsync(request.AgentId, caller(), cancellationToken);
        }

        public Task<HostBoardSnapshot> ReadBoardAsync(HostBoardReadRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.ReadBoardAsync(request, caller(), cancellationToken);
        }

        public Task<HostBoardMessageInfo> PostBoardAsync(HostBoardPostRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.SendMessage));
            return backend.PostBoardAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<LanPeerBeacon>> ListLanPeersAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.ListLanPeersAsync(cancellationToken);
        }

        public Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.CreateAgentAsync(request, caller(), cancellationToken);
        }

        public Task<AgentProfile> WakeAgentAsync(RemoteMeshAgentRef request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.WakeAgentAsync(request.AgentId, caller(), cancellationToken);
        }

        public Task<bool> SuspendAgentAsync(RemoteMeshAgentRef request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.SuspendAgentAsync(request.AgentId, caller(), cancellationToken);
        }

        public async Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.SendMessage));
            var currentCaller = caller();
            if (currentCaller.IsScoped && !string.IsNullOrWhiteSpace(request.TargetSessionId))
                await authorizeSessionAction(request.TargetSessionId, HostAction.SendMessage, cancellationToken).ConfigureAwait(false);
            return await backend.SendToAgentAsync(request, currentCaller, cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.ListRoomsAsync(caller(), cancellationToken);
        }

        public Task<CollaborationRoom> CreateRoomAsync(RemoteRoomCreateRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.CreateRoomAsync(request, caller(), cancellationToken);
        }

        public Task<CollaborationRoom> AddAgentToRoomAsync(RemoteRoomAddAgentRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.AddAgentToRoomAsync(request, caller(), cancellationToken);
        }

        public Task<CollaborationRoom> SetRoomParticipantRoleAsync(RemoteRoomSetRoleRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.SetRoomParticipantRoleAsync(request, caller(), cancellationToken);
        }

        public Task<RemoteRoomParticipantRemoval> RemoveRoomParticipantAsync(RemoteRoomRemoveParticipantRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.RemoveRoomParticipantAsync(request, caller(), cancellationToken);
        }

        public Task<RoomMessage> PostRoomMessageAsync(RemoteRoomPostRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.SendMessage));
            return backend.PostRoomMessageAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(RemoteRoomMessagesRequest request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(new(HostShareCapabilities.Agent, Action: HostAction.Read));
            return backend.ReadRoomMessagesAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.ListChannelsAsync(cancellationToken);
        }

        public Task<ChannelBinding> BindChannelAsync(ChannelBinding request, CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.BindChannelAsync(request, caller(), cancellationToken);
        }

        public Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken)
        {
            _ = authorizeShare(HostShareAccessRequest.OwnerRequired);
            return backend.ListTriggersAsync(cancellationToken);
        }
    }
}




