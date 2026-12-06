using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace Dsh.Fabric.Runtime;

internal sealed class FabricMemberRecord
{
    public string EndpointId { get; set; } = string.Empty;
    public bool FilesRead { get; set; }
    public bool FilesWrite { get; set; }
    public bool Exec { get; set; }
    public bool Shell { get; set; }
    public bool Proxy { get; set; }
    public bool Process { get; set; }
    public bool Agent { get; set; }
    public bool Service { get; set; }
    public bool Revoked { get; set; }

    public bool HasCapability(string capability) => !Revoked && capability switch
    {
        "files_read" => FilesRead,
        "files_write" => FilesWrite,
        "exec" => Exec,
        "shell" => Shell,
        "proxy" => Proxy,
        "process" => Process,
        "agent" => Agent,
        "service" => Service,
        _ => false,
    };

    public JsonObject ToJson() => new()
    {
        ["endpoint_id"] = EndpointId,
        ["files_read"] = FilesRead,
        ["files_write"] = FilesWrite,
        ["exec"] = Exec,
        ["shell"] = Shell,
        ["proxy"] = Proxy,
        ["process"] = Process,
        ["agent"] = Agent,
        ["service"] = Service,
        ["revoked"] = Revoked,
    };

    public static FabricMemberRecord FromJson(JsonObject obj) => new()
    {
        EndpointId = obj["endpoint_id"]?.GetValue<string>() ?? string.Empty,
        FilesRead = obj["files_read"]?.GetValue<bool>() ?? false,
        FilesWrite = obj["files_write"]?.GetValue<bool>() ?? false,
        Exec = obj["exec"]?.GetValue<bool>() ?? false,
        Shell = obj["shell"]?.GetValue<bool>() ?? false,
        Proxy = obj["proxy"]?.GetValue<bool>() ?? false,
        Process = obj["process"]?.GetValue<bool>() ?? false,
        Agent = obj["agent"]?.GetValue<bool>() ?? false,
        Service = obj["service"]?.GetValue<bool>() ?? false,
        Revoked = obj["revoked"]?.GetValue<bool>() ?? false,
    };
}

internal sealed class FabricSpaceRecord
{
    public string SpaceId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string OwnerEndpointId { get; set; } = string.Empty;
    public ulong Generation { get; set; } = 1;
    public string ChainHash { get; set; } = string.Empty;
    public string PrevChainHash { get; set; } = string.Empty;
    public ulong RevokedCount { get; set; }
    public string OwnerSignature { get; set; } = string.Empty;
    public Dictionary<string, FabricMemberRecord> Members { get; set; } = new(StringComparer.Ordinal);

    public byte[] CanonicalSigningBytes()
    {
        using var stream = new MemoryStream();
        WriteLengthPrefixed(stream, "fabric-space-v1"u8);
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(SpaceId));
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(Name));
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(OwnerEndpointId));
        WriteUInt64(stream, Generation);
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(ChainHash));
        WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(PrevChainHash));
        WriteUInt64(stream, RevokedCount);

        var orderedMembers = Members.Values.OrderBy(member => member.EndpointId, StringComparer.Ordinal).ToList();
        WriteUInt64(stream, (ulong)orderedMembers.Count);
        foreach (var member in orderedMembers)
        {
            WriteLengthPrefixed(stream, Encoding.UTF8.GetBytes(member.EndpointId));
            var capabilities = (byte)(
                (member.FilesRead ? 1 : 0)
                | (member.FilesWrite ? 2 : 0)
                | (member.Exec ? 4 : 0)
                | (member.Shell ? 8 : 0)
                | (member.Proxy ? 16 : 0)
                | (member.Process ? 32 : 0)
                | (member.Agent ? 64 : 0)
                | (member.Service ? 128 : 0));
            stream.WriteByte(capabilities);
            stream.WriteByte(member.Revoked ? (byte)1 : (byte)0);
        }
        return stream.ToArray();
    }

    public bool HasValidOwnerSignature()
    {
        if (string.IsNullOrWhiteSpace(OwnerSignature) || string.IsNullOrWhiteSpace(ChainHash))
            return false;
        if (!FabricJson.IsHex(OwnerEndpointId, Ed25519.PublicKeySize))
            return false;
        try
        {
            var signature = FabricStateStore.Base64UrlDecode(OwnerSignature);
            return FabricIdentity.Verify(OwnerEndpointId, CanonicalSigningBytes(), signature);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public JsonObject ToSummaryJson() => new()
    {
        ["space_id"] = SpaceId,
        ["name"] = Name,
        ["owner_endpoint_id"] = OwnerEndpointId,
        ["member_count"] = Members.Values.Count(member => !member.Revoked),
        ["generation"] = Generation,
        ["chain_hash"] = ChainHash,
        ["revoked_count"] = RevokedCount,
    };

    public JsonObject ToDetailsJson() => new()
    {
        ["space_id"] = SpaceId,
        ["name"] = Name,
        ["owner_endpoint_id"] = OwnerEndpointId,
        ["generation"] = Generation,
        ["chain_hash"] = ChainHash,
        ["revoked_count"] = RevokedCount,
        ["members"] = new JsonArray([.. Members.Values.Where(m => !m.Revoked).OrderBy(m => m.EndpointId, StringComparer.Ordinal).Select(m => (JsonNode)m.ToJson())]),
    };

    public JsonObject ToPersistedJson() => new()
    {
        ["space_id"] = SpaceId,
        ["name"] = Name,
        ["owner_endpoint_id"] = OwnerEndpointId,
        ["generation"] = Generation,
        ["chain_hash"] = ChainHash,
        ["prev_chain_hash"] = PrevChainHash,
        ["revoked_count"] = RevokedCount,
        ["owner_signature"] = OwnerSignature,
        ["members"] = new JsonArray([.. Members.Values.Select(m => (JsonNode)m.ToJson())]),
    };

    public static FabricSpaceRecord FromJson(JsonObject obj)
    {
        var members = new Dictionary<string, FabricMemberRecord>(StringComparer.Ordinal);
        if (obj["members"] is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is JsonObject memberObj)
                {
                    var member = FabricMemberRecord.FromJson(memberObj);
                    members[member.EndpointId] = member;
                }
            }
        }
        return new FabricSpaceRecord
        {
            SpaceId = obj["space_id"]?.GetValue<string>() ?? string.Empty,
            Name = obj["name"]?.GetValue<string>() ?? string.Empty,
            OwnerEndpointId = obj["owner_endpoint_id"]?.GetValue<string>() ?? string.Empty,
            Generation = obj["generation"]?.GetValue<ulong>() ?? 1,
            ChainHash = obj["chain_hash"]?.GetValue<string>() ?? string.Empty,
            PrevChainHash = obj["prev_chain_hash"]?.GetValue<string>() ?? string.Empty,
            RevokedCount = obj["revoked_count"]?.GetValue<ulong>() ?? 0,
            OwnerSignature = obj["owner_signature"]?.GetValue<string>() ?? string.Empty,
            Members = members,
        };
    }

    private static void WriteLengthPrefixed(Stream stream, ReadOnlySpan<byte> bytes)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, bytes.Length);
        stream.Write(len);
        stream.Write(bytes);
    }

    private static void WriteUInt64(Stream stream, ulong value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, value);
        stream.Write(buffer);
    }
}

internal sealed class FabricInvitationRecord
{
    public string Nonce { get; set; } = string.Empty;
    public string SpaceId { get; set; } = string.Empty;
    public long ExpiresAtMs { get; set; }
    public string? RedeemedByEndpointId { get; set; }

    public JsonObject ToJson() => new()
    {
        ["nonce"] = Nonce,
        ["space_id"] = SpaceId,
        ["expires_at_ms"] = ExpiresAtMs,
        ["redeemed_by_endpoint_id"] = RedeemedByEndpointId,
    };

    public static FabricInvitationRecord FromJson(JsonObject obj) => new()
    {
        Nonce = obj["nonce"]?.GetValue<string>() ?? string.Empty,
        SpaceId = obj["space_id"]?.GetValue<string>() ?? string.Empty,
        ExpiresAtMs = obj["expires_at_ms"]?.GetValue<long>() ?? 0,
        RedeemedByEndpointId = obj["redeemed_by_endpoint_id"]?.GetValue<string>(),
    };
}

internal sealed class FabricExposureRecord
{
    public string SpaceId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string? Root { get; set; }
    public string? Path { get; set; }
    public string? Access { get; set; }
    public string? Host { get; set; }
    public int? PortStart { get; set; }
    public int? PortEnd { get; set; }
    public string? Agent { get; set; }
    public string? Service { get; set; }

    public bool MatchesSelector(FabricExposureRecord other)
        => SpaceId == other.SpaceId
           && Kind == other.Kind
           && string.Equals(Root, other.Root, StringComparison.Ordinal)
           && string.Equals(Host, other.Host, StringComparison.Ordinal)
           && PortStart == other.PortStart
           && PortEnd == other.PortEnd
           && string.Equals(Agent, other.Agent, StringComparison.Ordinal)
           && string.Equals(Service, other.Service, StringComparison.Ordinal);

    public JsonObject ToJson() => new()
    {
        ["space_id"] = SpaceId,
        ["kind"] = Kind,
        ["root"] = Root,
        ["path"] = Path,
        ["access"] = Access,
        ["host"] = Host,
        ["port_start"] = PortStart,
        ["port_end"] = PortEnd,
        ["agent"] = Agent,
        ["service"] = Service,
    };

    public static FabricExposureRecord FromJson(JsonObject obj) => new()
    {
        SpaceId = obj["space_id"]?.GetValue<string>() ?? string.Empty,
        Kind = obj["kind"]?.GetValue<string>() ?? string.Empty,
        Root = obj["root"]?.GetValue<string>(),
        Path = obj["path"]?.GetValue<string>(),
        Access = obj["access"]?.GetValue<string>(),
        Host = obj["host"]?.GetValue<string>(),
        PortStart = obj["port_start"]?.GetValue<int>(),
        PortEnd = obj["port_end"]?.GetValue<int>(),
        Agent = obj["agent"]?.GetValue<string>(),
        Service = obj["service"]?.GetValue<string>(),
    };
}

internal sealed record FabricEnvPair(string Name, string Value);

internal sealed class FabricAgentDefinition
{
    public string Agent { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Program { get; set; } = string.Empty;
    public List<string> Args { get; set; } = [];
    public string? Cwd { get; set; }
    public List<FabricEnvPair> Env { get; set; } = [];
    public List<string> Tools { get; set; } = [];
    public byte MaxTasks { get; set; } = 1;
    public bool Enabled { get; set; }

    public JsonObject ToPublicJson(JsonObject? instanceJson) => new()
    {
        ["agent"] = Agent,
        ["description"] = Description,
        ["program"] = Program,
        ["args"] = new JsonArray([.. Args.Select(a => (JsonNode)JsonValue.Create(a)!)]),
        ["cwd"] = Cwd,
        ["env_names"] = new JsonArray([.. Env.Select(e => (JsonNode)JsonValue.Create(e.Name)!)]),
        ["tools"] = new JsonArray([.. Tools.Select(t => (JsonNode)JsonValue.Create(t)!)]),
        ["max_tasks"] = MaxTasks,
        ["enabled"] = Enabled,
        ["elided"] = false,
        ["instance"] = instanceJson,
    };

    public JsonObject ToPersistedJson() => new()
    {
        ["agent"] = Agent,
        ["description"] = Description,
        ["program"] = Program,
        ["args"] = new JsonArray([.. Args.Select(a => (JsonNode)JsonValue.Create(a)!)]),
        ["cwd"] = Cwd,
        ["env"] = new JsonArray([.. Env.Select(e => (JsonNode)new JsonObject { ["name"] = e.Name, ["value"] = e.Value })]),
        ["tools"] = new JsonArray([.. Tools.Select(t => (JsonNode)JsonValue.Create(t)!)]),
        ["max_tasks"] = MaxTasks,
        ["enabled"] = Enabled,
    };

    public static FabricAgentDefinition FromJson(JsonObject obj) => new()
    {
        Agent = obj["agent"]?.GetValue<string>() ?? string.Empty,
        Description = obj["description"]?.GetValue<string>() ?? string.Empty,
        Program = obj["program"]?.GetValue<string>() ?? string.Empty,
        Args = obj["args"] is JsonArray args ? [.. args.Select(a => a!.GetValue<string>())] : [],
        Cwd = obj["cwd"]?.GetValue<string>(),
        Env = obj["env"] is JsonArray env
            ? [.. env.OfType<JsonObject>().Select(e => new FabricEnvPair(e["name"]!.GetValue<string>(), e["value"]!.GetValue<string>()))]
            : [],
        Tools = obj["tools"] is JsonArray tools ? [.. tools.Select(t => t!.GetValue<string>())] : [],
        MaxTasks = obj["max_tasks"]?.GetValue<byte>() ?? 1,
        Enabled = obj["enabled"]?.GetValue<bool>() ?? false,
    };
}

internal sealed class FabricHostedServiceDefinition
{
    public string Service { get; set; } = string.Empty;
    public JsonObject Manifest { get; set; } = new();
    public bool Enabled { get; set; }

    public JsonObject ToPersistedJson() => new()
    {
        ["service"] = Service,
        ["manifest"] = Manifest.DeepClone(),
        ["enabled"] = Enabled,
    };

    public static FabricHostedServiceDefinition FromJson(JsonObject obj) => new()
    {
        Service = obj["service"]?.GetValue<string>() ?? string.Empty,
        Manifest = obj["manifest"]?.DeepClone() as JsonObject ?? new JsonObject(),
        Enabled = obj["enabled"]?.GetValue<bool>() ?? false,
    };
}

internal sealed record FabricIdempotencyEntry(string DigestHex, string ResultType, JsonNode? Payload);

internal sealed record FabricControlRoundRecord(
    long TimestampMs,
    int PeerCount,
    string PeerEndpointId,
    string Outcome,
    string? Detail);
