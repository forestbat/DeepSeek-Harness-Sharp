using System.Diagnostics;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * GUI 发一条消息: 客户端必须很快收到"用户消息"那条事件。
 *
 * 界面上的用户消息只由宿主的事件流画(见 `MainViewModel.SubmitAsync`), 所以宿主从"接住消息"到
 * "用户消息落进日志"这一步一慢, 用户看到的就是"消息发不出去、输入区一直进行中、按停止也要等它忙完"。
 * 现场故障: 每一步之前的压缩预检从日志末尾往回扫到 #0, 窗口化会话里那就是把整份日志逐帧解压一遍
 * (百万条 46~209 秒) —— 用户消息在那之后才落日志。
 *
 * 用真实会话副本量: 语料里的日志才是"窗口化恢复 + 表面在尾窗"的真实形状。
 * 只驱动客户端那半条路(接上会话 → 订阅 → 发消息): 视图模型的投影成本与"发一条消息"无关。
 */
[Collection(GuiSerialCollection.CollectionName)]
[Trait("Category", "RealSessions")]
public sealed class HostChatSendTests
{
    private const string Prompt = "只回复 ok";

    /** 发出去到客户端收到用户消息的预算: 固定开销(系统提示装配 + 压缩预检)是亚秒级, 留足余量给机器抖动。 */
    private static readonly TimeSpan MessageBudget = TimeSpan.FromSeconds(10);

    [Fact(Timeout = HeadlessGui.FactTimeoutMilliseconds)]
    public async Task SendingToAResumedLargeSession_DeliversTheUserMessagePromptly() => await HeadlessGui.RunAsync(async () =>
    {
        var root = TuiHistoryAcceptanceTests.CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var pick = PickLargest(root);
        if (pick is null)
            Assert.Skip($"语料目录 {root} 里没有可用的会话");
        var (project, id) = pick.Value;
        var cancellationToken = TestContext.Current.CancellationToken;

        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        Seed(environment.App.Home, root, project, id);
        await using var restarted = await environment.RestartAsync();
        var chat = await restarted.OpenChatAsync(SessionId.Create(id));
        try
        {
            var host = restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(id));
            Assert.NotNull(host);
            Assert.True(host!.Session.ResidentFrom > 0,
                $"precondition: 语料会话必须窗口化恢复, residentFrom={host.Session.ResidentFrom} events={host.Session.Seq}");

            var delivered = new List<SessionEvent>();
            var failures = new List<string>();
            chat.Received += events => delivered.AddRange(events);
            chat.Failed += message => failures.Add(message);
            chat.Follow();
            var seqBefore = host.Session.Seq;
            var clock = Stopwatch.StartNew();
            await chat.SendAsync(Prompt);
            await WaitUntilAsync(
                () => delivered.Exists(IsThePrompt),
                MessageBudget,
                () => $"收到 {delivered.Count} 条事件({string.Join(", ", delivered.Select(sessionEvent => sessionEvent.Type).Distinct())}), "
                    + $"订阅失败=[{string.Join(" | ", failures)}], 宿主 seq {seqBefore} -> {host.Session.Seq}");
            var elapsed = clock.Elapsed;

            Assert.True(elapsed < MessageBudget,
                $"{id}: 用户消息用了 {elapsed.TotalSeconds:0.0}s 才到客户端");
            // 预检不该为了"看看有没有正在进行的压缩"把前缀读回来: 打开之后读回的段数必须还停在个位数。
            Assert.True(
                host.Session.BlockReads < 100,
                $"{id}: 发一条消息读回了 {host.Session.BlockReads} 段日志(不同段 {host.Session.BlockDistinct}), "
                + $"会话有 {host.Session.Seq} 条事件、常驻从 #{host.Session.ResidentFrom} 起");
            await Console.Out.WriteLineAsync(
                $"{id}: 用户消息 {elapsed.TotalMilliseconds:0}ms 后到客户端"
                + $"(宿主 seq {seqBefore} -> {host.Session.Seq}, block_reads={host.Session.BlockReads}/{host.Session.BlockDistinct})",
                cancellationToken);
        }
        finally
        {
            // 回合还在等模型: 停掉它, 别让收尾等一轮真实请求。
            restarted.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)?.Get(SessionId.Create(id))?.Cancel(new AgentCancelCause.Disposed());
            chat.Dispose();
        }
    }, TimeSpan.FromSeconds(600));

    /** 轮询等待: 超时按"没发生"报错, 并带上当时的界面/宿主状态。 */
    private static async Task WaitUntilAsync(Func<bool> ready, TimeSpan budget, Func<string> diagnostics)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < budget)
        {
            if (ready())
                return;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        if (!ready())
            throw new TimeoutException($"等待 {budget.TotalSeconds:0}s 仍未满足条件; {diagnostics()}");
    }

    private static bool IsThePrompt(SessionEvent sessionEvent)
        => sessionEvent.Data is UserMessagePayload { Message.Source: UserMessageSource } user
            && user.Message.Content.OfType<TextBlock>().Any(block => block.Text.Contains(Prompt, StringComparison.Ordinal));

    /** 语料里日志最大的那份: 卡顿随日志规模放大, 这里要的正是"最大的那份也很快"。 */
    private static (string Project, string Id)? PickLargest(string root)
        => Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(id => (Project: Path.GetFileName(project), Id: Path.GetFileName(id),
                    Log: Path.Combine(id, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .OrderByDescending(entry => new FileInfo(entry.Log).Length)
            .Select(entry => ((string Project, string Id)?)(entry.Project, entry.Id))
            .FirstOrDefault();

    private static void Seed(HarnessHome home, string root, string project, string id)
    {
        var source = Path.Combine(root, project, id);
        var target = Path.Combine(home.SessionsPath, project, id);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }
}
