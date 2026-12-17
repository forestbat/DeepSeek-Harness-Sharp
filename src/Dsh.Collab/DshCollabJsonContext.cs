using System.Text.Json.Serialization;
using Dsh.Core;

namespace Dsh.Collab;

internal sealed record CollabRoomEntry(
    CollaborationRoom Room,
    long NextSeq);

internal sealed record CollabRoomsDocument(
    List<CollabRoomEntry> Rooms);

internal sealed record CollabRoomMessagesDocument(
    RoomId RoomId,
    List<RoomMessage> Messages);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CollabRoomEntry))]
[JsonSerializable(typeof(CollabRoomsDocument))]
[JsonSerializable(typeof(CollabRoomMessagesDocument))]
[JsonSerializable(typeof(CollaborationRoom))]
[JsonSerializable(typeof(IReadOnlyList<CollaborationRoom>))]
[JsonSerializable(typeof(RoomParticipant))]
[JsonSerializable(typeof(IReadOnlyList<RoomParticipant>))]
[JsonSerializable(typeof(RoomPolicy))]
[JsonSerializable(typeof(RoomMessage))]
[JsonSerializable(typeof(IReadOnlyList<RoomMessage>))]
[JsonSerializable(typeof(RoomRole))]
[JsonSerializable(typeof(PrincipalKind))]
[JsonSerializable(typeof(RoomId))]
[JsonSerializable(typeof(AgentId))]
internal sealed partial class DshCollabJsonContext : JsonSerializerContext
{
}
