using System.Collections.Concurrent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Microsoft.Data.Sqlite;

namespace Dsh.SessionQuery;

/**
 * 会话全文检索: 活会话按事件数、落盘会话按持久层修订增量刷新索引。
 *
 * 索引落在缓存文件上并带着每个会话扫到哪一条的进度: 进程重启或下一次检索只补"上次之后新增/变化的会话",
 * 单次检索的代价只跟新数据量走, 不随会话库大小增长。
 * 冷建(缓存为空)按会话逐个事务提交、可随时取消并保留已完成的部分; 服务一起动就在后台补建,
 * 让第一次检索通常不必再付这份代价。
 */
public sealed class SessionQueryService : Service, IDisposable
{
    public const string ServiceName = "sessionQuery";

    private readonly SessionQueryIndex _index;
    private readonly SessionQueryConfig _config;
    private readonly Lock _gate = new();
    /** 读不动的会话(日志损坏/后端报错): 本进程里不再重试。 */
    private readonly HashSet<string> _faulted = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _warmUp;
    private bool _disposed;

    public SessionQueryService(Context ctx, SessionQueryConfig? config = null) : base(ctx, ServiceName)
    {
        _config = (config ?? new SessionQueryConfig()).Validate();
        _index = OpenIndex(ctx);
        if (!_index.UsesFullText)
            Ctx.Logger.Warn("%s", "system SQLite FTS5 is unavailable: session search uses local text matching");
        _warmUp = Task.Run(WarmUp);
    }

    /** 落盘索引放缓存目录; 没有配置路径的组合根(单元测试)仍用进程内索引。 */
    private static SessionQueryIndex OpenIndex(Context ctx)
    {
        if (DshPaths.FromContext(ctx) is not { } paths)
            return new SessionQueryIndex();
        var path = Path.Combine(paths.CachePath, "session-query.db");
        try
        {
            Directory.CreateDirectory(paths.CachePath);
            return new SessionQueryIndex(path);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            ctx.LoggerFor("sessionQuery").Warn($"session search cache \"{path}\" is unusable, rebuilding it: {error.Message}");
            if (TryResetIndex(path) is { } rebuilt)
                return rebuilt;
            ctx.LoggerFor("sessionQuery").Warn("session search falls back to the in-memory index");
            return new SessionQueryIndex();
        }
    }

    private static SessionQueryIndex? TryResetIndex(string path)
    {
        try
        {
            foreach (var file in new[] { path, $"{path}-wal", $"{path}-shm" })
                File.Delete(file);
            return new SessionQueryIndex(path);
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /** 配置面: session_search 用其中的上限与默认条数生成参数说明。 */
    public SessionQueryConfig Config => _config;

    /** 检索: limit 缺省取配置的默认条数, 超上限的请求夹到上限。 */
    public IReadOnlyList<SessionQueryHit> Search(string query, int? limit = null, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Refresh(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return _index.Search(query, _config.ResolveLimit(limit), cancellationToken);
        }
    }

    /** 后台补建: 与检索共用同一道锁, 谁先拿到谁把待办做完, 另一个再看时已经没有活了。 */
    private void WarmUp()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                Refresh(_lifetime.Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception error)
        {
            Ctx.LoggerFor("sessionQuery").Warn($"session search index warm-up stopped: {error.Message}");
        }
    }

    /**
     * 一次刷新: 已进过索引的会话先补增量(便宜且最新), 再按落盘快照的顺序(最近的在前)补冷会话。
     * 每个会话的"读日志、解正文"互相独立, 按核数并行(与会话历史按核数分块同一条口径);
     * 索引写入仍走同一条 SQLite 连接串行进行, 每个会话独立成一个事务: 中止只丢当前这个会话。
     */
    private void Refresh(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var states = new Dictionary<string, SessionIndexState>(_index.LoadStates(), StringComparer.Ordinal);
        var live = new Dictionary<string, Session>(StringComparer.Ordinal);
        foreach (var session in Ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.List() ?? [])
            live[session.Id.Value] = session;
        var persistence = Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        var snapshots = persistence?.List() ?? [];
        var known = new HashSet<string>(live.Keys, StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
            known.Add(snapshot.Header.Id.Value);
        // 已删掉的会话: 索引与进度一起删, 否则删过的会话永远还能被搜到。
        foreach (var id in states.Keys.Where(id => !known.Contains(id)).ToList())
        {
            _index.RemoveSession(id);
            states.Remove(id);
        }

        var work = new List<PendingIndex>();
        foreach (var session in live.Values)
        {
            var state = states.GetValueOrDefault(session.Id.Value);
            if (state is { Revision: null } && state.Seq == session.Seq)
                continue;
            work.Add(new PendingIndex(state is null, session.Id.Value, token => ScanLive(session, state, persistence, token)));
        }
        foreach (var snapshot in snapshots)
        {
            var id = snapshot.Header.Id.Value;
            if (persistence is null || live.ContainsKey(id))
                continue;
            var state = states.GetValueOrDefault(id);
            if (state is { Revision: not null } && state.Revision == snapshot.Revision)
                continue;
            work.Add(new PendingIndex(state is null, id, token => ScanStored(persistence, snapshot, state, token)));
        }
        if (work.Count == 0)
            return;
        var writeGate = new object();
        Parallel.ForEach(
            Partitioner.Create(work.OrderBy(item => item.Cold), EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            item => IndexWork(item, writeGate, cancellationToken));
    }

    private readonly record struct PendingIndex(bool Cold, string Id, Func<CancellationToken, TextJob> Scan);

    /** 一个会话扫出来的正文行与它的新进度: 读与解码在并行线程里做完, 写索引由主流程串行做。 */
    private readonly record struct TextJob(long FromSeq, bool Append, IReadOnlyList<SessionTextEntry> Entries, SessionIndexState State);

    private void IndexWork(PendingIndex item, object writeGate, CancellationToken cancellationToken)
    {
        lock (_faulted)
        {
            if (_faulted.Contains(item.Id))
                return;
        }
        try
        {
            var job = item.Scan(cancellationToken);
            lock (writeGate)
            {
                if (job.Append)
                    _ = _index.AppendEvents(item.Id, job.FromSeq, job.Entries, job.State, cancellationToken);
                else
                    _index.IndexEvents(item.Id, job.Entries, job.State, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            lock (_faulted)
                _faulted.Add(item.Id);
            Ctx.LoggerFor("sessionQuery").Warn($"session search index: \"{item.Id}\" could not be indexed: {error.Message}");
        }
    }

    /**
     * 活会话: 只追新增的那一段, 且只要正文行。
     * 窗口化会话(前缀不在内存里)的前缀走持久层的正文扫描, 尾窗直接筛内存事件 —— 不为正文把整份日志解成事件。
     */
    private static TextJob ScanLive(Session session, SessionIndexState? state, ISessionPersistence? persistence, CancellationToken cancellationToken)
    {
        var total = session.Seq;
        var append = state is not null && state.Seq <= total;
        var from = append ? state!.Seq : 0;
        var entries = new List<SessionTextEntry>();
        if (session.ResidentFrom > from && persistence?.ScanTextEvents(session.Id, from, session.ResidentFrom, cancellationToken) is { } prefix)
        {
            entries.AddRange(prefix.Entries);
            entries.AddRange(SessionEventText.EntriesOf(session.SnapshotEvents(session.ResidentFrom, total)));
        }
        else
        {
            entries.AddRange(SessionEventText.EntriesOf(session.SnapshotEvents(from, total)));
        }
        return new TextJob(from, append, entries, new SessionIndexState(total));
    }

    /** 落盘会话: 修订没变就跳过; 变了只补读尾巴(日志只会追加); 变短(修复/重写)才整份重扫。 */
    private static TextJob ScanStored(ISessionPersistence persistence, SessionPersistenceSnapshot snapshot, SessionIndexState? state, CancellationToken cancellationToken)
    {
        var append = state is not null && !Shrank(snapshot, state);
        var from = append ? state!.Seq : 0;
        var scan = persistence.ScanTextEvents(snapshot.Header.Id, from, null, cancellationToken)
            ?? ReadWholeText(persistence, snapshot.Header.Id, from);
        if (append && scan.TotalEvents < from)
        {
            // 快照没报条数时(文件后端)可能撞上被修短的日志: 尾巴读不出东西, 只能整份重来。
            append = false;
            from = 0;
            scan = persistence.ScanTextEvents(snapshot.Header.Id, 0, null, cancellationToken)
                ?? ReadWholeText(persistence, snapshot.Header.Id, 0);
        }
        return new TextJob(from, append, scan.Entries,
            new SessionIndexState(scan.TotalEvents, snapshot.Revision, snapshot.SizeBytes));
    }

    /** 后端不支持按正文扫时的退路: 整段读事件再筛(会连带把流式 chunk 展开, 仅在兼容后端上走)。 */
    private static SessionTextScan ReadWholeText(ISessionPersistence persistence, SessionId id, long fromSeq)
    {
        using var handle = persistence.Open(id, SessionAccess.Read);
        var stored = handle.Read(fromSeq);
        return new SessionTextScan(SessionEventText.EntriesOf(stored), fromSeq + stored.Count);
    }

    /** 日志被修短/重建(回退、修复、重写)时已索引的进度不再对得上, 只能整份重扫。 */
    private static bool Shrank(SessionPersistenceSnapshot snapshot, SessionIndexState state)
        => (snapshot.EventCount is { } stored && stored < state.Seq)
            || (snapshot.SizeBytes is { } size && state.SizeBytes is { } known && size < known);

    public void Dispose()
    {
        _lifetime.Cancel();
        lock (_gate)
        {
            _disposed = true;
            _index.Dispose();
        }
        _lifetime.Dispose();
    }
}
