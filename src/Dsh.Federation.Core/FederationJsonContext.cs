using System.Text.Json.Serialization;
using Dsh.Core;

namespace Dsh.Federation.Core;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(TrustStage))]
[JsonSerializable(typeof(TrustAdmissionMode))]
[JsonSerializable(typeof(ProtocolKind))]
[JsonSerializable(typeof(PrincipalBinding))]
[JsonSerializable(typeof(HybridSignatureDto))]
[JsonSerializable(typeof(HybridEncryptedEnvelopeDto))]
[JsonSerializable(typeof(HybridSigningPublicKeyDto))]
[JsonSerializable(typeof(HybridEncryptionPublicKeyDto))]
[JsonSerializable(typeof(TrustEndorsement))]
[JsonSerializable(typeof(TrustRevocation))]
[JsonSerializable(typeof(FederationPeerRecord))]
[JsonSerializable(typeof(TrustAdmissionDecision))]
[JsonSerializable(typeof(InboundCheckResult))]
[JsonSerializable(typeof(DidVerificationMethod))]
[JsonSerializable(typeof(DidServiceEndpoint))]
[JsonSerializable(typeof(DidDocument))]
[JsonSerializable(typeof(VerifiableCredential))]
[JsonSerializable(typeof(CredentialVerificationResult))]
[JsonSerializable(typeof(FederationTrustDocument))]
[JsonSerializable(typeof(IReadOnlyList<FederationPeerRecord>))]
[JsonSerializable(typeof(IReadOnlyList<TrustEndorsement>))]
[JsonSerializable(typeof(IReadOnlyList<TrustRevocation>))]
[JsonSerializable(typeof(IReadOnlyList<PrincipalBinding>))]
[JsonSerializable(typeof(IReadOnlyList<DidVerificationMethod>))]
[JsonSerializable(typeof(IReadOnlyList<DidServiceEndpoint>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(AgentTrustPermissions))]
[JsonSerializable(typeof(AgentId))]
internal sealed partial class FederationJsonContext : JsonSerializerContext
{
}
