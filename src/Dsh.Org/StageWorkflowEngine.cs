using System.Text;

namespace Dsh.Org;

/** Distills verbose stage inputs and outputs into bounded briefs and digests to limit context entropy. */
public static class ContextCurator
{
    public static string BuildStageBrief(
        GoalAncestry ancestry,
        StageDefinition stage,
        StageDigest? priorDigest,
        int maxChars = 1600)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Stage: {stage.StageId} (Assignee: {stage.AssigneeRoleSlug})");
        if (ancestry.Chain.Count > 0)
        {
            builder.Append("Goal Ancestry: ");
            builder.AppendLine(string.Join(" -> ", ancestry.Chain.Select(n => $"{n.OrgSlug}:{n.Title}")));
        }
        builder.AppendLine($"Instructions: {stage.Instructions}");
        if (priorDigest is not null)
        {
            builder.AppendLine($"Prior Digest ({priorDigest.StageId}): {priorDigest.Summary}");
            if (priorDigest.ArtifactRefs.Count > 0)
                builder.AppendLine($"Artifacts: {string.Join(", ", priorDigest.ArtifactRefs)}");
        }
        var text = builder.ToString().TrimEnd();
        return text.Length <= maxChars ? text : text[..maxChars];
    }

    public static StageDigest DigestOutput(
        string stageId,
        string rawOutput,
        IReadOnlyList<string>? artifactRefs = null,
        int maxSummaryChars = 400)
    {
        var lines = (rawOutput ?? string.Empty)
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var findings = lines.Take(5).ToArray();
        var joined = string.Join(" | ", findings);
        var summary = joined.Length <= maxSummaryChars
            ? joined
            : maxSummaryChars <= 3
                ? joined[..Math.Max(0, maxSummaryChars)]
                : $"{joined[..(maxSummaryChars - 3)]}...";
        return new StageDigest(stageId, summary, artifactRefs ?? [], findings);
    }
}

public sealed class WorkflowRunState
{
    public required string RunId { get; init; }
    public required string ProjectId { get; init; }
    public required OrgPack Org { get; init; }
    public required StageWorkflowTemplate BaseTemplate { get; init; }
    public required GoalAncestry Ancestry { get; init; }
    public required OrgBudgetPolicy BudgetPolicy { get; init; }
    public string CurrentStageId { get; internal set; } = string.Empty;
    public int Revision { get; internal set; } = 1;
    public WorkflowRunStatus Status { get; internal set; } = WorkflowRunStatus.Running;
    public bool CircuitBreakerTripped { get; internal set; }
    public string? CircuitBreakerReason { get; internal set; }
    public long TokensUsed { get; internal set; }
    public double CostUsdUsed { get; internal set; }
    public long StartedAtMs { get; init; }
    public Dictionary<string, StageOverride> ProjectOverrides { get; } = new(StringComparer.Ordinal);
    public List<StageDigest> Digests { get; } = [];
    public List<BlockedEscalation> Escalations { get; } = [];
    public ConfirmationRequest? PendingConfirmation { get; internal set; }
    public Dictionary<(string Key, int Revision), ConfirmationDecisionResult> ConfirmationHistory { get; } = [];
}

public sealed record StageStepResult(
    string RunId,
    string StageId,
    int Revision,
    WorkflowRunStatus Status,
    string? NextStageId,
    StageDigest? Digest,
    string? Brief,
    BlockedEscalation? Escalation = null,
    ConfirmationRequest? ConfirmationRequest = null);

/** Executes declarative stage workflows with copy-on-write per-project template overrides, GoalAncestry propagation, separate Blocked escalation routing, budget circuit breakers, and revision-bound idempotent confirmation gates. */
public sealed class StageWorkflowEngine(
    OrgOptions options,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, WorkflowRunState> _runs = new(StringComparer.Ordinal);

    public event Action<BlockedEscalation>? BlockedEscalated;

    public WorkflowRunState StartRun(
        string projectId,
        OrgPack org,
        string templateId,
        GoalAncestry ancestry,
        OrgBudgetPolicy? budgetOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentNullException.ThrowIfNull(org);
        ArgumentException.ThrowIfNullOrWhiteSpace(templateId);
        ArgumentNullException.ThrowIfNull(ancestry);

        var template = org.FindWorkflow(templateId)
            ?? throw new KeyNotFoundException($"Workflow template '{templateId}' was not found in Org '{org.Slug}'.");
        if (template.Stages.All(stage => !string.Equals(stage.StageId, template.EntryStageId, StringComparison.Ordinal)))
            throw new InvalidOperationException($"Workflow template '{templateId}' references missing entry stage '{template.EntryStageId}'.");
        var defaultBudget = budgetOverride
            ?? org.DefaultBudget
            ?? new OrgBudgetPolicy(
                options.DefaultTokenBudget,
                options.DefaultCostBudgetUsd,
                Math.Max(1, options.DefaultDurationBudgetSeconds) * 1000L);
        if (double.IsNaN(defaultBudget.MaxCostUsd) || double.IsInfinity(defaultBudget.MaxCostUsd))
            throw new ArgumentOutOfRangeException(nameof(budgetOverride), "Budget MaxCostUsd must be finite.");

        var run = new WorkflowRunState
        {
            RunId = $"run-{Guid.NewGuid():N}",
            ProjectId = projectId,
            Org = org,
            BaseTemplate = template,
            Ancestry = ancestry,
            BudgetPolicy = defaultBudget,
            CurrentStageId = template.EntryStageId,
            StartedAtMs = _clock.GetUtcNow().ToUnixTimeMilliseconds(),
        };

        lock (_gate)
            _runs[run.RunId] = run;
        return run;
    }

    public void ApplyProjectOverride(string runId, StageOverride stageOverride)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(stageOverride);

        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            if (run.Status is WorkflowRunStatus.Completed or WorkflowRunStatus.BudgetExceeded)
                throw new InvalidOperationException($"Cannot apply stage override to terminal workflow run '{runId}'.");
            if (run.BaseTemplate.Stages.All(stage => !string.Equals(stage.StageId, stageOverride.StageId, StringComparison.Ordinal)))
                throw new KeyNotFoundException($"Stage '{stageOverride.StageId}' does not exist in template '{run.BaseTemplate.TemplateId}'.");
            if (!string.IsNullOrWhiteSpace(stageOverride.NextStage)
                && run.BaseTemplate.Stages.All(stage => !string.Equals(stage.StageId, stageOverride.NextStage, StringComparison.Ordinal)))
            {
                throw new KeyNotFoundException($"Override NextStage '{stageOverride.NextStage}' does not exist in template '{run.BaseTemplate.TemplateId}'.");
            }
            if (!string.IsNullOrWhiteSpace(stageOverride.ReworkStage)
                && run.BaseTemplate.Stages.All(stage => !string.Equals(stage.StageId, stageOverride.ReworkStage, StringComparison.Ordinal)))
            {
                throw new KeyNotFoundException($"Override ReworkStage '{stageOverride.ReworkStage}' does not exist in template '{run.BaseTemplate.TemplateId}'.");
            }
            // Copy-on-write: store override on the project run state without mutating BaseTemplate.
            run.ProjectOverrides[stageOverride.StageId] = stageOverride;
            run.Revision++;
        }
    }

    public StageDefinition ResolveEffectiveStage(string runId, string stageId)
    {
        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            return ResolveEffectiveStageLocked(run, stageId);
        }
    }

    public string BuildCurrentBrief(string runId)
    {
        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            var stage = ResolveEffectiveStageLocked(run, run.CurrentStageId);
            var prior = run.Digests.Count > 0 ? run.Digests[^1] : null;
            return ContextCurator.BuildStageBrief(run.Ancestry, stage, prior);
        }
    }

    public StageStepResult AdvanceStage(
        string runId,
        StageOutcome outcome,
        string rawOutput,
        IReadOnlyList<string>? artifactRefs = null,
        long tokensDelta = 0,
        double costUsdDelta = 0,
        string? blockedReason = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokensDelta);
        if (costUsdDelta < 0 || double.IsNaN(costUsdDelta) || double.IsInfinity(costUsdDelta))
            throw new ArgumentOutOfRangeException(nameof(costUsdDelta), "Cost delta must be finite and non-negative.");

        BlockedEscalation? emittedEscalation = null;
        StageStepResult stepResult;

        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            if (run.Status is WorkflowRunStatus.Completed or WorkflowRunStatus.BudgetExceeded)
                throw new InvalidOperationException($"Workflow run '{runId}' is already in terminal state '{run.Status}'.");
            if (run.Status == WorkflowRunStatus.AwaitingConfirmation)
                throw new InvalidOperationException($"Workflow run '{runId}' is awaiting confirmation on stage '{run.CurrentStageId}'.");

            var stage = ResolveEffectiveStageLocked(run, run.CurrentStageId);
            run.TokensUsed += tokensDelta;
            run.CostUsdUsed += costUsdDelta;
            var elapsedMs = Math.Max(0, _clock.GetUtcNow().ToUnixTimeMilliseconds() - run.StartedAtMs);
            var budget = stage.BudgetOverride ?? run.BudgetPolicy;

            if (CheckBudgetExceeded(run.TokensUsed, run.CostUsdUsed, elapsedMs, budget) is { } breakerReason)
            {
                run.CircuitBreakerTripped = true;
                run.CircuitBreakerReason = breakerReason;
                run.Status = WorkflowRunStatus.BudgetExceeded;
                run.Revision++;
                emittedEscalation = CreateEscalation(run, stage, breakerReason);
                run.Escalations.Add(emittedEscalation);
                stepResult = new StageStepResult(run.RunId, stage.StageId, run.Revision, run.Status, null, null, null, emittedEscalation);
            }
            else if (outcome == StageOutcome.Blocked)
            {
                var reason = string.IsNullOrWhiteSpace(blockedReason) ? "Stage reported blocked state." : blockedReason;
                emittedEscalation = CreateEscalation(run, stage, reason);
                run.Escalations.Add(emittedEscalation);
                run.Status = WorkflowRunStatus.Blocked;
                run.Revision++;
                stepResult = new StageStepResult(run.RunId, stage.StageId, run.Revision, run.Status, null, null, null, emittedEscalation);
            }
            else if (stage.RequiresConfirmation && run.PendingConfirmation is not { Confirmed: true })
            {
                var digest = ContextCurator.DigestOutput(stage.StageId, rawOutput, artifactRefs);
                run.Digests.Add(digest);
                run.Revision++;
                var confirmation = new ConfirmationRequest(
                    $"confirm-{Guid.NewGuid():N}",
                    run.RunId,
                    stage.StageId,
                    run.Revision,
                    digest.Summary,
                    _clock.GetUtcNow().ToUnixTimeMilliseconds());
                run.PendingConfirmation = confirmation;
                run.Status = WorkflowRunStatus.AwaitingConfirmation;
                stepResult = new StageStepResult(run.RunId, stage.StageId, run.Revision, run.Status, stage.NextStage, digest, null, ConfirmationRequest: confirmation);
            }
            else
            {
                var digest = ContextCurator.DigestOutput(stage.StageId, rawOutput, artifactRefs);
                run.Digests.Add(digest);
                run.PendingConfirmation = null;
                run.Revision++;

                string? targetStage = outcome switch
                {
                    StageOutcome.Rework => stage.ReworkStage ?? stage.StageId,
                    StageOutcome.Completed => null,
                    _ => stage.NextStage,
                };

                if (string.IsNullOrWhiteSpace(targetStage))
                {
                    run.Status = WorkflowRunStatus.Completed;
                    stepResult = new StageStepResult(run.RunId, stage.StageId, run.Revision, run.Status, null, digest, null);
                }
                else
                {
                    run.CurrentStageId = targetStage;
                    run.Status = WorkflowRunStatus.Running;
                    var nextStage = ResolveEffectiveStageLocked(run, targetStage);
                    var nextBrief = ContextCurator.BuildStageBrief(run.Ancestry, nextStage, digest);
                    stepResult = new StageStepResult(run.RunId, stage.StageId, run.Revision, run.Status, targetStage, digest, nextBrief);
                }
            }
        }

        if (emittedEscalation is not null)
            BlockedEscalated?.Invoke(emittedEscalation);
        return stepResult;
    }

    public ConfirmationDecisionResult ConfirmStage(
        string runId,
        int expectedRevision,
        string actorPrincipalId,
        string idempotencyKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorPrincipalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        lock (_gate)
        {
            var run = RequireRunLocked(runId);
            if (run.ConfirmationHistory.TryGetValue((idempotencyKey, expectedRevision), out var replay))
                return replay with { IdempotentReplay = true };

            if (run.PendingConfirmation is null)
                return new(false, false, run.Revision, "Workflow run has no pending confirmation gate.");

            if (run.Revision != expectedRevision)
                return new(false, false, run.Revision, $"Stale confirmation revision {expectedRevision}; current revision is {run.Revision}.");

            if (run.PendingConfirmation.Confirmed)
                return new(false, false, run.Revision, "Confirmation gate for this revision has already been settled.");

            run.PendingConfirmation = run.PendingConfirmation with
            {
                Confirmed = true,
                ConfirmedByPrincipalId = actorPrincipalId,
                IdempotencyKey = idempotencyKey,
            };
            run.Status = WorkflowRunStatus.Running;
            var result = new ConfirmationDecisionResult(true, false, run.Revision);
            run.ConfirmationHistory[(idempotencyKey, expectedRevision)] = result;
            return result;
        }
    }

    public WorkflowRunState? GetRun(string runId)
    {
        lock (_gate)
            return _runs.GetValueOrDefault(runId);
    }

    private WorkflowRunState RequireRunLocked(string runId)
        => _runs.TryGetValue(runId, out var run)
            ? run
            : throw new KeyNotFoundException($"Workflow run '{runId}' was not found.");

    private static StageDefinition ResolveEffectiveStageLocked(WorkflowRunState run, string stageId)
    {
        var baseStage = run.BaseTemplate.Stages.FirstOrDefault(s => string.Equals(s.StageId, stageId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Stage '{stageId}' was not found in template '{run.BaseTemplate.TemplateId}'.");
        if (!run.ProjectOverrides.TryGetValue(stageId, out var over))
            return baseStage;
        return baseStage with
        {
            AssigneeRoleSlug = over.AssigneeRoleSlug ?? baseStage.AssigneeRoleSlug,
            Instructions = over.Instructions ?? baseStage.Instructions,
            NextStage = over.NextStage ?? baseStage.NextStage,
            ReworkStage = over.ReworkStage ?? baseStage.ReworkStage,
            BlockedEscalationTarget = over.BlockedEscalationTarget ?? baseStage.BlockedEscalationTarget,
            BudgetOverride = over.BudgetOverride ?? baseStage.BudgetOverride,
            RequiresConfirmation = over.RequiresConfirmation ?? baseStage.RequiresConfirmation,
        };
    }

    private BlockedEscalation CreateEscalation(WorkflowRunState run, StageDefinition stage, string reason)
    {
        var target = stage.BlockedEscalationTarget
            ?? run.Org.ChainOfCommand.ResolveParent(stage.AssigneeRoleSlug)
            ?? run.Org.ChainOfCommand.RootRoleSlug;
        return new BlockedEscalation(
            $"esc-{Guid.NewGuid():N}",
            run.RunId,
            stage.StageId,
            stage.AssigneeRoleSlug,
            target,
            reason,
            run.Ancestry,
            _clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    private static string? CheckBudgetExceeded(
        long tokensUsed,
        double costUsdUsed,
        long elapsedMs,
        OrgBudgetPolicy budget)
    {
        if (budget.MaxTokens > 0 && tokensUsed > budget.MaxTokens)
            return $"Token budget exceeded ({tokensUsed} > {budget.MaxTokens}).";
        if (budget.MaxCostUsd > 0 && costUsdUsed > budget.MaxCostUsd)
            return $"Cost budget exceeded ({costUsdUsed:F4} > {budget.MaxCostUsd:F4} USD).";
        if (budget.MaxDurationMs > 0 && elapsedMs > budget.MaxDurationMs)
            return $"Duration budget exceeded ({elapsedMs}ms > {budget.MaxDurationMs}ms).";
        return null;
    }
}
