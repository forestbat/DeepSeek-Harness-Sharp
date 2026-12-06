using System.Text.Json.Serialization;
using Dsh.Core;
using Dsh.Federation.Core;

namespace Dsh.Federation;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentCardRecord))]
[JsonSerializable(typeof(OrgContractRecord))]
[JsonSerializable(typeof(TaskRfpRecord))]
[JsonSerializable(typeof(VerifyReceiptRecord))]
[JsonSerializable(typeof(WellKnownAgentDocument))]
[JsonSerializable(typeof(WebFingerLink))]
[JsonSerializable(typeof(WebFingerResponse))]
[JsonSerializable(typeof(XrpcCreateRecordRequest<AgentCardRecord>))]
[JsonSerializable(typeof(XrpcCreateRecordRequest<OrgContractRecord>))]
[JsonSerializable(typeof(XrpcCreateRecordRequest<TaskRfpRecord>))]
[JsonSerializable(typeof(XrpcCreateRecordRequest<VerifyReceiptRecord>))]
[JsonSerializable(typeof(XrpcPutRecordRequest<AgentCardRecord>))]
[JsonSerializable(typeof(XrpcRecordRef))]
[JsonSerializable(typeof(XrpcListRecordsItem))]
[JsonSerializable(typeof(XrpcListRecordsResponse))]
[JsonSerializable(typeof(AtProtoLabel))]
[JsonSerializable(typeof(XrpcQueryLabelsResponse))]
[JsonSerializable(typeof(ActivityPubPublicKey))]
[JsonSerializable(typeof(ActivityPubEndpoints))]
[JsonSerializable(typeof(ActivityPubActor))]
[JsonSerializable(typeof(ActivityPubTaskObject))]
[JsonSerializable(typeof(ActivityPubTaskActivity))]
[JsonSerializable(typeof(FederationIdentityDocument))]
[JsonSerializable(typeof(DidDocument))]
[JsonSerializable(typeof(DidVerificationMethod))]
[JsonSerializable(typeof(DidServiceEndpoint))]
[JsonSerializable(typeof(HybridSigningPublicKeyDto))]
[JsonSerializable(typeof(HybridEncryptionPublicKeyDto))]
[JsonSerializable(typeof(HybridSignatureDto))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(AgentId))]
internal sealed partial class FederationPluginJsonContext : JsonSerializerContext
{
}
