using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dsh.Llm;

/** Shared PKCE S256, constant-time state comparison, and OAuth callback input parsing helpers. */
public static class OAuthPkce
{
    private const int VerifierBytes = 32;

    private const int StateBytes = 32;

    public static string NewVerifier() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(VerifierBytes));

    public static string NewState() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(StateBytes));

    public static string Challenge(string verifier)
        => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static bool FixedTimeEquals(string expected, string actual)
    {
        var left = Encoding.ASCII.GetBytes(expected);
        var right = Encoding.ASCII.GetBytes(actual);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    /**
     * Extracts a single non-empty query parameter value from a URL query string.
     * A repeated key returns null: ambiguous callback parameters (code/state/client_id)
     * must be rejected rather than silently taking the first occurrence.
     */
    public static string? TryGetSingleQueryParameter(string query, string name)
    {
        string? found = null;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
                continue;
            var key = Uri.UnescapeDataString(pair[..separator]);
            if (!string.Equals(key, name, StringComparison.Ordinal))
                continue;
            if (found is not null)
                return null;
            var value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            if (value.Length == 0)
                return null;
            found = value;
        }
        return found;
    }

    /** Parses full callback URLs, query strings, `code#state` pairs, or bare authorization codes. */
    public static (string? Code, string? State) ParseAuthorizationInput(string? input)
    {
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value))
            return (null, null);
        if (Uri.TryCreate(value, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps))
        {
            var code = TryGetSingleQueryParameter(url.Query, "code");
            var state = TryGetSingleQueryParameter(url.Query, "state");
            return (code, state);
        }
        if (value.Contains('#'))
        {
            var index = value.IndexOf('#');
            var code = value[..index].Trim();
            var state = value[(index + 1)..].Trim();
            return (code.Length > 0 ? code : null, state.Length > 0 ? state : null);
        }
        if (value.Contains("code=", StringComparison.Ordinal))
        {
            var code = TryGetSingleQueryParameter(value, "code");
            var state = TryGetSingleQueryParameter(value, "state");
            return (code, state);
        }
        return (value, null);
    }
}

/** Lightweight JWT payload reader for extracting non-security metadata claims without reflection. */
public static class OAuthJwt
{
    public const string OpenAiAuthClaim = "https://api.openai.com/auth";

    public const string ChatGptAccountIdClaim = "chatgpt_account_id";

    public static JsonElement? TryReadPayload(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt))
            return null;
        var parts = jwt.Split('.');
        if (parts.Length != 3 || parts[1].Length == 0)
            return null;
        try
        {
            var bytes = DecodeBase64Url(parts[1]);
            using var document = JsonDocument.Parse(bytes);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public static string? TryGetStringClaim(string? jwt, params string[] path)
    {
        var element = TryTraverse(jwt, path);
        return element is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    }

    public static long? TryGetLongClaim(string? jwt, params string[] path)
    {
        var element = TryTraverse(jwt, path);
        return element is { ValueKind: JsonValueKind.Number } num && num.TryGetInt64(out var value) ? value : null;
    }

    public static string? TryGetChatGptAccountId(string? jwt)
        => TryGetStringClaim(jwt, OpenAiAuthClaim, ChatGptAccountIdClaim);

    private static JsonElement? TryTraverse(string? jwt, params string[] path)
    {
        var current = TryReadPayload(jwt);
        if (current is null)
            return null;
        foreach (var segment in path)
        {
            if (current.Value.ValueKind != JsonValueKind.Object || !current.Value.TryGetProperty(segment, out var next))
                return null;
            current = next;
        }
        return current;
    }

    private static byte[] DecodeBase64Url(string segment)
    {
        var buffer = new byte[(segment.Length * 3 + 3) / 4];
        if (Base64Url.TryDecodeFromChars(segment, buffer, out var written))
            return buffer[..written];
        var padded = segment.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod > 0)
            padded = padded + new string('=', 4 - mod);
        return Convert.FromBase64String(padded);
    }
}

/** Persisted P-256 signing key pair metadata used to emit RFC 9449 DPoP proofs. */
public sealed record OAuthDpopKey(string KeyId, string PrivateKeyPkcs8Base64, string PublicJwkJson)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"KeyId = {KeyId}, PrivateKeyPkcs8Base64 = ***, PublicJwkJson = <{PublicJwkJson.Length} chars>");
        return true;
    }
}

/** Generates P-256 keys, RFC 7638 thumbprints, and RFC 9449 ES256 DPoP proof JWTs using raw R||S signatures. */
public static class OAuthDpop
{
    public static OAuthDpopKey CreateKey()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
        var x = Base64Url.EncodeToString(parameters.Q.X!);
        var y = Base64Url.EncodeToString(parameters.Q.Y!);
        var jwkBytes = SerializeCanonicalEcJwk(x, y);
        var keyId = Base64Url.EncodeToString(SHA256.HashData(jwkBytes));
        var privateKey = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey());
        return new OAuthDpopKey(keyId, privateKey, Encoding.UTF8.GetString(jwkBytes));
    }

    public static string CreateProof(
        OAuthDpopKey key,
        string httpMethod,
        string requestUrl,
        string? nonce = null,
        string? accessToken = null,
        DateTimeOffset? issuedAt = null,
        string? jti = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (string.IsNullOrWhiteSpace(httpMethod))
            throw new ArgumentException("HTTP method is required.", nameof(httpMethod));
        if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("Absolute request URL is required.", nameof(requestUrl));
        var htu = uri.GetLeftPart(UriPartial.Path);
        var headerJson = SerializeHeader(key.PublicJwkJson);
        var payloadJson = SerializePayload(
            jti ?? Guid.NewGuid().ToString("D"),
            httpMethod.ToUpperInvariant(),
            htu,
            (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds(),
            nonce,
            accessToken);
        var signingInput = $"{Base64Url.EncodeToString(headerJson)}.{Base64Url.EncodeToString(payloadJson)}";
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(key.PrivateKeyPkcs8Base64), out _);
        // RFC 7518 / RFC 9449 ES256 requires raw fixed-width 64-byte IEEE P1363 R||S signatures rather than ASN.1 DER.
        var signature = ecdsa.SignData(
            Encoding.ASCII.GetBytes(signingInput),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{signingInput}.{Base64Url.EncodeToString(signature)}";
    }

    private static byte[] SerializeCanonicalEcJwk(string x, string y)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("crv", "P-256");
            writer.WriteString("kty", "EC");
            writer.WriteString("x", x);
            writer.WriteString("y", y);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static byte[] SerializeHeader(string publicJwkJson)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("typ", "dpop+jwt");
            writer.WriteString("alg", "ES256");
            writer.WritePropertyName("jwk");
            writer.WriteRawValue(publicJwkJson);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static byte[] SerializePayload(
        string jti,
        string htm,
        string htu,
        long iat,
        string? nonce,
        string? accessToken)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("jti", jti);
            writer.WriteString("htm", htm);
            writer.WriteString("htu", htu);
            writer.WriteNumber("iat", iat);
            if (nonce is { Length: > 0 })
                writer.WriteString("nonce", nonce);
            if (accessToken is { Length: > 0 })
            {
                var hash = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
                writer.WriteString("ath", hash);
            }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }
}
