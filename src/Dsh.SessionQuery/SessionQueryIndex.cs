using Dsh.Core;

namespace Dsh.SessionQuery;

/** 会话全文检索的门面:优先 SQLite FTS5,不可用时退化为本地文本匹配(插件激活不受依赖缺失影响)。 */
public sealed class SessionQueryIndex : IDisposable
{
    private readonly ISessionTextSearch _search;

    public SessionQueryIndex(string databasePath = ":memory:")
        => _search = SessionTextSearchFactory.Create(databasePath);

    /** 当前是否走 SQLite FTS5;false 表示退化成本地匹配,仅用于诊断。 */
    public bool UsesFullText => _search is FtsSessionTextSearch;

    public IReadOnlyDictionary<string, SessionIndexState> LoadStates() => _search.LoadStates();

    public void IndexSession(Session session, CancellationToken cancellationToken = default)
        => _search.IndexEvents(session.Id.Value, SessionEventText.EntriesOf(session.SnapshotEvents()),
            new SessionIndexState(session.Seq), cancellationToken);

    /** 用这份正文行重建这个会话的索引(旧行一起替换), 并把进度记成 state。 */
    public void IndexEvents(string sessionId, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default)
        => _search.IndexEvents(sessionId, entries, state, cancellationToken);

    /** 追加这个会话新增的正文行(只在这个会话的进度正好是 fromSeq 时生效), 进度记成 state。 */
    public bool AppendEvents(string sessionId, long fromSeq, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default)
        => _search.AppendEvents(sessionId, fromSeq, entries, state, cancellationToken);

    public void RemoveSession(string sessionId) => _search.RemoveSession(sessionId);

    public IReadOnlyList<SessionQueryHit> Search(string query, int limit, CancellationToken cancellationToken = default)
        => _search.Search(query, limit, cancellationToken);

    public void Dispose() => _search.Dispose();
}
