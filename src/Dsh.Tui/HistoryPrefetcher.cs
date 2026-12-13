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
            _windowStart = 0;
            _windowEnd = 0;
            _ready.Clear();
            _planned.Clear();
        }
    }

    /**
     * 排一段 [from, to) 待解; 同一个方向上只留最新的一段。
     *
     * 调用方要的永远是"窗口这一侧的下一段", 而窗口每按一次就挪一次: 把过期的那几段留在队列里,
     * 解码速度赶不上按键速度时队列会无限长, 每一段都提着它的事件对象 —— 那是把整份历史重新搬回内存。
     */
    public void Request(Session session, long from, long to)
    {
        if (to <= from)
            return;
        lock (_gate)
        {
            KeepOnlyLocked();
            if (ReadyLocked(from, to) || _planned.Any(plan => plan.From == from && plan.To == to))
                return;
            _planned.Enqueue(new Plan(session, from, to));
            if (_running)
                return;
            _running = true;
        }
        _ = Task.Run(Drain);
    }

    /**
     * 只留"紧挨着当前窗口两端"的那两页: 其余已排的、已解的一律放掉。
     *
     * 每一页都提着它的事件, 而事件的负载是帧明文的切片 —— 留着一条事件就连整帧明文一起留着。
     * 而"哪一页还用得上"只有一个答案: 结尾正好接着窗口起点(更早方向的下一页), 或者
     * 开头正好接着窗口终点(更晚方向的下一页)。窗口一旦挪过去, 刚才那一页就再也不会被取走,
     * 判据必须按"还挨不挨着窗口"来, 不能按"在窗口的哪一侧"来 —— 后者会把翻过的每一页都留下。
     */
    private void KeepOnlyLocked()
    {
        // 排队的那一段也用同一条判据: 只留还挨着窗口的(两端各一段), 其余作废。
        var planned = _planned.Where(plan => plan.To == _windowStart || plan.From == _windowEnd).ToList();
        _planned.Clear();
        foreach (var plan in planned)
            _planned.Enqueue(plan);
        _ready.RemoveAll(page => page.To != _windowStart && page.From != _windowEnd);
    }

    /** 当前窗口的起止: "下一页"是紧挨着这两端的那一段。 */
    private long _windowStart;
    private long _windowEnd;

    /** 窗口挪了: 判"哪一页还挨着窗口"要用新的两端。 */
    public void Follow(long windowStart, long windowEnd)
    {
        lock (_gate)
        {
            _windowStart = windowStart;
            _windowEnd = windowEnd;
            KeepOnlyLocked();
        }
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
                // 解完再看一眼窗口: 这期间用户可能已经翻过去了, 那这一段谁也不想要了。
                if (generation == _generation
                    && (plan.To == _windowStart || plan.From == _windowEnd))
                    _ready.Add(new Page(plan.From, plan.To, events));
            }
        }
    }

    private sealed record Plan(Session Session, long From, long To);

    private sealed record Page(long From, long To, IReadOnlyList<SessionEvent>? Events);
}
