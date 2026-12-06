using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Dsh.Federation.Core;

namespace Dsh.Decentralized;

public static class NostrKinds
{
    public const int Metadata = 0;
    public const int Seal = 13;
    public const int PrivateDirectMessage = 14;
    public const int GiftWrap = 1059;
    public const int WotEndorsement = 30080;
    public const int WotRevocation = 30081;
    public const int AgentCard = 31990;
}

public sealed record NostrEvent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("pubkey")] string PubKey,
    [property: JsonPropertyName("created_at")] long CreatedAt,
    [property: JsonPropertyName("kind")] int Kind,
    [property: JsonPropertyName("tags")] IReadOnlyList<IReadOnlyList<string>> Tags,
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("sig")] string? Sig = null)
{
    private const int HexIdLength = 64;
    private const int HexSigLength = 128;

    public static NostrEvent CreateUnsigned(
        string pubKeyHex,
        long createdAt,
        int kind,
        IReadOnlyList<IReadOnlyList<string>> tags,
        string content)
    {
        var normalizedPubKey = NostrCrypto.ResolveHexPubKey(pubKeyHex);
        var id = ComputeId(normalizedPubKey, createdAt, kind, tags, content);
        return new NostrEvent(id, normalizedPubKey, createdAt, kind, tags, content, null);
    }

    public static NostrEvent CreateSigned(
        NostrKeyPair keys,
        long createdAt,
        int kind,
        IReadOnlyList<IReadOnlyList<string>> tags,
        string content,
        ReadOnlySpan<byte> auxRand32 = default)
    {
        var id = ComputeId(keys.PublicKeyHex, createdAt, kind, tags, content);
        var idBytes = Convert.FromHexString(id);
        var sig = NostrCrypto.SignBip340(keys.PrivateKey, idBytes, auxRand32);
        return new NostrEvent(id, keys.PublicKeyHex, createdAt, kind, tags, content, Convert.ToHexStringLower(sig));
    }

    public bool VerifySignature()
    {
        if (!IsLowerHex(Id, HexIdLength)
            || !IsLowerHex(PubKey, HexIdLength)
            || !IsLowerHex(Sig, HexSigLength)
            || !HasValidTagsAndContent())
        {
            return false;
        }
        var expectedId = ComputeId(PubKey, CreatedAt, Kind, Tags, Content);
        if (!string.Equals(Id, expectedId, StringComparison.Ordinal))
            return false;
        try
        {
            var pubBytes = Convert.FromHexString(PubKey);
            var idBytes = Convert.FromHexString(Id);
            var sigBytes = Convert.FromHexString(Sig!);
            return NostrCrypto.VerifyBip340(pubBytes, idBytes, sigBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public bool VerifyRumorId()
    {
        if (Sig is not null
            || !IsLowerHex(Id, HexIdLength)
            || !IsLowerHex(PubKey, HexIdLength)
            || !HasValidTagsAndContent())
        {
            return false;
        }
        var expectedId = ComputeId(PubKey, CreatedAt, Kind, Tags, Content);
        return string.Equals(Id, expectedId, StringComparison.Ordinal);
    }

    public static string ComputeId(
        string pubKeyHex,
        long createdAt,
        int kind,
        IReadOnlyList<IReadOnlyList<string>> tags,
        string content)
    {
        ArgumentNullException.ThrowIfNull(pubKeyHex);
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(content);

        var buffer = new ArrayBufferWriter<byte>(256);
        WriteUtf8(buffer, "[0,"u8);
        WriteNip01String(buffer, pubKeyHex.ToLowerInvariant());
        WriteByte(buffer, (byte)',');
        WriteUtf8(buffer, createdAt.ToString(CultureInfo.InvariantCulture));
        WriteByte(buffer, (byte)',');
        WriteUtf8(buffer, kind.ToString(CultureInfo.InvariantCulture));
        WriteUtf8(buffer, ",["u8);
        for (var i = 0; i < tags.Count; i++)
        {
            if (i > 0)
                WriteByte(buffer, (byte)',');
            var tag = tags[i] ?? throw new ArgumentException("Tag entries cannot be null.", nameof(tags));
            WriteByte(buffer, (byte)'[');
            for (var j = 0; j < tag.Count; j++)
            {
                if (j > 0)
                    WriteByte(buffer, (byte)',');
                WriteNip01String(buffer, tag[j] ?? throw new ArgumentException("Tag items cannot be null.", nameof(tags)));
            }
            WriteByte(buffer, (byte)']');
        }
        WriteUtf8(buffer, "],"u8);
        WriteNip01String(buffer, content);
        WriteByte(buffer, (byte)']');
        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    private bool HasValidTagsAndContent()
    {
        if (Tags is null || Content is null)
            return false;
        foreach (var tag in Tags)
        {
            if (tag is null)
                return false;
            foreach (var item in tag)
            {
                if (item is null)
                    return false;
            }
        }
        return true;
    }

    private static bool IsLowerHex(string? value, int expectedLength)
    {
        if (value is null || value.Length != expectedLength)
            return false;
        foreach (var c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
        return true;
    }

    private static void WriteNip01String(ArrayBufferWriter<byte> buffer, string value)
    {
        WriteByte(buffer, (byte)'"');
        foreach (var rune in value.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case '"':
                    WriteUtf8(buffer, "\\\""u8);
                    break;
                case '\\':
                    WriteUtf8(buffer, "\\\\"u8);
                    break;
                case '\b':
                    WriteUtf8(buffer, "\\b"u8);
                    break;
                case '\f':
                    WriteUtf8(buffer, "\\f"u8);
                    break;
                case '\n':
                    WriteUtf8(buffer, "\\n"u8);
                    break;
                case '\r':
                    WriteUtf8(buffer, "\\r"u8);
                    break;
                case '\t':
                    WriteUtf8(buffer, "\\t"u8);
                    break;
                case < 0x20:
                    WriteUtf8(buffer, $"\\u{rune.Value:x4}");
                    break;
                default:
                    var utf8Span = buffer.GetSpan(4);
                    var written = rune.EncodeToUtf8(utf8Span);
                    buffer.Advance(written);
                    break;
            }
        }
        WriteByte(buffer, (byte)'"');
    }

    private static void WriteByte(ArrayBufferWriter<byte> buffer, byte value)
    {
        var span = buffer.GetSpan(1);
        span[0] = value;
        buffer.Advance(1);
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> utf8)
    {
        var span = buffer.GetSpan(utf8.Length);
        utf8.CopyTo(span);
        buffer.Advance(utf8.Length);
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> buffer, string ascii)
    {
        var count = Encoding.UTF8.GetByteCount(ascii);
        var span = buffer.GetSpan(count);
        Encoding.UTF8.GetBytes(ascii, span);
        buffer.Advance(count);
    }
}

public sealed record NostrFilter(
    [property: JsonPropertyName("ids")] IReadOnlyList<string>? Ids = null,
    [property: JsonPropertyName("authors")] IReadOnlyList<string>? Authors = null,
    [property: JsonPropertyName("kinds")] IReadOnlyList<int>? Kinds = null,
    [property: JsonPropertyName("#p")] IReadOnlyList<string>? ReferencedPubKeys = null,
    [property: JsonPropertyName("#d")] IReadOnlyList<string>? DTags = null,
    [property: JsonPropertyName("since")] long? Since = null,
    [property: JsonPropertyName("until")] long? Until = null,
    [property: JsonPropertyName("limit")] int? Limit = null);

public sealed record NostrAgentCardPayload(
    string CardId,
    string Name,
    string Description,
    string Endpoint,
    IReadOnlyList<string> Capabilities,
    string? AgentId = null,
    string? BackendKind = null,
    HybridSigningPublicKeyDto? HybridSigningKey = null,
    HybridEncryptionPublicKeyDto? HybridEncryptionKey = null,
    HybridSignatureDto? HybridSignature = null);

public sealed record NostrWotEndorsementPayload(
    string EndorsementId,
    string SubjectPubKey,
    int TrustLevel,
    string Scope,
    long IssuedAt,
    long ExpiresAt,
    HybridSigningPublicKeyDto? IssuerHybridKey = null,
    HybridSignatureDto? HybridSignature = null,
    string? Note = null);

public sealed record NostrWotRevocationPayload(
    string RevocationId,
    string TargetPubKey,
    string Reason,
    long RevokedAt,
    HybridSigningPublicKeyDto? IssuerHybridKey = null,
    HybridSignatureDto? HybridSignature = null);

public sealed record NostrDirectMessagePayload(
    string MessageType,
    string Body,
    string? TargetAgentId = null,
    string? ThreadId = null,
    string? FabricInviteEnvelopeJson = null,
    string? CorrelationId = null);

internal sealed record DecentralizedIdentityDocument(
    string NostrPrivateKeyHex,
    string NostrPublicKeyHex,
    string HybridSigningEd25519PrivateBase64,
    string HybridSigningEd25519PublicBase64,
    string HybridSigningMlDsaPrivateBase64,
    string HybridSigningMlDsaPublicBase64,
    string HybridEncryptionX25519PrivateBase64,
    string HybridEncryptionX25519PublicBase64,
    string HybridEncryptionMlKemPrivateBase64,
    string HybridEncryptionMlKemPublicBase64);
