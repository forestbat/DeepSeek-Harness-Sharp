using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Agent;

/**
 * 打开一个已存在的会话: **有折叠检查点才窗口化**, 否则整份恢复。
 *
 * 这是宿主、TUI、GUI 宿主服务与离线探针共用的那一条路径 —— 以前它写在 `AgentLoop` 里(private),
 * 于是"打开性能基准"只能按同样的顺序把同一批产品函数再调一遍; 现在基准调的就是产品本身。
 */
public static class SessionRestore
{
    public static Session Restore(
        SessionId id,
        ISessionPersistence persistence,
        ISessionHandle handle)
    {
        var adopted = persistence.TryLoadSurfaceFold(id);
        if (adopted is not null && persistence.TryOpenWindow(id) is { } paged)
        {
            // 中断收尾只看尾部: 未闭合的 turn / 悬空工具调用只可能出现在最后。
            // 第二个参数是"传入列表内的偏移": 窗口会话里自有的起点是 ResidentFrom, 所以 fork 种子前缀
            // 在窗口内那一段要按 (inherited - ResidentFrom) 跳过, 否则会给冻结前缀补合成事件。
            var closers = SessionRepair.InterruptedTurnClosers(
                paged.Resident,
                Math.Max(0, handle.InheritedEventCount - paged.ResidentFrom));
            var resident = closers.Count > 0 ? [.. paged.Resident, .. closers] : paged.Resident;
            // 旧检查点里没有请求头/请求上下文(那时还不进快照): 从日志尾部往前找最近的那两条补上,
            // 而不是"缺这两项就整份恢复"—— 那会把 2 秒的冷启动变成 5 秒, 换来一个后台就能补的字段。
            var needsBackfill = adopted.RequestHeader is null || adopted.RequestContext is null || !adopted.OffloadTracked;
            var coordinator = needsBackfill ? new BackfillCoordinator(persistence, id) : null;
            // 检查点里的表面折叠结果直接用: 这条路径因此不必再折前缀(那是 5–21s 的量级)。
            var windowed = Session.FromWindowWithOffloadSyncCallback(id,
                paged with { Resident = resident, TotalEvents = paged.TotalEvents + closers.Count },
                handle.Header, handle.InheritedEventCount, adopted,
                deferOffloadSync: !adopted.OffloadTracked,
                coordinator is { } active && !adopted.OffloadTracked && adopted.TotalEvents > 0 ? active.OnOffloadSynced : null);
            coordinator?.StartInitial(windowed, adopted.OffloadTracked);
            return windowed;
        }
        var persisted = handle.Read();
        // 只对"本会话自有"的事件补中断收尾; 种子(fork 前缀)是冻结历史, 不在其中(见 InterruptedTurnClosers)。
        var fullClosers = SessionRepair.InterruptedTurnClosers(persisted, handle.InheritedEventCount);
        var events = fullClosers.Count > 0 ? [.. persisted, .. fullClosers] : persisted;
        var restored = Session.FromRestore(id, events, handle.Header, handle.InheritedEventCount);
        SaveCheckpointAfterFullRestore(persistence, id, restored, handle.Count);
        return restored;
    }

    /**
     * 表面已经折到日志末尾时把检查点落一份: 下一次打开只补新事件, 不必把整条历史再折一遍。
     *
     * 库后端 15 万条事件的会话在这里折过一次却不落盘, 每次启动都要重折(几十秒);
     * 两个后端的 `SaveSurfaceFold` 都会把快照按已落盘条数裁一遍(`ClipTo`), 恢复时补的合成事件不会写进检查点。
     */
    internal static void SaveFoldCheckpoint(ISessionPersistence persistence, SessionId id, Session session)
    {
        if (!session.FoldToEnd() || session.FoldSnapshot() is not { } fold)
            return;
        persistence.SaveSurfaceFold(id, fold);
    }

    /**
     * 整份恢复刚把整条日志折完: 趁现在写一次检查点, 下次冷启动就能走窗口化(读尾窗 + 用检查点),
     * 不必再把整份日志解析一遍。没有检查点就得把整份日志解析一遍, 那是冷启动里最贵的一段。
     *
     * 只在**折叠确实跟到日志末尾**时写(`FoldToEnd`), 其余情形宁可不写: 半截的检查点会让下次
     * 窗口化打开少一截历史, 而界面上看不出来。至于"恢复时补的收尾事件还没落盘"那一层, 在这里按已落盘条数
     * 裁掉(`TotalEvents` 与节点都是): 两个后端都要求检查点不得指向日志之外, 库后端更是整份拒收 ——
     * 裁在这里, 才有同样的一份检查点写下去(否则每次恢复都白折一遍)。
     */
    private static void SaveCheckpointAfterFullRestore(
        ISessionPersistence persistence, SessionId id, Session restored, long storedCount)
    {
        if (storedCount <= 0 || !restored.FoldToEnd() || restored.FoldSnapshot() is not { } fold)
            return;
        if (fold.ClipTo(storedCount) is { } durable)
            persistence.SaveSurfaceFold(id, durable);
    }

    private sealed class BackfillCoordinator(
        ISessionPersistence persistence,
        SessionId id)
    {
        private readonly Lock _saveGate = new();
        private Session? _session;
        private bool _initialDone;

        public void StartInitial(Session session, bool offloadTracked)
        {
            _session = session;
            _ = Task.Run(() => RunInitialAsync(session, offloadTracked), CancellationToken.None);
        }

        public void OnOffloadSynced()
        {
            lock (_saveGate)
            {
                if (!Volatile.Read(ref _initialDone) || _session is not { } session)
                    return;
                SaveBackfilledFoldIfNeeded(persistence, id, session, hasProgress: true);
            }
        }

        private async Task RunInitialAsync(Session session, bool offloadTracked)
        {
            const int page = 4096;
            const int maxPages = 16;
            await Task.Yield();
            if (!offloadTracked)
                TrySyncPrefixOffloads(session);
            var adoptedMeta = BackfillHeaderAndContext(persistence, id, session, page, maxPages);
            lock (_saveGate)
            {
                Volatile.Write(ref _initialDone, true);
                SaveBackfilledFoldIfNeeded(
                    persistence,
                    id,
                    session,
                    hasProgress: adoptedMeta || (!offloadTracked && session.SurfaceManager.IsOffloadSynced));
            }
        }
    }

    private static void TrySyncPrefixOffloads(Session session)
    {
        try
        {
            _ = session.SurfaceManager.SyncPrefixOffloads();
        }
        catch (Exception error) when (error is IOException or FormatException or InvalidOperationException)
        {
        }
    }

    private static bool BackfillHeaderAndContext(
        ISessionPersistence persistence,
        SessionId id,
        Session session,
        int page,
        int maxPages)
    {
        var hadHeader = session.RequestHeader() is not null;
        var hadContext = session.RequestContext() is not null;
        if (hadHeader && hadContext)
            return false;
        ISessionHandle handle;
        try
        {
            handle = persistence.Open(id, SessionAccess.Read);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return false;
        }
        using var _ = handle;
        EpochHeader? header = null;
        RequestContextPayload? context = null;
        var from = handle.Count;
        for (var read = 0; read < maxPages && from > 0 && (header is null || context is null); read += 1)
        {
            var start = Math.Max(0, from - page);
            IReadOnlyList<SessionEvent> slice;
            try
            {
                slice = handle.Read(start, (int)(from - start));
            }
            catch (Exception error) when (error is IOException or FormatException or InvalidOperationException)
            {
                break;
            }
            for (var index = slice.Count - 1; index >= 0; index -= 1)
            {
                switch (slice[index].Data)
                {
                    case RequestHeaderPayload request when header is null:
                        header = request.Header;
                        break;
                    case RequestContextPayload request when context is null:
                        context = request;
                        break;
                }
                if (header is not null && context is not null)
                    break;
            }
            from = start;
        }
        session.AdoptFoldMeta(header, context);
        return (!hadHeader && session.RequestHeader() is not null)
            || (!hadContext && session.RequestContext() is not null);
    }

    private static void SaveBackfilledFoldIfNeeded(
        ISessionPersistence persistence,
        SessionId id,
        Session session,
        bool hasProgress)
    {
        if (!hasProgress)
            return;
        try
        {
            for (var attempt = 0; attempt < 2; attempt += 1)
            {
                var durableCount = persistence.StoredEventCount(id);
                if (durableCount <= 0 || !session.FoldToEnd() || session.FoldSnapshot() is not { } fold)
                    return;
                if (fold.ClipTo(durableCount) is not { } durable)
                    return;
                if (persistence.TrySaveBackfillSurfaceFold(id, durable) || session.Seq <= durable.TotalEvents)
                    return;
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
        }
    }
}

