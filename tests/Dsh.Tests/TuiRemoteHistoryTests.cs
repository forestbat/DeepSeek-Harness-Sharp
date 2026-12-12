using System.Diagnostics;
using System.Globalization;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.RemoteHost;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 客户端模式下打开大会话与 `/timestamp jump` 必须和 GUI 同一个量级:
 * 打开把整段历史并行取齐(每个用户消息都已是本地数据), 跳转是本地滚动而不是现场搬几百页。
 *
 * 守的是纯客户端改造里最容易丢掉的两件事:
 * 1. 整段历史一次取齐 —— 按需分页在"跳到很早的消息"时要搬回中间整段, 百万条会话要几十秒;
 * 2. 时间线候选问宿主要一次(它手里有整份日志), 不在客户端按页把前缀扫一遍。
 *
 * 语料是**真实会话的只读副本**(`artifacts/real-sessions-copy/sessions`, 缺失时退回 `~/.dsh/sessions`),
 * 与 `TuiHistoryAcceptanceTests` 用的是同一份; 不存在则跳过。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "RealSessions")]
public sealed class TuiRemoteHistoryTests
{
    [Fact(Timeout = 1_800_000)]
    public async Task Opening_a_real_session_through_the_client_loads_it_whole_and_jumps_instantly()
    {
        var root = CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var picks = PickCorpus(root);
        if (picks.Count == 0)
            Assert.Skip($"语料目录 {root} 里没有可用的会话");
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var fixture = await HarnessHostFixture.CreateAsync("tui-real-jump", cancellationToken);
        foreach (var (project, id, _) in picks)
            Seed(fixture.Environment.App.Home, root, project, id);
        var client = await fixture.ConnectAsync("tui", cancellationToken);

        var verified = 0;
        foreach (var (_, id, megabytes) in picks)
        {
            var messages = await client.SessionEditing.SessionTimelineAsync(id, cancellationToken);
            if (messages.Count < 10)
                continue;
            await VerifyAsync(client, fixture.Environment, id, megabytes, messages.Count, cancellationToken);
            verified += 1;
        }
        Assert.True(verified > 0, "语料里没有跳转数足够多的会话");
    }

    /** 一份会话: 打开必须是"整段历史都在手上", 之后每条用户消息都要瞬时跳得到。 */
    private static async Task VerifyAsync(
        RemoteHostClient client, GuiTestEnvironment environment, string id, long megabytes, int messageCount,
        CancellationToken cancellationToken)
    {
        var total = await client.TotalEventCountAsync(id, cancellationToken);
        Assert.True(total > 0, "precondition: 语料会话没有事件");

        var clock = Stopwatch.StartNew();
        using var chat = await OpenChatAsync(client, environment, id, cancellationToken);
        var pane = chat.InputPane;
        Draw(chat);
        var openMs = clock.ElapsedMilliseconds;

        // 1. 整段历史都在手上: 没有"更早的历史要再取"这回事, 跳转才可能与目标位置无关。
        Assert.Equal(0, pane.Agent.Session.ResidentFrom);
        Assert.Equal(total, pane.Agent.Session.Seq);
        Assert.False(pane.HasOlderHistory, "整段历史必须一次取齐");

        // 2. 时间线来自宿主: 一次 RPC 覆盖整段, 不在客户端按页扫前缀。
        var messages = chat.TimestampCandidates(pane);
        Assert.Equal(messageCount, messages.Count);

        // 3. 每条用户消息都跳得到, 且跳转是本地滚动 —— 代价与目标在会话里的位置无关。
        var jumpMs = 0L;
        var slowest = 0L;
        foreach (var candidate in messages)
        {
            var seq = long.Parse(candidate.Value.TrimStart('#'), CultureInfo.InvariantCulture);
            var anchor = pane.TimelineEntries.First(entry => entry.Seq == seq);
            clock.Restart();
            chat.RunSlashCommand(pane, $"/timestamp jump {seq}");
            await SettleAsync(chat, () => pane.ViewportTopText().Contains(AnchorTextOf(anchor), StringComparison.Ordinal));
            Draw(chat);
            jumpMs += clock.ElapsedMilliseconds;
            slowest = Math.Max(slowest, clock.ElapsedMilliseconds);
            Assert.Contains(AnchorTextOf(anchor), pane.ViewportTopText(), StringComparison.Ordinal);
            Assert.Null(pane.OlderHistoryStatusText);
        }
        await Console.Out.WriteLineAsync(
            $"real {id} ({megabytes}MB, {total} events, {messages.Count} jumps): open {openMs}ms, "
            + $"jumps total {jumpMs}ms, slowest {slowest}ms",
            cancellationToken);

        Assert.True(slowest < 1_000, $"{id}: 最慢一次跳转 {slowest}ms, 超过 1s");
    }

    /** 会话在宿主里, 本进程只有投影: 与 `TuiRunner` 在客户端形态下搭的是同一套东西。 */
    private static async Task<ChatWindow> OpenChatAsync(
        RemoteHostClient client, GuiTestEnvironment environment, string sessionId, CancellationToken cancellationToken)
    {
        var ctx = environment.App.Ctx;
        var agent = await RemoteAgent.OpenAsync(ctx, client, sessionId, new AgentOptions("test", "test-model"), cancellationToken);
        return new ChatWindow(ctx, agent, environment.App.Home, persistence: null, settings: null,
            agents: new RemoteTuiAgents(client, ctx), sessions: new RemoteTuiSessions(client, ctx));
    }

    /** 与 `TuiHistoryAcceptanceTests` 同一份语料: 真实会话的只读副本。 */
    private static string? CorpusRoot()
    {
        var copy = Path.Combine(TempTree.RepositoryRoot, "artifacts", "real-sessions-copy", "sessions");
        if (Directory.Exists(copy))
            return copy;
        var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions");
        return Directory.Exists(live) ? live : null;
    }

    /** 取最大的几份: 大会话才是跳转代价的真实场景。 */
    private static List<(string Project, string Id, long Megabytes)> PickCorpus(string root)
        => [.. Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(id => (Project: Path.GetFileName(project), Id: Path.GetFileName(id),
                    Log: Path.Combine(id, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .Select(entry => (entry.Project, entry.Id, Bytes: new FileInfo(entry.Log).Length))
            .Where(entry => entry.Bytes >= 1024L * 1024L)
            .OrderByDescending(entry => entry.Bytes)
            .Take(4)
            .Select(entry => (entry.Project, entry.Id, Megabytes: entry.Bytes / 1024 / 1024))];

    private static void Seed(HarnessHome home, string root, string project, string id)
    {
        var source = Path.Combine(root, project, id);
        var target = Path.Combine(home.SessionsPath, project, id);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    /**
     * 跳转后应当出现在视口顶行的那段文字: 只取首行的前 12 个字。
     * 顶行有列宽上限(长消息首行会被截成 `…`), 拿整段前缀去比就成了比"截断规则"。
     */
    private static string AnchorTextOf(SessionTimeline.Entry entry)
    {
        var first = entry.Text.Split('\n')[0].Trim();
        return first.Length <= 12 ? first : first[..12];
    }

    private static void Draw(ChatWindow chat)
    {
        chat.DrainUi();
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, LayoutEngine.Calculate(100, 30));
    }

    private static async Task SettleAsync(ChatWindow chat, Func<bool> ready)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            chat.DrainUi();
            if (ready())
                return;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
