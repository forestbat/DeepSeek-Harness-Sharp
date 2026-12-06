using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsh.RemoteHost.Share;

[Flags]
public enum HostShareCapabilities
{
    None = 0,
    FilesRead = 1 << 0,
    FilesWrite = 1 << 1,
    Exec = 1 << 2,
    Shell = 1 << 3,
    Proxy = 1 << 4,
    Process = 1 << 5,
    Agent = 1 << 6,
    Service = 1 << 7,
    All = FilesRead | FilesWrite | Exec | Shell | Proxy | Process | Agent | Service,
}

public sealed record HostShareMember(string NodeId, HostShareCapabilities Capabilities, IReadOnlyList<string> ExposedRoots, DateTimeOffset? ExpiresAtUtc = null);

public sealed record HostShareSpace(
    string SpaceId, string Name, string OwnerNodeId, long Generation,
    string PrevChainHash, string ChainHash, IReadOnlyList<HostShareMember> Members, string OwnerSignature);

public sealed record HostShareInvitation(
    string InviteId, string SpaceId, string SecretHash, HostShareCapabilities Capabilities, IReadOnlyList<string> ExposedRoots,
    DateTimeOffset CreatedAtUtc, DateTimeOffset ExpiresAtUtc, int MaxUses, int UsedCount, DateTimeOffset? MemberExpiresAtUtc = null);

public sealed record HostShareInviteTokenPayload(string SpaceId, string InviteId, string Secret, string OwnerNodeId, string Endpoint);
public sealed record HostSharePeer(string NodeId, string? DisplayName, IReadOnlyList<string> SpaceIds, HostShareCapabilities Capabilities, DateTimeOffset? ExpiresAtUtc, DateTimeOffset AddedAtUtc, DateTimeOffset LastSeenUtc);
public sealed record HostShareStateSnapshot(IReadOnlyList<HostShareSpace> Spaces, IReadOnlyList<HostShareInvitation> Invitations, IReadOnlyList<HostSharePeer> Peers);

public sealed record HostShareControlFrame(
    string Kind, string RequestId, string? InviteId = null, string? SpaceId = null,
    string? Secret = null, string? DisplayName = null, HostShareSpace? Space = null, string? Error = null, long? TimestampMs = null);

public sealed record HostShareDiagnostics(
    bool Succeeded, string State, string NodeId, string ListenScope, IReadOnlyList<string> ListenAddresses, string? Error = null, string? Remediation = null);

public static class HostShareCapabilityParser
{
    private static readonly Dictionary<string, HostShareCapabilities> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["none"] = HostShareCapabilities.None,
        ["read"] = HostShareCapabilities.FilesRead, ["files-read"] = HostShareCapabilities.FilesRead, ["files_read"] = HostShareCapabilities.FilesRead, ["filesread"] = HostShareCapabilities.FilesRead,
        ["write"] = HostShareCapabilities.FilesWrite, ["files-write"] = HostShareCapabilities.FilesWrite, ["files_write"] = HostShareCapabilities.FilesWrite, ["fileswrite"] = HostShareCapabilities.FilesWrite,
        ["exec"] = HostShareCapabilities.Exec, ["shell"] = HostShareCapabilities.Shell, ["proxy"] = HostShareCapabilities.Proxy,
        ["process"] = HostShareCapabilities.Process, ["agent"] = HostShareCapabilities.Agent, ["service"] = HostShareCapabilities.Service, ["all"] = HostShareCapabilities.All,
    };

    public static HostShareCapabilities Parse(string? text, HostShareCapabilities fallback = HostShareCapabilities.FilesRead)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var result = HostShareCapabilities.None;
        foreach (var raw in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            result |= Map.TryGetValue(raw, out var cap) ? cap : throw new ArgumentException($"Unknown host share capability \"{raw}\".");
        return result;
    }
}

public static class HostShareSpaceSigner
{
    public static readonly string InitialPrevChainHash = new('0', 64);

    public static HostShareSpace SignSpace(HostShareIdentity owner, string spaceId, string name, long generation, string prevChainHash, IReadOnlyList<HostShareMember> members)
    {
        var normalized = NormalizeMembers(members);
        var chainHash = ComputeChainHash(spaceId, name, owner.NodeId, generation, prevChainHash, normalized);
        var unsigned = new HostShareSpace(spaceId, name, owner.NodeId, generation, prevChainHash, chainHash, normalized, "");
        return unsigned with { OwnerSignature = Convert.ToHexStringLower(owner.Sign(CanonicalSigningBytes(unsigned))) };
    }

    public static string ComputeChainHash(HostShareSpace s) => ComputeChainHash(s.SpaceId, s.Name, s.OwnerNodeId, s.Generation, s.PrevChainHash, s.Members);

    public static string ComputeChainHash(string spaceId, string name, string ownerNodeId, long generation, string prevChainHash, IReadOnlyList<HostShareMember> members)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendString(sha, "dsh-host-share-space-v1"); AppendString(sha, spaceId); AppendString(sha, name);
        AppendString(sha, ownerNodeId); AppendInt64(sha, generation); AppendString(sha, prevChainHash);
        var sorted = NormalizeMembers(members);
        AppendInt32(sha, sorted.Count);
        foreach (var member in sorted)
        {
            AppendString(sha, member.NodeId); AppendInt32(sha, (int)member.Capabilities);
            AppendInt32(sha, member.ExposedRoots.Count);
            foreach (var root in member.ExposedRoots) AppendString(sha, root);
            if (member.ExpiresAtUtc is { } exp) { sha.AppendData([1]); AppendInt64(sha, exp.ToUniversalTime().ToUnixTimeMilliseconds()); }
            else sha.AppendData([0]);
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static byte[] CanonicalSigningBytes(HostShareSpace space)
    {
        using var stream = new MemoryStream();
        WriteLengthPrefixed(stream, "dsh-host-share-space-sig-v1");
        WriteLengthPrefixed(stream, space.SpaceId);
        WriteLengthPrefixed(stream, space.OwnerNodeId);
        Span<byte> gen = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(gen, space.Generation);
        stream.Write(gen);
        WriteLengthPrefixed(stream, space.ChainHash);
        return stream.ToArray();
    }

    public static bool VerifySpace(HostShareSpace space)
    {
        if (string.IsNullOrWhiteSpace(space.SpaceId) || string.IsNullOrWhiteSpace(space.Name) || space.Generation < 1) return false;
        if (space.Generation == 1 && !string.Equals(space.PrevChainHash, InitialPrevChainHash, StringComparison.Ordinal)) return false;
        if (HostShareIdentity.TryDecodeNodeId(space.OwnerNodeId) is not { } ownerKey) return false;
        if (space.Members.Select(m => m.NodeId).Distinct(StringComparer.Ordinal).Count() != space.Members.Count) return false;
        if (space.Members.Any(m => HostShareIdentity.TryDecodeNodeId(m.NodeId) is null)) return false;
        var expectedHash = ComputeChainHash(space);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedHash), Encoding.ASCII.GetBytes(space.ChainHash))) return false;
        if (space.OwnerSignature.Length != Ed25519.SignatureSize * 2) return false;
        try { return HostShareIdentity.Verify(ownerKey, CanonicalSigningBytes(space), Convert.FromHexString(space.OwnerSignature)); }
        catch (FormatException) { return false; }
    }

    private static IReadOnlyList<HostShareMember> NormalizeMembers(IReadOnlyList<HostShareMember> members)
        => [.. members.Select(m => m with { ExposedRoots = [.. m.ExposedRoots.Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal)] }).OrderBy(m => m.NodeId, StringComparer.Ordinal)];

    private static void AppendString(IncrementalHash h, string v) { var b = Encoding.UTF8.GetBytes(v); AppendInt32(h, b.Length); h.AppendData(b); }
    private static void AppendInt32(IncrementalHash h, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); h.AppendData(b); }
    private static void AppendInt64(IncrementalHash h, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); h.AppendData(b); }
    private static void WriteLengthPrefixed(Stream s, string v) { var b = Encoding.UTF8.GetBytes(v); Span<byte> l = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(l, b.Length); s.Write(l); s.Write(b); }
}

public static class HostShareInviteTokens
{
    private const string Prefix = "dshshare1:";

    public static string Encode(HostShareInviteTokenPayload payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, HostShareJsonContext.Default.HostShareInviteTokenPayload);
        return $"{Prefix}{Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
    }

    public static HostShareInviteTokenPayload Decode(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("Invalid host share invite token prefix.");
        var encoded = token[Prefix.Length..].Replace('-', '+').Replace('_', '/');
        var padded = (encoded.Length % 4) switch { 2 => $"{encoded}==", 3 => $"{encoded}=", 0 => encoded, _ => throw new FormatException("Invalid invite token encoding.") };
        return JsonSerializer.Deserialize(Convert.FromBase64String(padded), HostShareJsonContext.Default.HostShareInviteTokenPayload)
            ?? throw new FormatException("Invite token payload is empty.");
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(HostShareStateSnapshot))]
[JsonSerializable(typeof(HostShareSpace))]
[JsonSerializable(typeof(HostShareMember))]
[JsonSerializable(typeof(HostShareInvitation))]
[JsonSerializable(typeof(HostSharePeer))]
[JsonSerializable(typeof(HostShareInviteTokenPayload))]
[JsonSerializable(typeof(HostShareControlFrame))]
[JsonSerializable(typeof(IReadOnlyList<HostShareSpace>))]
[JsonSerializable(typeof(IReadOnlyList<HostShareMember>))]
[JsonSerializable(typeof(IReadOnlyList<HostShareInvitation>))]
[JsonSerializable(typeof(IReadOnlyList<HostSharePeer>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
public partial class HostShareJsonContext : JsonSerializerContext;
