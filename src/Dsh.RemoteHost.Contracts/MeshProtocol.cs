using System.Text.Json.Serialization;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.RemoteHost;

public static class MeshProtocol
{
    public const string CapabilityMesh = "agents.mesh";
    public const string CapabilityDiscovery = "agents.discovery";
    public const string CapabilityRooms = "collab.rooms";
    public const string CapabilityChannels = "channels.ingress";

    public const string MethodAgentsList = "host.mesh.agents.list";
    public const string MethodAgentsDiscover = "host.mesh.agents.discover";
    public const string MethodAgentsDispatch = "host.mesh.agents.dispatch";
    public const string MethodAgentsRead = "host.mesh.agents.read";
    public const string MethodAgentsWait = "host.mesh.agents.wait";
    public const string MethodAgentsCancel = "host.mesh.agents.cancel";
    public const string MethodAgentsCreate = "host.mesh.agents.create";
    public const string MethodAgentsWake = "host.mesh.agents.wake";
    public const string MethodAgentsSuspend = "host.mesh.agents.suspend";
    public const string MethodAgentsSend = "host.mesh.agents.send";
    public const string MethodBoardRead = "host.mesh.board.read";
    public const string MethodBoardPost = "host.mesh.board.post";
    public const string MethodPeersLan = "host.mesh.peers.lan";

    public const string MethodRoomsList = "host.mesh.rooms.list";
    public const string MethodRoomsCreate = "host.mesh.rooms.create";
    public const string MethodRoomsAddAgent = "host.mesh.rooms.addAgent";
    public const string MethodRoomsSetRole = "host.mesh.rooms.setRole";
    public const string MethodRoomsRemoveParticipant = "host.mesh.rooms.removeParticipant";
    public const string MethodRoomsPost = "host.mesh.rooms.post";
    public const string MethodRoomsMessages = "host.mesh.rooms.messages";

    public const string MethodChannelsList = "host.mesh.channels.list";
    public const string MethodChannelsBind = "host.mesh.channels.bind";
    public const string MethodChannelsTriggers = "host.mesh.channels.triggers";

    public const string NotificationMeshChanged = "host.mesh.changed";

    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
    [
        MethodAgentsList,
        MethodAgentsDiscover,
        MethodAgentsDispatch,
        MethodAgentsRead,
        MethodAgentsWait,
        MethodAgentsCancel,
        MethodAgentsCreate,
        MethodAgentsWake,
        MethodAgentsSuspend,
        MethodAgentsSend,
        MethodBoardRead,
        MethodBoardPost,
        MethodPeersLan,
        MethodRoomsList,
        MethodRoomsCreate,
        MethodRoomsAddAgent,
        MethodRoomsSetRole,
        MethodRoomsRemoveParticipant,
        MethodRoomsPost,
        MethodRoomsMessages,
        MethodChannelsList,
        MethodChannelsBind,
        MethodChannelsTriggers,
    ]);
}

[JsonConverter(typeof(JsonStringEnumConverter<MeshChangeArea>))]
public enum MeshChangeArea
{
    Snapshot,
    Agents,
    Rooms,
    Channels,
}

public sealed record RemoteMeshAgentRef(string AgentId);

public sealed record RemoteMeshSendRequest(
    string AgentId,
    string Body,
    AgentMessageIntent Intent = AgentMessageIntent.Task,
    string? TargetSessionId = null,
    string? CorrelationId = null,
    string? IdempotencyKey = null,
    bool WakeIfSuspended = true);

public sealed record RemoteRoomCreateRequest(string Name, RoomPolicy? Policy = null, string? SpaceId = null);

public sealed record RemoteRoomAddAgentRequest(string RoomId, string AgentId, string? DisplayName = null);

public sealed record RemoteRoomSetRoleRequest(string RoomId, string PrincipalId, RoomRole Role, string? DisplayName = null);

public sealed record RemoteRoomRemoveParticipantRequest(string RoomId, string PrincipalId);

public sealed record RemoteRoomParticipantRemoval(CollaborationRoom Room, RoomParticipantRemovalResult Removal);

public sealed record RemoteRoomPostRequest(string RoomId, string Body, string? TargetAgentId = null, string? ReplyToMessageId = null);

public sealed record RemoteRoomMessagesRequest(string RoomId, long AfterSeq = 0, int Limit = 100);

public sealed record RemoteMeshSnapshot(
    IReadOnlyList<AgentProfile>? Agents = null,
    IReadOnlyList<CollaborationRoom>? Rooms = null,
    IReadOnlyList<ChannelBinding>? Channels = null,
    IReadOnlyList<AutomationTriggerRule>? Triggers = null,
    IReadOnlyList<string>? ChannelSecretRefs = null,
    IReadOnlyList<string>? ChannelAdapterKinds = null,
    IReadOnlyList<string>? ShareSpaceIds = null);

public sealed record RemoteMeshChange(MeshChangeArea Area, RemoteMeshSnapshot? Snapshot = null, string? EntityId = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(MeshChangeArea))]
[JsonSerializable(typeof(AgentId))]
[JsonSerializable(typeof(MessageId))]
[JsonSerializable(typeof(RoomId))]
[JsonSerializable(typeof(SessionId))]
[JsonSerializable(typeof(AgentLifecycleState))]
[JsonSerializable(typeof(AgentBackendKind))]
[JsonSerializable(typeof(AgentProfile))]
[JsonSerializable(typeof(IReadOnlyList<AgentProfile>))]
[JsonSerializable(typeof(AgentProfileRegistration))]
[JsonSerializable(typeof(AgentOptions))]
[JsonSerializable(typeof(PrincipalKind))]
[JsonSerializable(typeof(MessageTrustLevel))]
[JsonSerializable(typeof(AgentMessageIntent))]
[JsonSerializable(typeof(AgentDeliveryStatus))]
[JsonSerializable(typeof(AgentDeliveryResult))]
[JsonSerializable(typeof(RoomRole))]
[JsonSerializable(typeof(RoomParticipantRemovalResult))]
[JsonSerializable(typeof(RoomParticipant))]
[JsonSerializable(typeof(IReadOnlyList<RoomParticipant>))]
[JsonSerializable(typeof(RoomPolicy))]
[JsonSerializable(typeof(RoomMessage))]
[JsonSerializable(typeof(IReadOnlyList<RoomMessage>))]
[JsonSerializable(typeof(CollaborationRoom))]
[JsonSerializable(typeof(IReadOnlyList<CollaborationRoom>))]
[JsonSerializable(typeof(ChannelBinding))]
[JsonSerializable(typeof(IReadOnlyList<ChannelBinding>))]
[JsonSerializable(typeof(AutomationTriggerRule))]
[JsonSerializable(typeof(IReadOnlyList<AutomationTriggerRule>))]
[JsonSerializable(typeof(RemoteMeshAgentRef))]
[JsonSerializable(typeof(RemoteMeshSendRequest))]
[JsonSerializable(typeof(RemoteRoomCreateRequest))]
[JsonSerializable(typeof(RemoteRoomAddAgentRequest))]
[JsonSerializable(typeof(RemoteRoomSetRoleRequest))]
[JsonSerializable(typeof(RemoteRoomRemoveParticipantRequest))]
[JsonSerializable(typeof(RemoteRoomParticipantRemoval))]
[JsonSerializable(typeof(RemoteRoomPostRequest))]
[JsonSerializable(typeof(RemoteRoomMessagesRequest))]
[JsonSerializable(typeof(RemoteMeshSnapshot))]
[JsonSerializable(typeof(RemoteMeshChange))]
[JsonSerializable(typeof(AgentDiscoverySource))]
[JsonSerializable(typeof(AgentDiscoveryScope))]
[JsonSerializable(typeof(AgentDiscoveryQuery))]
[JsonSerializable(typeof(AgentDiscoveryEntry))]
[JsonSerializable(typeof(IReadOnlyList<AgentDiscoveryEntry>))]
[JsonSerializable(typeof(AgentOutputSnapshot))]
[JsonSerializable(typeof(LanPeerBeacon))]
[JsonSerializable(typeof(IReadOnlyList<LanPeerBeacon>))]
[JsonSerializable(typeof(HostBoardMessageInfo))]
[JsonSerializable(typeof(HostBoardClaimInfo))]
[JsonSerializable(typeof(HostBoardSnapshot))]
[JsonSerializable(typeof(HostBoardReadRequest))]
[JsonSerializable(typeof(HostBoardPostRequest))]
[JsonSerializable(typeof(RemoteMeshReadRequest))]
[JsonSerializable(typeof(RemoteMeshWaitRequest))]
[JsonSerializable(typeof(RemoteMeshDispatchRequest))]
[JsonSerializable(typeof(AgentExecutionSnapshot))]
[JsonSerializable(typeof(AgentExecutionOutcome))]
[JsonSerializable(typeof(IReadOnlyList<SessionId>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
public partial class MeshProtocolJsonContext : JsonSerializerContext;
