using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Dsh.Core;
using Dsh.RemoteHost.Rpc;

namespace Dsh.RemoteHost;

/** Client implementation of the optional 0.5.0 Agent Mesh domain. */
public sealed class RemoteMeshClient : IWorkspaceMesh
{
    private const int MeshChangeBufferCapacity = 16;

    private readonly IMeshRpc _rpc;
    private readonly Lock _gate = new();
    private readonly HashSet<Channel<RemoteMeshChange>> _subscribers = [];
    private RemoteMeshChange? _latest;
    private bool _closed;
    private Exception? _closedError;

    internal RemoteMeshClient(RemoteHostClient host, IMeshRpc rpc) => _rpc = rpc;

    public Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(CancellationToken cancellationToken = default)
        => _rpc.ListAgentsAsync(cancellationToken);

    public Task<IReadOnlyList<AgentDiscoveryEntry>> DiscoverAgentsAsync(AgentDiscoveryQuery? query = null, CancellationToken cancellationToken = default)
        => _rpc.DiscoverAgentsAsync(query ?? new AgentDiscoveryQuery(), cancellationToken);

    public Task<AgentExecutionSnapshot> DispatchAgentAsync(RemoteMeshDispatchRequest request, CancellationToken cancellationToken = default)
        => _rpc.DispatchAgentAsync(request, cancellationToken);

    public Task<AgentOutputSnapshot> ReadAgentOutputAsync(RemoteMeshReadRequest request, CancellationToken cancellationToken = default)
        => _rpc.ReadAgentOutputAsync(request, cancellationToken);

    public Task<AgentExecutionSnapshot> WaitAgentAsync(RemoteMeshWaitRequest request, CancellationToken cancellationToken = default)
        => _rpc.WaitAgentAsync(request, cancellationToken);

    public Task<bool> CancelAgentAsync(string targetId, CancellationToken cancellationToken = default)
        => _rpc.CancelAgentAsync(new RemoteMeshAgentRef(targetId), cancellationToken);

    public Task<HostBoardSnapshot> ReadBoardAsync(HostBoardReadRequest? request = null, CancellationToken cancellationToken = default)
        => _rpc.ReadBoardAsync(request ?? new HostBoardReadRequest(), cancellationToken);

    public Task<HostBoardMessageInfo> PostBoardAsync(HostBoardPostRequest request, CancellationToken cancellationToken = default)
        => _rpc.PostBoardAsync(request, cancellationToken);

    public Task<IReadOnlyList<LanPeerBeacon>> ListLanPeersAsync(CancellationToken cancellationToken = default)
        => _rpc.ListLanPeersAsync(cancellationToken);

    public Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, CancellationToken cancellationToken = default)
        => _rpc.CreateAgentAsync(request, cancellationToken);

    public Task<AgentProfile> WakeAgentAsync(string agentId, CancellationToken cancellationToken = default)
        => _rpc.WakeAgentAsync(new RemoteMeshAgentRef(agentId), cancellationToken);

    public Task<bool> SuspendAgentAsync(string agentId, CancellationToken cancellationToken = default)
        => _rpc.SuspendAgentAsync(new RemoteMeshAgentRef(agentId), cancellationToken);

    public Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, CancellationToken cancellationToken = default)
        => _rpc.SendToAgentAsync(request, cancellationToken);

    public Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(CancellationToken cancellationToken = default)
        => _rpc.ListRoomsAsync(cancellationToken);

    public Task<CollaborationRoom> CreateRoomAsync(string name, RoomPolicy? policy = null, string? spaceId = null, CancellationToken cancellationToken = default)
        => _rpc.CreateRoomAsync(new RemoteRoomCreateRequest(name, policy, spaceId), cancellationToken);

    public Task<CollaborationRoom> AddAgentToRoomAsync(string roomId, string agentId, string? displayName = null, CancellationToken cancellationToken = default)
        => _rpc.AddAgentToRoomAsync(new RemoteRoomAddAgentRequest(roomId, agentId, displayName), cancellationToken);

    public Task<CollaborationRoom> SetRoomParticipantRoleAsync(string roomId, string principalId, RoomRole role, string? displayName = null, CancellationToken cancellationToken = default)
        => _rpc.SetRoomParticipantRoleAsync(new RemoteRoomSetRoleRequest(roomId, principalId, role, displayName), cancellationToken);

    public Task<RemoteRoomParticipantRemoval> RemoveRoomParticipantAsync(string roomId, string principalId, CancellationToken cancellationToken = default)
        => _rpc.RemoveRoomParticipantAsync(new RemoteRoomRemoveParticipantRequest(roomId, principalId), cancellationToken);

    public Task<RoomMessage> PostRoomMessageAsync(string roomId, string body, string? targetAgentId = null, string? replyToMessageId = null, CancellationToken cancellationToken = default)
        => _rpc.PostRoomMessageAsync(new RemoteRoomPostRequest(roomId, body, targetAgentId, replyToMessageId), cancellationToken);

    public Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(string roomId, long afterSeq = 0, int limit = 100, CancellationToken cancellationToken = default)
        => _rpc.ReadRoomMessagesAsync(new RemoteRoomMessagesRequest(roomId, afterSeq, limit), cancellationToken);

    public Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken = default)
        => _rpc.ListChannelsAsync(cancellationToken);

    public Task<ChannelBinding> BindChannelAsync(ChannelBinding binding, CancellationToken cancellationToken = default)
        => _rpc.BindChannelAsync(binding, cancellationToken);

    public Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken = default)
        => _rpc.ListTriggersAsync(cancellationToken);

    public async IAsyncEnumerable<RemoteMeshChange> MeshChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<RemoteMeshChange>(new BoundedChannelOptions(MeshChangeBufferCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        lock (_gate)
        {
            if (_latest is { } latest)
                channel.Writer.TryWrite(latest);
            if (_closed)
                channel.Writer.TryComplete(_closedError);
            else
                _subscribers.Add(channel);
        }
        try
        {
            await foreach (var change in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return change;
        }
        finally
        {
            lock (_gate)
                _subscribers.Remove(channel);
            channel.Writer.TryComplete();
        }
    }

    internal Task OnChangedAsync(RemoteMeshChange change)
    {
        lock (_gate)
        {
            if (_closed)
                return Task.CompletedTask;
            _latest = change;
            foreach (var subscriber in _subscribers)
                subscriber.Writer.TryWrite(change);
        }
        return Task.CompletedTask;
    }

    internal void OnClosed(Exception failure)
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            _closedError = failure;
            foreach (var subscriber in _subscribers)
                subscriber.Writer.TryComplete(failure);
        }
    }
}
