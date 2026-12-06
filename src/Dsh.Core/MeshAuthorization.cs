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

/** Single source of truth for role, room, invite-scope, and capability authorization across Host, Collab, and Mesh. */
public static class MeshAuthorization
{
    public static AuthorizationDecision AuthorizeHostAction(
        RoomRole role,
        HostAction action,
        bool isInviteScoped,
        bool allowCollaboratorApprovals)
    {
        if (isInviteScoped && action is HostAction.Admin or HostAction.MutateSession or HostAction.HostRead)
            return new(false, $"invite-scoped role {role} is not authorized to perform this operation");

        var allowed = role switch
        {
            RoomRole.Owner => true,
            RoomRole.Approver => action != HostAction.Admin,
            RoomRole.Collaborator => action switch
            {
                HostAction.Read or HostAction.HostRead or HostAction.SendMessage or HostAction.MutateSession => true,
                HostAction.Approve => allowCollaboratorApprovals,
                _ => false,
            },
            _ => action is HostAction.Read or HostAction.HostRead,
        };
        return allowed
            ? new(true)
            : new(false, $"role {role} is not authorized to perform this operation");
    }

    public static bool CanPerformRoomAction(RoomRole role, RoomPolicy policy, string action) => role switch
    {
        RoomRole.Owner => action is RoomActions.Read or RoomActions.Post or RoomActions.PromptAgent or RoomActions.Approve or RoomActions.Invite or RoomActions.ManageMembers,
        RoomRole.Approver => action is RoomActions.Read or RoomActions.Post or RoomActions.PromptAgent or RoomActions.Approve,
        RoomRole.Collaborator => action switch
        {
            RoomActions.Read or RoomActions.Post => true,
            RoomActions.PromptAgent => policy.AllowCollaboratorPrompts,
            RoomActions.Approve => policy.AllowCollaboratorApprovals,
            _ => false,
        },
        RoomRole.Observer => action == RoomActions.Read && policy.AllowObserverRead,
        RoomRole.AgentParticipant => action is RoomActions.Read or RoomActions.Post,
        _ => false,
    };

    public static AuthorizationDecision CanAccessScopedRoom(RoomId? scopedRoomId, RoomId targetRoomId, bool isInviteScoped)
    {
        if (!isInviteScoped || scopedRoomId == targetRoomId)
            return new(true);
        return new(false, $"invite-scoped caller is not authorized to access room '{targetRoomId.Value}'");
    }

    public static AuthorizationDecision CanSendControlIntent(RoomRole role, bool isInviteScoped)
    {
        if (isInviteScoped)
            return new(false, "invite-scoped callers cannot send Control messages");
        return role == RoomRole.Owner
            ? new(true)
            : new(false, "only Owner principals can send Control messages");
    }

    public static bool IsAgentParticipant(CollaborationRoom? room, AgentId agentId)
        => room is not null && room.Participants.Any(p =>
            (p.Role == RoomRole.AgentParticipant || p.AgentId is not null)
            && (p.AgentId == agentId || string.Equals(p.PrincipalId, agentId.Value, StringComparison.Ordinal)));

    public static IReadOnlyList<string> FilterVisibleCapabilities(
        IReadOnlyList<string> allCapabilities,
        RoomRole role,
        bool isInviteScoped,
        bool allowCollaboratorApprovals,
        IReadOnlySet<string> inviteReadCapabilities)
    {
        if (!isInviteScoped)
            return allCapabilities;
        var canRead = AuthorizeHostAction(role, HostAction.Read, isInviteScoped: true, allowCollaboratorApprovals).Allowed;
        if (!canRead)
            return [];
        return [.. allCapabilities.Where(inviteReadCapabilities.Contains)];
    }
}
