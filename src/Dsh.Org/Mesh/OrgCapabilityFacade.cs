using System.Text;
using Dsh.Federation.Core;

namespace Dsh.Org.Mesh;

public sealed record OrgGoalSubmissionResult(
    string RunId,
    string OutputSummary,
    VerificationReceipt? Receipt,
    BlockedEscalation? BlockedEscalation = null,
    ConfirmationRequest? PendingConfirmation = null);

/** Encapsulates an organization as a black-box capability unit exposing only a public capability card, GoalAncestry entry point, blocked callback, and verifiable completion receipt. */
public sealed class OrgCapabilityFacade(
    OrgPack org,
    HybridSigningKeyPair orgSigningKey,
    HybridEncryptionKeyPair orgEncryptionKey,
    StageWorkflowEngine workflowEngine,
    VerificationMeshService verificationMesh,
    string? fabricEndpointId = null)
{
    public OrgPublicCapabilityCard PublicCard { get; } = new(
        org.OrgId,
        org.Slug,
        org.Name,
        org.Description ?? org.Name,
        [.. org.Squads.SelectMany(s => new[] { s.Slug, s.CapabilitySummary })
            .Concat(org.Roles.Select(r => r.Slug))
            .Distinct(StringComparer.OrdinalIgnoreCase)],
        HybridSigningPublicKeyDto.FromKey(orgSigningKey.PublicKey),
        HybridEncryptionPublicKeyDto.FromKey(orgEncryptionKey.PublicKey),
        fabricEndpointId);

    public event Action<BlockedEscalation>? BlockedReported;

    public async Task<OrgGoalSubmissionResult> ExecuteGoalAsync(
        string projectId,
        string workflowTemplateId,
        GoalAncestry callerAncestry,
        string taskTitle,
        Func<StageDefinition, string, CancellationToken, Task<(StageOutcome Outcome, string Output, string? BlockedReason)>> stageRunner,
        string? externalVerifierPrincipalId = null,
        HybridSigningKeyPair? externalVerifierSigningKey = null,
        string? externalVerifierOrgSlug = null,
        CancellationToken cancellationToken = default,
        Func<ConfirmationRequest, CancellationToken, Task<bool>>? confirmationHandler = null)
    {
        ArgumentNullException.ThrowIfNull(callerAncestry);
        ArgumentNullException.ThrowIfNull(stageRunner);

        var childAncestry = callerAncestry.Append($"goal-{Guid.NewGuid():N}", taskTitle, org.Slug);
        var run = workflowEngine.StartRun(projectId, org, workflowTemplateId, childAncestry);
        var latestOutput = string.Empty;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stage = workflowEngine.ResolveEffectiveStage(run.RunId, run.CurrentStageId);
            var brief = workflowEngine.BuildCurrentBrief(run.RunId);
            var (outcome, output, blockedReason) = await stageRunner(stage, brief, cancellationToken).ConfigureAwait(false);
            latestOutput = output;

            var step = workflowEngine.AdvanceStage(run.RunId, outcome, output, blockedReason: blockedReason);
            if (step.Status == WorkflowRunStatus.AwaitingConfirmation && step.ConfirmationRequest is { } confirmation)
            {
                if (confirmationHandler is null
                    || !await confirmationHandler(confirmation, cancellationToken).ConfigureAwait(false))
                {
                    return new OrgGoalSubmissionResult(run.RunId, latestOutput, null, PendingConfirmation: confirmation);
                }

                var decision = workflowEngine.ConfirmStage(
                    run.RunId,
                    confirmation.ExpectedRevision,
                    externalVerifierPrincipalId ?? org.Slug,
                    $"facade-confirm:{confirmation.ConfirmationId}");
                if (!decision.Accepted)
                    return new OrgGoalSubmissionResult(run.RunId, latestOutput, null, PendingConfirmation: confirmation);
                step = workflowEngine.AdvanceStage(run.RunId, outcome, output, blockedReason: blockedReason);
            }
            if (step.Escalation is not null)
            {
                BlockedReported?.Invoke(step.Escalation);
                return new OrgGoalSubmissionResult(run.RunId, latestOutput, null, step.Escalation);
            }
            if (step.Status == WorkflowRunStatus.Completed)
                break;
            if (step.Status != WorkflowRunStatus.Running)
                return new OrgGoalSubmissionResult(run.RunId, latestOutput, null);
        }

        VerificationReceipt? receipt = null;
        if (!string.IsNullOrWhiteSpace(externalVerifierPrincipalId) && externalVerifierSigningKey is not null)
        {
            receipt = verificationMesh.IssueReceipt(
                run.RunId,
                Encoding.UTF8.GetBytes(latestOutput),
                org.Slug,
                externalVerifierPrincipalId,
                externalVerifierSigningKey,
                passed: true,
                $"Org '{org.Slug}' completed goal '{taskTitle}'.",
                workerOrgSlug: org.Slug,
                verifierOrgSlug: externalVerifierOrgSlug ?? externalVerifierPrincipalId);
        }

        return new OrgGoalSubmissionResult(run.RunId, latestOutput, receipt);
    }
}
