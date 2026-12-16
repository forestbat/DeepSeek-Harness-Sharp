using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Agent;

/** Shared summary of the latest or targeted turn extracted from session events. */
public readonly record struct AgentTurnOutcomeInfo(
    string? Output,
    string? Error,
    bool TurnEnded,
    TurnEndReason? Reason,
    int? ClaimedTurn = null);

/** Extracts turn boundaries, assistant text output, and normalized execution outcomes from session events. */
public static class AgentTurnOutcomeReader
{
    public static AgentTurnOutcomeInfo ReadTurnOutcome(Session session, long? sinceSeq)
    {
        var fromSeq = sinceSeq is { } minSeq ? Math.Max(session.ResidentFrom, minSeq) : session.ResidentFrom;
        var events = session.SnapshotEvents(fromSeq);
        var hasTurn = sinceSeq is null;
        var seenTurnStart = false;
        string? output = null;
        var turnEnded = false;
        TurnEndReason? reason = null;

        foreach (var evt in events)
        {
            if (session.IsReverted(evt.Seq))
                continue;
            switch (evt.Data)
            {
                case TurnStartPayload:
                    hasTurn = true;
                    seenTurnStart = true;
                    output = null;
                    turnEnded = false;
                    reason = null;
                    break;
                case AssistantMessagePayload assistant when hasTurn:
                    output = string.Concat(assistant.Message.Content.OfType<TextBlock>().Select(block => block.Text));
                    break;
                case TurnEndPayload end when hasTurn:
                    turnEnded = true;
                    reason = end.Reason;
                    break;
            }
        }

        if (sinceSeq is not null && !seenTurnStart)
            return new AgentTurnOutcomeInfo(null, null, false, null);

        var error = reason is TurnEndReason.Error turnError ? turnError.Failure.Message : null;
        return new AgentTurnOutcomeInfo(output, error, turnEnded, reason);
    }

    public static (AgentExecutionOutcome? Outcome, string? Error) ClassifyTurnEnd(TurnEndReason? reason, bool includeStatusErrorText = true) => reason switch
    {
        TurnEndReason.Completed or TurnEndReason.MaxTokens => (AgentExecutionOutcome.Completed, null),
        TurnEndReason.Interrupted or TurnEndReason.Aborted => (AgentExecutionOutcome.Cancelled, includeStatusErrorText ? "turn was cancelled" : null),
        TurnEndReason.Error failure => (AgentExecutionOutcome.Failed, failure.Failure.Message),
        TurnEndReason.Blocked => (AgentExecutionOutcome.Failed, includeStatusErrorText ? "turn was blocked" : null),
        null => (null, null),
        _ => (AgentExecutionOutcome.Failed, includeStatusErrorText ? $"turn ended abnormally ({reason.Kind})" : null),
    };
}

/** Constructs consistent local AgentExecutionSnapshot instances. */
public static class AgentExecutionSnapshotFactory
{
    public static AgentExecutionSnapshot Create(
        AgentId agentId,
        SessionId? sessionId,
        AgentLifecycleState state,
        string? summary = null,
        bool completed = false,
        string? output = null,
        string? error = null,
        long? updatedAt = null,
        AgentExecutionOutcome? outcome = null)
        => new(
            agentId,
            sessionId,
            state,
            Summary: summary,
            Completed: completed,
            Output: output,
            Error: error,
            UpdatedAt: updatedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Outcome: outcome);
}
