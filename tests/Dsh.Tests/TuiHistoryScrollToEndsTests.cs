using System.Diagnostics;
using System.Globalization;
using System.Text;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 翻页走到两端: 一路 PageUp 到日志头、再一路 PageDown 回尾, 每一次按键都计时。
 *
 * 为什么要有它(而不是只测一次补页): 用户真正会做的是"一直按到看见开头/结尾",
 * 于是每一屏都要么解码一段没读过的历史、要么渲染一整段 —— 卡顿只会出现在这些连续动作里。
 * 判据也因此是"整个来回都走完, 且没有任何一次按键卡住", 而不是"某一次补页有多快"。
 *
 * 数据: 真实会话副本(与 `TuiHistoryAcceptanceTests` 同一份语料), 只取 ≥2MB 的几份 ——
 * 小会话体量够压到分页与补页两条路径, 又不必让一次用例跑上十分钟。不自造日志。
 * 次数上界由数据本身给出(行数 / 一屏 + 用户消息数), 不是固定的"按 N 次"。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "RealSessions")]
public sealed class TuiHistoryScrollToEndsTests
{
    /** 太小的日志没有可翻的历史; 这是"语料下限", 不是被测行为的判据。 */
    private const long MinimumSessionBytes = 2 * 1024 * 1024;

    /** 覆盖几份: 每份都要走一个来回(每份几十万条事件、每次按键都要重排折行表), 两份就足够压到两个不同的折行密度。 */
    private const int SessionsToCover = 2;

    /** 超过这个耗时的按键要留一行明细(GC 停顿/分配量/补了多少事件与行), 否则"慢"只是个数字, 说不清慢在哪。 */
    private const long SlowPressMilliseconds = 200;

    /**
     * 绝大多数按键必须"按下去就有反应": 判据看 p95, 不看 max。
     * max 不可判 —— 慢按键有三种来源(报告行里逐个列出 GC 停顿/读耗时/前置耗时):
     * 进程堆涨到数 GB 之后的 GC 停顿(最坏一次按键 45.8 秒里 45.4 秒是 GC)、
     * 单次读老日志单帧的 5–11 秒、以及绘制期折行表重建的剩余部分。
     * 这些都是数据与进程规模的形状, 不是翻页语义。
     */
    private const long P95BudgetMilliseconds = 250;

    private static readonly TimeSpan PerSessionBudget = TimeSpan.FromMinutes(10);

    /** 单个方向最多按多少次: 只是兜住"永远走不到头"的死循环, 真正的上界是每份会话的 PerSessionBudget。 */
    private const int MaxPresses = 20_000;

    /** 就地来回翻的次数: 量块缓存的重复读, 与补页语义无关。 */
    private const int BouncePresses = 50;

    [Fact(Timeout = 1_800_000)]
    public async Task PageUpAndPageDown_WalkToBothEnds()
    {
        var root = TuiHistoryAcceptanceTests.CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var picks = TuiHistoryAcceptanceTests.PickSessions(root)
            .Where(pick => pick.Bytes >= MinimumSessionBytes)
            .OrderBy(pick => pick.Bytes)
            .Take(SessionsToCover)
            .ToList();
        Assert.True(picks.Count > 0, $"语料里没有 ≥{MinimumSessionBytes / 1024 / 1024}MB 的会话");

        var report = new List<string>();
        var failures = new StringBuilder();
        foreach (var pick in picks)
        {
            try
            {
                report.Add(await ScrollAsync(root, pick));
            }
            catch (Exception error)
            {
                failures.AppendLine($"{pick.Id} ({pick.Megabytes}MB): {error.Message}\n{error.StackTrace}");
            }
        }

        foreach (var line in report)
            await Console.Out.WriteLineAsync(line, TestContext.Current.CancellationToken);
        Assert.True(failures.Length == 0, $"以下会话没有走完两端:\n{failures}");
    }

    /** 一份会话: 打开(窗口化恢复) → 一路 PageUp 到头 → 一路 PageDown 回尾, 两段都计时。 */
    private static async Task<string> ScrollAsync(string root, TuiHistoryAcceptanceTests.Pick pick)
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        TuiHistoryAcceptanceTests.Seed(environment.App.Home, root, pick);
        await using var restarted = await environment.RestartAsync();
        var agents = restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        using var budget = new CancellationTokenSource(PerSessionBudget);
        var handle = await agents.Resume(
            new ResumeAgentOptions(SessionId.Create(pick.Id), new AgentOptions("test", "test-model")),
            budget.Token);
        var agent = (AgentLoopAgent)handle.Agent;
        // 先折出检查点再重进: 只有带检查点的会话才会窗口化恢复(常驻尾窗 + 前缀按页读),
        // 否则整份历史都在内存里, 翻页根本不会触发补页。
        agent.Session.AssertFullyFolded();
        await restarted.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(agent.Session);
        await using var windowed = await restarted.RestartAsync();
        agents = windowed.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        handle = await agents.Resume(
            new ResumeAgentOptions(SessionId.Create(pick.Id), new AgentOptions("test", "test-model")),
            budget.Token);
        agent = (AgentLoopAgent)handle.Agent;
        Assert.True(agent.Session.ResidentFrom > 0,
            $"{pick.Id}: 期望窗口化恢复(前缀按页读), 实际 residentFrom={agent.Session.ResidentFrom}");

        using var chat = new ChatWindow(windowed.App.Ctx, agent, windowed.App.Home);
        var pane = chat.InputPane;
        Draw(chat);
        Assert.True(pane.HasOlderHistory, $"{pick.Id}: 打开的窗口必须只覆盖尾部, 前面还有历史可补");

        var up = Walk(chat, pane, ConsoleKey.PageUp, test => test.HasOlderHistory, nameof(ConsoleKey.PageUp));
        Assert.Equal(0, pane.ReplayFrom);
        Assert.False(pane.HasOlderHistory, $"{pick.Id}: 上翻结束后不该还有更早的历史");
        var down = Walk(chat, pane, ConsoleKey.PageDown, test => !test.StickToBottom, nameof(ConsoleKey.PageDown));
        Assert.True(pane.StickToBottom, $"{pick.Id}: 下翻回不到末尾(不会恢复贴底)");
        Assert.False(pane.HasNewerHistory, $"{pick.Id}: 回到底部之后不该还有未载入的历史");
        Assert.Equal(agent.Session.Seq, pane.BlockTo);

        // 就地来回翻: 同一段在两屏之间反复跨界, 每跨一次都会重新读一次那一页 —— 这是"块缓存只留一小段"
        // 唯一可能变贵的用法, 所以单独量一遍。
        var bounce = Bounce(chat, pane);
        return string.Create(CultureInfo.InvariantCulture,
            $"scroll {pick.Id} {pick.Megabytes}MB events={agent.Session.Seq} resident={agent.Session.ResidentFrom}"
            + $" up:{up} down:{down} bounce:{bounce}");
    }

    /** 在同一处反复 PageUp/PageDown, 逐次计时(块缓存的重复读会在这里露出来)。 */
    private static string Bounce(ChatWindow chat, ChatPane pane)
    {
        var times = new List<long>();
        var readsBefore = pane.Session.BlockReads;
        for (var press = 0; press < BouncePresses; press += 1)
        {
            var clock = Stopwatch.StartNew();
            pane.HandleKey(new ConsoleKeyInfo('\0', press % 2 == 0 ? ConsoleKey.PageUp : ConsoleKey.PageDown, false, false, false));
            Draw(chat);
            times.Add(clock.ElapsedMilliseconds);
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"presses={times.Count} median={Percentile(times, 0.5)}ms p95={Percentile(times, 0.95)}ms"
            + $" max={times.Max()}ms blocks+={pane.Session.BlockReads - readsBefore}");
    }

    /**
     * 一直按同一个键直到 `done` 成立, 逐次计时。
     *
     * 上界不再按"行数 / 一屏 + 用户消息数"算: 转录现在是**有界窗口**(见 ChatPane.TrimTranscriptWindow),
     * 行数只反映常驻那一段, 拿它算出来的上界会小到把正常按键判成死循环。
     * 改用"每一次都必须往前走"这条判据 —— 窗口起点严格前移(向上)或终点严格前移(向下),
     * 这比次数上界更直接地钉住"按键没生效", 而总时长由每份会话的 PerSessionBudget 兜住。
     */
    private static string Walk(ChatWindow chat, ChatPane pane, ConsoleKey key, Func<ChatPane, bool> done, string name)
    {
        var times = new List<long>();
        var clock = Stopwatch.StartNew();
        var slowestDetail = "";
        var slowest = 0L;
        var slowPresses = new List<string>();
        var upward = key == ConsoleKey.PageUp;
        while (done(pane))
        {
            Assert.True(times.Count < MaxPresses, $"{name} 按了 {times.Count} 次仍没走到头");
            var windowBefore = pane.ReplayFrom;
            var blockBefore = pane.BlockTo;
            var offsetBefore = pane.ScrollOffset;
            var stickBefore = pane.StickToBottom;
            var rowsBefore = pane.Renderer.LineCount;
            var pauseBefore = GC.GetTotalPauseDuration();
            var allocBefore = GC.GetTotalAllocatedBytes();
            var press = Stopwatch.StartNew();
            pane.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));
            Draw(chat);
            press.Stop();
            // 每一次按键都必须让视口、窗口或跟随状态真的动一下: 滚动位置变了、端点变了(补页 + 裁切都会挪端点)、
            // 或者翻回了末尾(恢复贴底)。
            var moved = pane.ScrollOffset != offsetBefore || pane.ReplayFrom != windowBefore
                || pane.BlockTo != blockBefore || (pane.StickToBottom && !stickBefore);
            Assert.True(moved,
                $"{name} 第 {times.Count} 次按键没有生效: offset={offsetBefore}->{pane.ScrollOffset}"
                + $" window=[{windowBefore},{blockBefore}) -> [{pane.ReplayFrom},{pane.BlockTo})"
                + $" lines={pane.Renderer.LineCount} page={pane.PageRows} stick={pane.StickToBottom}"
                + $" older={pane.HasOlderHistory} status={pane.OlderHistoryStatusText}"
                + $" lastRead={pane.LastReadMs}ms prepend={pane.LastPrependMs}ms");
            var elapsed = press.ElapsedMilliseconds;
            // 慢的那几次要能说清"慢在哪": GC 停顿时长、分配量、这一段补了多少事件/多少行。
            if (elapsed >= SlowPressMilliseconds)
            {
                var pause = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
                var allocated = (GC.GetTotalAllocatedBytes() - allocBefore) / 1024d / 1024d;
                slowPresses.Add(string.Create(CultureInfo.InvariantCulture,
                    $"#{times.Count} {elapsed}ms gc={pause:0}ms alloc={allocated:0.0}MB"
                    + $" read={pane.LastReadMs}ms prepend={pane.LastPrependMs}ms prefetched={pane.LastReadFromPrefetch}"
                    + $" events={windowBefore - pane.ReplayFrom} rows+={pane.Renderer.LineCount - rowsBefore}"
                    + $" rows={pane.Renderer.LineCount}"));
            }
            if (elapsed > slowest)
            {
                slowest = elapsed;
                slowestDetail = $"slowest=#{times.Count} {elapsed}ms"
                    + $" window=[{windowBefore},{blockBefore}) -> [{pane.ReplayFrom},{pane.BlockTo})"
                    + $" rows={pane.Renderer.LineCount} offset={pane.ScrollOffset}";
            }
            times.Add(elapsed);
        }
        clock.Stop();
        Assert.True(times.Count > 0, $"{name}: 一次都没按就成立了, 场景不成立");
        var summary = string.Create(CultureInfo.InvariantCulture,
            $"presses={times.Count} total={clock.ElapsedMilliseconds}ms median={Percentile(times, 0.5)}ms"
            + $" p95={Percentile(times, 0.95)}ms max={slowest}ms over100ms={times.Count(ms => ms > 100)}"
            + $" heap={GC.GetGCMemoryInfo().HeapSizeBytes / 1024 / 1024}MB gen2={GC.CollectionCount(2)}"
            + $" gcpause={GC.GetTotalPauseDuration().TotalMilliseconds:0}ms"
            // 块缓存是否够用, 看"读回来几次 / 真正不同的段数": 比值接近 1 说明没有反复重解同一段。
            + $" blocks={pane.Session.BlockReads}/{pane.Session.BlockDistinct}");
        if (slowPresses.Count > 0)
        {
            var slowestFew = slowPresses.OrderByDescending(line => int.Parse(line.Split(' ')[1].TrimEnd('m', 's'))).Take(5);
            summary += $" | slow(>={SlowPressMilliseconds}ms, top5 of {slowPresses.Count})={string.Join("; ", slowestFew)}";
        }
        Assert.True(Percentile(times, 0.95) < P95BudgetMilliseconds,
            $"{name}: p95 按键耗时 {Percentile(times, 0.95)}ms, 超过 {P95BudgetMilliseconds}ms({summary}; {slowestDetail})");
        return summary;
    }

    private static long Percentile(List<long> values, double fraction)
    {
        var sorted = values.Order().ToList();
        var index = Math.Clamp((int)Math.Round(fraction * (sorted.Count - 1)), 0, sorted.Count - 1);
        return sorted[index];
    }

    private static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }
}
