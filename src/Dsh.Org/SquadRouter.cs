using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Org;

public sealed record SquadDispatchResult(
    SquadCard Squad,
    RoleContract CaptainRole,
    AgentId? CaptainAgentId,
    IReadOnlyList<AgentId> WokenAgents,
    SquadEvaluation? Evaluation = null,
    AgentDeliveryResult? DeliveryResult = null);

/** Routes squad work by waking only the designated captain/router agent first and capturing structured SquadEvaluation decisions before waking any downstream squad members. */
public sealed class SquadRouter(Context ctx, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly List<SquadEvaluation> _evaluations = [];
    private readonly List<AgentId> _wokenAgents = [];

    public IReadOnlyList<SquadEvaluation> Evaluations
    {
        get
        {
            lock (_gate)
                return [.. _evaluations];
        }
    }

    public IReadOnlyList<AgentId> WokenAgents
    {
        get
        {
            lock (_gate)
                return [.. _wokenAgents];
        }
    }

    public async Task<SquadDispatchResult> DispatchToCaptainAsync(
        OrgPack org,
        string squadSlug,
        string taskBrief,
        GoalAncestry? ancestry = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(org);
        ArgumentException.ThrowIfNullOrWhiteSpace(squadSlug);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskBrief);

        var squad = org.FindSquad(squadSlug)
            ?? throw new KeyNotFoundException($"Squad '{squadSlug}' was not found in Org '{org.Slug}'.");
        var captain = org.FindRole(squad.CaptainRoleSlug)
            ?? throw new InvalidOperationException($"Captain role '{squad.CaptainRoleSlug}' was not found in Org '{org.Slug}'.");

        var woken = new List<AgentId>();
        AgentDeliveryResult? delivery = null;
        if (captain.BoundAgentId is { } captainAgentId)
        {
            delivery = await WakeAndSendAsync(
                captainAgentId,
                $"squad-captain:{squad.Slug}",
                BuildCaptainPrompt(squad, captain, taskBrief, ancestry),
                cancellationToken).ConfigureAwait(false);
            woken.Add(captainAgentId);
        }

        return new SquadDispatchResult(squad, captain, captain.BoundAgentId, woken, null, delivery);
    }

    public async Task<SquadDispatchResult> ApplyEvaluationAsync(
        OrgPack org,
        SquadEvaluation evaluation,
        string brief,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(org);
        ArgumentNullException.ThrowIfNull(evaluation);

        var squad = org.FindSquad(evaluation.SquadSlug)
            ?? throw new KeyNotFoundException($"Squad '{evaluation.SquadSlug}' was not found in Org '{org.Slug}'.");
        var captain = org.FindRole(squad.CaptainRoleSlug)
            ?? throw new InvalidOperationException($"Captain role '{squad.CaptainRoleSlug}' was not found in Org '{org.Slug}'.");

        lock (_gate)
            _evaluations.Add(evaluation);

        var woken = new List<AgentId>();
        AgentDeliveryResult? delivery = null;
        if (evaluation.WakeTargetMember
            && evaluation.Decision is SquadDispatchDecision.Dispatch or SquadDispatchDecision.Rework or SquadDispatchDecision.Review)
        {
            var isSquadRole = string.Equals(evaluation.TargetRoleSlug, squad.CaptainRoleSlug, StringComparison.Ordinal)
                || squad.MemberRoleSlugs.Contains(evaluation.TargetRoleSlug, StringComparer.Ordinal);
            if (!isSquadRole)
                throw new InvalidOperationException($"Role '{evaluation.TargetRoleSlug}' is not a member of squad '{squad.Slug}'.");
            var targetRole = org.FindRole(evaluation.TargetRoleSlug);
            if (targetRole?.BoundAgentId is { } targetAgentId)
            {
                var body = $"[{evaluation.Decision}] Rationale: {evaluation.Rationale}\n{brief}";
                delivery = await WakeAndSendAsync(
                    targetAgentId,
                    $"squad-member:{targetRole.Slug}",
                    body,
                    cancellationToken).ConfigureAwait(false);
                woken.Add(targetAgentId);
            }
        }
        else if (evaluation.Decision == SquadDispatchDecision.Escalate)
        {
            var escalationSlug = org.ChainOfCommand.ResolveParent(squad.CaptainRoleSlug) ?? org.ChainOfCommand.RootRoleSlug;
            var escalationRole = org.FindRole(escalationSlug);
            if (escalationRole?.BoundAgentId is { } escalationAgentId)
            {
                delivery = await WakeAndSendAsync(
                    escalationAgentId,
                    $"squad-escalation:{escalationSlug}",
                    $"[Escalate] {evaluation.Rationale}\n{brief}",
                    cancellationToken).ConfigureAwait(false);
                woken.Add(escalationAgentId);
            }
        }

        return new SquadDispatchResult(squad, captain, captain.BoundAgentId, woken, evaluation, delivery);
    }

    private async Task<AgentDeliveryResult?> WakeAndSendAsync(
        AgentId targetAgentId,
        string senderId,
        string body,
        CancellationToken cancellationToken)
    {
        var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        if (manager is not null)
            await manager.WakeAsync(targetAgentId, cancellationToken).ConfigureAwait(false);

        AgentDeliveryResult? result = null;
        var bus = ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is not null)
        {
            var envelope = AgentEnvelopeFactory.Create(
                targetAgentId,
                new MessagePrincipal(PrincipalKind.System, senderId, senderId),
                MessageTrustLevel.TrustedPeerAgent,
                AgentMessageIntent.Task,
                body,
                createdAt: _clock.GetUtcNow().ToUnixTimeMilliseconds(),
                wakeIfSuspended: true,
                envelopePrefix: "org");
            result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }

        lock (_gate)
            _wokenAgents.Add(targetAgentId);
        return result;
    }

    private static string BuildCaptainPrompt(SquadCard squad, RoleContract captain, string taskBrief, GoalAncestry? ancestry)
    {
        var ancestryText = ancestry is { Chain.Count: > 0 }
            ? string.Join(" -> ", ancestry.Chain.Select(node => $"{node.OrgSlug}:{node.Title}"))
            : "direct";
        return $"Squad: {squad.Name} ({squad.Slug})\nCaptain: {captain.Title} ({captain.Slug})\nMembers: {string.Join(", ", squad.MemberRoleSlugs)}\nGoal Ancestry: {ancestryText}\nTask: {taskBrief}";
    }
}
