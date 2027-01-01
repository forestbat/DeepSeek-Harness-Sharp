using Dsh.Agent;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Sdk;

namespace Dsh.Host;

/** Commands, persisted session mutations and subagent inspection. */
internal sealed class HarnessRemoteSessionEditingBackend(HarnessRemoteRuntime runtime, IRemoteAgentBackend agents, HostPtySessions ptys) : IRemoteSessionEditingBackend
{
    public async Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken)
    {
        var commands = runtime.App.Ctx.Get<CommandsService>(CommandsService.ServiceName, false);
        var execution = commands is null ? null : await commands.Execute(runtime.Require(sessionId), line).ConfigureAwait(false);
        if (execution?.Result is CommandResult.Success result)
        {
            RegisterForkedSession(result.Text);
            return new(true, result.Text, result.FollowupPrompt, true);
        }
        return execution?.Result switch
        {
            CommandResult.Error error => new(true, error.Text, error.FollowupPrompt, false),
            _ => new(false, null, null, false),
        };
    }

    private void RegisterForkedSession(string? output)
    {
        if (output is not { Length: > 0 })
            return;
        const string marker = "forked -> ";
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return;
        var rest = output[(start + marker.Length)..];
        var end = rest.IndexOfAny([':', ' ', '\n']);
        var forkedId = end < 0 ? rest : rest[..end];
        if (forkedId.Length == 0 || runtime.Persistence?.Stat(SessionId.Create(forkedId))?.Header is not { } header)
            return;
        runtime.Sessions.Register(new RemoteSessionSummary(
            header.Id.Value, header.Cwd ?? "", HostSessionStatuses.Exited, header.CreatedAt, header.Title, null, header.CreatedAt));
    }

    public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var commands = runtime.App.Ctx.Get<CommandsService>(CommandsService.ServiceName, false)?.List(runtime.Require(sessionId)) ?? [];
        return Task.FromResult<IReadOnlyList<RemoteCommandDescriptor>>([.. commands.Select(command => new RemoteCommandDescriptor(command.Name, command.Description))]);
    }

    public Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        var persistence = runtime.Persistence ?? throw new InvalidOperationException("session persistence is unavailable");
        // 空会话默认不落盘, 但改名是用户明确动作: 先把只含头的日志建出来, 标题才能持久化。
        var header = runtime.Store.Get(id)?.Header ?? persistence.Stat(id)?.Header;
        if (header is not null)
            persistence.RenameSession(header with { Title = title }, title);
        if (runtime.Store.Get(id) is { } session)
            session.Rename(title);
        runtime.Sessions.SetTitle(sessionId, title);
        return Task.CompletedTask;
    }

    /**
     * 会话整条消失: 先结束它的进程, 再删日志与登记。
     * 终端类会话的 PTY 由 daemon 持有, 删除时要连启动记录一起丢掉 —— 只删登记的话, 它还能被重新列出来或按记录复活。
     */
    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        switch (runtime.Sessions.Get(sessionId)?.Kind)
        {
            case HostSessionKinds.Terminal:
            case HostSessionKinds.External:
                await ptys.DeleteAsync(sessionId, cancellationToken).ConfigureAwait(false);
                break;
            case not null:
                await agents.StopAgentAsync(sessionId, cancellationToken).ConfigureAwait(false);
                break;
        }
        (runtime.Persistence ?? throw new InvalidOperationException("session persistence is unavailable")).Delete(SessionId.Create(sessionId));
        runtime.Sessions.Remove(sessionId);
    }

    public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<ApprovalPolicy>(policy, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"unknown approval policy: {policy}", nameof(policy));
        var approvals = runtime.App.Ctx.Get<ApprovalService>(ApprovalService.ServiceName)
            ?? throw new InvalidOperationException("approval service is unavailable");
        approvals.SetPolicy(runtime.Require(sessionId), parsed);
        return Task.CompletedTask;
    }

    /**
     * 会话整段的用户消息时间线: 活会话扫内存, 非活会话按帧扫日志。
     *
     * 客户端要用它在"还没渲染多少历史"的时候就把时间轴画满, 因此这里不能依赖客户端已拿到多少事件。
     * 也不能整份物化: 百万条的会话物化一次的代价随日志长度增长, 而这里只要用户消息
     * —— 逐帧解压、解完就放, 峰值内存只与一帧有关。按日志修订缓存, 同一份日志只扫一遍。
     *
     * 扫一份大日志是同步的磁盘+CPU 活: 留在 JSON-RPC 的读循环上, 客户端紧接着发出的
     * 表头探针/取字节/订阅就全被排在它后面。交给线程池。
     */
    public Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken cancellationToken)
        => Task.Run(() => ReadTimeline(sessionId, cancellationToken), cancellationToken);

    private IReadOnlyList<RemoteTimelineEntry> ReadTimeline(string sessionId, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        IReadOnlyList<SessionTimeline.Entry> entries;
        if (runtime.Store.Get(id) is { } live)
            return Describe(LiveEntries(live, cancellationToken));
        var persistence = runtime.Persistence
            ?? throw new InvalidOperationException("session persistence is unavailable");
        var revision = persistence.Stat(id)?.Revision ?? string.Empty;
        lock (_timelineGate)
        {
            if (_timelines.TryGetValue(id.Value, out var cached) && cached.Revision == revision)
                return cached.Entries;
        }
        entries = FromStoredLog(persistence, id, long.MaxValue, cancellationToken);
        var described = Describe(entries);
        lock (_timelineGate)
            _timelines[id.Value] = (revision, described);
        return described;
    }

    /**
     * 活会话的时间线: 常驻窗口之前的部分来自日志, 窗口之内直接读内存。
     *
     * 不能对活会话直接走 `SessionTimeline.UserMessages(live)`: 那是"整份历史都物化"的老路,
     * 恢复一份百万条事件的会话之后, 一次 `/timestamp` 就等于把整份日志重新读一遍再逐条解码。
     */
    private IReadOnlyList<SessionTimeline.Entry> LiveEntries(Session live, CancellationToken cancellationToken)
    {
        var resident = live.ResidentFrom;
        var persistence = runtime.Persistence
            ?? throw new InvalidOperationException("session persistence is unavailable");
        List<SessionTimeline.Entry> entries = resident > 0
            ? [.. FromStoredLog(persistence, live.Header.Id, resident, cancellationToken),
               .. SessionTimeline.FromEvents(live.SnapshotEvents(resident, live.Seq))]
            : [.. SessionTimeline.FromEvents(live.SnapshotEvents())];
        var ranges = live.RevertedRanges;
        return [.. entries.Where(entry => !SessionTimeline.Contains(ranges, entry.Seq))];
    }

    /**
     * 日志里的用户消息, 只扫到 `toSeqExclusive`(活会话只扫常驻窗口之前的那半份)。
     *
     * 只解用户消息与回退这两类记录(见 `ISessionPersistence.ScanTimelineEvents`): 时间轴要的只是"我说过的话"
     * 与回退区间, 而流式 chunk 占了日志里的绝大多数事件 —— 为它们把整份日志解成事件是不必要的。
     *
     * 回退只追加, 被收掉的用户消息仍在日志里但已经不是"我说过的话": 区间与内存会话的
     * `Session.RevertedRanges` 同一套算法(回退事件自己也算区间的上界), 扫完再统一滤掉。
     */
    private static IReadOnlyList<SessionTimeline.Entry> FromStoredLog(
        ISessionPersistence persistence, SessionId id, long toSeqExclusive, CancellationToken cancellationToken)
    {
        if (persistence.ScanTimelineEvents(id, toSeqExclusive, cancellationToken) is { } scanned)
            return EntriesOf(scanned.Events, toSeqExclusive, cancellationToken);
        // 后端没有快速路径: 退回整份读, 之后与快速路径同一套筛选。
        using var handle = persistence.Open(id, SessionAccess.Read);
        return EntriesOf(handle.Read(), toSeqExclusive, cancellationToken);
    }

    private static IReadOnlyList<SessionTimeline.Entry> EntriesOf(
        IReadOnlyList<SessionEvent> records, long toSeqExclusive, CancellationToken cancellationToken)
    {
        var entries = new List<SessionTimeline.Entry>();
        var reverted = new List<(long From, long To)>();
        foreach (var sessionEvent in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sessionEvent.Seq >= toSeqExclusive)
                break;
            if (sessionEvent.Type == SessionEventTypes.SessionRevert)
            {
                if (sessionEvent.Data is SessionRevertPayload revert)
                    reverted.Add((revert.TargetSeq, sessionEvent.Seq));
                continue;
            }
            if (sessionEvent.Type != SessionEventTypes.UserMessage)
                continue;
            var text = SessionTimeline.UserText(sessionEvent);
            if (text.Length > 0)
                entries.Add(new SessionTimeline.Entry(sessionEvent.Seq, sessionEvent.Time, text));
        }
        return reverted.Count == 0
            ? entries
            : [.. entries.Where(entry => !SessionTimeline.Contains(reverted, entry.Seq))];
    }

    private static IReadOnlyList<RemoteTimelineEntry> Describe(IReadOnlyList<SessionTimeline.Entry> entries)
        => [.. entries.Select(entry => new RemoteTimelineEntry(entry.Seq, entry.Time, SessionTimeline.Preview(entry.Text)))];

    private readonly Lock _timelineGate = new();

    private readonly Dictionary<string, (string Revision, IReadOnlyList<RemoteTimelineEntry> Entries)> _timelines = [];

    /** 子会话的创建时刻: 它永不改变, 记住就不会在每秒一次的目录刷新里给每个子代理 stat 一次磁盘。 */
    private readonly Dictionary<SessionId, long> _createdAt = [];

    public async Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken)
    {
        var subagents = runtime.App.Ctx.Get<ISubagentService>(ISubagentService.ServiceName, false);
        if (subagents is null)
            return [];
        var entries = await subagents.ListDescendantsAsync(SessionId.Create(rootSessionId), signal: cancellationToken).ConfigureAwait(false);
        return [.. entries.OfType<SubagentListEntry.Child>().Select(child =>
        {
            var live = subagents.GetLive(child.Id);
            var createdAt = live?.Session.Header.CreatedAt ?? CreatedAtOf(child.Id);
            return new RemoteSubagentInfo(child.Id.Value, child.Parent?.Value, child.Depth ?? 1, child.Mode, child.Label,
                child.HasChildren, live is not null, createdAt);
        })];
    }

    private long CreatedAtOf(SessionId id)
    {
        long known;
        lock (_createdAt)
        {
            if (_createdAt.TryGetValue(id, out known))
                return known;
        }
        // 还没落盘的子会话此刻 stat 不到: 那就先给 0, 不写进缓存, 下次再问(写进去就永远停在 0 了)。
        known = runtime.Persistence?.Stat(id)?.Header.CreatedAt ?? 0;
        if (known > 0)
        {
            lock (_createdAt)
                _createdAt[id] = known;
        }
        return known;
    }

    /**
     * 会话全文检索: 索引与库都在宿主这边, 客户端不必为了侧栏搜索打开会话库。
     * 检索会读历史日志(首次建索引), 放到线程池上跑, 免得占住 JSON-RPC 的读循环。
     */
    public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var service = runtime.App.Ctx.Get<Dsh.SessionQuery.SessionQueryService>(Dsh.SessionQuery.SessionQueryService.ServiceName, false);
        if (service is null || string.IsNullOrWhiteSpace(query))
            return Task.FromResult<IReadOnlyList<RemoteSessionSearchHit>>([]);
        var take = Math.Max(1, limit);
        return Task.Run<IReadOnlyList<RemoteSessionSearchHit>>(() =>
            [.. service.Search(query, take, cancellationToken).Select(hit => new RemoteSessionSearchHit(hit.SessionId, hit.Seq, hit.Type, hit.Snippet))],
            cancellationToken);
    }

    public Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("queued message text cannot be empty", nameof(text));
        if (runtime.Registry.Get(SessionId.Create(sessionId)) is not AgentLoopAgent loop)
            return Task.FromResult(new RemoteInboxMutationResult(false, "unavailable"));
        var updated = loop.Inbox.ReplaceText(MessageId.Create(messageId), text);
        return Task.FromResult(new RemoteInboxMutationResult(updated, updated ? "edited" : "consumed"));
    }

    public Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken)
    {
        if (runtime.Registry.Get(SessionId.Create(sessionId)) is not AgentLoopAgent loop)
            return Task.FromResult(new RemoteInboxMutationResult(false, "unavailable"));
        var removed = loop.Inbox.Remove(MessageId.Create(messageId));
        return Task.FromResult(new RemoteInboxMutationResult(removed, removed ? "canceled" : "consumed"));
    }

    public Task<RemoteSessionSummary> SetSessionReadStateAsync(
        string sessionId, int? acknowledgeThroughTurn, bool? manualUnread, CancellationToken cancellationToken)
    {
        if (runtime.Sessions.Get(sessionId) is null)
        {
            var id = SessionId.Create(sessionId);
            var header = runtime.Store.Get(id)?.Header ?? runtime.Persistence?.Stat(id)?.Header;
            if (header is not null)
            {
                runtime.Sessions.Register(new RemoteSessionSummary(
                    header.Id.Value, HostSessionKinds.Harness, HostAgentKinds.Dsharp, header.Cwd, header.Title,
                    runtime.Registry.Get(id) is { } live ? (live.Status == AgentStatus.Running ? HostSessionStatuses.Running : HostSessionStatuses.Idle) : HostSessionStatuses.Exited,
                    header.CreatedAt, header.CreatedAt, 0, null));
            }
        }
        return Task.FromResult(runtime.Sessions.SetReadState(sessionId, acknowledgeThroughTurn, manualUnread));
    }
}
