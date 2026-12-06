using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Dsh.Federation.Core;

/** Issues and verifies DID-bound Verifiable Credentials signed with HybridPqCrypto. */
public static class VerifiableCredentialService
{
    public static VerifiableCredential Issue(
        string issuerDid,
        string subjectDid,
        IReadOnlyList<string> credentialTypes,
        IReadOnlyDictionary<string, string> claims,
        HybridSigningKeyPair issuerKey,
        TimeSpan ttl,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuerDid);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectDid);
        ArgumentNullException.ThrowIfNull(credentialTypes);
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(issuerKey);

        var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAt = now + Math.Max(1, (long)ttl.TotalMilliseconds);
        var id = $"urn:uuid:{Guid.NewGuid()}";
        var payload = CanonicalCredentialBytes(id, issuerDid, subjectDid, credentialTypes, claims, now, expiresAt);
        var signature = HybridPqCrypto.Sign(issuerKey, payload);
        return new VerifiableCredential(
            id,
            issuerDid,
            subjectDid,
            credentialTypes,
            claims,
            now,
            expiresAt,
            HybridSignatureDto.FromSignature(signature));
    }

    public static CredentialVerificationResult Verify(
        VerifiableCredential credential,
        DidDocument issuerDidDocument,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(issuerDidDocument);

        if (!string.Equals(credential.IssuerDid, issuerDidDocument.Id, StringComparison.Ordinal))
            return new(false, $"Issuer DID '{credential.IssuerDid}' does not match DID document '{issuerDidDocument.Id}'.");

        var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
        if (credential.ExpiresAt > 0 && credential.ExpiresAt <= now)
            return new(false, "Verifiable credential has expired.");

        var signingKey = issuerDidDocument.VerificationMethod?
            .Select(method => method.HybridSigningKey)
            .FirstOrDefault(key => key is not null);
        if (signingKey is null)
            return new(false, $"DID document '{issuerDidDocument.Id}' contains no hybrid PQ verification method.");

        var payload = CanonicalCredentialBytes(
            credential.Id,
            credential.IssuerDid,
            credential.SubjectDid,
            credential.CredentialTypes,
            credential.Claims,
            credential.IssuedAt,
            credential.ExpiresAt);
        try
        {
            var valid = HybridPqCrypto.Verify(signingKey.ToKey(), payload, credential.Proof.ToSignature());
            return valid ? new(true) : new(false, "Verifiable credential hybrid PQ signature verification failed.");
        }
        catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException)
        {
            return new(false, "Malformed verifiable credential signature or verification key.");
        }
    }

    private static byte[] CanonicalCredentialBytes(
        string id,
        string issuerDid,
        string subjectDid,
        IReadOnlyList<string> types,
        IReadOnlyDictionary<string, string> claims,
        long issuedAt,
        long expiresAt)
    {
        using var stream = new MemoryStream();
        WriteField(stream, "dsh-vc-v1");
        WriteField(stream, id);
        WriteField(stream, issuerDid);
        WriteField(stream, subjectDid);
        WriteInt32(stream, types.Count);
        foreach (var type in types)
            WriteField(stream, type);
        var sortedClaims = claims.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
        WriteInt32(stream, sortedClaims.Count);
        foreach (var (key, value) in sortedClaims)
        {
            WriteField(stream, key);
            WriteField(stream, value);
        }
        WriteInt64(stream, issuedAt);
        WriteInt64(stream, expiresAt);
        return stream.ToArray();
    }

    private static void WriteField(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        stream.Write(buffer);
    }
}
