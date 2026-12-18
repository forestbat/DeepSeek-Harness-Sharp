using Dsh.Core;

namespace Dsh.RemoteHost.Share;

/** Adapts HostShareStore space membership and agent capabilities for collaboration room authorization. */
public sealed class HostShareRoomSpaceAuthority(Func<HostShareStore> storeAccessor, TimeProvider? clock = null) : IHostShareRoomSpaceAuthority
{
    public HostShareRoomSpaceAuthority(HostShareStore store, TimeProvider? clock = null) : this(() => store, clock) { }

    public HostShareRoomSpaceAuthority(HostShareControl control, TimeProvider? clock = null) : this(() => control.Store, clock) { }

    public bool IsSpaceKnown(string spaceId)
        => !string.IsNullOrWhiteSpace(spaceId) && storeAccessor().GetSpace(spaceId) is not null;

    public HostShareRoomMember? ResolveSpaceMember(string spaceId, string nodeId)
    {
        if (string.IsNullOrWhiteSpace(spaceId) || string.IsNullOrWhiteSpace(nodeId))
            return null;
        if (storeAccessor().GetAuthorizedMember(spaceId, nodeId, clock?.GetUtcNow()) is not { } member)
            return null;
        return new HostShareRoomMember(
            member.NodeId,
            (member.Capabilities & HostShareCapabilities.Agent) == HostShareCapabilities.Agent,
            member.ExpiresAtUtc);
    }
}
