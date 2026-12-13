using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Microsoft.Extensions.AI;

namespace Dsh.Tests;

/**
 * 真实会话能不能"接着用": 把语料里的会话复制出来, 走产品的接续路径(取写权 → 重切 → 折叠),
 * 再向真实模型发一句话。
 *
 * 守的是三件事, 缺一条会话就算废了:
 * 1. 折叠回来的助手消息里**思维链还在**(`ReasoningBlock`) —— 少了它, 下一轮请求就带不上 `reasoning_content`;
 * 2. 真实模型确实回了话(没有 4xx/连接错误);
 * 3. 会话还能继续用: 第二条消息也发得出去, 序号照常增长。
 *
 * 用真实 provider 与真实 key(与其它 LlmSmoke 同一口径), 模型默认挑便宜的 flash; 不允许落在 pro 上。
 */
[Trait("Category", "LlmSmoke")]
public sealed class ResumeRealSessionsSmokeTests
{
    private const string SmokePrompt = "不要调用任何工具。只回复两个字:收到";

    [Fact(Timeout = 900_000)]
    public async Task ResumeTwoRealSessions_KeepsReasoningAndStillAnswers()
    {
        var settings = HarnessSettings.Load(HarnessHome.Resolve());
        var providerId = Environment.GetEnvironmentVariable("DSH_REAL_LLM_PROVIDER") ?? "deepseek-official";
        var model = Environment.GetEnvironmentVariable("DSH_REAL_LLM_MODEL") ?? "deepseek-v4-flash";
        if (model.Contains("pro", StringComparison.OrdinalIgnoreCase))
            model = "deepseek-v4-flash";
        if (!settings.Providers.TryGetValue(providerId, out var provider)
            || string.IsNullOrEmpty(provider.Options?.ApiKey))
            Assert.Skip($"没有可用的真实 provider({providerId})");
        var root = CorpusRoot();
        if (root is null)
            Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
        var picks = PickCorpus(root);
        if (picks.Count < 2)
            Assert.Skip($"语料目录 {root} 里可接续的会话不足两个");
        var cancellationToken = TestContext.Current.CancellationToken;

        var home = Path.Combine(Path.GetTempPath(), $"dsh-resume-real-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        try
        {
            File.Copy(Path.Combine(HarnessHome.Resolve().Root, "settings.yaml"),
                Path.Combine(home, "settings.yaml"), overwrite: true);
            // 端点自报的模型能力(思考档位等)缓存在 `cache/` 里: 用户机器上已经有了, 隔离 home 也要带上,
            // 否则"这个模型支持 max"这条事实在测试环境里凭空缺失。
            CopyDirectory(Path.Combine(HarnessHome.Resolve().Root, "cache"), Path.Combine(home, "cache"));
            var resolved = HarnessHome.Resolve(home);
            foreach (var (project, id, _) in picks)
                Seed(resolved, root, project, id);

            // 先按产品里同一套维护动作把老日志收拾一次, 再让宿主接续 —— 顺序反了量的就是另一份日志。
            foreach (var (_, id, _) in picks)
                await CorpusCompaction.SettleAsync(resolved.SessionsPath, id);

            using var app = await HarnessComposer.Compose(
                new HarnessOptions(resolved, Cwd: Directory.GetCurrentDirectory(), Provider: providerId, Model: model),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var failures = new List<string>();
            app.Ctx.On<AgentErrorNotification>(notification => failures.Add(notification.Error.ToString()),
                new EventOptions { Global = true });
            var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;

            var agentRegistry = agents;
            var verified = 0;
            foreach (var (_, id, _) in picks)
            {
                if (verified >= 2)
                    break;
                var sessionId = SessionId.Create(id);
                var handle = await agentRegistry.Resume(
                    new ResumeAgentOptions(sessionId, new AgentOptions(providerId, model)), cancellationToken);
                var agent = (AgentLoopAgent)handle.Agent;
                try
                {
                    var resumed = agent.Session.SnapshotEvents();
                    var reasoning = resumed
                        .Select(sessionEvent => sessionEvent.Data)
                        .OfType<AssistantMessagePayload>()
                        .SelectMany(payload => payload.Message.Content)
                        .OfType<ReasoningBlock>()
                        .Count(block => block.Text.Length > 0);
                    await Console.Out.WriteLineAsync(
                        $"resume {id}: {resumed.Count} events, {reasoning} 段思维链在折叠结果里", cancellationToken);
                    Assert.True(reasoning > 0, $"{id}: 接续之后助手消息里没有思维链, 下一轮请求会把它丢掉");

                    var before = agent.Session.Seq;
                    // 会话记的模型能力(含思考档位)来自端点自报的清单: 先把清单拉一次, 与界面上"选模型"同一条路径。
                    if (agent.Session.RequestHeader()?.Config is { } route)
                        await WarmModelCapabilitiesAsync(app, route.Provider, route.Model, cancellationToken);
                    await SendAndWaitAsync(agent, failures, cancellationToken);
                    Assert.True(agent.Session.Seq > before, $"{id}: 第一轮之后序号没有增长");
                    // 第二轮证明会话没被第一轮弄坏(带思维链的历史能被再次接受)。
                    await SendAndWaitAsync(agent, failures, cancellationToken);
                    await Console.Out.WriteLineAsync(
                        $"resume {id}: 两轮都完成, 序号 {before} -> {agent.Session.Seq}", cancellationToken);
                    verified += 1;
                }
                catch (LlmException error) when (error.Message.Contains("reasoning effort", StringComparison.Ordinal))
                {
                    // 这份历史记的模型不支持当前思考档位: 换下一份真实会话, 不改用户设置。
                    await Console.Out.WriteLineAsync($"resume {id}: 跳过({error.Message})", cancellationToken);
                }
                finally
                {
                    handle.Dispose.Dispose();
                }
            }
            Assert.True(verified >= 2, $"只有 {verified} 份真实会话能接续并发消息");
        }
        finally
        {
            try
            {
                Directory.Delete(home, true);
            }
            catch (IOException)
            {
            }
        }
    }

    /**
     * 发一句真实的用户消息并等它跑完; 任何代理错误都算失败(会话废掉的典型症状就是这里静默不动)。
     *
     * 思考档位来自会话自己的请求头(用户选的就是这个档位), 不在这里改。未知模型的推理强度由适配器
     * 后台探测端点得到, 第一次请求可能正好撞上"还没探测完", 于是等探测落定后按**同一档位**重试。
     */
    /** 拉一次端点的模型清单(思考档位就从这里来): 拉不到只记一行, 不挡后续请求。 */
    private static async Task WarmModelCapabilitiesAsync(
        HarnessApp app, string provider, string model, CancellationToken cancellationToken)
    {
        if (app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false) is not { } llm)
            return;
        try
        {
            await llm.ResolveContextWindowAsync(provider, model, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await Console.Out.WriteLineAsync($"  model capabilities: {error.Message}", cancellationToken);
        }
    }

    private static async Task SendAndWaitAsync(AgentLoopAgent agent, List<string> failures, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt += 1)
        {
            failures.Clear();
            agent.Followup(MessageFactory.CreateUserText(SmokePrompt));
            try
            {
                await agent.WhenIdle().WaitAsync(TimeSpan.FromMinutes(3), cancellationToken);
            }
            catch (LlmException error) when (attempt < 10
                && error.Message.Contains("does not support reasoning effort", StringComparison.Ordinal))
            {
                await Console.Out.WriteLineAsync($"  reasoning 探测未就绪({error.Message}), 等 1s 后按原档位重试", cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                continue;
            }
            // 同样的失败也可能以"代理错误"的形式结束这一轮(不抛出): 两种都按同一档位重试。
            if (attempt < 10 && failures.Any(failure => failure.Contains("does not support reasoning effort", StringComparison.Ordinal)))
            {
                await Console.Out.WriteLineAsync($"  reasoning 探测未就绪({failures[0]}), 等 1s 后按原档位重试", cancellationToken);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                continue;
            }
            break;
        }
        Assert.True(failures.Count == 0, $"真实模型调用失败: {string.Join(" | ", failures)}");
        var assistant = agent.Session.SnapshotEvents()
            .Select(sessionEvent => sessionEvent.Data)
            .OfType<AssistantMessagePayload>()
            .LastOrDefault();
        Assert.NotNull(assistant);
        var answer = assistant!.Message.Content
            .Select(content => content switch
            {
                TextBlock text => text.Text,
                ReasoningBlock reasoning => reasoning.Text,
                _ => "",
            })
            .Where(text => text.Length > 0)
            .ToList();
        Assert.NotEmpty(answer);
    }

    private static string? CorpusRoot()
    {
        var copy = Path.Combine(TempTree.RepositoryRoot, "artifacts", "real-sessions-copy", "sessions");
        if (Directory.Exists(copy))
            return copy;
        var live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions");
        return Directory.Exists(live) ? live : null;
    }

    private static List<(string Project, string Id, long Megabytes)> PickCorpus(string root)
        => [.. Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(id => (Project: Path.GetFileName(project), Id: Path.GetFileName(id),
                    Log: Path.Combine(id, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .Select(entry => (entry.Project, entry.Id, Bytes: new FileInfo(entry.Log).Length))
            .Where(entry => entry.Bytes >= 1024L * 1024L)
            .OrderBy(entry => entry.Bytes)
            .Take(6)
            .Select(entry => (entry.Project, entry.Id, Megabytes: entry.Bytes / 1024 / 1024))];

    private static void CopyDirectory(string source, string target)
    {
        if (!Directory.Exists(source))
            return;
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }

    private static void Seed(HarnessHome home, string root, string project, string id)
    {
        var source = Path.Combine(root, project, id);
        var target = Path.Combine(home.SessionsPath, project, id);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
    }
}
