using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Gui.Services;

/** 一个子代理会话的本机副本: 事件连续到 NextSeq - 1, NextSeq 是下一次要补的序号。 */
public sealed record SubagentHistory(
    IReadOnlyList<SessionEvent> Events,
    long NextSeq,
    ProjectionSnapshot? Cached = null);

/** Read-only subagent queries are served by the same Host that owns the parent chat. */
public sealed class SubagentDirectory(HostChatSession chat)
{
    private readonly Dictionary<SessionId, SubagentHistory> _histories = [];
    private readonly Lock _gate = new();

    public Task<IReadOnlyList<RemoteSubagentInfo>> DescendantsAsync(SessionId root, CancellationToken cancellationToken = default)
        => DescendantsCoreAsync(root, waitForConnection: true, cancellationToken)!;

    internal Task<IReadOnlyList<RemoteSubagentInfo>?> TryDescendantsBackgroundAsync(SessionId root, CancellationToken cancellationToken)
        => DescendantsCoreAsync(root, waitForConnection: false, cancellationToken);

    private async Task<IReadOnlyList<RemoteSubagentInfo>?> DescendantsCoreAsync(
        SessionId root, bool waitForConnection, CancellationToken cancellationToken)
    {
        if (!chat.IsHarness)
            return [];
        if (await ResolveClientAsync(waitForConnection, cancellationToken).ConfigureAwait(false) is not { } client)
            return null;
        var entries = await client.SessionEditing.ListSubagentsAsync(root.Value, cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        // Keep the existing tree presentation: creation-ordered siblings, depth-first preorder.
        var byParent = entries.Where(entry => entry.Parent is not null)
            .GroupBy(entry => entry.Parent!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderBy(entry => entry.CreatedAt)
                .ThenBy(entry => entry.SessionId, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var ordered = new List<RemoteSubagentInfo>(entries.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal) { root.Value };
        AddChildren(root.Value);
        return ordered;

        void AddChildren(string parent)
        {
            if (!byParent.TryGetValue(parent, out var children))
                return;
            foreach (var child in children)
            {
                if (!visited.Add(child.SessionId))
                    continue;
                ordered.Add(child);
                AddChildren(child.SessionId);
            }
        }
    }

    public SubagentHistory? TryGetCachedHistory(SessionId id)
    {
        lock (_gate)
            return _histories.GetValueOrDefault(id);
    }

    public IReadOnlyList<SessionEvent>? FindEvents(SessionId id)
    {
        lock (_gate)
            return _histories.GetValueOrDefault(id)?.Events;
    }

    /** 已经渲染到哪一条之后: 订阅实时流要按序号起, 条数在窗口化/分页快照下不能当序号用。 */
    public long NextSeqOf(SessionId id)
    {
        lock (_gate)
            return _histories.GetValueOrDefault(id)?.NextSeq ?? 0;
    }

    /**
     * 刷新一个子代理的历史: 首次整段载入, 之后只补新事件。
     *
     * 首次走主会话同一条路(见 `HostChatSession.LoadReadOnlyHistoryAsync`); 之后的刷新只问"下一条起还有没有",
     * 没有新事件时宿主回的页是空的, 于是轮询成本与历史长度无关 —— 逐个节点整段重下是打开长会话时最贵的一段。
     */
    public Task<SubagentHistory> RefreshAsync(SessionId id, CancellationToken cancellationToken = default)
        => RefreshCoreAsync(id, waitForConnection: true, cancellationToken)!;

    internal Task<SubagentHistory?> TryRefreshBackgroundAsync(SessionId id, CancellationToken cancellationToken)
        => RefreshCoreAsync(id, waitForConnection: false, cancellationToken);

    private async Task<SubagentHistory?> RefreshCoreAsync(
        SessionId id, bool waitForConnection, CancellationToken cancellationToken)
    {
        SubagentHistory? cached;
        lock (_gate)
            _histories.TryGetValue(id, out cached);
        var refreshed = cached is null
            ? await LoadAsync(id, waitForConnection, cancellationToken).ConfigureAwait(false)
            : await TopUpAsync(id, cached, waitForConnection, cancellationToken).ConfigureAwait(false);
        if (refreshed is null)
            return null;
        lock (_gate)
            _histories[id] = refreshed;
        return refreshed;
    }

    /** 丢掉本机副本重新整段载入(宿主说序号被重排过时用它)。 */
    public async Task<SubagentHistory> ReloadAsync(SessionId id, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _histories.Remove(id);
        return await RefreshAsync(id, cancellationToken);
    }

    /** 目录里已经没有的节点连同历史一起丢掉: 不给关掉的子代理一直占着事件。 */
    public void Retain(IReadOnlySet<SessionId> live)
    {
        lock (_gate)
        {
            foreach (var stale in _histories.Keys.Where(id => !live.Contains(id)).ToList())
                _histories.Remove(stale);
        }
    }

    private async Task<IWorkspaceHost?> ResolveClientAsync(bool waitForConnection, CancellationToken cancellationToken)
        => waitForConnection
            ? await chat.ClientAsync(cancellationToken).ConfigureAwait(false)
            : chat.TryGetConnectedClient();

    private async Task<SubagentHistory?> LoadAsync(
        SessionId id, bool waitForConnection, CancellationToken cancellationToken)
    {
        if (await ResolveClientAsync(waitForConnection, cancellationToken).ConfigureAwait(false) is not { } client)
            return null;
        var loaded = await HostChatSession.LoadReadOnlyHistoryAsync(
            client, chat.Machine, id, chat.Projections, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        // 继承前缀是父会话的历史: 子代理视图只画会话自有区间, 否则转录里会混进父会话的内容。
        var events = loaded.InheritedEventCount > 0
            ? loaded.Events.Where(sessionEvent => sessionEvent.Seq >= loaded.InheritedEventCount).ToList()
            : loaded.Events;
        return new SubagentHistory(events, Math.Max(loaded.NextSeq, loaded.InheritedEventCount), loaded.Cached);
    }

    /** 存一份这个子会话的只读投影增量: 下次重开(含 GUI 重启)只补新增部分。 */
    public Task<ProjectionSaveResult> SaveProjectionAsync(SessionId id, ProjectionSaveRequest request, CancellationToken cancellationToken = default)
        => chat.SaveReadOnlyProjectionAsync(id, request, cancellationToken);

    private async Task<SubagentHistory?> TopUpAsync(
        SessionId id, SubagentHistory history, bool waitForConnection, CancellationToken cancellationToken)
    {
        if (await ResolveClientAsync(waitForConnection, cancellationToken).ConfigureAwait(false) is not RemoteHostClient client)
            return waitForConnection ? history : null;
        var next = history.NextSeq;
        var fresh = new List<SessionEvent>();
        while (true)
        {
            var page = await client.GetSessionSnapshotRangeAsync(id.Value, next, 0, cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            var applied = 0;
            foreach (var sessionEvent in page.Events)
            {
                if (sessionEvent.Seq < next)
                    continue;
                fresh.Add(sessionEvent);
                next = sessionEvent.Seq + 1;
                applied += 1;
            }
            if (applied == 0 || next >= page.TotalEventCount)
                break;
        }
        if (fresh.Count == 0)
            return history;
        var events = new List<SessionEvent>(history.Events.Count + fresh.Count);
        events.AddRange(history.Events);
        events.AddRange(fresh);
        return new SubagentHistory(events, events[^1].Seq + 1);
    }
}
