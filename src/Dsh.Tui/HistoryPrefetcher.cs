using Dsh.Core;

namespace Dsh.Tui;

/**
 * 补页的后台预取: 把"下一段历史"先在后台解出来, 前台按键时只渲染。
 *
 * 一段 = 一条用户消息到下一条之间的区间(见 `ChatPane.PreviousBoundaryBefore` / `NextBoundaryAfter`)。
 * 预取只做"解压 + 建事件", 渲染仍在 UI 线程 —— 解码与渲染不能写进同一次同步调用,
 * 否则连按 PageUp 时每一次按键都要付整段的解码代价。
 *
 * 段按请求顺序解, 消费即弃(取走就从队列里删掉), 所以队列里最多是"还没看到的那几段"。
 * 窗口换了(跳转/回放/回退/切会话)由 `Reset` 整体作废: 迟到的那一段读回来也直接丢掉。
 * 没有"还要不要继续"的判断 —— 到日志两端时调用方就没有下一段可排了。
 */
internal sealed class HistoryPrefetcher
{
    private readonly Lock _gate = new();
    private readonly List<Page> _ready = [];
    private readonly Queue<Plan> _planned = new();

    /** 窗口代数: 每次 Reset 递增, 用来丢掉跳转/回放之前排出去的读结果。 */
    private long _generation;
    private bool _running;

    /** 已经解出来的段数(诊断与测试读它)。 */
    public int ReadyPages
    {
        get
        {
            lock (_gate)
                return _ready.Count;
        }
    }

    /** 换窗口: 已排的、已解的都作废(在途的那次读回来时按代数丢掉)。 */
    public void Reset()
    {
        lock (_gate)
        {
            _generation += 1;
            _ready.Clear();
            _planned.Clear();
        }
    }

    /** 排一段 [from, to) 待解; 已经解好或已经排着的区间不重复排。 */
    public void Request(Session session, long from, long to)
    {
        if (to <= from)
            return;
        lock (_gate)
        {
            if (ReadyLocked(from, to) || _planned.Any(plan => plan.From == from && plan.To == to))
                return;
            _planned.Enqueue(new Plan(session, from, to));
            if (_running)
                return;
            _running = true;
        }
        _ = Task.Run(Drain);
    }

    /** 取走覆盖 [from, to) 的那一段; 没解好、或者那一段读不出来时返回 null(由调用方同步读一次)。 */
    public IReadOnlyList<SessionEvent>? Take(long from, long to)
    {
        lock (_gate)
        {
            for (var index = 0; index < _ready.Count; index += 1)
            {
                var page = _ready[index];
                if (page.From != from || page.To != to)
                    continue;
                _ready.RemoveAt(index);
                return page.Events;
            }
        }
        return null;
    }

    private bool ReadyLocked(long from, long to)
        => _ready.Any(page => page.From == from && page.To == to);

    private void Drain()
    {
        while (true)
        {
            Plan plan;
            long generation;
            lock (_gate)
            {
                if (_planned.Count == 0)
                {
                    _running = false;
                    return;
                }
                plan = _planned.Dequeue();
                generation = _generation;
            }
            IReadOnlyList<SessionEvent>? events = null;
            try
            {
                events = [.. plan.Session.SnapshotEvents(plan.From, plan.To)];
            }
            catch (Exception error) when (error is SessionEventUnavailableException or IOException or InvalidOperationException)
            {
                // 读不出来就当没预取: 用户真的走到那里时, 同步读一次会把原因写进状态行。
            }
            lock (_gate)
            {
                if (generation == _generation)
                    _ready.Add(new Page(plan.From, plan.To, events));
            }
        }
    }

    private sealed record Plan(Session Session, long From, long To);

    private sealed record Page(long From, long To, IReadOnlyList<SessionEvent>? Events);
}
