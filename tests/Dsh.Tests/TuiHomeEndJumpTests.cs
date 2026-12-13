using System.Diagnostics;
using System.Globalization;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 中段来回之后按 Home/End: 必须一步跳到会话头/尾, 且只付一屏的代价。
 *
 * 为什么单独测它: Home/End 是"跨过整段历史"的按键, 最容易被实现成"把中间那几十万条事件读回来再渲染" ——
 * 而用户恰恰是在翻过一段时间之后才按它, 于是卡顿总是出现在这一步。判据只有两条:
 * 落点对不对(头就是 #0, 尾就是贴底), 以及每一次按键有没有超过一屏的预算。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "RealSessions")]
public sealed class TuiHomeEndJumpTests
{
    /** 太小的日志没有"跨段"可言; 这是语料下限, 不是被测行为的判据。 */
    private const long MinimumSessionBytes = 2 * 1024 * 1024;

    /** 覆盖两份: 一份带巨型回合、一份普通密度, 两种折行/分页形状都压到。 */
    private const int SessionsToCover = 2;

    /** 反复按的次数: 用户就是这么用的(来回看头尾), 每一次都要快。 */
    private const int RoundTrips = 6;

    /**
     * 单次 Home/End 的预算。它只该**读一屏**: 顶点/尾点是常驻窗口与一页帧, 几十毫秒量级。
     * 留 1s 是给"这一页正好要解一帧大块"的余量, 不是给"整段重放"的。
     */
    private const long PressBudgetMilliseconds = 1_000;

    /** 中段: 先往下/上走这么多屏, 保证窗口真的离开了两端。 */
    private const int ScrollToMiddlePresses = 40;

    private static readonly TimeSpan PerSessionBudget = TimeSpan.FromMinutes(10);

    [Fact(Timeout = 1_800_000)]
    public async Task HomeAndEnd_JumpToTheEndsAfterScrollingInTheMiddle()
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
        var failures = new List<string>();
        foreach (var pick in picks)
        {
            var line = await JumpAsync(root, pick, failures);
            if (line is not null)
                report.Add(line);
        }

        foreach (var line in report)
            await Console.Out.WriteLineAsync(line, TestContext.Current.CancellationToken);
        Assert.True(failures.Count == 0, $"Home/End 跳转不达标:\n{string.Join('\n', failures)}");
        Assert.NotEmpty(report);
    }

    /** 一份会话: 窗口化打开 → 翻到中段 → 反复 Home/End, 每一次都计时并核对落点。 */
    private static async Task<string?> JumpAsync(string root, TuiHistoryAcceptanceTests.Pick pick, List<string> failures)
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
        // 与翻页验收同一条前置: 先折出检查点再重进, 让会话真的按窗口化恢复(前缀按页读)。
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
        if (agent.Session.Seq == 0)
            return null;

        // 走到中段: 一路 PageUp, 让窗口离开两端(索引/块缓存都不是刚打开时的那一份)。
        for (var press = 0; press < ScrollToMiddlePresses && pane.HasOlderHistory; press += 1)
        {
            pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.PageUp, false, false, false));
            Draw(chat);
        }

        var times = new List<long>();
        for (var round = 0; round < RoundTrips; round += 1)
        {
            // HOME: 落在 #0, 视口顶行必须是第一屏的内容(不是中段残留)。
            var home = Press(chat, pane, ConsoleKey.Home);
            times.Add(home);
            if (home > PressBudgetMilliseconds)
                failures.Add($"{pick.Id}: 第 {round + 1} 次 Home 用了 {home}ms (窗口=[{pane.ReplayFrom},{pane.BlockTo}), 行数={pane.Renderer.LineCount})");
            if (pane.ReplayFrom != 0)
                failures.Add($"{pick.Id}: 第 {round + 1} 次 Home 之后窗口起点是 {pane.ReplayFrom}, 不是 0");
            if (pane.StickToBottom)
                failures.Add($"{pick.Id}: 第 {round + 1} 次 Home 之后仍在贴底");
            if (!HasVisibleContent(pane))
                failures.Add($"{pick.Id}: 第 {round + 1} 次 Home 之后视口是空的(行数={pane.Renderer.LineCount})");

            // END: 回到常驻尾窗并贴底, 窗口终点就是会话末尾。
            var end = Press(chat, pane, ConsoleKey.End);
            times.Add(end);
            if (end > PressBudgetMilliseconds)
                failures.Add($"{pick.Id}: 第 {round + 1} 次 End 用了 {end}ms (窗口=[{pane.ReplayFrom},{pane.BlockTo}), 行数={pane.Renderer.LineCount})");
            if (!pane.StickToBottom)
                failures.Add($"{pick.Id}: 第 {round + 1} 次 End 之后没有贴底");
            if (pane.BlockTo != agent.Session.Seq)
                failures.Add($"{pick.Id}: 第 {round + 1} 次 End 之后窗口终点是 {pane.BlockTo}, 不是 {agent.Session.Seq}");
            if (!HasVisibleContent(pane))
                failures.Add($"{pick.Id}: 第 {round + 1} 次 End 之后视口是空的");

            // 再从中段回来: 保证下一次 Home/End 也不是"刚从另一端过来"的顺风局。
            for (var press = 0; press < ScrollToMiddlePresses / 4 && pane.HasOlderHistory; press += 1)
            {
                pane.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.PageUp, false, false, false));
                Draw(chat);
            }
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"home/end {pick.Id} {pick.Megabytes}MB events={agent.Session.Seq} resident={agent.Session.ResidentFrom}"
            + $" presses={times.Count} total={times.Sum()}ms max={times.Max()}ms heap={GC.GetTotalMemory(false) / 1024 / 1024}MB"
            + $" blocks={pane.Session.BlockReads}/{pane.Session.BlockDistinct}");
    }

    /**
     * 视口里有没有内容: 顶行可能正好是一条空行(消息之间的空行), 所以按"这一屏任意一行有字"判,
     * 而不是只看顶行。
     */
    private static bool HasVisibleContent(ChatPane pane)
        => pane.Renderer.LineCount > 0 && pane.SnapshotLines().Any(line => line.Trim().Length > 0);

    /** 按一次键并重绘, 返回这一次的耗时(毫秒)。 */
    private static long Press(ChatWindow chat, ChatPane pane, ConsoleKey key)
    {
        var clock = Stopwatch.StartNew();
        pane.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));
        Draw(chat);
        return clock.ElapsedMilliseconds;
    }

    private static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }
}