using System.Collections.Concurrent;
using System.Threading.Channels;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Host;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using Dsh.Transport;
using Nerdbank.Streams;

namespace Dsh.Tests;

/** Host-side mesh fakes shared by the mesh host, mesh GUI and mesh regression suites. */internal sealed class MeshTestHarness : IAsyncDisposable
{
    private readonly SessionOwnershipIndex _ownership;

    private MeshTestHarness(
        string directory,
        Context ctx,
        HostShareControl shareControl,
        HarnessRemoteShareBackend shareBackend,
        InMemoryPersistentAgents agents,
        InMemoryBus bus,
        CollaborationRoomService? rooms,
        SessionOwnershipIndex ownership)
    {
        Directory = directory;
        Ctx = ctx;
        ShareControl = shareControl;
        ShareBackend = shareBackend;
        Agents = agents;
        Bus = bus;
        Rooms = rooms!;
        _ownership = ownership;
    }

    public string Directory { get; }
    public Context Ctx { get; }
    public HostShareControl ShareControl { get; }
    internal HarnessRemoteShareBackend ShareBackend { get; }
    internal InMemoryPersistentAgents Agents { get; }
    internal InMemoryBus Bus { get; }
    public CollaborationRoomService Rooms { get; }

    public static async Task<MeshTestHarness> CreateAsync(string directory, CancellationToken cancellationToken, bool enableRooms = true)
    {
        var ctx = new Context();
        var ownership = new SessionOwnershipIndex(ctx, provideService: true);
        ownership.TryGetOwner(SessionId.Create("seed"));
        var home = new HarnessHome(directory);
        var shareControl = new HostShareControl(Path.Combine(directory, "share"));
        await shareControl.StartAsync(new HostShareStartOptions(BindAllInterfaces: false, ListenScope: HostShareSettings.LoopbackScope), cancellationToken);
        var shareBackend = new HarnessRemoteShareBackend(home, shareControl);
        ctx.SetOwn(HostShareControl.PropName, shareControl);
        ctx.Provide(IHostShareRoomSpaceAuthority.ServiceName, shareBackend);

        var bus = new InMemoryBus();
        var agents = new InMemoryPersistentAgents(bus);
        bus.Agents = agents;
        ctx.Provide(IPersistentAgentManager.ServiceName, agents);
        ctx.Provide(IAgentMessageBus.ServiceName, bus);
        CollaborationRoomService? rooms = enableRooms
            ? new CollaborationRoomService(ctx, collabDirectory: Path.Combine(directory, "collab"))
            : null;
        ctx.Provide(IExternalChannelRouter.ServiceName, new InMemoryChannelRouter());
        return new MeshTestHarness(directory, ctx, shareControl, shareBackend, agents, bus, rooms, ownership);
    }

    public void RegisterSessionOwnership(AgentId agentId, SessionId sessionId)
        => _ownership.Track(agentId, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public async ValueTask DisposeAsync()
    {
        Rooms?.Dispose();
        _ownership.Dispose();
        await ShareControl.DisposeAsync();
    }
}

internal sealed class MeshServerFixture : IAsyncDisposable
{
    private readonly MeshTestHarness _harness;
    private readonly TestHostBackend _backend;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Task> _servers = [];
    private readonly string? _token;

    private MeshServerFixture(MeshTestHarness harness, TestHostBackend backend, string? token, Action? requestShutdown)
    {
        _harness = harness;
        _backend = backend;
        _token = token;
        Server = new RemoteHostServer(new RemoteHostServerOptions(token, RequestShutdown: requestShutdown), backend);
    }

    public TestHostBackend Backend => _backend;
    public RemoteHostServer Server { get; }

    public static async Task<MeshServerFixture> StartAsync(MeshTestHarness harness, string? token, CancellationToken cancellationToken, Action? requestShutdown = null)
    {
        var pending = new HostPendingDecisions();
        var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(harness.Directory, "sessions.json"), pending, cancellationToken);
        var notifications = await HostNotificationCenter.OpenAsync(Path.Combine(harness.Directory, HostNotificationCenter.FileName), sessions, pending, cancellationToken);
        var mesh = new HarnessRemoteMeshBackend(harness.Ctx, id => sessions.Get(id)?.Cwd, harness.Rooms is null ? null : harness.Rooms.ListAll);
        var backend = new TestHostBackend(harness.Directory, pending, sessions, notifications, mesh, harness.ShareBackend);
        return new MeshServerFixture(harness, backend, token, requestShutdown);
    }

    public async Task<RemoteHostClient> ConnectAsync(string? clientName, string? token = null, CancellationToken cancellationToken = default)
    {
        var (clientSide, serverSide) = FullDuplexStream.CreatePair();
        _servers.Add(Server.ServeAsync(serverSide, _lifetime.Token));
        return await RemoteHostClient.ConnectAsync(clientSide, token ?? _token, clientName, cancellationToken);
    }

    public async Task<RemoteHostClient> ConnectScopedAsync(string? clientName, HostShareHelloAuth shareAuth, CancellationToken cancellationToken = default)
    {
        var (clientSide, serverSide) = FullDuplexStream.CreatePair();
        _servers.Add(Server.ServeAsync(serverSide, _lifetime.Token));
        return await RemoteHostClient.ConnectAsync(clientSide, token: null, clientName, shareAuth, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        try { await Task.WhenAll(_servers); }
        catch (OperationCanceledException) { }
        await _backend.DisposeAsync();
        await _harness.DisposeAsync();
        _lifetime.Dispose();
    }
}

internal sealed record RecordedSessionMessage(string SessionId, string Text, MessageAttribution? Attribution);

internal sealed class TestHostBackend : IRemoteHostBackend, IRemoteSessionBackend, IRemoteAgentBackend, IRemotePtyBackend, IAsyncDisposable
{
    private readonly string _directory;
    private readonly HarnessRemoteMeshBackend _mesh;
    private readonly HarnessRemoteShareBackend _share;
    private readonly ConcurrentDictionary<string, RemoteSessionSummary> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Channel<RemoteSessionEvent>> _events = new(StringComparer.Ordinal);

    internal TestHostBackend(string directory, HostPendingDecisions pending, HostSessionRegistry sessions, HostNotificationCenter notifications, HarnessRemoteMeshBackend mesh, HarnessRemoteShareBackend share)
    {
        _directory = directory;
        Pending = pending;
        Sessions = sessions;
        Notifications = notifications;
        _mesh = mesh;
        _share = share;
        Files = new HostFileSystem(new HostPathPolicy([directory], () => []));
    }

    public List<RecordedSessionMessage> SentMessages { get; } = [];
    public HostPendingDecisions Pending { get; }
    public HostSessionRegistry Sessions { get; }
    public IRemoteSessionBackend Session => this;
    public IRemoteAgentBackend Agent => this;
    public IRemotePtyBackend Pty => this;
    public HostFileSystem Files { get; }
    public HostGitService? Git => null;
    public HostNotificationCenter Notifications { get; }
    public IRemoteSessionEditingBackend? SessionEditing => null;
    public IRemotePluginsBackend? Plugins => null;
    public IRemoteNetworkBackend? Network => null;
    public IRemoteShareBackend? Share => _share;
    public IRemoteMeshBackend Mesh => _mesh;

    public Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
        => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", _directory));

    public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([.. _sessions.Values]);

    public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
    {
        var summary = new RemoteSessionSummary($"session-{_sessions.Count + 1}", cwd, HostSessionStatuses.Idle, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "Test", null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _sessions[summary.Id] = summary;
        _events[summary.Id] = Channel.CreateUnbounded<RemoteSessionEvent>();
        Sessions.Register(summary);
        return Task.FromResult(summary);
    }

    public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
        => Task.FromResult(_sessions[sessionId]);

    public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
        => Task.FromResult(new RemoteSessionSnapshot(_sessions[sessionId].Header, [], 0));

    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
    {
        SentMessages.Add(new RecordedSessionMessage(sessionId, text, null));
        return Task.CompletedTask;
    }

    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, MessageAttribution? attribution, CancellationToken cancellationToken)
    {
        SentMessages.Add(new RecordedSessionMessage(sessionId, text, attribution));
        return Task.CompletedTask;
    }

    public Task InterruptAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);
    public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
        => Task.FromResult(new RemoteHostStream<RemoteSessionEvent>(_events[sessionId].Reader.ReadAllAsync(cancellationToken)));
    public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<RemoteAgentCatalogEntry>>([]);
    public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
        => CreateSessionAsync(request.ProjectPath, request.Route, request.Provider, cancellationToken);
    public Task PromptAgentAsync(string sessionId, string text, MessageAttribution? attribution, CancellationToken cancellationToken)
    {
        SentMessages.Add(new RecordedSessionMessage(sessionId, text, attribution));
        return Task.CompletedTask;
    }
    public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken)
        => ResumeSessionAsync(sessionId, route: null, provider: null, cancellationToken);
    public Task<string> StartPtyAsync(RemotePtyStartRequest request, CancellationToken cancellationToken) => Task.FromResult($"pty-{Guid.NewGuid():N}");
    public Task WritePtyAsync(string ptyId, byte[] data, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ResizePtyAsync(string ptyId, int columns, int rows, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopPtyAsync(string ptyId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<RemoteHostStream<RemotePtyOutput>> AttachPtyAsync(string ptyId, CancellationToken cancellationToken)
        => Task.FromResult(new RemoteHostStream<RemotePtyOutput>(Channel.CreateUnbounded<RemotePtyOutput>().Reader.ReadAllAsync(cancellationToken)));

    public async ValueTask DisposeAsync()
    {
        _mesh.Dispose();
        await Notifications.DisposeAsync();
        await Sessions.DisposeAsync();
        Pending.Dispose();
    }
}

internal sealed class InMemoryPersistentAgents(IAgentMessageBus bus) : IPersistentAgentManager
{
    private readonly ConcurrentDictionary<AgentId, AgentProfile> _profiles = new();
    public int ListCallCount => Volatile.Read(ref _listCallCount);
    private int _listCallCount;

    public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
    {
        var id = registration.AgentId ?? AgentId.New();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var profile = new AgentProfile(
            id, registration.Name, registration.Description, registration.BackendKind,
            registration.InitialSessionId, registration.InitialSessionId is { } sid ? [sid] : [],
            AgentLifecycleState.Suspended, registration.TargetMachine, registration.TargetUri,
            registration.Cwd, registration.Options, registration.AgentPreset, now, now,
            registration.Capabilities, registration.Metadata);
        _profiles[id] = profile;
        return Task.FromResult(profile);
    }

    public AgentProfile? Get(AgentId id) => _profiles.GetValueOrDefault(id);
    public AgentProfile? GetWithSessions(AgentId id) => _profiles.GetValueOrDefault(id);

    public IReadOnlyList<AgentProfile> List()
    {
        Interlocked.Increment(ref _listCallCount);
        return [.. _profiles.Values];
    }

    public async Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        var profile = _profiles[id];
        var sessionId = profile.ActiveSessionId ?? SessionId.Create($"s-{Guid.NewGuid():N}");
        _profiles[id] = profile with
        {
            ActiveSessionId = sessionId,
            SessionIds = profile.SessionIds.Contains(sessionId) ? profile.SessionIds : [.. profile.SessionIds, sessionId],
            State = AgentLifecycleState.Idle,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        await bus.PublishEventAsync(new AgentRuntimeEvent(Guid.NewGuid().ToString("N"), id, sessionId, AgentRuntimeEventKind.AgentWoken, "woken", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken);
        return null!;
    }

    public async Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default)
    {
        var profile = _profiles[id];
        _profiles[id] = profile with { State = AgentLifecycleState.Suspended, UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        await bus.PublishEventAsync(new AgentRuntimeEvent(Guid.NewGuid().ToString("N"), id, profile.ActiveSessionId, AgentRuntimeEventKind.AgentSuspended, "suspended", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken);
    }

    public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
    {
        var profile = _profiles[id];
        var updated = profile with { ActiveSessionId = sessionId, SessionIds = [.. profile.SessionIds, sessionId] };
        _profiles[id] = updated;
        return Task.FromResult(updated);
    }

    public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default)
        => Task.FromResult(_profiles.TryRemove(id, out _));

    public async Task<AgentExecutionSnapshot> SpawnAsync(
        AgentProfileRegistration registration, string? prompt = null, bool waitForCompletion = false,
        MessagePrincipal? sender = null, int? delegationDepth = null, CancellationToken cancellationToken = default)
    {
        var profile = await CreateAsync(registration, cancellationToken);
        return new AgentExecutionSnapshot(
            profile.AgentId,
            profile.ActiveSessionId,
            profile.BackendKind,
            profile.TargetMachine ?? profile.TargetUri ?? profile.AgentId.Value,
            profile.State,
            Completed: true);
    }
}

internal sealed class InMemoryBus : IAgentMessageBus
{
    private readonly ConcurrentDictionary<string, (AgentEventSubscription Sub, Func<AgentRuntimeEvent, ValueTask> Handler)> _subs = new(StringComparer.Ordinal);
    public IPersistentAgentManager? Agents { get; set; }
    public IReadOnlyList<AgentEventSubscription> Subscriptions => [.. _subs.Values.Select(v => v.Sub)];

    public Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
    {
        var sessionId = Agents?.TryGetActiveSession(envelope.TargetAgentId) ?? Agents?.GetWithSessions(envelope.TargetAgentId)?.ActiveSessionId;
        return Task.FromResult(new AgentDeliveryResult(envelope.EnvelopeId, AgentDeliveryStatus.DeliveredLive, envelope.TargetAgentId, sessionId));
    }

    public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default) => Task.FromResult(0);
    public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];

    public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
    {
        if (handler is not null)
            _subs[subscription.SubscriptionId] = (subscription, handler);
        return new SubscriptionHandle(() => _subs.TryRemove(subscription.SubscriptionId, out _));
    }

    public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null) => [.. _subs.Values.Select(v => v.Sub)];

    public async Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default)
    {
        foreach (var (sub, handler) in _subs.Values)
        {
            if (sub.Kinds is { Count: > 0 } kinds && !kinds.Contains(runtimeEvent.Kind))
                continue;
            await handler(runtimeEvent);
        }
    }

    private sealed class SubscriptionHandle(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}

internal sealed class InMemoryChannelRouter : IExternalChannelRouter
{
    private readonly List<ChannelBinding> _bindings = [];
    private readonly List<AutomationTriggerRule> _triggers =
    [
        new("trig-1", "CI Failure", "webhook", "ci.failed", AgentId.Create("agent-ci"), "Investigate failure"),
    ];
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal) { "sec-webhook" };

    public IDisposable RegisterAdapter(IExternalChannelAdapter adapter) => V050TestHelpers.NoopDisposable;
    public ChannelBinding Bind(ChannelBinding binding) { _bindings.Add(binding); return binding; }
    public bool Unbind(string bindingId) => _bindings.RemoveAll(b => b.BindingId == bindingId) > 0;
    public IReadOnlyList<ChannelBinding> ListBindings() => [.. _bindings];
    public Task<AgentDeliveryResult> DispatchInboundAsync(ChannelInboundMessage message, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SendOutboundAsync(ChannelOutboundMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public AutomationTriggerRule AddTrigger(AutomationTriggerRule rule) { _triggers.Add(rule); return rule; }
    public bool RemoveTrigger(string ruleId) => _triggers.RemoveAll(t => t.RuleId == ruleId) > 0;
    public IReadOnlyList<AutomationTriggerRule> ListTriggers() => [.. _triggers];
    public Task<int> FireTriggerAsync(string sourceKind, string eventName, string payloadSummary, CancellationToken cancellationToken = default) => Task.FromResult(0);
    public IReadOnlyList<string> ListSecretRefs() => [.. _secrets];
    public bool HasSecret(ChannelBinding binding) => binding.SecretRef is { } s && _secrets.Contains(s);
    public IReadOnlyList<string> ListAdapterKinds() => ["webhook", "github"];
}

internal sealed class SpySessionPersistence : ISessionPersistence
{
    public int StatCalls => Volatile.Read(ref _statCalls);
    private int _statCalls;

    public event Action<SessionId>? Deleted
    {
        add { }
        remove { }
    }

    public ISessionHandle Create(SessionHeader header, long? inheritedEventCount = null) => throw new NotSupportedException();
    public ISessionHandle Open(SessionId id, SessionAccess access) => throw new NotSupportedException();
    public SessionPersistenceSnapshot? Stat(SessionId id)
    {
        Interlocked.Increment(ref _statCalls);
        return null;
    }
    public IReadOnlyList<SessionPersistenceSnapshot> List() => [];
    public long StoredEventCount(SessionId id) => 0;
    public void Rename(SessionId id, string title) { }
    public void Delete(SessionId id) { }
}

internal sealed class RoomsWithoutCatalogStub : ICollaborationRoomService
{
    private readonly CollaborationRoom _room = new(
        RoomId.New(),
        "stub-room",
        "owner-principal",
        new RoomPolicy(),
        [],
        1,
        1);

    public event Action<RoomId>? RoomChanged
    {
        add { }
        remove { }
    }

    public int ListRoomsForCalls { get; private set; }

    public Task<CollaborationRoom> CreateRoomAsync(string name, MessagePrincipal owner, RoomPolicy? policy = null, string? spaceId = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public CollaborationRoom? GetRoom(RoomId roomId) => roomId == _room.Id ? _room : null;

    public IReadOnlyList<CollaborationRoom> ListRoomsFor(string principalId)
    {
        ListRoomsForCalls++;
        return [_room];
    }

    public Task<CollaborationRoom> SetParticipantRoleAsync(RoomId roomId, MessagePrincipal actor, MessagePrincipal member, RoomRole role, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<RoomParticipantRemovalResult> RemoveParticipantAsync(RoomId roomId, MessagePrincipal actor, string principalId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<CollaborationRoom> AddAgentAsync(RoomId roomId, MessagePrincipal actor, AgentId agentId, string? displayName = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<RoomPostResult> PostMessageAsync(RoomId roomId, MessagePrincipal sender, string body, AgentId? targetAgentId = null, string? replyToMessageId = null, CancellationToken cancellationToken = default, MessageTrustLevel? callerTrust = null)
        => throw new NotSupportedException();

    public IReadOnlyList<RoomMessage> ReadMessagesFor(RoomId roomId, string principalId, long afterSeq = 0, int limit = 100) => [];

    public bool CanPerform(RoomId roomId, string principalId, string action) => false;

    public RoomRole? ResolveRole(RoomId roomId, string principalId) => null;
}

internal sealed class RecordingPushTarget : IHostPush
{
    public ConcurrentQueue<string> Notifications { get; } = new();
    public ConcurrentQueue<RemoteMeshChange> MeshChanges { get; } = new();
    public ConcurrentQueue<RemoteSessionChange> SessionChanges { get; } = new();
    public ConcurrentQueue<RemotePendingChange> PendingChanges { get; } = new();

    public Task EventAsync(RemoteEventFrame frame, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(HostProtocol.NotificationEvent);
        return Task.CompletedTask;
    }

    public Task PendingChangedAsync(RemotePendingChange change, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(HostProtocol.NotificationPendingChanged);
        PendingChanges.Enqueue(change);
        return Task.CompletedTask;
    }

    public Task SessionsChangedAsync(RemoteSessionChange change, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(HostProtocol.NotificationSessionsChanged);
        SessionChanges.Enqueue(change);
        return Task.CompletedTask;
    }

    public Task SubagentsChangedAsync(RemoteSubagentChange change, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(HostProtocol.NotificationSubagentsChanged);
        return Task.CompletedTask;
    }

    public Task NotifyChangedAsync(RemoteNotificationChange change, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(NotificationsProtocol.NotificationNotifyChanged);
        return Task.CompletedTask;
    }

    public Task PtyOutputAsync(RemotePtyFrame frame, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(PtyProtocol.NotificationPtyOutput);
        return Task.CompletedTask;
    }

    public Task SoftwareEventAsync(RemoteSoftwareEvent frame, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task MeshChangedAsync(RemoteMeshChange change, CancellationToken cancellationToken = default)
    {
        Notifications.Enqueue(MeshProtocol.NotificationMeshChanged);
        MeshChanges.Enqueue(change);
        return Task.CompletedTask;
    }
}
