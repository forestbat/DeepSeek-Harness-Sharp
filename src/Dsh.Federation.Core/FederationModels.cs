using System.Text.Json.Serialization;
using Dsh.Core;

namespace Dsh.Federation.Core;

[JsonConverter(typeof(JsonStringEnumConverter<TrustStage>))]
public enum TrustStage
{
    Untrusted,
    Probing,
    Trusted,
    Revoked,
}

[JsonConverter(typeof(JsonStringEnumConverter<TrustAdmissionMode>))]
public enum TrustAdmissionMode
{
    CaOnly,
    DirectOrCommonTrustWot,
}

[JsonConverter(typeof(JsonStringEnumConverter<ProtocolKind>))]
public enum ProtocolKind
{
    Nostr,
    DidWeb,
    DidPlc,
    ActivityPub,
    Fabric,
    A2a,
}

public sealed record PrincipalBinding(
    ProtocolKind Protocol,
    string ExternalPrincipalId,
    AgentId AgentId,
    string? CardId = null,
    long BoundAt = 0,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record HybridSignatureDto(
    int Version,
    string Algorithm,
    string Ed25519SignatureBase64,
    string MlDsaSignatureBase64)
{
    public static HybridSignatureDto FromSignature(HybridSignature signature)
        => new(
            signature.Version,
            signature.Algorithm,
            Convert.ToBase64String(signature.Ed25519Signature),
            Convert.ToBase64String(signature.MlDsaSignature));

    public HybridSignature ToSignature()
        => new(
            Version,
            Algorithm,
            Convert.FromBase64String(Ed25519SignatureBase64),
            Convert.FromBase64String(MlDsaSignatureBase64));
}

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
        => new(
            envelope.Version,
            envelope.Algorithm,
            Convert.ToBase64String(envelope.EphemeralX25519PublicKey),
            Convert.ToBase64String(envelope.MlKemCiphertext),
            Convert.ToBase64String(envelope.Nonce),
            Convert.ToBase64String(envelope.Tag),
            Convert.ToBase64String(envelope.Ciphertext));

    public HybridEncryptedEnvelope ToEnvelope()
        => new(
            Version,
            Algorithm,
            Convert.FromBase64String(EphemeralX25519PublicKeyBase64),
            Convert.FromBase64String(MlKemCiphertextBase64),
            Convert.FromBase64String(NonceBase64),
            Convert.FromBase64String(TagBase64),
            Convert.FromBase64String(CiphertextBase64));
}

public sealed record HybridSigningPublicKeyDto(
    string Ed25519PublicKeyBase64,
    string MlDsaPublicKeyBase64)
{
    public static HybridSigningPublicKeyDto FromKey(HybridSigningPublicKey key)
        => new(Convert.ToBase64String(key.Ed25519PublicKey), Convert.ToBase64String(key.MlDsaPublicKey));

    public HybridSigningPublicKey ToKey()
        => new(Convert.FromBase64String(Ed25519PublicKeyBase64), Convert.FromBase64String(MlDsaPublicKeyBase64));
}

public sealed record HybridEncryptionPublicKeyDto(
    string X25519PublicKeyBase64,
    string MlKemPublicKeyBase64)
{
    public static HybridEncryptionPublicKeyDto FromKey(HybridEncryptionPublicKey key)
        => new(Convert.ToBase64String(key.X25519PublicKey), Convert.ToBase64String(key.MlKemPublicKey));

    public HybridEncryptionPublicKey ToKey()
        => new(Convert.FromBase64String(X25519PublicKeyBase64), Convert.FromBase64String(MlKemPublicKeyBase64));
}

public sealed record TrustEndorsement(
    string EndorsementId,
    string IssuerPubKey,
    string SubjectPubKey,
    int TrustLevel,
    string Scope,
    long IssuedAt,
    long ExpiresAt,
    HybridSignatureDto? Signature = null,
    string? Note = null);

public sealed record TrustRevocation(
    string RevocationId,
    string IssuerPubKey,
    string TargetPubKey,
    string Reason,
    long RevokedAt,
    HybridSignatureDto? Signature = null);

public sealed record FederationPeerRecord(
    string PubKey,
    string? CardId,
    string? DisplayName,
    AgentId? AgentId,
    TrustStage Stage,
    AgentTrustPermissions Permissions,
    IReadOnlyList<string> Capabilities,
    int ProbeCount,
    int SuccessfulProbes,
    long LastSeenAt,
    long UpdatedAt,
    HybridSigningPublicKeyDto? SigningPublicKey = null,
    HybridEncryptionPublicKeyDto? EncryptionPublicKey = null,
    string? Note = null);

public sealed record TrustAdmissionDecision(
    bool Admitted,
    TrustStage Stage,
    string Reason,
    int Hops = 0,
    string? MatchedAnchor = null);

public sealed record InboundCheckResult(bool Accepted, string? RejectionReason = null);

public sealed record DidVerificationMethod(
    string Id,
    string Type,
    string Controller,
    string? PublicKeyMultibase = null,
    HybridSigningPublicKeyDto? HybridSigningKey = null);

public sealed record DidServiceEndpoint(
    string Id,
    string Type,
    string ServiceEndpoint);

public sealed record DidDocument(
    string Id,
    IReadOnlyList<string>? AlsoKnownAs = null,
    IReadOnlyList<DidVerificationMethod>? VerificationMethod = null,
    IReadOnlyList<DidServiceEndpoint>? Service = null);

public sealed record VerifiableCredential(
    string Id,
    string IssuerDid,
    string SubjectDid,
    IReadOnlyList<string> CredentialTypes,
    IReadOnlyDictionary<string, string> Claims,
    long IssuedAt,
    long ExpiresAt,
    HybridSignatureDto Proof);

public sealed record CredentialVerificationResult(
    bool Valid,
    string? FailureReason = null);

internal sealed record FederationTrustDocument(
    int Version,
    IReadOnlyList<FederationPeerRecord> Peers,
    IReadOnlyList<TrustEndorsement> Endorsements,
    IReadOnlyList<TrustRevocation> Revocations,
    IReadOnlyList<PrincipalBinding> Bindings);
