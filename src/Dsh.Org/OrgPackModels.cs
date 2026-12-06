using System.Text.Json.Serialization;
using Dsh.Core;
using Dsh.Federation.Core;

namespace Dsh.Org;

public sealed record PermissionScope(
    bool AllowRead = true,
    bool AllowWrite = false,
    bool AllowNetwork = false,
    bool AllowShell = false,
    IReadOnlyList<string>? AllowedPaths = null);

public sealed record RoleContract(
    string Slug,
    string Title,
    string CapabilitySummary,
    IReadOnlyList<string> AllowedSkills,
    IReadOnlyList<string> AllowedTools,
    PermissionScope MinimalPermissions,
    AgentId? BoundAgentId = null);

public sealed record SquadCard(
    string Slug,
    string Name,
    string CaptainRoleSlug,
    string CapabilitySummary,
    IReadOnlyList<string> MemberRoleSlugs,
    string? Description = null);

public sealed record ChainOfCommand(
    string RootRoleSlug,
    IReadOnlyDictionary<string, string> EscalatesTo)
{
    public string? ResolveParent(string roleSlug)
        => EscalatesTo.TryGetValue(roleSlug, out var parent) ? parent : null;
}

public sealed record OrgBudgetPolicy(
    long MaxTokens,
    double MaxCostUsd,
    long MaxDurationMs);

public sealed record StageDefinition(
    string StageId,
    string AssigneeRoleSlug,
    string Instructions,
    string? NextStage = null,
    string? ReworkStage = null,
    string? BlockedEscalationTarget = null,
    OrgBudgetPolicy? BudgetOverride = null,
    bool RequiresConfirmation = false);

public sealed record StageWorkflowTemplate(
    string TemplateId,
    string Name,
    string EntryStageId,
    IReadOnlyList<StageDefinition> Stages);

public sealed record OrgPack(
    string OrgId,
    string Slug,
    string Name,
    string Version,
    string? Description,
    IReadOnlyList<RoleContract> Roles,
    IReadOnlyList<SquadCard> Squads,
    IReadOnlyList<StageWorkflowTemplate> Workflows,
    ChainOfCommand ChainOfCommand,
    OrgBudgetPolicy? DefaultBudget = null)
{
    public RoleContract? FindRole(string slug)
        => Roles.FirstOrDefault(role => string.Equals(role.Slug, slug, StringComparison.Ordinal));

    public SquadCard? FindSquad(string slug)
        => Squads.FirstOrDefault(squad => string.Equals(squad.Slug, slug, StringComparison.Ordinal));

    public StageWorkflowTemplate? FindWorkflow(string templateId)
        => Workflows.FirstOrDefault(workflow => string.Equals(workflow.TemplateId, templateId, StringComparison.Ordinal));
}

[JsonConverter(typeof(JsonStringEnumConverter<SquadDispatchDecision>))]
public enum SquadDispatchDecision
{
    Dispatch,
    Rework,
    Review,
    Escalate,
    Complete,
}

public sealed record SquadEvaluation(
    string DecisionId,
    string SquadSlug,
    SquadDispatchDecision Decision,
    string TargetRoleSlug,
    string Rationale,
    IReadOnlyList<string>? RequiredArtifacts = null,
    string? ReworkReason = null,
    bool WakeTargetMember = true);

public sealed record GoalAncestryNode(
    string GoalId,
    string Title,
    string? ParentGoalId,
    string OrgSlug,
    int Depth);

public sealed record GoalAncestry(IReadOnlyList<GoalAncestryNode> Chain)
{
    public GoalAncestry Append(string goalId, string title, string orgSlug)
    {
        var parentId = Chain.Count > 0 ? Chain[^1].GoalId : null;
        return new GoalAncestry([.. Chain, new GoalAncestryNode(goalId, title, parentId, orgSlug, Chain.Count)]);
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<StageOutcome>))]
public enum StageOutcome
{
    Advance,
    Rework,
    Blocked,
    Completed,
}

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowRunStatus>))]
public enum WorkflowRunStatus
{
    Running,
    AwaitingConfirmation,
    Blocked,
    BudgetExceeded,
    Completed,
}

public sealed record StageOverride(
    string StageId,
    string? AssigneeRoleSlug = null,
    string? Instructions = null,
    string? NextStage = null,
    string? ReworkStage = null,
    string? BlockedEscalationTarget = null,
    OrgBudgetPolicy? BudgetOverride = null,
    bool? RequiresConfirmation = null);

public sealed record StageDigest(
    string StageId,
    string Summary,
    IReadOnlyList<string> ArtifactRefs,
    IReadOnlyList<string> KeyFindings);

public sealed record BlockedEscalation(
    string EscalationId,
    string RunId,
    string StageId,
    string SourceRoleSlug,
    string TargetRoleSlug,
    string Reason,
    GoalAncestry Ancestry,
    long Timestamp);

public sealed record BudgetConsumption(
    long TokensUsed,
    double CostUsdUsed,
    long ElapsedMs);

public sealed record ConfirmationRequest(
    string ConfirmationId,
    string RunId,
    string StageId,
    int ExpectedRevision,
    string Summary,
    long CreatedAt,
    bool Confirmed = false,
    string? ConfirmedByPrincipalId = null,
    string? IdempotencyKey = null);

public sealed record ConfirmationDecisionResult(
    bool Accepted,
    bool IdempotentReplay,
    int CurrentRevision,
    string? RejectionReason = null);

public sealed record ClaimLease(
    string ResourceKey,
    string HolderId,
    string LeaseToken,
    long AcquiredAt,
    long ExpiresAt);

public sealed record ClaimLeaseResult(
    bool Acquired,
    ClaimLease? Lease = null,
    ClaimLease? ExistingHolder = null);

[JsonConverter(typeof(JsonStringEnumConverter<RoutineConcurrencyPolicy>))]
public enum RoutineConcurrencyPolicy
{
    Coalesce,
    Skip,
    Queue,
}

[JsonConverter(typeof(JsonStringEnumConverter<RoutineTriggerStatus>))]
public enum RoutineTriggerStatus
{
    Executed,
    Coalesced,
    Queued,
    Skipped,
    Deduplicated,
}

public sealed record OrgPublicCapabilityCard(
    string OrgId,
    string Slug,
    string Name,
    string Description,
    IReadOnlyList<string> Capabilities,
    HybridSigningPublicKeyDto SigningPublicKey,
    HybridEncryptionPublicKeyDto EncryptionPublicKey,
    string? FabricEndpointId = null);

public sealed record VerificationReceipt(
    string ReceiptId,
    string TaskId,
    string SubjectDigestSha256,
    string WorkerPrincipalId,
    string VerifierPrincipalId,
    string? WorkerOrgSlug,
    string? VerifierOrgSlug,
    bool Passed,
    string Summary,
    long IssuedAt,
    HybridSignatureDto Signature);

public sealed record TaskRfp(
    string RfpId,
    string IssuerOrgSlug,
    string TaskTitle,
    IReadOnlyList<string> RequiredCapabilities,
    OrgBudgetPolicy Budget,
    int DelegationDepth,
    int MaxDelegationDepth,
    long ExpiresAt,
    string? PreferredFabricSpaceId = null);

public sealed record RfpBid(
    string BidId,
    string RfpId,
    string BidderOrgSlug,
    string BidderPubKey,
    IReadOnlyList<string> OfferedCapabilities,
    double EstimatedCostUsd,
    string? FabricEndpointId = null,
    string? FabricSpaceId = null);

public sealed record GrantLease(
    string GrantId,
    string RfpId,
    string ParentOrgSlug,
    string GranteeOrgSlug,
    OrgBudgetPolicy AllocatedBudget,
    OrgBudgetPolicy ConsumedBudget,
    ClaimLease Lease,
    int DelegationDepth,
    bool Reclaimed = false);

internal sealed record OrgIdentityDocument(
    string HybridSigningEd25519PrivateBase64,
    string HybridSigningEd25519PublicBase64,
    string HybridSigningMlDsaPrivateBase64,
    string HybridSigningMlDsaPublicBase64,
    string HybridEncryptionX25519PrivateBase64,
    string HybridEncryptionX25519PublicBase64,
    string HybridEncryptionMlKemPrivateBase64,
    string HybridEncryptionMlKemPublicBase64);
