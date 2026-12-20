using System.Text.Json.Serialization;
using Dsh.Llm;

namespace Dsh.Core;

[JsonConverter(typeof(BrandJsonConverter<RoomId>))]
public readonly record struct RoomId(string Value) : IBrand<RoomId>
{
    public static RoomId Create(string value) => new(value);

    public static RoomId New() => new($"room-{Guid.NewGuid():N}");

    public override string ToString() => Value;
}

[JsonConverter(typeof(JsonStringEnumConverter<RoomRole>))]
public enum RoomRole
{
    Owner,
    Approver,
    Collaborator,
    Observer,
    AgentParticipant,
}

public static class RoomActions
{
    public const string Read = "read";
    public const string Post = "post";
    public const string PromptAgent = "prompt-agent";
    public const string Approve = "approve";
    public const string ManageMembers = "manage-members";
}

public sealed record RoomParticipant(
    string PrincipalId,
    PrincipalKind Kind,
    string DisplayName,
    RoomRole Role,
    long JoinedAt,
    string? MachineId = null,
    AgentId? AgentId = null);

public sealed record RoomPolicy(
    bool AllowCollaboratorPrompts = true,
    bool AllowCollaboratorApprovals = false,
    bool AllowObserverRead = true,
    bool RequireExplicitAgentMention = true);

public sealed record RoomMessage(
    string MessageId,
    RoomId RoomId,
    long Seq,
    string SenderPrincipalId,
    PrincipalKind SenderKind,
    string SenderDisplayName,
    string Body,
    long Timestamp,
    AgentId? TargetAgentId = null,
    string? ReplyToMessageId = null);

public sealed record CollaborationRoom(
    RoomId Id,
    string Name,
    string OwnerPrincipalId,
    RoomPolicy Policy,
    IReadOnlyList<RoomParticipant> Participants,
    long CreatedAt,
    long UpdatedAt,
    string? SpaceId = null);

public sealed record HostShareRoomMember(
    string NodeId,
    bool CanControlAgent,
    DateTimeOffset? ExpiresAtUtc = null);

public interface IHostShareRoomSpaceAuthority
{
    const string ServiceName = "hostShareRoomAuthority";

    bool IsSpaceKnown(string spaceId);
    HostShareRoomMember? ResolveSpaceMember(string spaceId, string nodeId);
}

public sealed record RoomParticipantRemovalResult(
    bool Removed,
    bool SpaceAccessStillActive = false,
    RoomRole? RemainingRole = null,
    string? SpaceId = null,
    string? Notice = null,
    int RemainingParticipantCount = 0);

public sealed record RoomPostResult(
    RoomMessage Message,
    string? DispatchStatus = null,
    string? DispatchError = null);

/** Host-only room catalog contract; plugins obtain principal-scoped views via ICollaborationRoomService. */
public interface IHostRoomCatalog
{
    const string ServiceName = "hostRoomCatalog";

    IReadOnlyList<CollaborationRoom> ListAll();
}

public interface ICollaborationRoomService
{
    const string ServiceName = "collabRooms";

    event Action<RoomId>? RoomChanged;

    Task<CollaborationRoom> CreateRoomAsync(
        string name,
        MessagePrincipal owner,
        RoomPolicy? policy = null,
        string? spaceId = null,
        CancellationToken cancellationToken = default);

    /** Trusted in-process host lookup only; tool and scoped callers must use principal-scoped methods. */
    CollaborationRoom? GetRoom(RoomId roomId);

    IReadOnlyList<CollaborationRoom> ListRoomsFor(string principalId);

    Task<CollaborationRoom> SetParticipantRoleAsync(
        RoomId roomId,
        MessagePrincipal actor,
        MessagePrincipal member,
        RoomRole role,
        CancellationToken cancellationToken = default);

    Task<RoomParticipantRemovalResult> RemoveParticipantAsync(
        RoomId roomId,
        MessagePrincipal actor,
        string principalId,
        CancellationToken cancellationToken = default);

    Task<CollaborationRoom> AddAgentAsync(
        RoomId roomId,
        MessagePrincipal actor,
        AgentId agentId,
        string? displayName = null,
        CancellationToken cancellationToken = default);

    Task<RoomPostResult> PostMessageAsync(
        RoomId roomId,
        MessagePrincipal sender,
        string body,
        AgentId? targetAgentId = null,
        string? replyToMessageId = null,
        CancellationToken cancellationToken = default,
        MessageTrustLevel? callerTrust = null);

    IReadOnlyList<RoomMessage> ReadMessagesFor(RoomId roomId, string principalId, long afterSeq = 0, int limit = 100);

    bool CanPerform(RoomId roomId, string principalId, string action);
}
