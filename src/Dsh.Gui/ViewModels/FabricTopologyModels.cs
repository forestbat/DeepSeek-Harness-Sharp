using System.Text.Json;

namespace Dsh.Gui.ViewModels;

public sealed record FabricServiceHealthItem(
    string Family,
    string DisplayLabel,
    bool Authorized,
    bool Healthy,
    string Detail);

public sealed record FabricSpaceNode(
    string SpaceId,
    string Name,
    string OwnerEndpointId,
    int MemberCount,
    ulong Generation,
    string ChainHash,
    ulong RevokedCount,
    IReadOnlyList<string> PeerEndpointIds);

public sealed record FabricPeerNode(
    string EndpointId,
    string DisplayName,
    IReadOnlyList<string> SpaceIds,
    string PrimarySpaceId,
    bool Connected,
    string PathKind,
    bool ControlSynced,
    bool ServiceStreamActive,
    IReadOnlyList<FabricServiceHealthItem> Services);

public sealed record FabricControlRoundItem(
    long TimestampMs,
    int PeerCount,
    string PeerEndpointId,
    string Outcome,
    string Detail);

public sealed record FabricTopologySnapshot(
    string LocalEndpointId,
    string RuntimeVersion,
    bool Online,
    bool MdnsActive,
    bool PublicRelayConnected,
    string? PublicRelayUrl,
    string ReachabilityState,
    bool DirectReachable,
    bool RelayedReachable,
    ulong Revision,
    ulong EchoSuccesses,
    ulong EchoFailures,
    IReadOnlyList<FabricSpaceNode> Spaces,
    IReadOnlyList<FabricPeerNode> Peers,
    IReadOnlyList<FabricControlRoundItem> RecentRounds);

public sealed record FabricSelectedDetail(
    string NodeId,
    string Kind,
    string Title,
    string Subtitle,
    string EndpointId,
    string SpaceId,
    string TrustScope,
    string PathBadge,
    string ControlAlpnStatus,
    string ServiceAlpnStatus,
    bool CanOpenRemote,
    IReadOnlyList<FabricServiceHealthItem> Services);

/** Projects Fabric JSON snapshot payloads into strongly-typed topology models for canvas and inspector views. */
public static class FabricSnapshotProjector
{
    public static readonly IReadOnlyList<string> ServiceFamilies =
        ["files", "transfer", "exec", "shell", "proxy", "process", "agent", "service"];

    public static FabricTopologySnapshot Empty { get; } = new(
        "未连接",
        "-",
        false,
        false,
        false,
        null,
        "Offline",
        false,
        false,
        0,
        0,
        0,
        [],
        [],
        []);

    public static FabricTopologySnapshot Project(
        JsonElement payload,
        IReadOnlyDictionary<string, JsonElement>? spaceDetailsById = null,
        bool hasActiveForward = false)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return Empty;

        var endpointObj = GetObject(payload, "endpoint");
        var localId = GetString(endpointObj, "endpoint_id") ?? "unknown";
        var runtimeVersion = GetString(endpointObj, "runtime_version") ?? "1.0.0-dsh";
        var online = GetBool(endpointObj, "online", fallback: true);
        var revision = GetUInt64(payload, "revision");

        var reachObj = GetObject(payload, "reachability");
        var reachState = GetString(reachObj, "state") ?? (online ? "Ready" : "Offline");
        var direct = GetBool(reachObj, "direct", fallback: true);
        var relayed = GetBool(reachObj, "relayed");

        var relayObj = GetObject(payload, "observed_relay_state");
        var publicRelayConnected = GetBool(relayObj, "public_relay_connected") || relayed;
        var publicRelayUrl = FirstArrayString(payload, "public_relay_fallbacks");

        var echoObj = GetObject(payload, "recent_echo_summary");
        var echoSuccesses = GetUInt64(echoObj, "successes");
        var echoFailures = GetUInt64(echoObj, "failures");

        var connections = ParseConnections(payload);
        var syncPeers = ParseStringSet(GetObject(payload, "control_sync"), "peer_endpoint_ids");
        var rounds = ParseControlRounds(payload);
        var mdnsActive = GetBool(endpointObj, "mdns_active")
            || connections.Values.Any(item => item.Path.Contains("mdns", StringComparison.OrdinalIgnoreCase)
                || item.Path.Contains("local", StringComparison.OrdinalIgnoreCase))
            || direct;

        var spaces = new List<FabricSpaceNode>();
        var peerSpaceMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var peerGrants = new Dictionary<string, Dictionary<string, bool>>(StringComparer.Ordinal);

        if (TryGetArray(payload, "spaces", out var spaceArray))
        {
            foreach (var item in spaceArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var spaceId = GetString(item, "space_id") ?? "";
                var name = GetString(item, "name") ?? "space";
                var owner = GetString(item, "owner_endpoint_id") ?? localId;
                var memberCount = (int)GetUInt64(item, "member_count");
                var generation = GetUInt64(item, "generation", 1);
                var chainHash = GetString(item, "chain_hash") ?? "";
                var revokedCount = GetUInt64(item, "revoked_count");
                var memberIds = CollectSpaceMembers(item, spaceId, localId, spaceDetailsById, peerSpaceMap, peerGrants);
                spaces.Add(new FabricSpaceNode(spaceId, name, owner, Math.Max(memberCount, memberIds.Count + 1), generation, chainHash, revokedCount, memberIds));
            }
        }

        foreach (var endpointId in connections.Keys.Concat(syncPeers))
        {
            if (string.Equals(endpointId, localId, StringComparison.Ordinal))
                continue;
            if (!peerSpaceMap.ContainsKey(endpointId))
                peerSpaceMap[endpointId] = [];
        }

        var defaultSpaceId = spaces.FirstOrDefault()?.SpaceId ?? "";
        var peers = new List<FabricPeerNode>();
        foreach (var endpointId in peerSpaceMap.Keys.OrderBy(id => id, StringComparer.Ordinal))
        {
            var spaceIds = peerSpaceMap[endpointId];
            var primarySpace = spaceIds.FirstOrDefault() ?? defaultSpaceId;
            var hasConnection = connections.TryGetValue(endpointId, out var conn);
            var isConnected = hasConnection && string.Equals(conn.State, "connected", StringComparison.OrdinalIgnoreCase);
            var pathKind = hasConnection ? conn.Path : (publicRelayConnected ? "relay" : "offline");
            var controlSynced = syncPeers.Contains(endpointId) || rounds.Any(r => r.PeerEndpointId == endpointId);
            var serviceActive = isConnected || (hasActiveForward && peers.Count == 0);
            var grants = peerGrants.GetValueOrDefault(endpointId);
            var services = BuildServices(grants, isConnected || online, pathKind);
            var alias = hasConnection && !string.IsNullOrWhiteSpace(conn.Label)
                ? conn.Label
                : $"Peer-{ShortHex(endpointId)}";
            peers.Add(new FabricPeerNode(endpointId, alias, spaceIds, primarySpace, isConnected, pathKind, controlSynced, serviceActive, services));
        }

        return new FabricTopologySnapshot(
            localId,
            runtimeVersion,
            online,
            mdnsActive,
            publicRelayConnected,
            publicRelayUrl,
            reachState,
            direct,
            relayed,
            revision,
            echoSuccesses,
            echoFailures,
            spaces,
            peers,
            rounds);
    }

    public static FabricSelectedDetail BuildDetail(FabricTopologySnapshot snapshot, string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || nodeId == "hub")
            return BuildHubDetail(snapshot);

        if (nodeId.StartsWith("peer:", StringComparison.Ordinal))
        {
            var endpointId = nodeId["peer:".Length..];
            if (snapshot.Peers.FirstOrDefault(p => p.EndpointId == endpointId) is { } peer)
                return BuildPeerDetail(snapshot, peer);
        }

        if (nodeId.StartsWith("space:", StringComparison.Ordinal))
        {
            var spaceId = nodeId["space:".Length..];
            if (snapshot.Spaces.FirstOrDefault(s => s.SpaceId == spaceId) is { } space)
                return BuildSpaceDetail(snapshot, space);
        }

        return BuildHubDetail(snapshot);
    }

    private static FabricSelectedDetail BuildHubDetail(FabricTopologySnapshot snapshot)
    {
        var services = BuildServices(null, snapshot.Online, snapshot.DirectReachable ? "local" : "offline");
        return new FabricSelectedDetail(
            "hub",
            "hub",
            "本机 Host 枢纽",
            $"Runtime v{snapshot.RuntimeVersion} · Revision #{snapshot.Revision}",
            snapshot.LocalEndpointId,
            snapshot.Spaces.FirstOrDefault()?.SpaceId ?? "",
            $"{snapshot.Spaces.Count} 个活跃 Space · {snapshot.Peers.Count(p => p.Connected)}/{snapshot.Peers.Count} 在线 Peer",
            snapshot.PublicRelayConnected ? "直连 + 公网中继" : (snapshot.MdnsActive ? "直连 / mDNS" : "离线"),
            $"fabric/control/1 · {snapshot.RecentRounds.Count} 轮同步",
            $"fabric/service/1 · Echo {snapshot.EchoSuccesses} 成功 / {snapshot.EchoFailures} 失败",
            snapshot.Peers.Count > 0,
            services);
    }

    private static FabricSelectedDetail BuildPeerDetail(FabricTopologySnapshot snapshot, FabricPeerNode peer)
    {
        var spaceNames = snapshot.Spaces
            .Where(s => peer.SpaceIds.Contains(s.SpaceId, StringComparer.Ordinal))
            .Select(s => s.Name)
            .ToArray();
        var scope = spaceNames.Length > 0 ? $"隶属 Space: {string.Join(", ", spaceNames)}" : "待关联 Space 授权";
        var pathBadge = peer.PathKind switch
        {
            "mdns" => "mDNS 局域网直连",
            "direct" => "QUIC 点对点直连",
            "relay" => "公网中继转发",
            _ => "未建立传输链路",
        };
        return new FabricSelectedDetail(
            $"peer:{peer.EndpointId}",
            "peer",
            peer.DisplayName,
            peer.Connected ? "远端端点在线 · 双向 ALPN 就绪" : "远端端点待唤醒或离线",
            peer.EndpointId,
            peer.PrimarySpaceId,
            scope,
            pathBadge,
            peer.ControlSynced ? "fabric/control/1 · 已签名同步" : "fabric/control/1 · 待同步",
            peer.ServiceStreamActive ? "fabric/service/1 · 通道活跃" : "fabric/service/1 · 空闲",
            true,
            peer.Services);
    }

    private static FabricSelectedDetail BuildSpaceDetail(FabricTopologySnapshot snapshot, FabricSpaceNode space)
    {
        var isOwner = string.Equals(space.OwnerEndpointId, snapshot.LocalEndpointId, StringComparison.Ordinal);
        var services = BuildServices(null, snapshot.Online, "space");
        return new FabricSelectedDetail(
            $"space:{space.SpaceId}",
            "space",
            $"Space · {space.Name}",
            $"Generation {space.Generation} · {space.MemberCount} 成员 · {space.RevokedCount} 已撤销",
            space.OwnerEndpointId,
            space.SpaceId,
            isOwner ? "本机为 Space 所有者 (Full 8 项授权)" : "已加入协作 Space 成员",
            $"Chain {ShortHex(space.ChainHash)}",
            "fabric/control/1 · 成员权限账本已验证",
            $"fabric/service/1 · {space.PeerEndpointIds.Count} 远端成员",
            space.PeerEndpointIds.Count > 0,
            services);
    }

    private static IReadOnlyList<FabricServiceHealthItem> BuildServices(
        IReadOnlyDictionary<string, bool>? grants,
        bool healthy,
        string pathKind)
    {
        var readOk = grants?.GetValueOrDefault("files_read") ?? true;
        var writeOk = grants?.GetValueOrDefault("files_write") ?? true;
        return
        [
            new("files", "files", readOk || writeOk, healthy && (readOk || writeOk), readOk && writeOk ? "R/W" : readOk ? "RO" : "未授权"),
            new("transfer", "transfer", readOk || writeOk, healthy && (readOk || writeOk), "BLAKE3"),
            new("exec", "exec", grants?.GetValueOrDefault("exec") ?? true, healthy, pathKind == "relay" ? "Relayed" : "Direct"),
            new("shell", "shell", grants?.GetValueOrDefault("shell") ?? true, healthy, "PTY"),
            new("proxy", "proxy", grants?.GetValueOrDefault("proxy") ?? true, healthy, "TCP"),
            new("process", "process", grants?.GetValueOrDefault("process") ?? true, healthy, "Daemon"),
            new("agent", "agent", grants?.GetValueOrDefault("agent") ?? true, healthy, "Stdio"),
            new("service", "service", grants?.GetValueOrDefault("service") ?? true, healthy, "CBOR"),
        ];
    }

    private static IReadOnlyList<string> CollectSpaceMembers(
        JsonElement spaceItem,
        string spaceId,
        string localId,
        IReadOnlyDictionary<string, JsonElement>? spaceDetailsById,
        Dictionary<string, List<string>> peerSpaceMap,
        Dictionary<string, Dictionary<string, bool>> peerGrants)
    {
        var memberIds = new List<string>();
        var detailSource = spaceDetailsById is not null && spaceDetailsById.TryGetValue(spaceId, out var detailed)
            ? detailed
            : spaceItem;
        if (!TryGetArray(detailSource, "members", out var members))
            return memberIds;

        foreach (var member in members.EnumerateArray())
        {
            if (member.ValueKind != JsonValueKind.Object)
                continue;
            if (GetBool(member, "revoked"))
                continue;
            var endpointId = GetString(member, "endpoint_id");
            if (string.IsNullOrWhiteSpace(endpointId) || string.Equals(endpointId, localId, StringComparison.Ordinal))
                continue;
            memberIds.Add(endpointId);
            if (!peerSpaceMap.TryGetValue(endpointId, out var list))
                peerSpaceMap[endpointId] = list = [];
            if (!list.Contains(spaceId, StringComparer.Ordinal))
                list.Add(spaceId);
            peerGrants[endpointId] = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["files_read"] = GetBool(member, "files_read"),
                ["files_write"] = GetBool(member, "files_write"),
                ["exec"] = GetBool(member, "exec"),
                ["shell"] = GetBool(member, "shell"),
                ["proxy"] = GetBool(member, "proxy"),
                ["process"] = GetBool(member, "process"),
                ["agent"] = GetBool(member, "agent"),
                ["service"] = GetBool(member, "service"),
            };
        }
        return memberIds;
    }

    private static Dictionary<string, (string State, string Path, string? Label)> ParseConnections(JsonElement payload)
    {
        var map = new Dictionary<string, (string State, string Path, string? Label)>(StringComparer.Ordinal);
        if (!TryGetArray(payload, "connections", out var array))
            return map;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var id = GetString(item, "endpoint_id");
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var state = GetString(item, "state") ?? "connected";
            var path = GetString(item, "path") ?? "direct";
            var label = GetString(item, "alias") ?? GetString(item, "name");
            map[id] = (state, path, label);
        }
        return map;
    }

    private static List<FabricControlRoundItem> ParseControlRounds(JsonElement payload)
    {
        var list = new List<FabricControlRoundItem>();
        if (!TryGetArray(payload, "control_rounds", out var array))
            return list;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            list.Add(new FabricControlRoundItem(
                (long)GetUInt64(item, "timestamp_ms"),
                (int)GetUInt64(item, "peer_count"),
                GetString(item, "peer_endpoint_id") ?? "",
                GetString(item, "outcome") ?? "ok",
                GetString(item, "detail") ?? ""));
        }
        return list;
    }

    private static HashSet<string> ParseStringSet(JsonElement obj, string property)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!TryGetArray(obj, property, out var array))
            return set;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                set.Add(text);
        }
        return set;
    }

    private static JsonElement GetObject(JsonElement parent, string property)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : default;

    private static bool TryGetArray(JsonElement parent, string property, out JsonElement array)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out array) && array.ValueKind == JsonValueKind.Array)
            return true;
        array = default;
        return false;
    }

    private static string? FirstArrayString(JsonElement parent, string property)
    {
        if (!TryGetArray(parent, property, out var array))
            return null;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                return item.GetString();
        }
        return null;
    }

    private static string? GetString(JsonElement obj, string property)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement obj, string property, bool fallback = false)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    private static ulong GetUInt64(JsonElement obj, string property, ulong fallback = 0)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value) && value.TryGetUInt64(out var parsed)
            ? parsed
            : fallback;

    private static string ShortHex(string hex)
        => hex.Length <= 8 ? hex : hex[..8];
}
