using System.Threading.Channels;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using Dsh.Transport;
using StreamJsonRpc;

namespace Dsh.Host;

/** Serves 0.5.0 mesh, HostShare-bound collaboration rooms, and external channel ingress over RemoteHost. */
public sealed class HarnessRemoteMeshBackend : IRemoteMeshBackend, IDisposable
{
    private sealed class MeshSubscriber(HostMeshCaller caller, Channel<HostNotification> channel)
    {
        public HostMeshCaller Caller { get; } = caller;
        public Channel<HostNotification> Channel { get; } = channel;
    }

    private const int SubscriberQueueCapacity = 16;

    private readonly Context _ctx;
    private readonly HostAgentDiscoveryService? _discovery;
    private readonly Func<string, string?>? _sessionCwdLookup;
    private readonly Func<IReadOnlyList<CollaborationRoom>?>? _listAllRooms;
    private readonly Lock _subscribersGate = new();
    private readonly List<MeshSubscriber> _subscribers = [];
    private readonly Lock _cacheGate = new();
    private readonly IDisposable? _busSubscription;
    private ICollaborationRoomService? _subscribedRooms;
    private HostShareStore? _subscribedShareStore;
    private bool _disposed;
    private bool _hasAgentCache;
    private IReadOnlyList<AgentProfile> _cachedAgents = [];

    public HarnessRemoteMeshBackend(
        Context ctx,
        Func<string, string?>? sessionCwdLookup = null,
        Func<IReadOnlyList<CollaborationRoom>?>? listAllRooms = null)
        : this(ctx, null, sessionCwdLookup, listAllRooms)
    {
    }

    internal HarnessRemoteMeshBackend(
        Context ctx,
        HostAgentDiscoveryService? discovery,
        Func<string, string?>? sessionCwdLookup = null,
        Func<IReadOnlyList<CollaborationRoom>?>? listAllRooms = null)
    {
        _ctx = ctx;
        _discovery = discovery;
        _sessionCwdLookup = sessionCwdLookup;
        _listAllRooms = listAllRooms;
        EnsureSubscriptions();
        if (Bus is { } bus)
        {
            _busSubscription = bus.Subscribe(
                new AgentEventSubscription(
                    $"mesh-host-{Guid.NewGuid():N}",
                    default,
                    null,
                    [AgentRuntimeEventKind.AgentWoken, AgentRuntimeEventKind.AgentSuspended],
                    WakeSubscriber: false),
                runtimeEvent =>
                {
                    _ = PublishChangeSafeAsync(MeshChangeArea.Agents, runtimeEvent.AgentId.Value);
                    return ValueTask.CompletedTask;
                });
        }
    }

    private IPersistentAgentManager? Agents => _ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, strict: false);
    private IAgentMessageBus? Bus => _ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, strict: false);
    private ICollaborationRoomService? Rooms => _ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, strict: false);
    private IExternalChannelRouter? Channels => _ctx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, strict: false);
    private IHostShareRoomSpaceAuthority? SpaceAuthority => _ctx.Get<IHostShareRoomSpaceAuthority>(IHostShareRoomSpaceAuthority.ServiceName, strict: false);
    private HostShareControl? ShareControl => _ctx.GetProp(HostShareControl.PropName) as HostShareControl;

    public bool SupportsMesh => Agents is not null || Bus is not null;
    public bool SupportsDiscovery => _discovery is not null;
    public bool SupportsRooms => Rooms is not null;
    public bool SupportsChannels => Channels is not null;

    public async Task<HostSubscription> SubscribeAsync(HostMeshCaller caller, CancellationToken cancellationToken)
    {
        EnsureSubscriptions();
        var snapshot = await BuildSnapshotAsync(caller, MeshChangeArea.Snapshot, cancellationToken).ConfigureAwait(false);
        var channel = Channel.CreateBounded<HostNotification>(new BoundedChannelOptions(SubscriberQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        channel.Writer.TryWrite(HostNotification.Create(
            MeshProtocol.NotificationMeshChanged,
            new RemoteMeshChange(MeshChangeArea.Snapshot, snapshot),
            MeshProtocolJsonContext.Default.RemoteMeshChange));
        var subscriber = new MeshSubscriber(caller, channel);
        lock (_subscribersGate)
            _subscribers.Add(subscriber);
        return new HostSubscription(channel.Reader, () => Unsubscribe(subscriber));
    }

    public Task<bool> CanAccessSessionAsync(HostMeshCaller caller, string sessionId, string requiredRoomAction, CancellationToken cancellationToken)
    {
        if (!caller.IsScoped || Rooms is null)
            return Task.FromResult(true);
        var agentId = ResolveSessionAgentId(sessionId);
        return Task.FromResult(agentId is { } resolved && FindAuthorizingRooms(caller, resolved, requiredRoomAction).Count > 0);
    }

    public Task<RoomRole?> ResolveSessionRoleAsync(HostMeshCaller caller, string sessionId, string requiredRoomAction, CancellationToken cancellationToken)
    {
        if (!caller.IsScoped)
            return Task.FromResult<RoomRole?>(RoomRole.Owner);
        if (Rooms is not { } rooms)
            return Task.FromResult<RoomRole?>(RoomRole.Collaborator);
        var agentId = ResolveSessionAgentId(sessionId);
        if (agentId is null)
            return Task.FromResult<RoomRole?>(null);
        return Task.FromResult(ResolveBestRole(rooms, FindAuthorizingRooms(caller, agentId.Value, requiredRoomAction), caller.PrincipalId));
    }

    public Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var agents = RequireAgents();
        if (!caller.IsScoped)
            return Task.FromResult(agents.List());
        if (Rooms is null)
            return Task.FromResult(ResolveScopedAgentsByPath(agents, caller));
        var visibleAgentIds = VisibleAgentIdsFor(VisibleRoomsFor(caller));
        return Task.FromResult(ResolveAgentProfiles(agents, visibleAgentIds));
    }

    public Task<IReadOnlyList<AgentDiscoveryEntry>> DiscoverAgentsAsync(AgentDiscoveryQuery query, HostMeshCaller caller, CancellationToken cancellationToken)
        => RequireDiscovery().DiscoverAsync(query, caller, cancellationToken);

    public async Task<AgentExecutionSnapshot> DispatchAgentAsync(RemoteMeshDispatchRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var snapshot = await RequireDiscovery().DispatchAsync(request, PrincipalOf(caller), cancellationToken).ConfigureAwait(false);
        await PublishChangeSafeAsync(MeshChangeArea.Agents, snapshot.AgentId.Value, cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<AgentOutputSnapshot> ReadAgentOutputAsync(RemoteMeshReadRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        await EnsureTargetAccessAsync(request.TargetId, caller, RoomActions.Read, cancellationToken).ConfigureAwait(false);
        return await RequireDiscovery().ReadOutputAsync(request.TargetId, request.AfterSeq, request.MaxLines, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentExecutionSnapshot> WaitAgentAsync(RemoteMeshWaitRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        await EnsureTargetAccessAsync(request.TargetId, caller, RoomActions.Read, cancellationToken).ConfigureAwait(false);
        return await RequireDiscovery().WaitAsync(request.TargetId, request.TimeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> CancelAgentAsync(string targetId, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        await EnsureTargetAccessAsync(targetId, caller, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false);
        var cancelled = await RequireDiscovery().CancelAsync(targetId, cancellationToken).ConfigureAwait(false);
        if (cancelled)
            await PublishChangeSafeAsync(MeshChangeArea.Agents, targetId, cancellationToken).ConfigureAwait(false);
        return cancelled;
    }

    public Task<HostBoardSnapshot> ReadBoardAsync(HostBoardReadRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (caller.IsScoped)
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to read host board") { ErrorCode = RemoteHostServer.Unauthorized };
        return Task.FromResult(RequireDiscovery().ReadBoard(request));
    }

    public Task<HostBoardMessageInfo> PostBoardAsync(HostBoardPostRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (caller.IsScoped)
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to post to host board") { ErrorCode = RemoteHostServer.Unauthorized };
        var effective = string.IsNullOrWhiteSpace(request.SenderId) ? request with { SenderId = caller.PrincipalId } : request;
        return Task.FromResult(RequireDiscovery().PostBoard(effective));
    }

    public Task<IReadOnlyList<LanPeerBeacon>> ListLanPeersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(RequireDiscovery().ListLanPeers());
    }

    private HostAgentDiscoveryService RequireDiscovery()
        => _discovery ?? throw new InvalidOperationException("host discovery service is not configured");

    private async Task EnsureTargetAccessAsync(string targetId, HostMeshCaller caller, string requiredAction, CancellationToken cancellationToken)
    {
        if (!caller.IsScoped)
            return;
        if (!await CanAccessSessionAsync(caller, targetId, requiredAction, cancellationToken).ConfigureAwait(false)
            && FindAuthorizingRooms(caller, AgentId.Create(targetId), requiredAction).Count == 0)
        {
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to {requiredAction} target '{targetId}'") { ErrorCode = RemoteHostServer.Unauthorized };
        }
    }

    public async Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var profile = await RequireAgents().CreateAsync(request, cancellationToken).ConfigureAwait(false);
        await PublishChangeSafeAsync(MeshChangeArea.Agents, profile.AgentId.Value, cancellationToken).ConfigureAwait(false);
        return profile;
    }

    public async Task<AgentProfile> WakeAgentAsync(string agentId, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var agents = RequireAgents();
        var id = AgentId.Create(agentId);
        await agents.WakeAsync(id, cancellationToken).ConfigureAwait(false);
        var profile = agents.GetWithSessions(id) ?? agents.Get(id)
            ?? throw new LocalRpcException($"unknown agent: {agentId}") { ErrorCode = JsonRpcException.InvalidParams };
        await PublishChangeSafeAsync(MeshChangeArea.Agents, profile.AgentId.Value, cancellationToken).ConfigureAwait(false);
        return profile;
    }

    public async Task<bool> SuspendAgentAsync(string agentId, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        await RequireAgents().SuspendAsync(AgentId.Create(agentId), cancellationToken).ConfigureAwait(false);
        await PublishChangeSafeAsync(MeshChangeArea.Agents, agentId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var targetAgentId = AgentId.Create(request.AgentId);
        var effectiveRole = await ValidateAgentSendAccessAsync(request, caller, targetAgentId, cancellationToken).ConfigureAwait(false);
        var bus = RequireBus();
        SessionId? sessionId = string.IsNullOrWhiteSpace(request.TargetSessionId) ? null : SessionId.Create(request.TargetSessionId);
        var envelope = AgentEnvelopeFactory.Create(
            targetAgentId,
            PrincipalOf(caller),
            AgentEnvelopeFactory.ResolveRoomTrust(effectiveRole, isDelegatedMember: caller.IsScoped, caller.IsScoped ? PrincipalKind.RemoteUser : PrincipalKind.Human),
            request.Intent,
            request.Body,
            sessionId,
            correlationId: request.CorrelationId,
            idempotencyKey: request.IdempotencyKey,
            wakeIfSuspended: request.WakeIfSuspended);
        var result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        await PublishChangeSafeAsync(MeshChangeArea.Agents, request.AgentId, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task<RoomRole> ValidateAgentSendAccessAsync(
        RemoteMeshSendRequest request,
        HostMeshCaller caller,
        AgentId targetAgentId,
        CancellationToken cancellationToken)
    {
        if (request.Intent == AgentMessageIntent.Control)
        {
            var controlDecision = MeshAuthorization.CanSendControlIntent(caller.Role, caller.IsScoped);
            if (!controlDecision.Allowed)
                throw new LocalRpcException(controlDecision.Reason ?? "not authorized to send Control messages") { ErrorCode = RemoteHostServer.Unauthorized };
        }
        if (!caller.IsScoped)
            return RoomRole.Owner;
        if (Rooms is not { } rooms)
            return ValidateScopedAgentSendWithoutRooms(request, caller, targetAgentId);
        var matchingRooms = FindAuthorizingRooms(caller, targetAgentId, RoomActions.PromptAgent);
        var resolvedRole = ResolveBestRole(rooms, matchingRooms, caller.PrincipalId);
        if (resolvedRole is null)
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to prompt agent '{request.AgentId}'") { ErrorCode = RemoteHostServer.Unauthorized };
        if (!string.IsNullOrWhiteSpace(request.TargetSessionId)
            && (!await CanAccessSessionAsync(caller, request.TargetSessionId, RoomActions.PromptAgent, cancellationToken).ConfigureAwait(false)
                || ResolveSessionAgentId(request.TargetSessionId) != targetAgentId))
        {
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to prompt session '{request.TargetSessionId}'") { ErrorCode = RemoteHostServer.Unauthorized };
        }
        return resolvedRole.Value;
    }

    private RoomRole ValidateScopedAgentSendWithoutRooms(
        RemoteMeshSendRequest request,
        HostMeshCaller caller,
        AgentId targetAgentId)
    {
        if (SpaceAuthority is { } authority
            && caller.SpaceId is { } spaceId
            && authority.ResolveSpaceMember(spaceId, caller.PrincipalId) is not { CanControlAgent: true })
        {
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to prompt agent '{request.AgentId}'") { ErrorCode = RemoteHostServer.Unauthorized };
        }
        var profile = Agents?.GetWithSessions(targetAgentId) ?? Agents?.Get(targetAgentId);
        if (profile is null || !IsAgentProfileInCallerScope(caller, profile))
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to prompt agent '{request.AgentId}'") { ErrorCode = RemoteHostServer.Unauthorized };
        if (!string.IsNullOrWhiteSpace(request.TargetSessionId)
            && (!IsSessionOwnedByAgent(targetAgentId, profile, request.TargetSessionId)
                || !IsCallerPathAllowed(caller, ResolveSessionCwd(request.TargetSessionId))))
        {
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to prompt session '{request.TargetSessionId}'") { ErrorCode = RemoteHostServer.Unauthorized };
        }
        return RoomRole.Collaborator;
    }

    public Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(HostMeshCaller caller, CancellationToken cancellationToken)
    {
        _ = RequireRooms();
        return Task.FromResult(VisibleRoomsFor(caller));
    }

    public async Task<CollaborationRoom> CreateRoomAsync(RemoteRoomCreateRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => await RequireRooms().CreateRoomAsync(request.Name, PrincipalOf(caller), request.Policy, request.SpaceId, cancellationToken).ConfigureAwait(false);

    public async Task<CollaborationRoom> AddAgentToRoomAsync(RemoteRoomAddAgentRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => await RequireRooms().AddAgentAsync(RoomId.Create(request.RoomId), PrincipalOf(caller), AgentId.Create(request.AgentId), request.DisplayName, cancellationToken).ConfigureAwait(false);

    public async Task<CollaborationRoom> SetRoomParticipantRoleAsync(RemoteRoomSetRoleRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var member = new MessagePrincipal(PrincipalKind.RemoteUser, request.PrincipalId, request.DisplayName);
        return await RequireRooms().SetParticipantRoleAsync(RoomId.Create(request.RoomId), PrincipalOf(caller), member, request.Role, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteRoomParticipantRemoval> RemoveRoomParticipantAsync(RemoteRoomRemoveParticipantRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var roomId = RoomId.Create(request.RoomId);
        var rooms = RequireRooms();
        var removal = await rooms.RemoveParticipantAsync(roomId, PrincipalOf(caller), request.PrincipalId, cancellationToken).ConfigureAwait(false);
        var room = rooms.GetRoom(roomId) ?? throw new InvalidOperationException($"Room not found: {request.RoomId}");
        return new RemoteRoomParticipantRemoval(room, removal);
    }

    public async Task<RoomMessage> PostRoomMessageAsync(RemoteRoomPostRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var rooms = RequireRooms();
        var roomId = RoomId.Create(request.RoomId);
        EnsureScopedRoomAccess(rooms, roomId, caller, RoomActions.Post);
        AgentId? targetAgentId = string.IsNullOrWhiteSpace(request.TargetAgentId) ? null : AgentId.Create(request.TargetAgentId);
        var result = await rooms.PostMessageAsync(
            roomId,
            PrincipalOf(caller),
            request.Body,
            targetAgentId,
            request.ReplyToMessageId,
            cancellationToken,
            caller.IsScoped ? MessageTrustLevel.DelegatedHuman : null).ConfigureAwait(false);
        return result.Message;
    }

    public Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(RemoteRoomMessagesRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var rooms = RequireRooms();
        var roomId = RoomId.Create(request.RoomId);
        EnsureScopedRoomAccess(rooms, roomId, caller, RoomActions.Read);
        return Task.FromResult(rooms.ReadMessagesFor(roomId, caller.PrincipalId, request.AfterSeq, request.Limit));
    }

    private static void EnsureScopedRoomAccess(ICollaborationRoomService rooms, RoomId roomId, HostMeshCaller caller, string requiredRoomAction)
    {
        if (!caller.IsScoped)
            return;
        var room = rooms.GetRoom(roomId);
        if (!MeshAuthorization.IsRoomInSpace(room, caller.SpaceId, caller.IsScoped)
            || !rooms.CanPerform(roomId, caller.PrincipalId, requiredRoomAction))
        {
            throw new LocalRpcException($"peer {caller.PrincipalId} is not authorized to perform {requiredRoomAction} on room '{roomId.Value}'") { ErrorCode = RemoteHostServer.Unauthorized };
        }
    }

    public Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken)
        => Task.FromResult(RequireChannels().ListBindings());

    public async Task<ChannelBinding> BindChannelAsync(ChannelBinding request, HostMeshCaller caller, CancellationToken cancellationToken)
    {
        var channels = RequireChannels();
        if (!string.IsNullOrWhiteSpace(request.SecretRef) && !channels.HasSecret(request))
            throw new LocalRpcException($"channel signing secret ref '{request.SecretRef}' is not configured") { ErrorCode = JsonRpcException.InvalidParams };
        var binding = channels.Bind(request);
        await PublishChangeSafeAsync(MeshChangeArea.Channels, binding.BindingId, cancellationToken).ConfigureAwait(false);
        return binding;
    }

    public Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken)
        => Task.FromResult(RequireChannels().ListTriggers());

    private async Task PublishChangeSafeAsync(MeshChangeArea area, string? entityId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await PublishChangeAsync(area, entityId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _ctx.LoggerFor("mesh").Warn("%s", $"Mesh change broadcast failed ({area}): {error.Message}");
        }
    }

    private async Task PublishChangeAsync(MeshChangeArea area, string? entityId = null, CancellationToken cancellationToken = default)
    {
        var subscribers = SnapshotSubscribers();
        if (subscribers.Length == 0)
            return;
        RemoteMeshSnapshot? ownerSnapshot = null;
        foreach (var subscriber in subscribers)
        {
            try
            {
                if (!ShouldDeliverToSubscriber(subscriber.Caller, area, entityId))
                    continue;
                var snapshot = !subscriber.Caller.IsScoped
                    ? ownerSnapshot ??= await BuildSnapshotAsync(subscriber.Caller, area, cancellationToken).ConfigureAwait(false)
                    : await BuildSnapshotAsync(subscriber.Caller, area, cancellationToken).ConfigureAwait(false);
                if (subscriber.Caller.IsScoped
                    && area == MeshChangeArea.Agents
                    && entityId is not null
                    && snapshot.Agents?.Any(a => string.Equals(a.AgentId.Value, entityId, StringComparison.Ordinal)) != true)
                {
                    continue;
                }
                subscriber.Channel.Writer.TryWrite(HostNotification.Create(
                    MeshProtocol.NotificationMeshChanged,
                    new RemoteMeshChange(area, snapshot, entityId),
                    MeshProtocolJsonContext.Default.RemoteMeshChange));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _ctx.LoggerFor("mesh").Warn("%s", $"Mesh subscriber delivery failed ({area}): {error.Message}");
            }
        }
    }

    private MeshSubscriber[] SnapshotSubscribers()
    {
        lock (_subscribersGate)
            return _subscribers.Count == 0 ? [] : [.. _subscribers];
    }

    private bool ShouldDeliverToSubscriber(HostMeshCaller caller, MeshChangeArea area, string? entityId)
    {
        if (!caller.IsScoped)
            return true;
        if (area == MeshChangeArea.Channels)
            return false;
        if (area == MeshChangeArea.Snapshot && entityId is not null)
            return string.Equals(caller.SpaceId, entityId, StringComparison.Ordinal);
        if (area == MeshChangeArea.Rooms)
        {
            if (Rooms is not { } rooms || entityId is null)
                return false;
            var room = rooms.GetRoom(RoomId.Create(entityId));
            return MeshAuthorization.IsRoomInSpace(room, caller.SpaceId, caller.IsScoped)
                && rooms.CanPerform(room!.Id, caller.PrincipalId, RoomActions.Read);
        }
        return true;
    }

    private Task<RemoteMeshSnapshot> BuildSnapshotAsync(HostMeshCaller caller, MeshChangeArea area, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!caller.IsScoped)
        {
            return Task.FromResult(area switch
            {
                MeshChangeArea.Agents => new RemoteMeshSnapshot(Agents: ResolveOwnerAgentsForSnapshot(area)),
                MeshChangeArea.Rooms => new RemoteMeshSnapshot(Rooms: VisibleRoomsFor(caller)),
                MeshChangeArea.Channels => new RemoteMeshSnapshot(
                    Channels: Channels?.ListBindings() ?? [],
                    Triggers: Channels?.ListTriggers() ?? [],
                    ChannelSecretRefs: Channels?.ListSecretRefs() ?? [],
                    ChannelAdapterKinds: Channels?.ListAdapterKinds() ?? []),
                _ => new RemoteMeshSnapshot(
                    ResolveOwnerAgentsForSnapshot(area),
                    VisibleRoomsFor(caller),
                    Channels?.ListBindings() ?? [],
                    Channels?.ListTriggers() ?? [],
                    Channels?.ListSecretRefs() ?? [],
                    Channels?.ListAdapterKinds() ?? [],
                    ListShareSpaceIds()),
            });
        }
        var visibleRooms = VisibleRoomsFor(caller);
        IReadOnlyList<AgentProfile> ResolveScopedAgents()
        {
            if (Agents is not { } manager)
                return [];
            return Rooms is null
                ? ResolveScopedAgentsByPath(manager, caller)
                : ResolveAgentProfiles(manager, VisibleAgentIdsFor(visibleRooms));
        }
        return Task.FromResult(area switch
        {
            MeshChangeArea.Agents => new RemoteMeshSnapshot(Agents: ResolveScopedAgents()),
            _ => new RemoteMeshSnapshot(Agents: ResolveScopedAgents(), Rooms: visibleRooms),
        });
    }

    private IReadOnlyList<AgentProfile> ResolveOwnerAgentsForSnapshot(MeshChangeArea area)
    {
        if (Agents is not { } agents)
            return [];
        lock (_cacheGate)
        {
            if (!_hasAgentCache || area is MeshChangeArea.Snapshot or MeshChangeArea.Agents)
            {
                _cachedAgents = agents.List();
                _hasAgentCache = true;
            }
            return _cachedAgents;
        }
    }

    private static IReadOnlyList<AgentProfile> ResolveAgentProfiles(IPersistentAgentManager agents, HashSet<AgentId> ids)
    {
        if (ids.Count == 0)
            return [];
        List<AgentProfile> result = new(ids.Count);
        foreach (var id in ids)
        {
            if ((agents.GetWithSessions(id) ?? agents.Get(id)) is { } profile)
                result.Add(profile);
        }
        return result;
    }

    private IReadOnlyList<string> ListShareSpaceIds()
        => ShareControl?.Store.ListSpaces().Select(space => space.SpaceId).ToArray() ?? [];

    private IReadOnlyList<CollaborationRoom> VisibleRoomsFor(HostMeshCaller caller)
    {
        if (Rooms is not { } rooms)
            return [];
        if (!caller.IsScoped)
        {
            if (_listAllRooms?.Invoke() is { } allRooms)
                return allRooms;
            _ctx.LoggerFor("mesh").Warn("%s", "Owner room listing skipped because host room listing delegate is unavailable.");
            return [];
        }
        return [.. rooms.ListRoomsFor(caller.PrincipalId)
            .Where(room => MeshAuthorization.IsRoomInSpace(room, caller.SpaceId, true))];
    }

    private IReadOnlyList<AgentProfile> ResolveScopedAgentsByPath(IPersistentAgentManager agents, HostMeshCaller caller)
        => [.. agents.List().Where(profile => IsAgentProfileInCallerScope(caller, profile))];

    private bool IsAgentProfileInCallerScope(HostMeshCaller caller, AgentProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Cwd))
            return IsCallerPathAllowed(caller, profile.Cwd);
        if (profile.ActiveSessionId is { } activeId)
            return IsCallerPathAllowed(caller, ResolveSessionCwd(activeId.Value));
        return profile.SessionIds.Any(id => IsCallerPathAllowed(caller, ResolveSessionCwd(id.Value)));
    }

    private bool IsSessionOwnedByAgent(AgentId targetAgentId, AgentProfile profile, string sessionId)
    {
        if (ResolveSessionAgentId(sessionId) is { } owner)
            return owner == targetAgentId;
        var sid = SessionId.Create(sessionId);
        return profile.ActiveSessionId == sid || profile.SessionIds.Contains(sid);
    }

    private bool IsCallerPathAllowed(HostMeshCaller caller, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            if (caller.IsPathAllowed is { } check)
                return check(path);
            if (string.IsNullOrWhiteSpace(caller.SpaceId)
                || ShareControl?.Store.GetAuthorizedMember(caller.SpaceId, caller.PrincipalId) is not { } member)
            {
                return false;
            }
            return HostShareGuard.IsWithinExposedRoots(member, HostPathPolicy.Expand(path));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException or PathTooLongException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private string? ResolveSessionCwd(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        if (_sessionCwdLookup?.Invoke(sessionId) is { Length: > 0 } registeredCwd)
            return registeredCwd;
        var sid = SessionId.Create(sessionId);
        return _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)?.Get(sid)?.Session.Header.Cwd
            ?? _ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(sid)?.Header.Cwd
            ?? _ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(sid)?.Header.Cwd;
    }

    private List<CollaborationRoom> FindAuthorizingRooms(HostMeshCaller caller, AgentId agentId, string requiredRoomAction)
    {
        if (Rooms is not { } rooms || !caller.IsScoped)
            return [];
        List<CollaborationRoom> matches = [];
        foreach (var room in rooms.ListRoomsFor(caller.PrincipalId))
        {
            if (MeshAuthorization.IsRoomInSpace(room, caller.SpaceId, caller.IsScoped)
                && MeshAuthorization.IsAgentParticipant(room, agentId)
                && rooms.CanPerform(room.Id, caller.PrincipalId, requiredRoomAction))
            {
                matches.Add(room);
            }
        }
        return matches;
    }

    private static RoomRole? ResolveBestRole(
        ICollaborationRoomService rooms,
        IReadOnlyList<CollaborationRoom> authorizingRooms,
        string principalId)
    {
        RoomRole? best = null;
        foreach (var room in authorizingRooms)
        {
            var role = rooms.ResolveRole(room.Id, principalId);
            if (role is { } resolved && (best is null || RoleRank(resolved) > RoleRank(best.Value)))
                best = resolved;
        }
        return best;
    }

    private static int RoleRank(RoomRole role) => role switch
    {
        RoomRole.Owner => 4,
        RoomRole.Approver => 3,
        RoomRole.Collaborator => 2,
        RoomRole.Observer => 1,
        _ => 0,
    };

    private static HashSet<AgentId> VisibleAgentIdsFor(IReadOnlyList<CollaborationRoom> visibleRooms)
    {
        HashSet<AgentId> result = [];
        foreach (var room in visibleRooms)
        {
            foreach (var participant in room.Participants)
            {
                if (participant.Role == RoomRole.AgentParticipant || participant.AgentId is not null)
                    result.Add(participant.AgentId ?? AgentId.Create(participant.PrincipalId));
            }
        }
        return result;
    }

    private AgentId? ResolveSessionAgentId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        var sid = SessionId.Create(sessionId);
        return _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)?.Get(sid)?.AgentId
            ?? _ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(sid)?.Header.AgentId
            ?? SessionOwnershipIndex.ResolveShared(_ctx)?.TryGetOwner(sid);
    }

    private void Unsubscribe(MeshSubscriber subscriber)
    {
        lock (_subscribersGate)
            _subscribers.Remove(subscriber);
        subscriber.Channel.Writer.TryComplete();
    }

    private static MessagePrincipal PrincipalOf(HostMeshCaller caller)
        => AgentEnvelopeFactory.PrincipalForHostCaller(caller.PrincipalId, caller.ClientName, caller.Role, caller.IsScoped, caller.SpaceId);

    private IPersistentAgentManager RequireAgents()
        => Agents ?? throw new LocalRpcException("persistent agent manager is unavailable") { ErrorCode = JsonRpcException.MethodNotFound };

    private IAgentMessageBus RequireBus()
        => Bus ?? throw new LocalRpcException("agent message bus is unavailable") { ErrorCode = JsonRpcException.MethodNotFound };

    private ICollaborationRoomService RequireRooms()
        => Rooms ?? throw new LocalRpcException("collaboration rooms service is unavailable") { ErrorCode = JsonRpcException.MethodNotFound };

    private IExternalChannelRouter RequireChannels()
        => Channels ?? throw new LocalRpcException("external channel router is unavailable") { ErrorCode = JsonRpcException.MethodNotFound };

    private void EnsureSubscriptions()
    {
        lock (_subscribersGate)
        {
            if (_disposed)
                return;
            if (Rooms is { } rooms && !ReferenceEquals(_subscribedRooms, rooms))
            {
                if (_subscribedRooms is not null)
                    _subscribedRooms.RoomChanged -= OnRoomChanged;
                _subscribedRooms = rooms;
                rooms.RoomChanged += OnRoomChanged;
            }
            if (ShareControl?.Store is { } store && !ReferenceEquals(_subscribedShareStore, store))
            {
                if (_subscribedShareStore is not null)
                    _subscribedShareStore.SpaceChanged -= OnSpaceChanged;
                _subscribedShareStore = store;
                store.SpaceChanged += OnSpaceChanged;
            }
        }
    }

    private void OnRoomChanged(RoomId roomId)
        => _ = PublishChangeSafeAsync(MeshChangeArea.Rooms, roomId.Value);

    private void OnSpaceChanged(string spaceId)
        => _ = PublishChangeSafeAsync(MeshChangeArea.Snapshot, spaceId);

    public void Dispose()
    {
        _busSubscription?.Dispose();
        ICollaborationRoomService? subscribedRooms;
        HostShareStore? subscribedShareStore;
        MeshSubscriber[] subscribers;
        lock (_subscribersGate)
        {
            _disposed = true;
            subscribedRooms = _subscribedRooms;
            _subscribedRooms = null;
            subscribedShareStore = _subscribedShareStore;
            _subscribedShareStore = null;
            subscribers = [.. _subscribers];
            _subscribers.Clear();
        }
        if (subscribedRooms is not null)
            subscribedRooms.RoomChanged -= OnRoomChanged;
        if (subscribedShareStore is not null)
            subscribedShareStore.SpaceChanged -= OnSpaceChanged;
        foreach (var subscriber in subscribers)
            subscriber.Channel.Writer.TryComplete();
    }
}
