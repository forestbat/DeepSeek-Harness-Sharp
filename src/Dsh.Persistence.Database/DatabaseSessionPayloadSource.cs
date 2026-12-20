using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Persistence.Database;

/**
 * 全量打开的负载回读: 事件只留信封, 负载按序号从数据库的帧里取回。
 *
 * 帧是解压与校验的最小单位: 一次回读取回整帧并缓存, 事件按序号在帧内定位。
 * 事件不再持有解压明文的切片, 因此整帧明文可以在解码后释放, 不必随事件列表常驻。
 * 与 JSONL 后端的 `FramePayloadSource` 同一模型: 只钉住最近一帧, 其余帧只留弱引用。
 */
public sealed partial class DatabaseSessionPersistence
{
    private sealed class FramePayloadSource(DatabaseSessionPersistence owner, SessionId id) : ISessionEventSource
    {
        private readonly Lock _gate = new();
        private readonly List<BlockRef> _blocks = [];
        private List<SessionEvent>? _pinned;

        public SessionEventPayload ReadPayload(long seq)
        {
            if (seq < 0)
                throw new FormatException($"session event #{seq} could not be read back from the database");
            lock (_gate)
            {
                if (Cached(seq) is { } cached)
                    return cached.Data;
                var frame = ReadFrame(seq);
                if (frame.Count > 0 && At(frame, seq) is { } payload)
                {
                    Store(frame);
                    return payload.Data;
                }
                throw new FormatException($"session event #{seq} could not be read back from the database");
            }
        }

        private List<SessionEvent> ReadFrame(long seq)
        {
            if (owner.ReadCoveringFrame(id, seq) is not { } found)
                return [];
            var end = checked(found.FirstSeq + found.EventCount);
            if (seq < found.FirstSeq || seq >= end)
                return [];
            return owner.FrameEvents(id, found.FirstSeq, found.EventCount, found.Bytes);
        }

        private static SessionEvent? At(List<SessionEvent> frame, long seq)
        {
            if (frame.Count == 0)
                return null;
            var offset = seq - frame[0].Seq;
            if (offset < 0 || offset >= frame.Count)
                return null;
            var candidate = frame[(int)offset];
            return candidate.Seq == seq ? candidate : null;
        }

        private SessionEvent? Cached(long seq)
        {
            if (_pinned is { } pinned && At(pinned, seq) is { } hit)
                return hit;
            var index = BlockAt(seq);
            if (index < 0)
                return null;
            var entry = _blocks[index];
            return entry.Events.TryGetTarget(out var frame) ? At(frame, seq) : null;
        }

        private int BlockAt(long seq)
        {
            var low = 0;
            var high = _blocks.Count - 1;
            var found = -1;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (_blocks[middle].From <= seq)
                {
                    found = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }
            return found;
        }

        private void Store(List<SessionEvent> frame)
        {
            var from = frame[0].Seq;
            var index = BlockAt(from);
            var entry = new BlockRef(from, new WeakReference<List<SessionEvent>>(frame));
            if (index >= 0 && _blocks[index].From == from)
                _blocks[index] = entry;
            else
                _blocks.Insert(index + 1, entry);
            _pinned = frame;
        }

        private readonly record struct BlockRef(long From, WeakReference<List<SessionEvent>> Events);
    }

    /** 取覆盖 seq 的那一帧: 帧按 first_seq 单调整理, 所以只需要一次索引倒序查询。 */
    private (long FirstSeq, int EventCount, byte[] Bytes)? ReadCoveringFrame(SessionId id, long seq)
    {
        (long FirstSeq, int EventCount, byte[] Bytes)? frame = null;
        using var lease = Store.RentReader();
        lease.Connection.Query(
            "SELECT first_seq, event_count, bytes FROM frame WHERE session_id = ?1 AND first_seq <= ?2 " +
            "ORDER BY first_seq DESC LIMIT 1",
            statement =>
            {
                statement.BindText(1, id.Value);
                statement.BindInt(2, seq);
            },
            statement =>
                frame = (statement.Int(0), checked((int)statement.Int(1)), statement.Bytes(2) ?? []));
        return frame;
    }
}
