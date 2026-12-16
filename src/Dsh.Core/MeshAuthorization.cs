namespace Dsh.Core;

/** Logical host RPC authorization buckets shared across RemoteHostServer and domain guards. */
public enum HostAction
{
    Read,
    HostRead,
    SendMessage,
    MutateSession,
    Approve,
    Admin,
}

/** Result of an authorization decision with a diagnostic reason when denied. */
public readonly record struct AuthorizationDecision(bool Allowed, string? Reason = null);

/** Shared room/space/intent authorization helpers across Host, Collab, and Mesh. */
public static class MeshAuthorization
{
    public static AuthorizationDecision CanSendControlIntent(RoomRole? role, bool isScoped)
    {
        if (isScoped)
            return new(false, "scoped callers cannot send Control messages");
        return role == RoomRole.Owner
            ? new(true)
            : new(false, "only Owner principals can send Control messages");
    }

    public static bool IsRoomInSpace(CollaborationRoom? room, string? spaceId, bool isScoped)
        => !isScoped || (room is not null && !string.IsNullOrWhiteSpace(spaceId) && string.Equals(room.SpaceId, spaceId, StringComparison.Ordinal));

    public static bool IsAgentParticipant(CollaborationRoom? room, AgentId agentId)
        => room is not null && room.Participants.Any(p =>
            (p.Role == RoomRole.AgentParticipant || p.AgentId is not null)
            && (p.AgentId == agentId || string.Equals(p.PrincipalId, agentId.Value, StringComparison.Ordinal)));
}
