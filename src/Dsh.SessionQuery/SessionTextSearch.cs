using Dsh.Core;
using Dsh.Llm;
using Microsoft.Data.Sqlite;

namespace Dsh.SessionQuery;

/** 会话事件文本的检索后端:有 SQLite 时用 FTS5,缺失时用进程内匹配;数据始终来自本地会话文件。 */
public interface ISessionTextSearch : IDisposable
{
    /** 每个会话已经进索引到哪儿了。落盘索引跨进程持久化, 内存索引只在本进程存活。 */
    IReadOnlyDictionary<string, SessionIndexState> LoadStates();

    /** 用这份正文行重建这个会话的索引: 旧行随本次调用一起替换, 进度记成 state。 */
    void IndexEvents(string sessionId, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default);

    /**
     * 追加这个会话新增的正文行: 只插新行, 已有行不动, 进度记成 state。
     * 只有当前进度正好停在 fromSeq 上才生效(另一个进程已经推进过就跳过), 返回是否写入。
     */
    bool AppendEvents(string sessionId, long fromSeq, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default);

    /** 删掉这个会话的索引与进度(会话已被删除时用)。 */
    void RemoveSession(string sessionId);

    IReadOnlyList<SessionQueryHit> Search(string query, int limit, CancellationToken cancellationToken = default);
}

/** 后端选择:SQLite/FTS5 只是加速手段,装不上就换本地匹配,不阻断插件激活。 */
internal static class SessionTextSearchFactory
{
    public static ISessionTextSearch Create(string databasePath)
    {
        try
        {
            return new FtsSessionTextSearch(databasePath);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return new InMemorySessionTextSearch();
        }
    }

    private static bool IsUnavailable(Exception error)
        => error switch
        {
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                or PlatformNotSupportedException => true,
            TypeInitializationException { InnerException: { } inner } => IsUnavailable(inner),
            SqliteException sqlite => sqlite.SqliteErrorCode == SQLitePCL.raw.SQLITE_ERROR
                && sqlite.Message.Contains("no such module: fts5", StringComparison.Ordinal),
            _ => false,
        };

    /** 按空白切词:FTS5 的 MATCH 表达式与本地匹配共用同一分词视角。 */
    public static IReadOnlyList<string> Split(string query)
        => [.. query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    /** 去掉 FTS 操作符字符,得到本地匹配用的裸词。 */
    public static string Bare(string token) => token.Trim(Operators);

    private static readonly char[] Operators = ['-', '+', '"', '\'', '(', ')', '[', ']', '*', '^', ':'];
}
