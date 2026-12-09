using System.Text.Json.Serialization;
using PolyType;
using StreamJsonRpc;

namespace Dsh.RemoteHost
{
    /** Optional encrypted P2P host share wire contract; capability values are stable. */
    public static class HostShareProtocol
    {
        public const string Capability = "host.share";
        public const string MethodStatus = "host.share.status";
        public const string MethodEnable = "host.share.enable";
        public const string MethodDisable = "host.share.disable";
        public const string MethodSpaceCreate = "host.share.space.create";
        public const string MethodSpaceList = "host.share.space.list";
        public const string MethodInviteCreate = "host.share.invite.create";
        public const string MethodJoin = "host.share.join";
        public const string MethodPeerList = "host.share.peer.list";
        public const string MethodPeerRevoke = "host.share.peer.revoke";
        public const string MethodRevokeAll = "host.share.revoke.all";

        public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>([
            MethodStatus, MethodEnable, MethodDisable, MethodSpaceCreate, MethodSpaceList,
            MethodInviteCreate, MethodJoin, MethodPeerList, MethodPeerRevoke, MethodRevokeAll,
        ]);
    }

    public sealed record HostShareStatusDto(
        bool Enabled, string State, string NodeId, string ListenScope, IReadOnlyList<string> ListenAddresses,
        int SpaceCount, int PeerCount, int ActiveLeaseCount, string? Error = null, string? Remediation = null);

    public sealed record HostShareEnableRequest(string? ListenScope = null);
    public sealed record HostShareSpaceCreateRequest(string Name);
    public sealed record HostShareMemberDto(string NodeId, string Capabilities, IReadOnlyList<string> ExposedRoots, DateTimeOffset? ExpiresAtUtc = null);
    public sealed record HostShareSpaceDto(string SpaceId, string Name, string OwnerNodeId, long Generation, string ChainHash, IReadOnlyList<HostShareMemberDto> Members, string? PrevChainHash = null, string? OwnerSignature = null);
    public sealed record HostShareInviteRequest(string SpaceId, string? Capabilities = null, IReadOnlyList<string>? ExposedRoots = null, int? TtlSeconds = null, int MaxUses = 1, string? Endpoint = null);
    public sealed record HostShareInviteResult(string InviteId, string SpaceId, string InviteToken, DateTimeOffset ExpiresAtUtc);
    public sealed record HostShareJoinRequest(string InviteToken, string? DisplayName = null, string? Endpoint = null);
    public sealed record HostSharePeerDto(string NodeId, string? DisplayName, IReadOnlyList<string> SpaceIds, string Capabilities, DateTimeOffset? ExpiresAtUtc, DateTimeOffset LastSeenUtc, bool Connected);
    public sealed record HostShareRevokeRequest(string SpaceId, string PeerNodeId);
    public sealed record HostShareRevokeAllRequest(string? SpaceId = null);
    public sealed record HostShareRevokeResult(int RevokedSpaces, int CancelledLeases, int DisconnectedSessions);

    [JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(HostShareStatusDto))]
    [JsonSerializable(typeof(HostShareEnableRequest))]
    [JsonSerializable(typeof(HostShareSpaceCreateRequest))]
    [JsonSerializable(typeof(HostShareMemberDto))]
    [JsonSerializable(typeof(HostShareSpaceDto))]
    [JsonSerializable(typeof(IReadOnlyList<HostShareMemberDto>))]
    [JsonSerializable(typeof(IReadOnlyList<HostShareSpaceDto>))]
    [JsonSerializable(typeof(HostShareInviteRequest))]
    [JsonSerializable(typeof(HostShareInviteResult))]
    [JsonSerializable(typeof(HostShareJoinRequest))]
    [JsonSerializable(typeof(HostSharePeerDto))]
    [JsonSerializable(typeof(IReadOnlyList<HostSharePeerDto>))]
    [JsonSerializable(typeof(HostShareRevokeRequest))]
    [JsonSerializable(typeof(HostShareRevokeAllRequest))]
    [JsonSerializable(typeof(HostShareRevokeResult))]
    [JsonSerializable(typeof(IReadOnlyList<string>))]
    [JsonSerializable(typeof(DateTimeOffset))]
    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(bool))]
    [JsonSerializable(typeof(int))]
    [JsonSerializable(typeof(long))]
    public partial class HostShareProtocolJsonContext : JsonSerializerContext;
}

namespace Dsh.RemoteHost.Rpc
{
    /** Strongly-typed host share control RPC contract. */
    [JsonRpcContract, GenerateShape(IncludeMethods = MethodShapeFlags.PublicInstance)]
    public partial interface IHostShareRpc
    {
        [JsonRpcMethod(HostShareProtocol.MethodStatus)]
        Task<HostShareStatusDto> StatusAsync(CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodEnable)]
        Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest request, CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodDisable)]
        Task<HostShareStatusDto> DisableAsync(CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodSpaceCreate)]
        Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest request, CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodSpaceList)]
        Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodInviteCreate)]
        Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest request, CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodJoin)]
        Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodPeerList)]
        Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodPeerRevoke)]
        Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken = default);
        [JsonRpcMethod(HostShareProtocol.MethodRevokeAll)]
        Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken = default);
    }
}
