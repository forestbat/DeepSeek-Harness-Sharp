using Dsh.Core;
using Dsh.Llm;
using Dsh.Sdk;

namespace Dsh.Subagent;

public sealed partial class SubagentRuntime
{
    /**
     * 一个候选子会话: 头部(身份/父子关系先看它) + 活会话(A 内存里有它时才有).
     *
     * 头部是权威副本: 宿主重启之后会话内存清空, 只剩磁盘上的头部, 树必须靠它重建 ——
     * 否则"以前跑过哪些子代理"在重启那一刻整棵树消失。
     */
    private readonly record struct Candidate(SessionHeader Header, Session? Live)
    {
        public SessionId Id => Header.Id;

        public bool IsLive => Live is not null;
    }

    public Task<IReadOnlyList<SubagentListEntry>> ListChildrenAsync(SessionId parentSessionId, CancellationToken signal = default)
    {
        var sessions = SessionsOrThrow();
        signal.ThrowIfCancellationRequested();
        var candidates = Candidates(sessions);
        var subagentParents = SubagentParents(candidates);
        var rows = new List<SubagentListEntry>();
        foreach (var candidate in OrderedSubagentChildren(candidates, parentSessionId))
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
        var candidates = Candidates(sessions);
        var subagentParents = SubagentParents(candidates);
        var children = new Dictionary<SessionId, List<Candidate>>();
        foreach (var candidate in candidates)
        {
            if (candidate.Header is not { IsSubagent: true, ParentSession: { } parent } header
                || IdentityOf(candidate) is null)
            {
                continue;
            }
            if (!children.TryGetValue(parent, out var list))
                children[parent] = list = [];
            list.Add(candidate);
        }
        foreach (var list in children.Values)
            list.Sort(CompareByCreation);
        var positioned = WalkDescendants(children, parentSessionId, depth, signal);
        var rows = positioned
            .Select(item => ToEntry(item.Candidate, subagentParents, item.Parent, item.Depth))
            .ToList();
        return Task.FromResult<IReadOnlyList<SubagentListEntry>>(rows);
    }

    private static (string Mode, string? Label)? IdentityOf(Candidate candidate)
    {
        if (candidate.Header is { SubagentProvider: not null, SubagentMode: { } mode } header)
            return (mode, header.SubagentLabel);
        // 旧日志的子代理身份在 descriptor 事件里; 那要读会话自有事件, 因此只有活会话能这么认。
        return candidate.Live is { } live && SubagentDescriptorPayload.IdentityOf(live) is { } legacy
            ? (legacy.Mode, legacy.Label)
            : null;
    }

    private SessionStore SessionsOrThrow()
        => Ctx.Get<SessionStore>(SessionStore.ServiceName)
            ?? throw new SubagentException(
                "listing subagents requires the session store (load @deepseek-ai/dsh-session)",
                SubagentErrorCodes.SessionStoreUnavailable);

    /**
     * 可列的候选会话 = 店里登记的 + 只活在本次运行里的子会话 + 磁盘上登记过的子会话。
     *
     * 前两批是"这次运行里见过的": 无头子代理在"升档"(注入提示词/写操作)之前不进 SessionStore,
     * 但它已经在跑, 只按店里算就会看不到它。
     * 第三批是"上次运行留下的": 宿主重启后内存清零, 只有磁盘还能回答"这个会话以前跑过哪些子代理"。
     * 磁盘那批按有效期缓存 —— 目录每秒刷新一次, 不该每秒把整份会话目录读一遍。
     */
    private IReadOnlyList<Candidate> Candidates(SessionStore sessions)
    {
        var byId = new Dictionary<SessionId, Candidate>();
        foreach (var session in sessions.List())
            byId[session.Id] = new Candidate(session.Header, session);
        lock (_sync)
        {
            foreach (var run in _liveRuns.Values)
            {
                if (run.LocalAgent is { } agent && agent.Session.Header.ParentSession is not null)
                    byId.TryAdd(agent.Session.Id, new Candidate(agent.Session.Header, agent.Session));
            }
            // 已停止但仍可续跑的无头子会话不进 SessionStore，只能从 runtime 保留的引用里看见。
            foreach (var record in _children.Values)
            {
                if (record.Detached is { } detached)
                    byId.TryAdd(detached.Id, new Candidate(detached.Header, detached));
            }
        }
        foreach (var header in PersistedHeaders())
            byId.TryAdd(header.Id, new Candidate(header, null));
        return [.. byId.Values];
    }

    /**
     * 磁盘上登记过的子会话头部。
     *
     * 每次都现读, 不做时间窗缓存: 子会话是"刚写盘就该出现在树里"的东西, 缓存过期窗口里它既不在磁盘快照
     * 也不在内存登记(子代理跑完只留头部), 树就少一截 —— 少一段比慢难查得多。读的是与侧栏会话列表同一份
     * `List()`, 本来就按刷新节奏付这个代价。
     */
    private IReadOnlyList<SessionHeader> PersistedHeaders()
        => Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false) is { } persistence
            ? [.. persistence.List().Select(snapshot => snapshot.Header).Where(header => header.IsSubagent)]
            : [];

    private static HashSet<SessionId> SubagentParents(IReadOnlyList<Candidate> candidates)
    {
        var parents = new HashSet<SessionId>();
        foreach (var candidate in candidates)
        {
            if (candidate.Header is { IsSubagent: true, ParentSession: { } parent })
                parents.Add(parent);
        }
        return parents;
    }

    private static IEnumerable<Candidate> OrderedSubagentChildren(
        IReadOnlyList<Candidate> candidates, SessionId parentSessionId)
        => candidates
            .Where(candidate => candidate.Header.IsSubagent && candidate.Header.ParentSession == parentSessionId)
            .OrderBy(candidate => candidate.Header.CreatedAt)
            .ThenBy(candidate => candidate.Header.Id.Value, StringComparer.Ordinal);

    /**
     * 前序树: 同层兄弟按创建序, 每个兄弟的自有子节点紧跟在它后面。
     *
     * 用递归而不是栈: 栈会把"兄弟"排在"兄弟的孩子"前面, 画出来就不是一棵树了。
     */
    private static List<(Candidate Candidate, SessionId Parent, int Depth)> WalkDescendants(
        Dictionary<SessionId, List<Candidate>> children, SessionId root, int depth, CancellationToken signal)
    {
        var positioned = new List<(Candidate, SessionId, int)>();
        var visited = new HashSet<SessionId> { root };
        Walk(root, 0);
        return positioned;

        void Walk(SessionId parent, int level)
        {
            signal.ThrowIfCancellationRequested();
            if (level >= depth || !children.TryGetValue(parent, out var list))
                return;
            foreach (var child in list)
            {
                if (!visited.Add(child.Id))
                    continue;
                positioned.Add((child, parent, level + 1));
                Walk(child.Id, level + 1);
            }
        }
    }

    private static SubagentListEntry ToEntry(
        Candidate candidate, HashSet<SessionId> subagentParents, SessionId parent, int depth)
    {
        var identity = IdentityOf(candidate)!.Value;
        return new SubagentListEntry.Child
        {
            Id = candidate.Id,
            Mode = identity.Mode,
            Label = identity.Label,
            HasChildren = subagentParents.Contains(candidate.Id),
            Parent = parent,
            Depth = depth,
            CreatedAt = candidate.Header.CreatedAt,
        };
    }

    private static int CompareByCreation(Candidate left, Candidate right)
    {
        var byTime = left.Header.CreatedAt.CompareTo(right.Header.CreatedAt);
        return byTime != 0 ? byTime : string.CompareOrdinal(left.Header.Id.Value, right.Header.Id.Value);
    }
}
