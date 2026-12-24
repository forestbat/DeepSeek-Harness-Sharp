using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Host;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dsh.Tests;

/**
 * 远端会话的模型选择跟着客户端走: 宿主自己的 settings.yaml 里没有这条 provider 时, 客户端随会话带来的
 * 路由与端点(key)要能让会话直接跑起来; 同一宿主上两个客户端用同一个 provider id 配不同 key 时互不覆盖。
 */
public sealed class HostClientModelSelectionTests
{
    private const string ProviderId = "client-provider";
    private const string Model = "client-model";

    private static readonly string[] ChatSse =
    [
        """data: {"choices":[{"delta":{"role":"assistant","content":null,"reasoning_content":""}}]}""",
        "",
        """data: {"choices":[{"delta":{"content":"hi"}}]}""",
        "",
        """data: {"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""",
        "",
        "data: [DONE]",
        "",
    ];

    /** 记录每个请求带来的 Authorization: 用它证明两个会话各用各的 key。 */
    private sealed class StubEndpoint : IAsyncDisposable
    {
        private readonly WebApplication _application;

        private StubEndpoint()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _application = builder.Build();
            _application.Run(Serve);
        }

        public ConcurrentQueue<(string Path, string? Authorization, string Body)> Requests { get; } = new();

        public string BaseUrl { get; private set; } = "";

        public static async Task<StubEndpoint> StartAsync()
        {
            var endpoint = new StubEndpoint();
            await endpoint._application.StartAsync(TestContext.Current.CancellationToken);
            endpoint.BaseUrl = $"{new Uri(endpoint._application.Urls.First()).GetLeftPart(UriPartial.Authority)}/v1";
            return endpoint;
        }

        private async Task Serve(HttpContext context)
        {
            Requests.Enqueue((context.Request.Path.ToString(), context.Request.Headers.Authorization.FirstOrDefault(),
                await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted)));
            context.Response.ContentType = "text/event-stream";
            foreach (var line in ChatSse)
            {
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }

        public ValueTask DisposeAsync() => _application.DisposeAsync();
    }

    [Fact]
    public async Task Resume_RebindsTheClientProvider_SoSwitchingNeedsNoNewWireMethod()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("host-client-model-resume");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);

            var created = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-one", "hello-one", cancellationToken);
            // 切模型: 客户端没有新方法可用, 用恢复会话这一个既有方法承载新选择与端点。
            await backend.Session.ResumeSessionAsync(created, new RemoteModelRoute(ProviderId, Model),
                new RemoteProviderSpec(ProviderId, "openai-compatible", endpoint.BaseUrl, "key-two"), cancellationToken);
            var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(created))!;
            await backend.Session.SendMessageAsync(created, "hello-two", [], cancellationToken);
            await agent.WhenIdle();

            var conversations = endpoint.Requests.Where(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)
                // 标题/摘要/记忆这些旁路请求出现在哪一轮之后不确定, 它们不是"这一轮对话"的证据;
                // 它们把历史正文一并带上, 所以必须按提示词排除, 否则会被当成上一轮对话。
                && !request.Body.Contains("You maintain", StringComparison.Ordinal)
                && !request.Body.Contains("You are summarizing", StringComparison.Ordinal)).ToArray();
            // 第二轮请求带着第一轮的历史, 所以"body 含 hello-one"会同时命中两轮; 按最新一条用户消息区分。
            var firstTurn = conversations.Where(request => request.Body.Contains("hello-one", StringComparison.Ordinal)
                && !request.Body.Contains("hello-two", StringComparison.Ordinal)).ToArray();
            var secondTurn = conversations.Where(request => request.Body.Contains("hello-two", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(firstTurn);
            Assert.NotEmpty(secondTurn);
            Assert.All(firstTurn, request => Assert.Equal("Bearer key-one", request.Authorization));
            Assert.All(secondTurn, request => Assert.Equal("Bearer key-two", request.Authorization));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task ClientProviderSpec_IsBoundToItsOwnSessionAndNeverBecomesHostWide()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("host-client-model-selection");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);
            var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;

            var first = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-one", "hello-one", cancellationToken);
            var second = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-two", "hello-two", cancellationToken);

            var conversations = endpoint.Requests
                .Where(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal))
                .ToArray();
            // 宿主自己还会跑标题/摘要/记忆这类旁路请求; 这里只要求"属于某个会话的请求必须带该会话的 key"。
            var oneChats = conversations.Where(request => request.Body.Contains("hello-one", StringComparison.Ordinal)).ToArray();
            var twoChats = conversations.Where(request => request.Body.Contains("hello-two", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(oneChats);
            Assert.NotEmpty(twoChats);
            Assert.All(oneChats, request => Assert.Equal("Bearer key-one", request.Authorization));
            Assert.All(twoChats, request => Assert.Equal("Bearer key-two", request.Authorization));
            Assert.Equal(ProviderId, llm.ResolveModelInfo(ProviderId, Model, first).Provider);
            Assert.Equal(ProviderId, llm.ResolveModelInfo(ProviderId, Model, second).Provider);
            // 客户端带来的 provider 不得进宿主全局表: 否则另一个客户端的同名 provider 会被这次覆盖。
            Assert.Throws<LlmException>(() => llm.ResolveModelInfo(ProviderId, Model));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private sealed class MarkerAdapter(string marker) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new(ProviderId, ProviderId);

        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override LlmResolvedModelInfo ResolveModel(string model) => new(ProviderId, model, model);

        public override async IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new StreamChunk.BlockStart(0, "text");
            yield return new StreamChunk.TextDelta(0, marker);
            yield return new StreamChunk.BlockEnd(0, new TextBlock(marker));
            yield return new StreamChunk.Finish(new FinishReason.Stop());
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SessionScopedAdapters_AreResolvedByTheRequestSession()
    {
        var ctx = new Context();
        var llm = new LlmRuntime(ctx);
        using var first = llm.RegisterSessionAdapter("s1", ProviderId, new MarkerAdapter("one"));
        using var second = llm.RegisterSessionAdapter("s2", ProviderId, new MarkerAdapter("two"));

        Assert.Equal("one", await FirstTextAsync(llm, "s1"));
        Assert.Equal("two", await FirstTextAsync(llm, "s2"));
    }

    /**
     * 子代理自己没有 provider 绑定: 它的请求要沿着会话树上溯, 用根会话投递进来的那一份。
     * 否则子代理会落到进程级适配器, 在远端宿主上表现为 no adapter。
     */
    [Fact]
    public async Task SubagentSession_InheritsTheRootSessionsProvider()
    {
        var ctx = new Context();
        var store = new SessionStore(ctx);
        var rootId = SessionId.Create("root");
        var childId = SessionId.Create("child");
        store.Create(rootId);
        store.Create(childId, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = childId,
            CreatedAt = 1,
            IsSeeded = false,
            ParentSession = rootId,
            RootSession = rootId,
        });
        var llm = new LlmRuntime(ctx);
        using var registration = llm.RegisterSessionAdapter(rootId.Value, ProviderId, new MarkerAdapter("root-key"));

        Assert.Equal("root-key", await FirstTextAsync(llm, childId.Value));
        // 不是同一个线程的会话照旧走进程级表: 树上溯只认真正有根的那一个。
        Assert.Throws<LlmException>(() => llm.ResolveModelInfo(ProviderId, Model, "stranger"));
    }

    private static async Task<string> FirstTextAsync(LlmRuntime llm, string sessionId)
    {
        var text = "";
        await foreach (var chunk in llm.Stream(new GenerateOptions
        {
            Provider = ProviderId,
            Model = Model,
            Messages = [],
            SessionId = SessionId.Create(sessionId),
            Cancellation = TestContext.Current.CancellationToken,
        }))
        {
            if (chunk is StreamChunk.TextDelta delta)
                text += delta.Text;
        }
        return text;
    }

    /**
     * 打开/恢复会话不得改写它的模型: 客户端切换会话时带的是"另一个会话"的选择,
     * 一旦宿主据此追加请求头, 两个会话的模型就会互相污染。
     */
    [Fact]
    public async Task Resume_KeepsTheSessionsOwnModel_EvenWhenTheClientSendsAnotherSelection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("host-resume-keeps-model");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);

            var sessionId = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-one", "hello-one", cancellationToken);
            var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(sessionId))!;
            var before = agent.Session.RequestHeader()!.Config;

            // 另一个会话(可能是远端机器上的另一个模型)的选择被带了过来。
            var other = new RemoteModelRoute(ProviderId, "some-other-model");
            await backend.Session.ResumeSessionAsync(sessionId, other,
                new RemoteProviderSpec(ProviderId, "openai-compatible", endpoint.BaseUrl, "key-other"), cancellationToken);

            var after = agent.Session.RequestHeader()!.Config;
            Assert.Equal(before.Provider, after.Provider);
            Assert.Equal(before.Model, after.Model);

            // 客户端带来的模型元数据仍然记在会话上: 它是"这个模型支持什么", 不是"这个会话用什么"。
            var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
            llm.RegisterSessionModelInfo(sessionId, new LlmResolvedModelInfo(
                before.Provider, before.Model, before.Model, Reasoning: LlmModelReasoningInfo.FromIds(["low", "max"])));
            Assert.NotNull(llm.ResolveModelInfo(before.Provider, before.Model, sessionId).Reasoning);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /**
     * 重开会话后 provider 必须还在: 远端 settings.yaml 里那条 key 常常是占位符,
     * 会话级绑定一旦丢失, 请求就回落到宿主全局 adapter, 表现为 HTTP 401 无效令牌。
     */
    [Fact]
    public async Task ReopeningASession_KeepsItsClientProviderAcrossResumes()
    {
        var ctx = new Context();
        var llm = new LlmRuntime(ctx);
        // 前两轮模拟"绑定 → 重新绑定": 新注册先落地, 旧句柄随后释放, 必须不能删掉新注册。
        var first = llm.RegisterSessionAdapter("s1", ProviderId, new MarkerAdapter("round-0"));
        Assert.Equal("round-0", await FirstTextAsync(llm, "s1"));
        llm.UnregisterSessionAdapter("s1", ProviderId);
        var second = llm.RegisterSessionAdapter("s1", ProviderId, new MarkerAdapter("round-1"));
        first.Dispose();
        Assert.Equal("round-1", await FirstTextAsync(llm, "s1"));
        llm.UnregisterSessionAdapter("s1", ProviderId);
        using var third = llm.RegisterSessionAdapter("s1", ProviderId, new MarkerAdapter("final"));
        second.Dispose();
        Assert.Equal("final", await FirstTextAsync(llm, "s1"));
    }

    /**
     * 客户端带来的凭据只活在该会话的适配器里, 不写进宿主的 settings.yaml:
     * 写进去就成了宿主全局配置, 同一 Host 上别的客户端会跟着花这支 key 的钱。
     */
    [Fact]
    public async Task ClientProvider_StaysInTheSessionAndNeverWritesHostSettings()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("host-provider-persist");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);

            await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-one", "hello-one", cancellationToken);
            Assert.Null(HarnessSettings.Load(home).ResolveProvider(ProviderId));

            // 第二次带不同的 key: 同样不落盘, 会话用自己投递的那一支。
            var second = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-two", "hello-two", cancellationToken);
            Assert.Null(HarnessSettings.Load(home).ResolveProvider(ProviderId));
            var conversations = endpoint.Requests
                .Where(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)
                    && request.Body.Contains("hello-two", StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(conversations);
            Assert.All(conversations, request => Assert.Equal("Bearer key-two", request.Authorization));
            Assert.Equal(ProviderId, app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!.ResolveModelInfo(ProviderId, Model, second).Provider);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 客户端投递的 provider 规格要带上 requestBody 与模型限制, 否则宿主会话适配器会用默认路由发请求。 */
    [Fact]
    public async Task ClientProviderSpec_CarriesRequestBodyAndModelRestrictions_ToTheSessionAdapter()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("host-provider-request-body");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);
            var requestBody = JsonSerializer.SerializeToElement(new
            {
                provider = new { only = new[] { "stepfun" }, allow_fallbacks = false },
            });
            var spec = new RemoteProviderSpec(
                ProviderId,
                "openai-compatible",
                endpoint.BaseUrl,
                "key-one",
                RequestBody: requestBody,
                ModelsOnly: true,
                Models: [new RemoteProviderModel(Model)]);

            var created = await backend.Session.CreateSessionAsync(
                root, new RemoteModelRoute(ProviderId, Model), spec, cancellationToken);
            var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(created.Id))!;
            await backend.Session.SendMessageAsync(created.Id, "hello-request-body", [], cancellationToken);
            await agent.WhenIdle();

            var request = endpoint.Requests.Last(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)
                && request.Body.Contains("hello-request-body", StringComparison.Ordinal));
            using var document = JsonDocument.Parse(request.Body);
            var provider = document.RootElement.GetProperty("provider");
            Assert.Equal("stepfun", provider.GetProperty("only")[0].GetString());
            Assert.False(provider.GetProperty("allow_fallbacks").GetBoolean());
            var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
            Assert.Equal([Model], llm.ListModels(ProviderId, created.Id).Select(model => model.Id));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /**
     * 宿主重启后会话适配器没有了: 客户端下一次发消息重新投递规格就该继续跑, 而不是报 no adapter。
     */
    [Fact]
    public async Task MessageAfterTheAdaptorIsGone_RedeliversTheProviderAndKeepsWorking()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("host-provider-redeliver");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, cancellationToken);
            string sessionId;
            using (var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
            {
                await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);
                sessionId = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-after-restart", "hello-before", cancellationToken);
            }

            // 宿主进程重来: 会话级的 provider 绑定与已投递规格摘要都不在了。
            using var restarted = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var restartedBackend = await HarnessRemoteHostBackend.CreateAsync(restarted, cancellationToken);
            var spec = new RemoteProviderSpec(ProviderId, "openai-compatible", endpoint.BaseUrl, "key-after-restart");
            await restartedBackend.Session.ResumeSessionAsync(sessionId, null, spec, cancellationToken);
            await restartedBackend.Session.SendMessageAsync(sessionId, "hello-after", [], cancellationToken);
            await restarted.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(sessionId))!.WhenIdle();

            var after = endpoint.Requests
                .Where(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)
                    && request.Body.Contains("hello-after", StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(after);
            Assert.All(after, request => Assert.Equal("Bearer key-after-restart", request.Authorization));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private static async Task<string> CreateAndAskAsync(
        HarnessApp app, HarnessRemoteHostBackend backend, string root, string baseUrl, string apiKey, string prompt, CancellationToken cancellationToken)
    {
        var route = new RemoteModelRoute(ProviderId, Model);
        var spec = new RemoteProviderSpec(ProviderId, "openai-compatible", baseUrl, apiKey);
        var created = await backend.Session.CreateSessionAsync(root, route, spec, cancellationToken);
        var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(created.Id))
            ?? throw new InvalidOperationException($"session {created.Id} was not created");
        await backend.Session.SendMessageAsync(created.Id, prompt, [], cancellationToken);
        await agent.WhenIdle();
        return created.Id;
    }
}
