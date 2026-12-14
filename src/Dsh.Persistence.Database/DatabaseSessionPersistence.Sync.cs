using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Persistence.Database;

/**
 * jsonl 目录 → 库 的增量同步: 库里没有的会话导进来, 库里已有但 jsonl 更长的把缺的那段接上。
 *
 * 宿主每次以 database 后端启动都会跑一遍 —— 库文件早就存在时(之前实验留下的, 或上一次切换时建的), 用户在 jsonl 后端期间写出来的新会话与新增的事件同样进得了库。
 * 每个 jsonl 日志按(长度, 修改时间)记在库的 meta 表里(`jsonl_sync:<相对路径>`), 没动过的文件连头都不读, 所以"什么都没变"的启动只花一次目录枚举。
 * 只增不删: 库里有、jsonl 没有的会话原样保留。
 */
public sealed partial class DatabaseSessionPersistence
{
    /** 同步记账的键前缀; 值形如 `v2:<长度>:<修改时间 ticks>`(版本号一变就整目录重查一遍, 新加的同步动作因此能补到老会话上)。 */
    private const string SyncStatePrefix = "jsonl_sync:";

    /** 前缀区间查询的上界: 冒号的下一个字符(`key >= 前缀 AND key < 上界` 正好圈住这一族键)。 */
    private const string SyncStateLimit = "jsonl_sync;";

    /** 记账格式的版本: v2 起把 jsonl 旁的折叠检查点也搬进库(旧的记录因此会重查一次)。 */
    private const string SyncStampVersion = "v2";

    /**
     * 把 jsonl 目录同步进库, 返回有变化的会话数(整份导入 / 接尾巴 / 换头帧)。
     *
     * 一份日志读不出来或写不进去只记警告, 不拖垮其余会话: 它不记账, 下一次启动再试。
     */
    public int SyncFrom(string jsonlRoot, Action<string>? progress = null)
    {
        if (!Directory.Exists(jsonlRoot))
            return 0;
        var known = ReadSyncState();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var synced = 0;
        foreach (var file in SessionLogFile.EnumerateLogFiles(jsonlRoot))
        {
            var key = Path.GetRelativePath(jsonlRoot, file.Path);
            var stamp = SyncStamp(file.Length, file.WriteTimeUtc);
            seen.Add(key);
            if (known.TryGetValue(key, out var recorded) && recorded == stamp)
                continue;
            if (SyncJsonlFile(file.Path, key, stamp, progress))
                synced += 1;
        }
        ForgetMissingSyncState(known, seen);
        return synced;
    }

    /**
     * 同步一份 jsonl 日志: 库里没有就整份导入, 库里有就按两边条数决定换头帧/接尾巴; 有变化返回 true。
     *
     * 本进程正拿着句柄的会话不碰, 也不记账(内存里那份与库里的行一一对应): 下一次启动再看。
     */
    private bool SyncJsonlFile(string path, string key, string stamp, Action<string>? progress)
    {
        try
        {
            if (SessionLogFile.TryReadHeader(path) is not { } stored)
                return false;
            var row = ReadRow(stored.Meta.Id);
            if (row is null)
            {
                InsertJsonlLog(path, stored, progress);
                CarrySurfaceFold(stored.Meta.Id, path);
                SaveSyncState(key, stamp);
                return true;
            }
            if (IsOpen(stored.Meta.Id))
                return false;
            var changed = SyncExistingSession(row, ReadJsonlFrames(path, stored), progress);
            CarrySurfaceFold(stored.Meta.Id, path);
            SaveSyncState(key, stamp);
            return changed;
        }
        catch (Exception error) when (IsSyncFailure(error))
        {
            Warn?.Invoke($"session database: syncing {path} failed ({error.GetType().Name}: {error.Message}); "
                + "left as is and retried on the next start");
            return false;
        }
    }

    /** 库里有这一行: 条数相同换头帧(改名只动头帧), jsonl 更长接尾巴(先核接缝), 更短说明库更新、不动。 */
    private bool SyncExistingSession(LogRow row, SessionLogFrames frames, Action<string>? progress)
    {
        if (frames.TotalEventCount < row.DurabilitySeq)
            return false;
        if (frames.TotalEventCount == row.DurabilitySeq)
            return UpdateHeaderIfChanged(row, frames.HeaderFrame);
        if (!TailFollowsLog(row, frames))
            return false;
        var tail = JsonlTailFrames(frames, row.DurabilitySeq);
        if (tail.Count == 0)
            return false;
        AppendFrames(row, tail);
        UpdateHeaderFrame(row.Header.Id, frames.HeaderFrame);
        progress?.Invoke($"synced \"{row.Header.Id}\": {frames.TotalEventCount - row.DurabilitySeq} event(s) appended");
        return true;
    }

    /**
     * 接缝那一条(库里的最后一条)两边必须是同一条事件: 两边都是同一份只追加日志, 接缝一致尾部就是它的延续。
     * 对不上说明两边已经分叉, 宁可不同步也不把两份历史拼成一条。
     */
    private bool TailFollowsLog(LogRow row, SessionLogFrames frames)
    {
        var seam = row.DurabilitySeq - 1;
        if (seam < 0)
            return true;
        var stored = ReadEvents(row.Header.Id, seam, 1).FirstOrDefault();
        var onDisk = frames.ReadFrames(seam, 1)
            .Select(frame => SessionLogFrameCodec.DecodeFrame(frame.Bytes, seam, 1).FirstOrDefault())
            .FirstOrDefault(sessionEvent => sessionEvent is not null);
        if (stored is not null && onDisk is not null && SameEvent(stored, onDisk))
            return true;
        Warn?.Invoke($"session \"{row.Header.Id}\": jsonl holds {frames.TotalEventCount} event(s) but the seam at #{seam} "
            + "is not the same event as the database's last one; the database copy is left alone");
        return false;
    }

    /**
     * 同一位置的两条事件是不是同一件事: 时刻可以不同 —— 恢复时补的合成标记(如 `session/end-seed`)
     * 记的是各自恢复那一刻, 两边本来就不会相等; 其余字段必须一致。
     */
    private static bool SameEvent(SessionEvent left, SessionEvent right)
    {
        var expected = JsonSerializer.SerializeToNode(left, DshJson.Options) as JsonObject;
        var actual = JsonSerializer.SerializeToNode(right, DshJson.Options) as JsonObject;
        expected?.Remove("time");
        actual?.Remove("time");
        return expected is not null && expected.ToJsonString() == actual?.ToJsonString();
    }

    /** 尾部帧: 帧边界正好落在库尾就原样搬运; 跨过接缝的那一帧解出来从库尾重切, 之后的帧原样搬。 */
    private List<SessionLogFrames.Frame> JsonlTailFrames(SessionLogFrames frames, long from)
    {
        var count = checked((int)(frames.TotalEventCount - from));
        var tail = frames.ReadFrames(from, count).ToList();
        if (tail.Count == 0 || tail[0].FirstSeq == from)
            return tail;
        var first = tail[0];
        var reseamed = SessionFrameWriter.Encode(
                SessionLogFrameCodec.DecodeFrame(first.Bytes, from, checked((int)(first.FirstSeq + first.EventCount - from))),
                PackChunks, WriteBatch.MaxPlaintextBytes, compress: true)
            .Select(frame => new SessionLogFrames.Frame(frame.FirstSeq, frame.EventCount, frame.Content)
            {
                MinReplaceStart = frame.MinReplaceStart,
            });
        return [.. reseamed, .. tail.Skip(1)];
    }

    /** 条数没变也要把 jsonl 的头帧同步过来: 改名只重写头帧, 条数一条都不加。 */
    private bool UpdateHeaderIfChanged(LogRow row, byte[] headerFrame)
    {
        if (ReadHeaderFrame(row.Header.Id) is { } stored && stored.AsSpan().SequenceEqual(headerFrame))
            return false;
        UpdateHeaderFrame(row.Header.Id, headerFrame);
        return true;
    }

    private void UpdateHeaderFrame(SessionId id, byte[] headerFrame)
        => Store.Admin(connection => connection.Execute(
            "UPDATE log SET header_frame = ?1 WHERE session_id = ?2",
            statement =>
            {
                statement.BindBlob(1, headerFrame);
                statement.BindText(2, id.Value);
            }));

    /** 本进程里是否正拿着这个会话的句柄(读或写)。 */
    private bool IsOpen(SessionId id)
    {
        lock (_gate)
            return _writers.ContainsKey(id) || _pending.ContainsKey(id) || _handles.Any(handle => handle.Id == id);
    }

    /** 一份日志的失败不该拖垮宿主启动: 读/写/格式/引擎问题都按"下一次再试"处理。 */
    private static bool IsSyncFailure(Exception error)
        => error is IOException or UnauthorizedAccessException or FormatException or JsonException
            or SessionPersistenceException or SessionDatabaseException or OverflowException;

    /** 同步记账(meta 表): `jsonl_sync:<jsonl 根下的相对路径>` → `<长度>:<修改时间 ticks>`。 */
    private Dictionary<string, string> ReadSyncState()
    {
        var state = new Dictionary<string, string>(StringComparer.Ordinal);
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT key, value FROM meta WHERE key >= ?1 AND key < ?2",
            statement =>
            {
                statement.BindText(1, SyncStatePrefix);
                statement.BindText(2, SyncStateLimit);
            },
            statement =>
            {
                if (statement.Text(0) is { } key && statement.Text(1) is { } value)
                    state[key[SyncStatePrefix.Length..]] = value;
            });
        return state;
    }

    private void SaveSyncState(string key, string stamp)
        => Store.Admin(connection => connection.Execute(
            "INSERT OR REPLACE INTO meta(key, value) VALUES(?1, ?2)",
            statement =>
            {
                statement.BindText(1, SyncStatePrefix + key);
                statement.BindText(2, stamp);
            }));

    /** 已经不在 jsonl 目录里的日志把它的记账删掉, meta 不跟着历史无限长。 */
    private void ForgetMissingSyncState(Dictionary<string, string> known, HashSet<string> seen)
    {
        foreach (var key in known.Keys.Where(key => !seen.Contains(key)))
            Store.Admin(connection => connection.Execute(
                "DELETE FROM meta WHERE key = ?1",
                statement => statement.BindText(1, SyncStatePrefix + key)));
    }

    /**
     * 把 jsonl 日志旁的折叠检查点一并搬进库(两个后端同一份编码): 会话打开时折过的前缀不必重折。
     *
     * 只在它比库里那份折得更远时才用; 越界的部分由 `SaveSurfaceFold` 按已落盘条数裁掉。
     */
    private void CarrySurfaceFold(SessionId id, string logPath)
    {
        if (SessionLogFile.TryReadSurfaceFold(logPath, Warn) is not { } fold)
            return;
        if (TryLoadSurfaceFold(id) is { } stored && stored.TotalEvents >= fold.TotalEvents)
            return;
        // 旁车记的日志长度是字节数; 库的检查点两格都按事件条数记。
        SaveSurfaceFold(id, fold with { LogLength = fold.TotalEvents });
    }

    private static string SyncStamp(long length, DateTime writeTimeUtc)
        => string.Create(CultureInfo.InvariantCulture, $"{SyncStampVersion}:{length}:{writeTimeUtc.Ticks}");
}
