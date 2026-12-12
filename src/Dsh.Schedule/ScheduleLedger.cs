using Dsh.Core;

namespace Dsh.Schedule;

/** The reminders a session's own `schedule/change` events describe, in creation order. */
public sealed class ScheduleLedger
{
    private readonly List<ScheduleRecord> _active = [];
    private readonly HashSet<string> _ended = [];

    public IReadOnlyList<ScheduleRecord> Active => [.. _active];

    /**
     * 本会话自己的 schedule/change 事件描述的提醒。
     * 只看常驻段: 窗口化恢复的会话里往前扫到第一条事件等于把整份日志按页读回来(383MB 会话实测 24s);
     * 仍然有效的提醒每次派发都会再写一条 change, 所以尾部一段就足以还原"现在还有哪些"。
     */
    public static ScheduleLedger Of(Session session, bool includePrefix = false)
    {
        var residentFrom = Math.Max(session.InheritedEventCount, session.ResidentFrom);
        var hasPrefix = session.ResidentFrom > session.InheritedEventCount;
        if (!hasPrefix || !includePrefix)
        {
            var residentLedger = new ScheduleLedger();
            var hasOrphan = false;
            foreach (var sessionEvent in session.SnapshotEvents(residentFrom))
            {
                // 先按类型筛: 负载是惰性回读的, 全驻留的百万条会话上"每条取一次 Data"要 20s 以上
                // (agent 创建时 Arming 会走这里, 于是每次打开会话都付一遍)。
                if (sessionEvent.Type != ScheduleChangePayload.EventType)
                    continue;
                if (session.IsReverted(sessionEvent.Seq))
                    continue;
                if (sessionEvent.Data is not ScheduleChangePayload payload)
                    continue;
                if (hasPrefix && residentLedger.IsOrphanChange(payload.Change))
                {
                    hasOrphan = true;
                    break;
                }
                residentLedger.Apply(payload.Change);
            }
            if (!hasPrefix || !hasOrphan)
                return residentLedger;
        }

        var revertedRanges = new List<(long From, long To)>(session.RevertedRanges);
        var changes = new List<(long Seq, ScheduleChange Change)>();
        foreach (var sessionEvent in session.SnapshotEvents(session.InheritedEventCount))
        {
            if (sessionEvent.Type == SessionRevertPayload.EventType && sessionEvent.Data is SessionRevertPayload revert)
                revertedRanges.Add((revert.TargetSeq, sessionEvent.Seq));
            else if (sessionEvent.Type == ScheduleChangePayload.EventType && sessionEvent.Data is ScheduleChangePayload payload)
                changes.Add((sessionEvent.Seq, payload.Change));
        }

        var ledger = new ScheduleLedger();
        foreach (var (seq, change) in changes)
        {
            if (IsRevertedInRanges(seq, revertedRanges))
                continue;
            ledger.Apply(change);
        }
        return ledger;
    }

    public ScheduleRecord? Find(string id) => _active.Find(record => record.Id == id);

    public bool HasEnded(string id) => _ended.Contains(id);

    private bool IsOrphanChange(ScheduleChange change)
        => change.Operation switch
        {
            ScheduleOperation.Update => change.Schedule is null && (change.Id is null || Find(change.Id) is null),
            ScheduleOperation.Dispatch when change.NextAt is not null =>
                change.Id is { } id && Find(id) is null && change.Schedule is null,
            _ => false,
        };

    private static bool IsRevertedInRanges(long seq, List<(long From, long To)> ranges)
    {
        foreach (var (from, to) in ranges)
        {
            if (seq >= from && seq <= to)
                return true;
        }
        return false;
    }

    private void Apply(ScheduleChange change)
    {
        switch (change.Operation)
        {
            case ScheduleOperation.Create when change.Schedule is { } created:
                _ended.Remove(created.Id);
                _active.Add(created);
                break;
            case ScheduleOperation.Update when change.Schedule is { } updated:
                if (!Replace(updated.Id, _ => updated))
                    _active.Add(updated);
                break;
            case ScheduleOperation.Delete when change.Id is { } deleted:
                _active.RemoveAll(record => record.Id == deleted);
                _ended.Remove(deleted);
                break;
            case ScheduleOperation.Dispatch when change.Id is { } id && change.NextAt is { } next:
                if (!Replace(id, record => record with { Rule = record.Rule with { ScheduledAt = next } })
                    && change.Schedule is { } snapshot)
                {
                    _active.Add(snapshot);
                }
                break;
            case ScheduleOperation.Dispatch when change.Id is { } id:
                _active.RemoveAll(record => record.Id == id);
                _ended.Add(id);
                break;
        }
    }

    private bool Replace(string id, Func<ScheduleRecord, ScheduleRecord> change)
    {
        var index = _active.FindIndex(record => record.Id == id);
        if (index < 0)
            return false;
        _active[index] = change(_active[index]);
        return true;
    }
}
