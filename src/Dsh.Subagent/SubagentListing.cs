using Dsh.Core;
using Dsh.Llm;
using Dsh.Sdk;

namespace Dsh.Subagent;

public sealed partial class SubagentRuntime
{
    public Task<IReadOnlyList<SubagentListEntry>> ListChildrenAsync(SessionId parentSessionId, CancellationToken signal = default)
    {
        var sessions = SessionsOrThrow();
        signal.ThrowIfCancellationRequested();
        var live = Candidates(sessions);
        var subagentParents = SubagentParents(live);
        var rows = new List<SubagentListEntry>();
        foreach (var candidate in OrderedSubagentChildren(live, parentSessionId))
        {
            signal.ThrowIfCancellationRequested();
            if (IdentityOf(candidate) is not { } identity)
                continue;
            rows.Add(new SubagentListEntry.Child
            {
                Id = candidate.Id,
                Mode = identity.Mode,
                Label = identity.Label,
                HasChildren = subagentParents.Contains(candidate.Id),
                CreatedAt = candidate.Header.CreatedAt,
            });
        }
        return Task.FromResult<IReadOnlyList<SubagentListEntry>>(rows);
    }

    public Task<IReadOnlyList<SubagentListEntry>> ListDescendantsAsync(
        SessionId parentSessionId, int depth = int.MaxValue, CancellationToken signal = default)
    {
        if (depth < 1)
            throw new ArgumentException("subagent listDescendants depth must be a positive safe integer");
        var sessions = SessionsOrThrow();
        signal.ThrowIfCancellationRequested();
        var live = Candidates(sessions);
        var subagentParents = SubagentParents(live);
        var children = new Dictionary<SessionId, List<Session>>();
        foreach (var session in live)
        {
            if (session.Header is not { Origin: "subagent", ParentSession: { } parent }
                || IdentityOf(session) is null)
            {
                continue;
            }
            if (!children.TryGetValue(parent, out var list))
                children[parent] = list = [];
            list.Add(session);
        }
        foreach (var list in children.Values)
            list.Sort(CompareByCreation);
        var positioned = WalkDescendants(children, parentSessionId, depth, signal);
        var rows = positioned
            .Select(item => ToEntry(item.Session, subagentParents, item.Parent, item.Depth))
            .ToList();
        return Task.FromResult<IReadOnlyList<SubagentListEntry>>(rows);
    }

    private static (string Mode, string? Label)? IdentityOf(Session session)
    {
        if (session.Header is { SubagentProvider: not null, SubagentMode: { } mode } header)
            return (mode, header.SubagentLabel);
        // 旧日志的子代理身份在 descriptor 事件里；新会话身份在头部，不走事件解析。
        return SubagentDescriptorPayload.IdentityOf(session) is { } legacy
            ? (legacy.Mode, legacy.Label)
            : null;
    }

    private SessionStore SessionsOrThrow()
        => Ctx.Get<SessionStore>(SessionStore.ServiceName)
            ?? throw new SubagentException(
                "listing subagents requires the session store (load @deepseek-ai/dsh-session)",
                SubagentErrorCodes.SessionStoreUnavailable);

    /**
     * 可列的候选会话 = 店里登记的 + 只活在本次运行里的子会话。
     *
     * 无头子代理在"升档"(注入提示词/写操作)之前不进 SessionStore, 但它已经在跑了: 只按店里的列表算,
     * 界面上就看不到它, 徽标一直是 0, 要等到某个把它写进店的时刻(下一回合)才出现。子代理一旦开跑,
     * _liveRuns 里就有它, 因此以运行态为准补上这一批。
     */
    private IReadOnlyList<Session> Candidates(SessionStore sessions)
    {
        var byId = new Dictionary<SessionId, Session>();
        foreach (var session in sessions.List())
            byId[session.Id] = session;
        lock (_sync)
        {
            foreach (var run in _liveRuns.Values)
            {
                if (run.LocalAgent is { } agent && agent.Session.Header.ParentSession is not null)
                    byId.TryAdd(agent.Session.Id, agent.Session);
            }
        }
        return [.. byId.Values];
    }

    private static HashSet<SessionId> SubagentParents(IReadOnlyList<Session> live)
    {
        var parents = new HashSet<SessionId>();
        foreach (var session in live)
        {
            if (session.Header is { Origin: "subagent", ParentSession: { } parent })
                parents.Add(parent);
        }
        return parents;
    }

    private static IEnumerable<Session> OrderedSubagentChildren(IReadOnlyList<Session> live, SessionId parentSessionId)
        => live
            .Where(session => session.Header.ParentSession == parentSessionId && session.Header.Origin == "subagent")
            .OrderBy(session => session.Header.CreatedAt)
            .ThenBy(session => session.Header.Id.Value, StringComparer.Ordinal);

    private static List<(Session Session, SessionId Parent, int Depth)> WalkDescendants(
        Dictionary<SessionId, List<Session>> children, SessionId root, int depth, CancellationToken signal)
    {
        var positioned = new List<(Session, SessionId, int)>();
        var visited = new HashSet<SessionId> { root };
        var stack = new Stack<(SessionId Id, int Level)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            signal.ThrowIfCancellationRequested();
            var (current, level) = stack.Pop();
            if (level >= depth || !children.TryGetValue(current, out var list))
                continue;
            for (var index = list.Count - 1; index >= 0; index--)
            {
                var child = list[index];
                if (!visited.Add(child.Id))
                    continue;
                positioned.Add((child, current, level + 1));
                stack.Push((child.Id, level + 1));
            }
        }
        return positioned;
    }

    private static SubagentListEntry ToEntry(Session session, HashSet<SessionId> subagentParents, SessionId parent, int depth)
    {
        var identity = IdentityOf(session)!;
        return new SubagentListEntry.Child
        {
            Id = session.Id,
            Mode = identity.Value.Mode,
            Label = identity.Value.Label,
            HasChildren = subagentParents.Contains(session.Id),
            Parent = parent,
            Depth = depth,
            CreatedAt = session.Header.CreatedAt,
        };
    }

    private static int CompareByCreation(Session left, Session right)
    {
        var byTime = left.Header.CreatedAt.CompareTo(right.Header.CreatedAt);
        return byTime != 0 ? byTime : string.CompareOrdinal(left.Header.Id.Value, right.Header.Id.Value);
    }
}
