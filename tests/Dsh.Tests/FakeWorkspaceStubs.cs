using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tests;

/** GUI-side workspace stubs with a configurable mesh per machine. */internal sealed class StubWorkspaceServices : IWorkspaceServices
{
    private readonly Func<IWorkspaceClient> _factory;
    private readonly FleetWorkspaceServices _inner;

    public StubWorkspaceServices(HarnessHome home, Func<IWorkspaceClient> factory)
    {
        _factory = factory;
        var store = new MachineStore(home);
        _inner = new FleetWorkspaceServices(store, new FleetOptions { LocalHome = home, AutoReconnect = false, StartLocalHost = null });
    }

    public HarnessHome? LocalHome => _inner.LocalHome;
    public IMachineCatalog Store => _inner.Store;
    public IMachineAdministration Administration => _inner.Administration;
    public IWorkspaceClient CreateClient() => _factory();
    public IWorkspaceProxyProbe CreateProxyProbe() => _inner.CreateProxyProbe();
    public Task SelectBorrowedOutboundAsync(string? machine, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<ProxyProbeResult> ProbeBorrowedOutboundAsync(string machine, Guid operationId, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}

internal sealed class StubWorkspaceClient(IReadOnlyList<IWorkspaceMachine> machines) : IWorkspaceClient
{
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WhenDisposed => _disposed.Task;
    public event Action? Changed { add { } remove { } }
    public IReadOnlyList<IWorkspaceMachine> Machines => machines;
    public IWorkspaceMachine? Find(string name) => machines.FirstOrDefault(m => string.Equals(m.Machine.Name, name, StringComparison.Ordinal));
    public void Start() { }
    public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public IReadOnlyList<FleetMachineStatus> Statuses() => [];
    public IReadOnlyList<FleetSession> Sessions() => [];
    public IReadOnlyList<FleetMachineGroup> Groups() => [];
    public IReadOnlyList<FleetPendingItem> Pending() => [];

    public async ValueTask DisposeAsync()
    {
        foreach (var machine in machines)
            await machine.DisposeAsync();
        _disposed.TrySetResult();
    }
}

internal sealed class StubWorkspaceMachine : IWorkspaceMachine
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RemoteHostClient? _remoteClient;
    private readonly IWorkspaceHost? _host;

    public StubWorkspaceMachine(MachineSpec machine, RemoteHostClient? client)
    {
        Machine = machine;
        _remoteClient = client;
    }

    public StubWorkspaceMachine(MachineSpec machine, IWorkspaceHost host)
    {
        Machine = machine;
        _host = host;
    }

    public MachineSpec Machine { get; }
    public MachineConnectionState State => _host is not null || _remoteClient is not null ? MachineConnectionState.Connected : MachineConnectionState.Offline;
    public string? Detail => null;
    public HostInfo? Info => null;
    public HostHelloResponse? Hello => _host?.Hello ?? _remoteClient?.Hello;
    public IReadOnlyList<RemoteSessionSummary> Sessions => [];
    public RemotePendingList Pending => new([], []);
    public RemoteNotifyPage? Notifications => null;
    public int UnreadNotifications => 0;
    public IWorkspaceMachineNetwork Network => throw new NotSupportedException();

    public event Action<IWorkspaceMachine>? StateChanged { add { } remove { } }
    public event Action<IWorkspaceMachine>? SessionsChanged { add { } remove { } }
    public event Action<IWorkspaceMachine>? SubagentsChanged { add { } remove { } }
    public event Action<IWorkspaceMachine>? PendingChanged { add { } remove { } }
    public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged { add { } remove { } }

    public void Start() { }
    public void RequestReconnect() { }
    public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
    {
        if (_host is not null)
            return Task.FromResult(new WorkspaceHostLease(_host, _lifetime.Token, Task.CompletedTask));
        if (_remoteClient is null)
            throw new InvalidOperationException("offline");
        return Task.FromResult(new WorkspaceHostLease(_remoteClient, _lifetime.Token, _remoteClient.WhenClosed));
    }
    public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
        Func<IWorkspaceHost, CancellationToken, Task>? prepare = null)
        => throw new NotSupportedException();

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        _lifetime.Dispose();
        if (_remoteClient is not null)
            await _remoteClient.DisposeAsync();
    }
}

internal sealed class StubWorkspaceMesh : IWorkspaceMesh
{
    private readonly Channel<RemoteMeshChange> _changes = Channel.CreateUnbounded<RemoteMeshChange>();

    public List<AgentProfile> Agents { get; } = [];
    public List<CollaborationRoom> Rooms { get; } = [];
    public Dictionary<string, List<RoomMessage>> MessagesByRoom { get; } = new(StringComparer.Ordinal);
    public List<ChannelBinding> BoundChannels { get; } = [];
    public List<AutomationTriggerRule> Triggers { get; } = [];
    public List<(string RoomId, long AfterSeq, int Limit)> ReadRequests { get; } = [];
    public List<string> WokenAgentIds { get; } = [];
    public List<string> SuspendedAgentIds { get; } = [];
    public List<string> RemovedParticipantIds { get; } = [];

    public bool YieldToThreadPool { get; set; }
    public string? NextRemovalNotice { get; set; }
    public Func<CancellationToken, Task<IReadOnlyList<AgentProfile>>>? OnListAgentsAsync { get; set; }
    public Func<string, long, int, CancellationToken, Task<IReadOnlyList<RoomMessage>>>? OnReadRoomMessagesAsync { get; set; }

    public ValueTask PushChangeAsync(RemoteMeshChange change)
        => _changes.Writer.WriteAsync(change, TestContext.Current.CancellationToken);

    public IReadOnlyList<RoomMessage> ReadPaged(string roomId, long afterSeq, int limit)
    {
        if (!MessagesByRoom.TryGetValue(roomId, out var list))
            return [];
        return [.. list.Where(m => m.Seq > afterSeq).OrderBy(m => m.Seq).Take(limit)];
    }

    private async Task<T> MaybeYieldAsync<T>(Func<T> valueFactory, CancellationToken ct)
    {
        if (YieldToThreadPool)
            return await Task.Run(valueFactory, ct).ConfigureAwait(false);
        return valueFactory();
    }

    public async Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(CancellationToken cancellationToken = default)
    {
        if (OnListAgentsAsync is not null)
            return await OnListAgentsAsync(cancellationToken).ConfigureAwait(false);
        return await MaybeYieldAsync<IReadOnlyList<AgentProfile>>(() => [.. Agents], cancellationToken).ConfigureAwait(false);
    }

    public Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, CancellationToken cancellationToken = default)
        => MaybeYieldAsync(() =>
        {
            var created = FakeWorkspaceEntities.Agent($"agent-{Agents.Count + 1}", request.Name);
            Agents.Add(created);
            return created;
        }, cancellationToken);

    public Task<AgentProfile> WakeAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        WokenAgentIds.Add(agentId);
        var existing = Agents.First(a => a.AgentId.Value == agentId) with { State = AgentLifecycleState.Idle };
        return Task.FromResult(existing);
    }

    public Task<bool> SuspendAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        SuspendedAgentIds.Add(agentId);
        return Task.FromResult(true);
    }

    public Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new AgentDeliveryResult("env-1", AgentDeliveryStatus.DeliveredLive, AgentId.Create(request.AgentId)));

    public Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(CancellationToken cancellationToken = default)
        => MaybeYieldAsync<IReadOnlyList<CollaborationRoom>>(() => [.. Rooms], cancellationToken);

    public Task<CollaborationRoom> CreateRoomAsync(string name, RoomPolicy? policy = null, string? spaceId = null, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var room = new CollaborationRoom(RoomId.Create($"room-{Rooms.Count + 1}"), name, "owner", policy ?? new RoomPolicy(), [], now, now, spaceId);
        Rooms.Add(room);
        return Task.FromResult(room);
    }

    public Task<CollaborationRoom> AddAgentToRoomAsync(string roomId, string agentId, string? displayName = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Rooms.First(r => r.Id.Value == roomId));

    public Task<CollaborationRoom> SetRoomParticipantRoleAsync(string roomId, string principalId, RoomRole role, string? displayName = null, CancellationToken cancellationToken = default)
        => Task.FromResult(Rooms.First(r => r.Id.Value == roomId));

    public Task<RemoteRoomParticipantRemoval> RemoveRoomParticipantAsync(string roomId, string principalId, CancellationToken cancellationToken = default)
    {
        RemovedParticipantIds.Add(principalId);
        var existing = Rooms.First(r => r.Id.Value == roomId);
        var remaining = existing.Participants.Where(p => !string.Equals(p.PrincipalId, principalId, StringComparison.Ordinal)).ToList();
        var updated = existing with { Participants = remaining };
        Rooms[Rooms.FindIndex(r => r.Id.Value == roomId)] = updated;
        return Task.FromResult(new RemoteRoomParticipantRemoval(
            updated,
            new RoomParticipantRemovalResult(
                remaining.Count != existing.Participants.Count,
                SpaceAccessStillActive: NextRemovalNotice is not null,
                RemainingRole: NextRemovalNotice is not null ? RoomRole.Collaborator : null,
                SpaceId: existing.SpaceId,
                Notice: NextRemovalNotice,
                RemainingParticipantCount: remaining.Count)));
    }

    public Task<RoomMessage> PostRoomMessageAsync(string roomId, string body, string? targetAgentId = null, string? replyToMessageId = null, CancellationToken cancellationToken = default)
    {
        if (!MessagesByRoom.TryGetValue(roomId, out var list))
        {
            list = [];
            MessagesByRoom[roomId] = list;
        }
        var nextSeq = list.Count == 0 ? 1 : list[^1].Seq + 1;
        var msg = FakeWorkspaceEntities.Message(roomId, nextSeq, body);
        list.Add(msg);
        return Task.FromResult(msg);
    }

    public async Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(string roomId, long afterSeq = 0, int limit = 100, CancellationToken cancellationToken = default)
    {
        ReadRequests.Add((roomId, afterSeq, limit));
        if (OnReadRoomMessagesAsync is not null)
            return await OnReadRoomMessagesAsync(roomId, afterSeq, limit, cancellationToken).ConfigureAwait(false);
        return await MaybeYieldAsync(() => ReadPaged(roomId, afterSeq, limit), cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken = default)
        => MaybeYieldAsync<IReadOnlyList<ChannelBinding>>(() => [.. BoundChannels], cancellationToken);

    public Task<ChannelBinding> BindChannelAsync(ChannelBinding binding, CancellationToken cancellationToken = default)
    {
        BoundChannels.Add(binding);
        return Task.FromResult(binding);
    }

    public Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken = default)
        => MaybeYieldAsync<IReadOnlyList<AutomationTriggerRule>>(() => [.. Triggers], cancellationToken);

    public async IAsyncEnumerable<RemoteMeshChange> MeshChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var change in _changes.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return change;
    }
}

internal sealed class StubWorkspaceHost(IWorkspaceMesh mesh) : IWorkspaceHost
{
    public HostHelloResponse Hello { get; } = new(
        true,
        1,
        "test",
        null,
        [
            MeshProtocol.CapabilityMesh,
            MeshProtocol.CapabilityRooms,
            MeshProtocol.CapabilityChannels,
        ]);

    public bool Supports(string capability) => Hello.Capabilities?.Contains(capability, StringComparer.Ordinal) == true;
    public T? GetCapability<T>() where T : class => mesh as T;
    public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);
    public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    public IWorkspaceAgents Agent => throw new NotSupportedException();
    public IWorkspaceFiles Files => throw new NotSupportedException();
    public IWorkspaceGit Git => throw new NotSupportedException();
    public IWorkspaceNotifications Notifications => throw new NotSupportedException();
    public IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
    public IWorkspacePlugins Plugins => throw new NotSupportedException();
    public IWorkspaceNetwork Network => throw new NotSupportedException();
    public IWorkspaceSoftware Software => throw new NotSupportedException();
    public IWorkspaceTerminals Pty => throw new NotSupportedException();
    public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
    public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
    public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => throw new NotSupportedException();
    public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => throw new NotSupportedException();
    public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

/** Entity factories for the in-memory mesh stubs. */
internal static class FakeWorkspaceEntities
{
    internal static AgentProfile Agent(string id, string name)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new AgentProfile(
            AgentId.Create(id), name, null, AgentBackendKind.Local, null, [],
            AgentLifecycleState.Suspended, null, null, null, null, null, now, now);
    }

    internal static CollaborationRoom Room(string id, string name)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new CollaborationRoom(RoomId.Create(id), name, "owner", new RoomPolicy(), [], now, now);
    }

    internal static RoomMessage Message(string roomId, long seq, string body)
        => new($"msg-{roomId}-{seq}", RoomId.Create(roomId), seq, "user", PrincipalKind.Human, "Owner", body, seq);
}
