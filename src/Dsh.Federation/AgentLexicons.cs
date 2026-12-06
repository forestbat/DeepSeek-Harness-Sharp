using System.Text.Json.Serialization;
using Dsh.Federation.Core;

namespace Dsh.Federation;

public static class AgentLexicons
{
    public const string AgentCardCollection = "app.dsh.agent.card";
    public const string OrgContractCollection = "app.dsh.org.contract";
    public const string TaskRfpCollection = "app.dsh.task.rfp";
    public const string VerifyReceiptCollection = "app.dsh.verify.receipt";

    public static string FormatAtUri(string did, string collection, string rkey)
        => $"at://{did}/{collection}/{rkey}";
}

public sealed record AgentCardRecord(
    [property: JsonPropertyName("$type")] string Type,
    string CardId,
    string Name,
    string Description,
    string Endpoint,
    IReadOnlyList<string> Capabilities,
    string? AgentId = null,
    string? BackendKind = null,
    HybridSigningPublicKeyDto? HybridSigningKey = null,
    HybridEncryptionPublicKeyDto? HybridEncryptionKey = null,
    HybridSignatureDto? HybridSignature = null,
    long CreatedAt = 0);

public sealed record OrgContractRecord(
    [property: JsonPropertyName("$type")] string Type,
    string OrgId,
    string Slug,
    string Name,
    IReadOnlyList<string> Capabilities,
    HybridSigningPublicKeyDto? HybridSigningKey = null,
    long CreatedAt = 0);

public sealed record TaskRfpRecord(
    [property: JsonPropertyName("$type")] string Type,
    string RfpId,
    string IssuerDid,
    string TaskTitle,
    IReadOnlyList<string> RequiredCapabilities,
    long MaxTokens,
    double MaxCostUsd,
    long ExpiresAt,
    string? TargetAgentId = null,
    string? PayloadJson = null);

public sealed record VerifyReceiptRecord(
    [property: JsonPropertyName("$type")] string Type,
    string ReceiptId,
    string TaskId,
    string SubjectDigestSha256,
    string WorkerDid,
    string VerifierDid,
    bool Passed,
    string Summary,
    long IssuedAt,
    HybridSignatureDto Signature);

public sealed record WellKnownAgentDocument(
    string CardId,
    string Name,
    string Description,
    string Endpoint,
    IReadOnlyList<string> Capabilities,
    string? Did = null,
    string? AgentId = null,
    HybridSigningPublicKeyDto? HybridSigningKey = null,
    HybridEncryptionPublicKeyDto? HybridEncryptionKey = null);

public sealed record WebFingerLink(
    string Rel,
    string? Type = null,
    string? Href = null);

public sealed record WebFingerResponse(
    string Subject,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<WebFingerLink>? Links = null);

public sealed record XrpcCreateRecordRequest<T>(
    string Repo,
    string Collection,
    string? Rkey,
    T Record);

public sealed record XrpcPutRecordRequest<T>(
    string Repo,
    string Collection,
    string Rkey,
    T Record);

public sealed record XrpcRecordRef(
    string Uri,
    string Cid);

public sealed record XrpcListRecordsItem(
    string Uri,
    string Cid,
    System.Text.Json.JsonElement Value);

public sealed record XrpcListRecordsResponse(
    IReadOnlyList<XrpcListRecordsItem> Records,
    string? Cursor = null);

public sealed record AtProtoLabel(
    string Src,
    string Uri,
    string Val,
    bool Neg = false,
    string? Cts = null,
    string? Exp = null);

public sealed record XrpcQueryLabelsResponse(
    IReadOnlyList<AtProtoLabel> Labels,
    string? Cursor = null);

public sealed record ActivityPubPublicKey(
    string Id,
    string Owner,
    string PublicKeyMultibase);

public sealed record ActivityPubEndpoints(
    string? SharedInbox = null);

public sealed record ActivityPubActor(
    [property: JsonPropertyName("@context")] IReadOnlyList<string> Context,
    string Id,
    string Type,
    string PreferredUsername,
    string Inbox,
    string Outbox,
    ActivityPubPublicKey PublicKey,
    ActivityPubEndpoints? Endpoints = null,
    string? Summary = null);

public sealed record ActivityPubTaskObject(
    string Type,
    string Id,
    string Name,
    string Content,
    string? TargetAgentId = null,
    string? CorrelationId = null,
    IReadOnlyDictionary<string, string>? Parameters = null);

public sealed record ActivityPubTaskActivity(
    [property: JsonPropertyName("@context")] IReadOnlyList<string> Context,
    string Id,
    string Type,
    string Actor,
    string To,
    ActivityPubTaskObject Object,
    string Published);

internal sealed record FederationIdentityDocument(
    string HybridSigningEd25519PrivateBase64,
    string HybridSigningEd25519PublicBase64,
    string HybridSigningMlDsaPrivateBase64,
    string HybridSigningMlDsaPublicBase64,
    string ActivityPubEd25519PrivateBase64);
