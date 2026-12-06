using System.Text.Json.Serialization;
using Dsh.Core;
using Dsh.Federation.Core;

namespace Dsh.Org;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(PermissionScope))]
[JsonSerializable(typeof(RoleContract))]
[JsonSerializable(typeof(SquadCard))]
[JsonSerializable(typeof(ChainOfCommand))]
[JsonSerializable(typeof(OrgBudgetPolicy))]
[JsonSerializable(typeof(StageDefinition))]
[JsonSerializable(typeof(StageWorkflowTemplate))]
[JsonSerializable(typeof(OrgPack))]
[JsonSerializable(typeof(SquadDispatchDecision))]
[JsonSerializable(typeof(SquadEvaluation))]
[JsonSerializable(typeof(GoalAncestryNode))]
[JsonSerializable(typeof(GoalAncestry))]
[JsonSerializable(typeof(StageOutcome))]
[JsonSerializable(typeof(WorkflowRunStatus))]
[JsonSerializable(typeof(StageOverride))]
[JsonSerializable(typeof(StageDigest))]
[JsonSerializable(typeof(BlockedEscalation))]
[JsonSerializable(typeof(BudgetConsumption))]
[JsonSerializable(typeof(ConfirmationRequest))]
[JsonSerializable(typeof(ConfirmationDecisionResult))]
[JsonSerializable(typeof(ClaimLease))]
[JsonSerializable(typeof(ClaimLeaseResult))]
[JsonSerializable(typeof(RoutineConcurrencyPolicy))]
[JsonSerializable(typeof(RoutineTriggerStatus))]
[JsonSerializable(typeof(OrgPublicCapabilityCard))]
[JsonSerializable(typeof(VerificationReceipt))]
[JsonSerializable(typeof(TaskRfp))]
[JsonSerializable(typeof(RfpBid))]
[JsonSerializable(typeof(GrantLease))]
[JsonSerializable(typeof(OrgIdentityDocument))]
[JsonSerializable(typeof(AgentId))]
[JsonSerializable(typeof(HybridSignatureDto))]
[JsonSerializable(typeof(HybridSigningPublicKeyDto))]
[JsonSerializable(typeof(HybridEncryptionPublicKeyDto))]
[JsonSerializable(typeof(IReadOnlyList<ClaimLease>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
internal sealed partial class OrgJsonContext : JsonSerializerContext
{
}
