using System.Runtime.InteropServices;
using Dsh.Core;
using Microsoft.Data.Sqlite;

namespace Dsh.SessionQuery;

/**
 * SQLite FTS5 后端: 把会话正文灌进 docs 表, 用 MATCH 查询。
 *
 * 默认落在磁盘缓存文件上(`SessionQueryService` 传缓存路径): 索引与"每个会话扫到哪一条"的进度持久化,
 * 进程重启只需补增量; 索引多大也只占磁盘, 不像内存库那样随会话库一起涨进常驻内存。
 * 索引与进度写在同一个事务里, 中途取消/崩溃回滚的只是当前这一个会话, 之前扫完的照样有效。
 */
public sealed class FtsSessionTextSearch : ISessionTextSearch
{
    /** 索引文件的结构版本: 对不上就清空重建(索引只是缓存, 丢了可以从日志再扫)。 */
    private const int SchemaVersion = 1;

    /** 另一个进程正在写索引时最多等多久。它的写事务只覆盖一个会话, 通常几十毫秒。 */
    private const int BusyTimeoutSeconds = 5;

    private const string DocsSchema = """
        CREATE VIRTUAL TABLE IF NOT EXISTS docs USING fts5(
          text,
          session_id UNINDEXED,
          seq UNINDEXED,
          type UNINDEXED,
          tokenize = 'unicode61'
        );
        """;

    private const string StateSchema = """
        CREATE TABLE IF NOT EXISTS index_state(
          session_id TEXT PRIMARY KEY,
          seq INTEGER NOT NULL,
          revision TEXT,
          size_bytes INTEGER
        );
        """;

    private readonly SqliteConnection _connection;
    private readonly bool _persistent;

    static FtsSessionTextSearch()
    {
        if (OperatingSystem.IsWindows())
        {
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
            return;
        }

        // Resolve the runtime library, not the development-package libsqlite3.so symlink.
        // Both providers use static P/Invoke entry points and remain usable under NativeAOT.
        NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly,
            (name, assembly, searchPath) => name == "sqlite3"
                ? NativeLibrary.Load(OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0", assembly, searchPath)
                : IntPtr.Zero);
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
    }

    public FtsSessionTextSearch(string databasePath)
    {
        _persistent = databasePath != ":memory:";
        var connectionString = _persistent
            ? new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = BusyTimeoutSeconds }.ToString()
            : "Data Source=:memory:";
        _connection = new SqliteConnection(connectionString);
        try
        {
            _connection.Open();
            Configure();
            Initialize();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    /** 磁盘缓存用 WAL: 读不挡写、写不挡读(检索与后台补建索引在多个进程里并行)。 */
    private void Configure()
    {
        if (!_persistent)
            return;
        Execute("PRAGMA journal_mode=WAL");
        Execute("PRAGMA synchronous=NORMAL");
        Execute($"PRAGMA busy_timeout={BusyTimeoutSeconds * 1000}");
    }

    private void Initialize()
    {
        Execute(DocsSchema);
        Execute(StateSchema);
        Execute("CREATE TABLE IF NOT EXISTS index_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        if (ReadSchemaVersion() == SchemaVersion)
            return;
        // 旧版本/别人的库: 表结构不可信, 清空重建再记下版本。
        Execute("DROP TABLE IF EXISTS docs");
        Execute("DROP TABLE IF EXISTS index_state");
        Execute(DocsSchema);
        Execute(StateSchema);
        using var schema = _connection.CreateCommand();
        schema.CommandText = "INSERT OR REPLACE INTO index_meta(key, value) VALUES ('schema', $version)";
        schema.Parameters.AddWithValue("$version", SchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        schema.ExecuteNonQuery();
    }

    private int? ReadSchemaVersion()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT value FROM index_meta WHERE key = 'schema'";
        return command.ExecuteScalar() is string value && int.TryParse(value, out var parsed) ? parsed : null;
    }

    public IReadOnlyDictionary<string, SessionIndexState> LoadStates()
    {
        var states = new Dictionary<string, SessionIndexState>(StringComparer.Ordinal);
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT session_id, seq, revision, size_bytes FROM index_state";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            states[reader.GetString(0)] = ReadState(reader, 1);
        return states;
    }

    /**
     * 整份替换: 删旧行、插新行与记进度同在一个事务里 —— 中途被取消就整段回滚, 索引不留半截。
     * 第一次进索引的会话没有旧行可删(session_id 是 UNINDEXED 列, 那条 DELETE 要扫全表), 只做插入。
     */
    public void IndexEvents(string sessionId, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default)
    {
        using var transaction = _connection.BeginTransaction(deferred: false);
        if (CurrentState(transaction, sessionId) is not null)
        {
            using var delete = _connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM docs WHERE session_id = $id";
            delete.Parameters.AddWithValue("$id", sessionId);
            delete.ExecuteNonQuery();
        }
        Insert(transaction, sessionId, entries, cancellationToken);
        SaveState(transaction, sessionId, state);
        transaction.Commit();
    }

    /** 追加新行: 只在这个会话的进度正好停在 fromSeq 上才写(另一个进程已推进过就跳过), 免出重复行。 */
    public bool AppendEvents(string sessionId, long fromSeq, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default)
    {
        using var transaction = _connection.BeginTransaction(deferred: false);
        if (CurrentState(transaction, sessionId) is not { Seq: var indexed } || indexed != fromSeq)
        {
            transaction.Rollback();
            return false;
        }
        Insert(transaction, sessionId, entries, cancellationToken);
        SaveState(transaction, sessionId, state);
        transaction.Commit();
        return true;
    }

    private SessionIndexState? CurrentState(SqliteTransaction transaction, string sessionId)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT seq, revision, size_bytes FROM index_state WHERE session_id = $id";
        command.Parameters.AddWithValue("$id", sessionId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadState(reader, 0) : null;
    }

    public void RemoveSession(string sessionId)
    {
        using var transaction = _connection.BeginTransaction(deferred: false);
        foreach (var sql in new[] { "DELETE FROM docs WHERE session_id = $id", "DELETE FROM index_state WHERE session_id = $id" })
        {
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", sessionId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private void Insert(SqliteTransaction transaction, string sessionId, IReadOnlyList<SessionTextEntry> entries, CancellationToken cancellationToken)
    {
        using var insert = _connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO docs(session_id, seq, type, text)
            VALUES ($id, $seq, $type, $text)
            """;
        var idParameter = insert.Parameters.Add("$id", SqliteType.Text);
        var seqParameter = insert.Parameters.Add("$seq", SqliteType.Integer);
        var typeParameter = insert.Parameters.Add("$type", SqliteType.Text);
        var textParameter = insert.Parameters.Add("$text", SqliteType.Text);
        idParameter.Value = sessionId;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Text.Length == 0)
                continue;
            seqParameter.Value = entry.Seq;
            typeParameter.Value = entry.Type;
            textParameter.Value = entry.Text;
            insert.ExecuteNonQuery();
        }
    }

    private void SaveState(SqliteTransaction transaction, string sessionId, SessionIndexState state)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO index_state(session_id, seq, revision, size_bytes)
            VALUES ($id, $seq, $revision, $size)
            ON CONFLICT(session_id) DO UPDATE SET
              seq = excluded.seq, revision = excluded.revision, size_bytes = excluded.size_bytes
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$seq", state.Seq);
        command.Parameters.AddWithValue("$revision", (object?)state.Revision ?? DBNull.Value);
        command.Parameters.AddWithValue("$size", (object?)state.SizeBytes ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static SessionIndexState ReadState(SqliteDataReader reader, int offset)
        => new(
            reader.GetInt64(offset),
            reader.IsDBNull(offset + 1) ? null : reader.GetString(offset + 1),
            reader.IsDBNull(offset + 2) ? null : reader.GetInt64(offset + 2));

    public IReadOnlyList<SessionQueryHit> Search(string query, int limit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var match = BuildMatch(query);
        if (match.Length == 0)
            return [];
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT session_id, seq, type, snippet(docs, 0, '[', ']', '...', 8) AS snippet
            FROM docs
            WHERE docs MATCH $query
            LIMIT $limit
            """;
        command.Parameters.AddWithValue("$query", match);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var hits = new List<SessionQueryHit>();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            hits.Add(new SessionQueryHit(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? "" : reader.GetString(3)));
        }
        return hits;
    }

    /** 用户输入按词逐个加引号,避免 FTS5 语法字符(-、OR、引号)被当作操作符或报错。 */
    private static string BuildMatch(string query)
    {
        var tokens = SessionTextSearchFactory.Split(query)
            .Select(token => "\"" + token.Replace("\"", "\"\"") + "\"");
        return string.Join(" AND ", tokens);
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /**
     * 连接池默认把关闭的连接留在池里(文件句柄不释放): 缓存库要被整体删除/重建, 把这条连接串的池一起清掉,
     * Dispose 之后句柄才真的还回去(活动中的连接不受影响, 归还时自然关闭)。
     */
    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearPool(_connection);
    }
}
