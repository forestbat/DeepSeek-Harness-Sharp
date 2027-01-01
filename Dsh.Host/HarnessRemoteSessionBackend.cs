using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.Runtime.Events;
using Dsh.Agent;

namespace Dsh.Host;

/** Core harness sessions and their ordered history/live event stream. */
internal sealed class HarnessRemoteSessionBackend(HarnessRemoteRuntime runtime, ExternalAgentSessions agents)
    : IRemoteSessionBackend, IRemoteLogSliceBackend, IRemoteLogChunkBackend
{
    public bool SupportsSessionOptions => true;

    public bool SupportsMessageCorrelation => true;
    public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
    {
        var byId = new Dictionary<string, RemoteSessionSummary>(StringComparer.Ordinal);
        var snapshots = runtime.Persistence?.List() ?? [];
        foreach (var snapshot in snapshots)
        {
            // 空会话(还没有事件)不落盘, 但内存里可能存在: 只有写过事件的会话才出现在列表里。
            // EventCount 为 null 表示磁盘上的日志(实现不为此数事件), 不能当作空会话丢掉。
            if (snapshot.Header.IsSubagent || snapshot.EventCount == 0)
                continue;
            byId[snapshot.Header.Id.Value] = MergeReadState(snapshot.Header.Id.Value, Describe(snapshot.Header));
        }
        foreach (var agent in runtime.Registry.List())
        {
            // 空会话判定只看序号: SnapshotEvents() 在窗口会话里会把整份日志按页读回来, 而这里只想知道有没有事件。
            if (agent.Session.Header.IsSubagent || agent.Session.Seq == 0)
                continue;
            byId[agent.Id.Value] = MergeReadState(agent.Id.Value, Describe(agent));
        }
        return Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([.. byId.Values.OrderByDescending(info => info.UpdatedAt)]);
    }

    public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
        => CreateSessionAsync(new RemoteSessionCreateRequest(cwd, route, provider), cancellationToken);

    public async Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken)
    {
        var resolved = HostPathPolicy.Expand(request.Cwd);
        var defaults = runtime.DefaultAgentOptions;
        // 用户此刻选的模型就是这个新会话的初始选择; 缺省字段时用宿主默认补齐。
        var options = HostModelSelection.AgentOptionsFor(request.Route);
        if (options is null && request.Route is { } partialRoute)
        {
            options = new AgentOptions(
                string.IsNullOrWhiteSpace(partialRoute.Provider) ? defaults.Provider : partialRoute.Provider,
                string.IsNullOrWhiteSpace(partialRoute.Model) ? defaults.Model : partialRoute.Model,
                string.IsNullOrWhiteSpace(partialRoute.ReasoningEffort)
                    ? defaults.ReasoningEffort
                    : ReasoningEffortId.Create(partialRoute.ReasoningEffort),
                defaults.MaxTokens);
        }
        var handle = await runtime.Registry.Create(
            new CreateAgentOptions(Cwd: resolved, AgentOptions: options ?? defaults, DelegationDepth: request.DelegationDepth),
            cancellationToken).ConfigureAwait(false);
        runtime.Own(handle);
        runtime.Track(handle.Agent);
        HostModelSelection.BindProvider(runtime, handle.Agent.Id.Value, request.Provider);
        // 新建会话: 客户端的当前选择就是它的初始选择(用户此刻确实选了它)。
        HostModelSelection.SelectRoute(handle.Agent, request.Route);
        HostModelSelection.RememberRoute(runtime, handle.Agent.Id.Value, request.Route);
        return Describe(handle.Agent);
    }

    /**
     * 接上一个会话: 读整份日志并折叠(`AgentLoop.Resume` 是同步的, 见下)。
     *
     * 这段是同步的磁盘+CPU 活(百万条会话几秒)。留在 JSON-RPC 的读循环上做完, 客户端同时发出的
     * "取表头 / 取切片"就全被排在它后面 —— 表头请求会被排在那些页后面。
     * 交给线程池之后两者真正并行, 打开时间从"和"降到"较大者"。
     */
    public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
        => Task.Run(() => ResumeBlocking(sessionId, route, provider), cancellationToken);

    private RemoteSessionSummary ResumeBlocking(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider)
    {
        var id = SessionId.Create(sessionId);
        if (runtime.Registry.Get(id) is { } live)
        {
            // 活会话也要按本次客户端的规格重新绑定: 同一个宿主上可能有另一个客户端带着自己的 key 接手它。
            // 但模型不跟着变 —— 会话用什么模型只由用户在该会话里的选择决定。
            HostModelSelection.BindProvider(runtime, sessionId, provider);
            HostModelSelection.RememberRoute(runtime, sessionId, route);
            runtime.Track(live);
            // 接上之后(客户端这时要么在取历史要么已经取完)请后端在后台收拾日志: 碎帧合并成预算大小的粗帧。
            // 有人在按字节取这段日志时后端会收手, 所以这一次打开不受影响; 空闲下来的下一次打开就是粗帧。
            runtime.Persistence?.CompactInBackground(id);
            return Describe(live);
        }
        AgentHandle handle;
        try
        {
            handle = runtime.Registry.Resume(new ResumeAgentOptions(id, runtime.DefaultAgentOptions), CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            // 续不上会话时必须留下"宿主这一侧看到了什么": 客户端只拿到一句话, 真正的判据(存储里有没有这条)在这里。
            runtime.App.Ctx.LoggerFor("host").Warn(
                $"resume {sessionId} failed from {runtime.Persistence?.GetType().Name ?? "(no persistence)"}: {error.Message}");
            throw;
        }
        runtime.Own(handle);
        runtime.Track(handle.Agent);
        HostModelSelection.BindProvider(runtime, sessionId, provider);
        HostModelSelection.RememberRoute(runtime, sessionId, route);
        runtime.Persistence?.CompactInBackground(id);
        return Describe(handle.Agent);
    }

    /**
     * 返回历史的一段; 分页由 RemoteHostServer 按请求头给的条数/字节上限切, 所以这里的 TotalEventCount 是整段条数。
     *
     * fromEvent/maxEvents 是**范围**而不是"整段历史再切": 会话有一百多万条事件时, 每次翻页都整份物化一遍
     * 等于把峰值内存与耗时都乘以页数(能把宿主顶到 OOM)。窗口会话按页读前缀, 这里只取被请求的那一段。
     * 请求没给条数上限(maxEvents <= 0)时按日志自己的帧边界给一页: 不把剩余事件无限地一次交出去。
     *
     * 取快照是同步的磁盘/CPU 活(内存会话要切片并序列化, 落盘会话要读日志), 交给线程池:
     * 留在 JSON-RPC 读循环上会把同时到达的 resume/整段打开请求全部排在它后面。
     */
    public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(
        string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
        => Task.Run(() => ReadSnapshot(sessionId, fromEvent, maxEvents), cancellationToken);

    private RemoteSessionSnapshot ReadSnapshot(string sessionId, long fromEvent, int maxEvents)
    {
        var id = SessionId.Create(sessionId);
        var approvals = runtime.App.Ctx.Get<ApprovalService>(ApprovalService.ServiceName, false);
        var (logLength, revision, inherited) = LogStamp(id);
        if (runtime.Store.Get(id) is { } session)
        {
            var total = session.Seq;
            var (from, to) = SnapshotPage(id, total, fromEvent, maxEvents);
            return new RemoteSessionSnapshot(
                session.Header,
                session.SnapshotEvents(from, to),
                total,
                approvals?.EffectivePolicy(session).ToString(),
                logLength,
                revision,
                session.InheritedEventCount);
        }
        // 会话不在内存里时也要窗口化: 只为一个策略值和一页历史把大批量日志整段解析成事件不划算。
        // 有帧索引时连读句柄都不开(打开读句柄会为了知道条数把整份日志解析一遍), 按帧切一段自己解。
        var persistence = runtime.Persistence;
        var requestedFrom = Math.Max(0, fromEvent);
        var pageEnd = maxEvents > 0 ? null : persistence?.SnapshotPageEnd(id, requestedFrom);
        var pageEvents = maxEvents > 0
            ? maxEvents
            : pageEnd is { } bounded && bounded > requestedFrom ? (int)Math.Min(int.MaxValue, bounded - requestedFrom) : 0;
        if (persistence is { } stored && stored.TryReadLogSlice(id, requestedFrom, pageEvents) is { } slice)
        {
            var total = slice.TotalEventCount;
            var from = Math.Clamp(requestedFrom, 0, total);
            var limit = pageEnd ?? (maxEvents > 0 ? from + maxEvents : total);
            var to = Math.Clamp(limit, from, total);
            var sliced = SessionLogSliceParser.Parse(slice.Bytes, slice.FromSeq)
                .Where(sessionEvent => sessionEvent.Seq >= from && sessionEvent.Seq < to)
                .ToList();
            return new RemoteSessionSnapshot(
                slice.Header, sliced, total, approvals?.EffectivePolicy(sliced).ToString(),
                logLength, revision, inherited);
        }
        using var handle = persistence?.Open(id, SessionAccess.Read)
            ?? throw new InvalidOperationException($"unknown session: {sessionId}");
        var window = persistence.TryOpenWindow(id);
        var known = window?.TotalEvents ?? handle.Count;
        var (start, end) = SnapshotPage(id, known, fromEvent, maxEvents);
        var events = handle.Read(start, end - start);
        // 只为一个策略值重建整篇派生状态(surface 折叠等)不划算: 策略就藏在事件流里。
        return new RemoteSessionSnapshot(
            handle.Header, events, known, approvals?.EffectivePolicy(events).ToString(), logLength, revision,
            handle.InheritedEventCount);
    }

    /**
     * 这一段事件的绝对序号区间 [from, to): 起点夹在历史范围内。
     *
     * maxEvents > 0 按条数截; 没给上限(0) 时按日志自己的帧边界给一页, 未落盘的尾巴整段给 ——
     * 一页多大因此由日志的分段决定, 不另设页条数/页字节常量, 也不会一次交出全部剩余事件。
     */
    private (long From, long To) SnapshotPage(SessionId id, long total, long fromEvent, int maxEvents)
    {
        var from = Math.Clamp(fromEvent, 0, total);
        if (maxEvents > 0)
            return (from, Math.Min(total, from + maxEvents));
        var end = runtime.Persistence?.SnapshotPageEnd(id, from) ?? total;
        return (from, Math.Clamp(end, from, total));
    }

    /**
     * 日志的修订标识: 已落盘字节数 + 文件戳记(长度/修改时间/创建时间), 每次 stat 就够, 不解压日志。
     * 客户端用它判断投影缓存是否还对得上: 追加只会让长度变大, 回退会让长度变小或戳记变化。
     *
     * 顺带回报继承前缀条数(fork/续接的子会话前若干条来自父会话): 客户端据此只显示会话自有区间,
     * 否则子会话转录里会混进父会话的历史。
     */
    private (long Length, string Revision, long InheritedEventCount) LogStamp(SessionId id)
    {
        if (runtime.Persistence?.Stat(id) is not { } stat)
            return (0, "", 0);
        return (stat.SizeBytes ?? 0, stat.Revision, stat.InheritedEventCount);
    }

    /**
     * 一段历史, 以日志字节交付: 只按帧索引切磁盘上的字节, 不解压、不物化、不序列化。
     *
     * 会话在内存里也只切磁盘: 内存里的尾巴可能在落盘批量里还没写出, 那几条由实时事件流补, 与切片按序号接上。
     *
     * 切一片是同步的磁盘活(逐帧 seek+read), 留在 JSON-RPC 的读循环上会把客户端并发的各片排成一串;
     * 交给线程池之后它们真正并行。
     */
    public Task<RemoteLogSlice> GetSessionLogSliceAsync(
        string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
        => Task.Run(() => ReadLogSlice(sessionId, fromEvent, maxEvents), cancellationToken);

    private RemoteLogSlice ReadLogSlice(string sessionId, long fromEvent, int maxEvents)
    {
        var id = SessionId.Create(sessionId);
        var persistence = runtime.Persistence
            ?? throw new InvalidOperationException($"session storage is unavailable: {sessionId}");
        var slice = persistence.TryReadLogSlice(id, fromEvent, maxEvents)
            ?? throw new InvalidOperationException($"session history is not readable as bytes: {sessionId}");
        var (policy, total) = ActiveSessionMeta(id, slice.TotalEventCount);
        return new RemoteLogSlice(
            slice.Bytes, slice.Header, slice.FromSeq, slice.EventCount, total, policy,
            slice.ContentHash);
    }

    /**
     * 一段历史, 按**字节区间**交付: 只按帧索引切一段连续字节, 不解压、不物化、不序列化。
     *
     * 与切片同一个理由交给线程池: 切一段是同步的磁盘活(一条事件一帧的日志上要连续读上百万个小帧),
     * 留在 JSON-RPC 的读循环上会把客户端并发的 K 段排成一串。
     */
    public Task<RemoteLogChunk> GetSessionLogChunkAsync(
        string sessionId, long fromByte, int maxBytes, CancellationToken cancellationToken)
        => Task.Run(() => ReadLogChunk(sessionId, fromByte, maxBytes), cancellationToken);

    private RemoteLogChunk ReadLogChunk(string sessionId, long fromByte, int maxBytes)
    {
        var id = SessionId.Create(sessionId);
        var persistence = runtime.Persistence
            ?? throw new InvalidOperationException($"session storage is unavailable: {sessionId}");
        var chunk = persistence.TryReadLogChunk(id, fromByte, maxBytes)
            ?? throw new InvalidOperationException($"session history is not readable as byte ranges: {sessionId}");
        var (policy, total) = ActiveSessionMeta(id, chunk.TotalEventCount);
        return new RemoteLogChunk(
            chunk.Bytes, chunk.Header, chunk.FromByte, chunk.NextByte, chunk.TotalBytes,
            chunk.FromSeq, chunk.EventCount, total, chunk.ContentHash, policy);
    }

    private (string? Policy, long Total) ActiveSessionMeta(SessionId id, long diskTotal)
    {
        var approvals = runtime.App.Ctx.Get<ApprovalService>(ApprovalService.ServiceName, false);
        return runtime.Store.Get(id) is { } active
            ? (approvals?.EffectivePolicy(active).ToString(), Math.Max(diskTotal, active.Seq))
            : (null, diskTotal);
    }

    public async Task<RemoteSessionSummary> CreateSessionForClientAsync(
        RemoteSessionCreateRequest request,
        string? clientName,
        CancellationToken cancellationToken)
    {
        var summary = await CreateSessionAsync(request, cancellationToken).ConfigureAwait(false);
        RecordClientContext(summary.Id, clientName);
        return summary;
    }

    public async Task<RemoteSessionSummary> CreateSessionForClientAsync(
        string cwd,
        RemoteModelRoute? route,
        RemoteProviderSpec? provider,
        string? clientName,
        CancellationToken cancellationToken)
    {
        var summary = await CreateSessionAsync(cwd, route, provider, cancellationToken).ConfigureAwait(false);
        RecordClientContext(summary.Id, clientName);
        return summary;
    }

    public async Task<RemoteSessionSummary> ResumeSessionForClientAsync(
        string sessionId,
        RemoteModelRoute? route,
        RemoteProviderSpec? provider,
        string? clientName,
        CancellationToken cancellationToken)
    {
        var summary = await ResumeSessionAsync(sessionId, route, provider, cancellationToken).ConfigureAwait(false);
        RecordClientContext(summary.Id, clientName);
        return summary;
    }

    public Task SendMessageForClientAsync(
        string sessionId,
        string text,
        IReadOnlyList<RemoteImageBlock> images,
        MessageAttribution? attribution,
        string? clientName,
        CancellationToken cancellationToken)
        => SendMessageForClientAsync(sessionId, text, images, attribution, clientName, messageId: null, cancellationToken);

    public Task SendMessageForClientAsync(
        string sessionId,
        string text,
        IReadOnlyList<RemoteImageBlock> images,
        MessageAttribution? attribution,
        string? clientName,
        string? messageId,
        CancellationToken cancellationToken)
    {
        RecordClientContext(sessionId, clientName);
        return SendMessageAsync(sessionId, text, images, attribution, messageId, cancellationToken);
    }

    private void RecordClientContext(string sessionId, string? clientName)
    {
        if (HarnessClientKinds.FromClientName(clientName) is { } clientKind
            && runtime.Store.Get(SessionId.Create(sessionId)) is { } session)
        {
            SessionClientContext.SetClient(session, clientKind);
        }
    }

    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
        => SendMessageAsync(sessionId, text, images, attribution: null, messageId: null, cancellationToken);

    public Task SendMessageAsync(
        string sessionId,
        string text,
        IReadOnlyList<RemoteImageBlock> images,
        MessageAttribution? attribution,
        CancellationToken cancellationToken)
        => SendMessageAsync(sessionId, text, images, attribution, messageId: null, cancellationToken);

    public Task SendMessageAsync(
        string sessionId,
        string text,
        IReadOnlyList<RemoteImageBlock> images,
        MessageAttribution? attribution,
        string? messageId,
        CancellationToken cancellationToken)
    {
        var senderLabel = attribution is null
            ? null
            : string.IsNullOrWhiteSpace(attribution.Sender.DisplayName)
                ? attribution.Sender.Id
                : attribution.Sender.DisplayName;
        if (agents.IsAcp(sessionId))
        {
            agents.Prompt(sessionId, text, attribution, messageId);
            return Task.CompletedTask;
        }
        var content = new List<ContentBlock>();
        if (senderLabel is not null)
            content.Add(new TextBlock($"[{senderLabel}]"));
        if (text.Length > 0)
            content.Add(new TextBlock(text));
        if (images.Count > 0 && runtime.App.Ctx.Get<IAttachmentStore>(FileAttachmentStore.ServiceName, false) is { } store)
        {
            foreach (var image in images)
                content.Add(new ImageBlock(store.Put(Convert.FromBase64String(image.Base64), image.MediaType, image.Width, image.Height, image.Name)));
        }
        var source = attribution is not null
            ? AgentEnvelopeFactory.CreateRemoteRoomPromptSource()
            : null;
        var userMessage = MessageFactory.CreateUserMessage(content, source);
        if (!string.IsNullOrWhiteSpace(messageId))
            userMessage = userMessage with { Id = MessageId.Create(messageId) };
        var agent = runtime.Require(sessionId);
        if (attribution is not null && agent is AgentLoopAgent loopAgent)
            loopAgent.SetMessageAttribution(userMessage.Id, attribution);
        agent.Followup(userMessage);
        return Task.CompletedTask;
    }

    /** Interrupt abandons this turn and cancels its outstanding approval/question decisions. */
    public Task InterruptAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (agents.IsAcp(sessionId))
            return agents.CancelAsync(sessionId, cancellationToken);
        runtime.Require(sessionId).Cancel(new AgentCancelCause.User());
        runtime.App.Ctx.LoggerFor("host").Info($"session stop: session={sessionId} cause=user");
        runtime.Pending.CancelSession(sessionId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var tools = runtime.App.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return Task.FromResult<IReadOnlyList<string>>([]);
        var scope = runtime.Registry.Get(SessionId.Create(sessionId))?.ScopeKey;
        IReadOnlyList<string> names = [.. tools.Schemas(scope).Select(schema => schema.Name)];
        return Task.FromResult(names);
    }

    /** Install live listeners before taking history so subscribe replies cannot lose subsequent events. */
    public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        var session = runtime.Store.Get(id);
        var stored = session is null ? runtime.Persistence?.Stat(id) : null;
        if (session is null && stored is null)
            throw new InvalidOperationException($"unknown session: {sessionId}");
        var reset = fromSeq > (session?.Seq ?? stored?.EventCount ?? long.MaxValue);
        var buffer = Channel.CreateUnbounded<RemoteSessionEvent>();
        var unsubscribe = runtime.App.Ctx.On<SessionEventNotification>(notification =>
        {
            if (notification.Session.Id == id)
                buffer.Writer.TryWrite(new RemoteSessionEvent(sessionId, notification.Event));
        });
        // 号被别的写者接管过: 已发出去的序号整体平移, 客户端按 Reset 信号从日志重放一遍即可。
        var unsubscribeRenumber = runtime.App.Ctx.On<SessionRenumberNotification>(notification =>
        {
            if (notification.Session.Id == id)
                buffer.Writer.TryWrite(new RemoteSessionEvent(sessionId, Reset: true));
        });

        ValueTask Release()
        {
            unsubscribeRenumber();
            unsubscribe();
            buffer.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
        try
        {
            var start = reset ? 0 : fromSeq;
            var total = session?.Seq ?? stored?.EventCount;
            // 客户端通常已经拿到整段快照再来订阅: 起点追平条数时没必要为一片空白解析整份日志。
            // 起点落后时只读 [start, total) —— 带长度的读走命中帧, 不必展开整份日志。
            var history = session is not null
                ? session.SnapshotEvents(start)
                : total is { } known && start >= known
                    ? []
                    : ReadPersisted(id, start, total);
            return Task.FromResult(new RemoteHostStream<RemoteSessionEvent>(
                LiveEventsAsync(sessionId, history, buffer, fromSeq, reset, cancellationToken), Release));
        }
        catch
        {
            Release().GetAwaiter().GetResult();
            throw;
        }
    }

    private static async IAsyncEnumerable<RemoteSessionEvent> LiveEventsAsync(
        string sessionId,
        IReadOnlyList<SessionEvent> history,
        Channel<RemoteSessionEvent> buffer,
        long fromSeq,
        bool reset,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var next = reset ? 0 : fromSeq;
        if (reset)
            yield return new RemoteSessionEvent(sessionId, Reset: true);
        foreach (var sessionEvent in history)
        {
            next = sessionEvent.Seq + 1;
            yield return new RemoteSessionEvent(sessionId, sessionEvent);
        }
        await foreach (var item in buffer.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!item.Reset && item.Event is { } current && current.Seq < next)
                continue;
            next = item.Reset ? 0 : (item.Event?.Seq ?? next - 1) + 1;
            yield return item;
        }
    }

    private RemoteSessionSummary Describe(IAgent agent)
    {
        var header = agent.Session.Header;
        return MergeReadState(header.Id.Value, new RemoteSessionSummary(
            header.Id.Value, header.Cwd ?? "", agent.Status.ToString(), header.CreatedAt,
            header.Title, Summarize(agent.Session), LastEventTime(agent.Session)));
    }

    private static RemoteSessionSummary Describe(SessionHeader header)
        => new(header.Id.Value, header.Cwd ?? "", "Idle", header.CreatedAt, header.Title, null, header.CreatedAt);

    private RemoteSessionSummary MergeReadState(string sessionId, RemoteSessionSummary summary)
    {
        if (runtime.Sessions.Get(sessionId) is not { } registered)
            return summary;
        return summary with
        {
            CompletedTurn = registered.CompletedTurn,
            LastCompletionFailed = registered.LastCompletionFailed,
            ReadTurn = registered.ReadTurn,
            ManualUnread = registered.ManualUnread,
        };
    }

    /** 最近一条非空的用户消息; 只看常驻尾窗, 否则窗口化恢复的会话会为一句摘要把整份日志按页读回来。 */
    private static string? Summarize(Session session)
    {
        for (var seq = session.Seq - 1; seq >= session.ResidentFrom; seq--)
        {
            // 先看类型: 负载是惰性回读的, 对尾窗里每条事件取一次 `Data` 就是每条一次解压+解码。
            if (session.EventAt(seq) is not { Type: SessionEventTypes.UserMessage } sessionEvent)
                continue;
            if (sessionEvent.Data is not UserMessagePayload { Message.Source: UserMessageSource } user)
                continue;
            var text = string.Concat(user.Message.Content.OfType<TextBlock>().Select(block => block.Text));
            if (text.Length > 0)
                return text.Length > 120 ? text[..120] : text;
        }
        return null;
    }

    /** 最后事件时间; 播种会话(fork)的最后一条事件带着父会话的旧时间, 所以以创建时间为下界。 */
    private static long LastEventTime(Session session)
    {
        // 只取最后一条: SnapshotEvents() 在窗口会话里等于把整份日志读回来。
        var seq = session.Seq;
        var last = seq > 0 ? session.EventAt(seq - 1) : null;
        return last is null ? session.Header.CreatedAt : Math.Max(last.Time, session.Header.CreatedAt);
    }


    private IReadOnlyList<SessionEvent> ReadPersisted(SessionId id, long fromSeq, long? totalEvents)
    {
        using var handle = runtime.Persistence?.Open(id, SessionAccess.Read);
        if (handle is null)
            return [];
        // 带上长度: 句柄据此只解压在范围内命中帧(索引可信时是几十毫秒), 而不是把整份日志展开成事件数组。
        // 总量未知(实现不数事件)时才退回无长度的整份读。
        return totalEvents is { } total ? handle.Read(fromSeq, total - fromSeq) : handle.Read(fromSeq);
    }
}

