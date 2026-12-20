using System.Text;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Agent;

/** Resolves live or persisted agent identities and prefixed target strings across execution backends. */
public static class AgentTargetResolver
{
    public static IAgent? ResolveLiveAgent(Context ctx, AgentId? agentId = null, SessionId? sessionId = null)
    {
        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (agents is null)
            return null;
        if (sessionId is { } sid && agents.Get(sid) is { } bySession)
            return bySession;
        if (agentId is not { } aid)
            return null;
        var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        var activeSid = manager?.TryGetActiveSession(aid) ?? manager?.GetWithSessions(aid)?.ActiveSessionId;
        if (activeSid is { } resolvedActiveSid && agents.Get(resolvedActiveSid) is { } byActive)
            return byActive;
        return agents.GetByAgent(aid)
            ?? agents.List().FirstOrDefault(candidate =>
                candidate.AgentId == aid || candidate.Session.Header.AgentId == aid);
    }

    public static AgentProfile? ResolveProfile(Context ctx, AgentId? agentId = null, SessionId? sessionId = null)
    {
        var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        if (manager is null)
            return null;
        if (agentId is { } aid && manager.GetWithSessions(aid) is { } byId)
            return byId;
        if (sessionId is not { } sid)
            return null;
        var owner = ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(sid)?.Header.AgentId
            ?? ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)?.Stat(sid)?.Header.AgentId;
        if (owner is { } resolvedAgentId && manager.GetWithSessions(resolvedAgentId) is { } byHeader)
            return byHeader;
        return manager.List().FirstOrDefault(profile =>
            profile.ActiveSessionId == sid || profile.SessionIds.Contains(sid));
    }

    public static string? ParsePrefixedTarget(string? targetId, string prefix)
    {
        if (string.IsNullOrWhiteSpace(targetId) || !targetId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var remainder = targetId[prefix.Length..];
        return remainder.Length > 0 ? remainder : null;
    }

    public static bool MatchesBackend(AgentDispatchRequest request, AgentBackendKind kind, string targetPrefix)
        => request.TargetId is { Length: > 0 } targetId
            ? targetId.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase)
            : request.PreferredBackend == kind;

    public static bool HasExplicitModelOptions(AgentOptions? options)
        => options is not null
            && (options.Provider is { Length: > 0 }
                || options.Model is { Length: > 0 }
                || options.ReasoningEffort is not null
                || options.MaxTokens is not null);

    public static bool IsLocalTarget(string? targetId, AgentBackendKind? preferredBackend)
        => (string.IsNullOrWhiteSpace(targetId) || string.Equals(targetId, LocalAgentExecutionBackend.LocalTargetId, StringComparison.OrdinalIgnoreCase))
            && (preferredBackend is null || preferredBackend == AgentBackendKind.Local);

    public static AgentBackendKind? InferBackendKind(string? targetId, AgentBackendKind? preferredBackend)
    {
        if (preferredBackend is { } explicitBackend)
            return explicitBackend;
        if (string.IsNullOrWhiteSpace(targetId))
            return null;
        if (string.Equals(targetId, AgentTargetPrefixes.Local, StringComparison.OrdinalIgnoreCase))
            return AgentBackendKind.Local;
        if (targetId.StartsWith(AgentTargetPrefixes.Fleet, StringComparison.OrdinalIgnoreCase))
            return AgentBackendKind.Fleet;
        if (targetId.StartsWith(AgentTargetPrefixes.A2a, StringComparison.OrdinalIgnoreCase))
            return AgentBackendKind.A2a;
        if (targetId.StartsWith(AgentTargetPrefixes.Acp, StringComparison.OrdinalIgnoreCase))
            return AgentBackendKind.Acp;
        return null;
    }

    public static bool AllowsModelOverride(string? targetId, AgentBackendKind? preferredBackend, string? persona = null)
    {
        var effectiveBackend = InferBackendKind(targetId, preferredBackend);
        if (effectiveBackend is AgentBackendKind.A2a or AgentBackendKind.Acp)
            return false;
        if (effectiveBackend == AgentBackendKind.Fleet
            && persona is { Length: > 0 }
            && !string.Equals(persona, "dsharp", StringComparison.Ordinal))
        {
            return false;
        }
        return true;
    }

    public static string? FindUnsupportedRemoteOptionError(
        string? targetId,
        AgentBackendKind? preferredBackend,
        AgentOptions? options,
        string? preset = null)
    {
        var effectiveBackend = InferBackendKind(targetId, preferredBackend);
        if (!AllowsModelOverride(targetId, preferredBackend, preset) && HasExplicitModelOptions(options))
        {
            return effectiveBackend == AgentBackendKind.Fleet && preset is { Length: > 0 }
                ? $"Fleet external agent preset \"{preset}\" does not support explicit model options."
                : $"{effectiveBackend} execution backend does not support overriding model or provider options.";
        }
        if (effectiveBackend == AgentBackendKind.A2a && preset is { Length: > 0 })
            return $"A2A execution backend does not support agent preset \"{preset}\".";
        if (effectiveBackend == AgentBackendKind.Fleet && options?.MaxTokens is not null)
            return "Fleet execution backend does not support overriding maxTokens.";
        return null;
    }
}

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
    public static long? FindOpenTurnStartSeq(Session session)
    {
        var events = session.ResidentEvents();
        for (var index = events.Count - 1; index >= 0; index--)
        {
            var evt = events[index];
            if (session.IsReverted(evt.Seq))
                continue;
            if (evt.Data is TurnEndPayload)
                return null;
            if (evt.Data is TurnStartPayload)
                return evt.Seq;
        }
        return null;
    }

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
                    output = ExtractAssistantText(assistant.Message);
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

    public static AgentTurnOutcomeInfo ReadEventsTurnOutcome(IReadOnlyList<SessionEvent> events, int targetTurn = 0)
    {
        var startIndex = -1;
        var resolvedTurn = 0;
        for (var index = events.Count - 1; index >= 0; index--)
        {
            if (events[index].Data is TurnStartPayload turnStart && (targetTurn <= 0 || turnStart.Turn == targetTurn))
            {
                startIndex = index;
                resolvedTurn = turnStart.Turn;
                break;
            }
        }
        if (startIndex < 0)
            return new AgentTurnOutcomeInfo(null, null, false, null);

        var text = new StringBuilder();
        TurnEndReason? endReason = null;
        for (var index = startIndex; index < events.Count; index++)
        {
            switch (events[index].Data)
            {
                case AssistantMessagePayload assistant when assistant.Turn == resolvedTurn:
                    AppendAssistantText(assistant.Message, text);
                    break;
                case TurnEndPayload turnEnd when turnEnd.Turn == resolvedTurn:
                    endReason = turnEnd.Reason;
                    break;
            }
        }

        var output = text.Length > 0 ? text.ToString() : null;
        return new AgentTurnOutcomeInfo(output, null, endReason is not null, endReason, resolvedTurn);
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

    /// <summary>Appends all text blocks of an assistant message to the target buffer.</summary>
    public static void AppendAssistantText(Dsh.Llm.Message message, StringBuilder destination)
    {
        foreach (var block in message.Content.OfType<TextBlock>())
            destination.Append(block.Text);
    }

    /// <summary>Extracts plain text from all text blocks of an assistant message.</summary>
    public static string ExtractAssistantText(Dsh.Llm.Message message)
    {
        var text = new StringBuilder();
        AppendAssistantText(message, text);
        return text.ToString();
    }

    /// <summary>Reads completion state, output text, and failure details from transcript events and process exit metadata.</summary>
    public static (bool Completed, string? Output, string? Error, AgentExecutionOutcome? Outcome) ReadTranscriptTurnOutcome(
        IReadOnlyList<SessionEvent>? events,
        bool exited,
        int? exitCode,
        bool isTurnRunning,
        int targetTurn,
        string runtimeLabel = "agent")
    {
        if (events is null || events.Count == 0)
        {
            if (!exited)
                return (false, null, null, null);
            return exitCode is { } code && code != 0
                ? (true, null, $"{runtimeLabel} exited with code {code}", AgentExecutionOutcome.Failed)
                : (true, null, null, AgentExecutionOutcome.Completed);
        }

        var turn = ReadEventsTurnOutcome(events, targetTurn);
        if (turn.ClaimedTurn is null || !turn.TurnEnded)
        {
            if (!exited)
                return (false, null, null, null);
            var exitError = exitCode is { } code && code != 0
                ? $"{runtimeLabel} exited with code {code}"
                : $"{runtimeLabel} session ended before completing turn";
            return (true, turn.Output, exitError, AgentExecutionOutcome.Failed);
        }

        if (isTurnRunning && !exited)
            return (false, null, null, null);

        var (outcome, error) = ClassifyTurnEnd(turn.Reason);
        var output = turn.Output is not null
            ? turn.Output
            : turn.Reason is TurnEndReason.Completed or TurnEndReason.MaxTokens ? "" : null;
        return (true, output, error, outcome);
    }
}

/** Constructs consistent AgentExecutionSnapshot instances across local and remote execution backends. */
public static class AgentExecutionSnapshotFactory
{
    public static AgentExecutionSnapshot Create(
        AgentId agentId,
        SessionId? sessionId,
        AgentBackendKind backendKind,
        string targetId,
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
            backendKind,
            targetId,
            state,
            Summary: summary,
            Completed: completed,
            Output: output,
            Error: error,
            UpdatedAt: updatedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Outcome: outcome);

    public static AgentLifecycleState MapHostSessionStatus(
        string? status,
        bool isTurnRunning = false,
        AgentLifecycleState exitedState = AgentLifecycleState.Disposed)
    {
        if (string.Equals(status, "Running", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "WaitingForUser", StringComparison.OrdinalIgnoreCase))
            return AgentLifecycleState.Active;
        if (string.Equals(status, "Exited", StringComparison.OrdinalIgnoreCase))
            return exitedState;
        return isTurnRunning ? AgentLifecycleState.Active : AgentLifecycleState.Idle;
    }

    public static AgentExecutionSnapshot FromRemoteTaskState(
        AgentId agentId,
        SessionId? sessionId,
        AgentBackendKind backendKind,
        string targetId,
        string? rawState,
        string? output,
        string? error,
        bool ok = true,
        string? backendLabel = null)
    {
        var label = backendLabel ?? backendKind.ToString().ToUpperInvariant();
        var normalized = rawState?.Trim().ToLowerInvariant() ?? "";
        var cancelled = normalized is "canceled" or "cancelled";
        var failed = normalized is "failed" or "rejected" || !ok;
        var completed = normalized == "completed";
        var state = cancelled ? AgentLifecycleState.Disposed : completed || failed ? AgentLifecycleState.Idle : AgentLifecycleState.Active;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (cancelled)
        {
            var cancelError = string.IsNullOrWhiteSpace(error) ? $"{label} task was cancelled" : error;
            return new(agentId, sessionId, backendKind, targetId, state, Summary: cancelError, Completed: true, Output: null, Error: cancelError, UpdatedAt: now, Outcome: AgentExecutionOutcome.Cancelled);
        }
        if (failed)
        {
            var failError = string.IsNullOrWhiteSpace(error)
                ? (string.IsNullOrWhiteSpace(output) ? $"{label} task ended with state {rawState}" : output)
                : error;
            return new(agentId, sessionId, backendKind, targetId, state, Summary: failError, Completed: true, Output: null, Error: failError, UpdatedAt: now, Outcome: AgentExecutionOutcome.Failed);
        }
        if (completed)
            return new(agentId, sessionId, backendKind, targetId, state, Summary: output, Completed: true, Output: output, Error: error, UpdatedAt: now, Outcome: AgentExecutionOutcome.Completed);

        return new(agentId, sessionId, backendKind, targetId, state, Summary: output ?? error, Completed: false, Output: output, Error: error, UpdatedAt: now, Outcome: null);
    }

    /// <summary>Converts a settled execution snapshot into uniform content blocks, cancellation/completion flags, and diagnostic error text.</summary>
    public static (bool Succeeded, bool Cancelled, IReadOnlyList<ContentBlock> Output, string? Error) ExtractTerminalOutcome(
        AgentExecutionSnapshot snapshot,
        string? defaultFailedError = null)
    {
        if (!snapshot.Completed)
            return (false, false, [], "remote agent did not complete");

        IReadOnlyList<ContentBlock> output = snapshot.Output is { Length: > 0 } text ? [new TextBlock(text)] : [];
        if (snapshot.Outcome == AgentExecutionOutcome.Cancelled)
            return (false, true, output, snapshot.Error);
        if (snapshot.Outcome == AgentExecutionOutcome.Failed || snapshot.Error is { Length: > 0 })
            return (false, false, output, snapshot.Error ?? defaultFailedError);
        return (true, false, output, null);
    }
}
