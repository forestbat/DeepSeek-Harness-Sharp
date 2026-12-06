using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsh.Transport.Pqc;

// JSON wire DTO for a hybrid encrypted envelope.
public sealed record HybridEncryptedEnvelopeDto(
    int Version,
    string Algorithm,
    string EphemeralX25519PublicKeyBase64,
    string MlKemCiphertextBase64,
    string NonceBase64,
    string TagBase64,
    string CiphertextBase64)
{
    public static HybridEncryptedEnvelopeDto FromEnvelope(HybridEncryptedEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new(
            envelope.Version,
            envelope.Algorithm,
            Convert.ToBase64String(envelope.EphemeralX25519PublicKey),
            Convert.ToBase64String(envelope.MlKemCiphertext),
            Convert.ToBase64String(envelope.Nonce),
            Convert.ToBase64String(envelope.Tag),
            Convert.ToBase64String(envelope.Ciphertext));
    }

    public HybridEncryptedEnvelope ToEnvelope()
    {
        ArgumentNullException.ThrowIfNull(Algorithm);
        ArgumentNullException.ThrowIfNull(EphemeralX25519PublicKeyBase64);
        ArgumentNullException.ThrowIfNull(MlKemCiphertextBase64);
        ArgumentNullException.ThrowIfNull(NonceBase64);
        ArgumentNullException.ThrowIfNull(TagBase64);
        ArgumentNullException.ThrowIfNull(CiphertextBase64);
        return new(
            Version,
            Algorithm,
            Convert.FromBase64String(EphemeralX25519PublicKeyBase64),
            Convert.FromBase64String(MlKemCiphertextBase64),
            Convert.FromBase64String(NonceBase64),
            Convert.FromBase64String(TagBase64),
            Convert.FromBase64String(CiphertextBase64));
    }
}

// JSON wire DTO for a hybrid dual signature.
public sealed record HybridSignatureDto(
    int Version,
    string Algorithm,
    string Ed25519SignatureBase64,
    string MlDsaSignatureBase64)
{
    public static HybridSignatureDto FromSignature(HybridSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        return new(
            signature.Version,
            signature.Algorithm,
            Convert.ToBase64String(signature.Ed25519Signature),
            Convert.ToBase64String(signature.MlDsaSignature));
    }

    public HybridSignature ToSignature()
    {
        ArgumentNullException.ThrowIfNull(Algorithm);
        ArgumentNullException.ThrowIfNull(Ed25519SignatureBase64);
        ArgumentNullException.ThrowIfNull(MlDsaSignatureBase64);
        return new(
            Version,
            Algorithm,
            Convert.FromBase64String(Ed25519SignatureBase64),
            Convert.FromBase64String(MlDsaSignatureBase64));
    }
}

// JSON wire DTO for a hybrid signing public key.
public sealed record HybridSigningPublicKeyDto(
    string Ed25519PublicKeyBase64,
    string MlDsaPublicKeyBase64)
{
    public static HybridSigningPublicKeyDto FromKey(HybridSigningPublicKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(
            Convert.ToBase64String(key.Ed25519PublicKey),
            Convert.ToBase64String(key.MlDsaPublicKey));
    }

    public HybridSigningPublicKey ToKey()
    {
        ArgumentNullException.ThrowIfNull(Ed25519PublicKeyBase64);
        ArgumentNullException.ThrowIfNull(MlDsaPublicKeyBase64);
        return new(
            Convert.FromBase64String(Ed25519PublicKeyBase64),
            Convert.FromBase64String(MlDsaPublicKeyBase64));
    }
}

// JSON wire DTO for a hybrid encryption public key.
public sealed record HybridEncryptionPublicKeyDto(
    string X25519PublicKeyBase64,
    string MlKemPublicKeyBase64)
{
    public static HybridEncryptionPublicKeyDto FromKey(HybridEncryptionPublicKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(
            Convert.ToBase64String(key.X25519PublicKey),
            Convert.ToBase64String(key.MlKemPublicKey));
    }

    public HybridEncryptionPublicKey ToKey()
    {
        ArgumentNullException.ThrowIfNull(X25519PublicKeyBase64);
        ArgumentNullException.ThrowIfNull(MlKemPublicKeyBase64);
        return new(
            Convert.FromBase64String(X25519PublicKeyBase64),
            Convert.FromBase64String(MlKemPublicKeyBase64));
    }
}

// Source-generated JSON serialization context for NativeAOT compatibility.
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HybridEncryptedEnvelopeDto))]
[JsonSerializable(typeof(HybridSignatureDto))]
[JsonSerializable(typeof(HybridSigningPublicKeyDto))]
[JsonSerializable(typeof(HybridEncryptionPublicKeyDto))]
internal sealed partial class HybridPqJsonContext : JsonSerializerContext
{
    public static HybridPqJsonContext Compact { get; } = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
