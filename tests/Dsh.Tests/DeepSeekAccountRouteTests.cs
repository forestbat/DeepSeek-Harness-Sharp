using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Dsh.Account;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dsh.Tests;

/**
 * 账号令牌走整条真实链路: 只登录账号、没有 API Key 的 provider 仍被注册,
 * 模型清单来自端点 /models, 对话带 x-dsh-auth-token(而不是 Bearer)。
 */
public sealed class DeepSeekAccountRouteTests
{
    private const string ListingJson = """
        {"object":"list","data":[
          {"id":"deepseek-flash","object":"model","name":"DeepSeek-V4.1-Flash","context_window":1048576,
           "max_output_tokens":393216,"input_modalities":["text","image"],"output_modalities":["text"],
           "api_capabilities":{"anthropic_messages":{"system_prompt_update":"in-history","tool_update":"addition-only"}},
           "effort":{"supported_levels":["low","high","max"],"default_level":"high"}},
          {"id":"deepseek-v4-pro","object":"model","name":"DeepSeek-V4-Pro","context_window":1048576,
           "max_output_tokens":393216,"input_modalities":["text"],"output_modalities":["text"],
           "api_capabilities":{"anthropic_messages":{"system_prompt_update":"in-history"}},
           "effort":{"supported_levels":["low","high","max"],"default_level":"high"}}]}
        """;

    /** Each SSE line terminates with '\n' so the line-based SSE parser yields message_stop cleanly. */
    private static readonly string Sse = string.Join('\n',
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":1,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"ok"}}""",
        "",
        "event: content_block_stop",
        """data: {"type":"content_block_stop","index":0}""",
        "",
        "event: message_delta",
        """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
        "",
        "event: message_stop",
        """data: {"type":"message_stop"}""",
        "",
        "",
    ]);

    /** 已登录且没有 API Key: provider 被注册, 模型来自端点, 对话走账号头。 */
    [Fact]
    public async Task SignedInAccount_ServesModelsAndChatWithoutAnApiKey()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome(Settings(endpoint, apiKey: null), signedIn: true);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;

        await WaitForAsync(() => ListModels(llm), expected: 2);
        var info = llm.ResolveModelInfo("ds", "deepseek-flash");
        Assert.Equal(1_048_576, info.ContextWindow);
        Assert.Equal(393_216, info.DefaultMaxTokens);
        Assert.Equal(["text", "image"], info.InputModalities);

        var (text, failure) = await StreamAsync(llm, "deepseek-flash");
        Assert.Null(failure);
        Assert.Equal("ok", text);
        var chat = Assert.Single(endpoint.Requests, request => request.Path.EndsWith("/v1/messages", StringComparison.Ordinal));
        Assert.Equal("account-token", chat.Header(LlmCredential.DshAuthTokenHeader));
        Assert.Null(chat.Header("Authorization"));
        // 清单可能被多处各问一次(适配器发现 + 账号路由), 只要求它们都带账号令牌。
        Assert.All(
            endpoint.Requests.Where(request => request.Path.EndsWith("/models", StringComparison.Ordinal)),
            listing => Assert.Equal("account-token", listing.Header(LlmCredential.DshAuthTokenHeader)));
    }

    /** 端点拒绝账号令牌: 失败的分类是"需要重新登录", 并清掉本地登录态, 而不是 API Key 无效。 */
    [Fact]
    public async Task RejectedAccountToken_ReportsAccountTokenInvalid()
    {
        await using var endpoint = await AccountEndpoint.StartAsync(chatStatus: HttpStatusCode.Unauthorized);
        using var home = new TestHome(Settings(endpoint, apiKey: null), signedIn: true);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;

        var (_, failure) = await StreamAsync(llm, "deepseek-flash");

        Assert.Equal(LlmFailureCodes.AccountTokenInvalid, failure!.Code);
        Assert.Equal(401, failure.Status);
        Assert.Null(new AccountStore(home.Home).ReadGrant(endpoint.BaseUrl));
    }

    /** 未登录时 provider 仍注册(注册只看 origin), 但请求以"需要登录"失败, 不会退化成 API Key 错误。 */
    [Fact]
    public async Task SignedOutAccount_FailsWithSignInRequired()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome(Settings(endpoint, apiKey: null), signedIn: false);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;

        var (_, failure) = await StreamAsync(llm, "deepseek-flash");

        Assert.Equal(LlmFailureCodes.AccountSignInRequired, failure!.Code);
    }

    /** 有 API Key 时优先 Bearer, 不去碰账号登录态。 */
    [Fact]
    public async Task ApiKey_WinsOverTheAccountTokenAndUsesBearer()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome(Settings(endpoint, apiKey: "sk-test"), signedIn: true);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;

        var (text, failure) = await StreamAsync(llm, "deepseek-flash");

        Assert.Null(failure);
        Assert.Equal("ok", text);
        var chat = Assert.Single(endpoint.Requests, request => request.Path.EndsWith("/v1/messages", StringComparison.Ordinal));
        Assert.Equal("sk-test", chat.Header("x-api-key"));
        Assert.Null(chat.Header("Authorization"));
        Assert.Null(chat.Header(LlmCredential.DshAuthTokenHeader));
    }

    private static string Settings(AccountEndpoint endpoint, string? apiKey, string type = "deepseek")
        => $"""
            plugins:
              "@deepseek-ai/dsh-account":
                platformOrigin: {endpoint.BaseUrl}
                inferenceOrigin: {endpoint.BaseUrl}
                allowLoopbackHttp: true
            providers:
              ds:
                type: {type}
                options:
                  baseUrl: {endpoint.BaseUrl}{(apiKey is null ? "" : $"\n      apiKey: {apiKey}")}
            """;

    private static int ListModels(LlmRuntime llm) => llm.ListProviders().Count == 0 ? 0 : llm.ListModels("ds").Count;

    /** 零配置: settings 里一条 provider 都没有, 只登录了账号, 请求也要落到账号路由上。 */
    [Fact]
    public async Task ZeroConfig_SendsTheFirstListedModelThroughTheAccountRoute()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome($"""
            plugins:
              "@deepseek-ai/dsh-account":
                platformOrigin: {endpoint.BaseUrl}
                inferenceOrigin: {endpoint.BaseUrl}
                allowLoopbackHttp: true
            """, signedIn: true);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var ctx = app.Ctx;
        await using var fixture = await AgentFixture.StartAsync(ctx);

        var model = await fixture.RunTurnAsync(TestContext.Current.CancellationToken);

        Assert.Equal("deepseek-flash", model);
        var chats = endpoint.Requests.Where(request => request.Path.EndsWith("/v1/messages", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(chats);
        Assert.All(chats, chat => Assert.Equal("account-token", chat.Header(LlmCredential.DshAuthTokenHeader)));
    }

    /** 用户配了自己的 provider 且它是账号路由: 不再另写一条 `deepseek-account`。 */
    [Fact]
    public async Task ConfiguredProvider_KeepsTheFallbackOut()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome(Settings(endpoint, apiKey: "sk-test"), signedIn: true);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        await using var fixture = await AgentFixture.StartAsync(app.Ctx);

        var model = await fixture.RunTurnAsync(new AgentOptions("ds", "deepseek-flash"), TestContext.Current.CancellationToken);

        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
        Assert.DoesNotContain(llm.ListProviders(), provider => provider.Id == "deepseek-account");
        Assert.Equal("deepseek-flash", model);
        var chats = endpoint.Requests.Where(request => request.Path.EndsWith("/v1/messages", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(chats);
        Assert.All(chats, chat => Assert.Equal("sk-test", chat.Header("x-api-key")));
        var settings = HarnessSettings.Load(home.Home);
        Assert.DoesNotContain("deepseek-account", settings.Providers.Keys);
    }

    /** 用户配了自己的 provider 但不用账号令牌: 登录账号仍然开一条账号路由并写回 settings。 */
    [Fact]
    public async Task SignedInAccount_AddsItsOwnRoute_BesideConfiguredProviders()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome(Settings(endpoint, apiKey: "sk-test", type: "openai-compatible"), signedIn: true);
        using var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        await using var fixture = await AgentFixture.StartAsync(app.Ctx);

        var model = await fixture.RunTurnAsync(TestContext.Current.CancellationToken);

        var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
        Assert.Contains(llm.ListProviders(), provider => provider.Id == "deepseek-account");
        Assert.Equal("deepseek-flash", model);
        var settings = HarnessSettings.Load(home.Home);
        var persisted = Assert.Single(settings.Providers, entry => entry.Key == "deepseek-account").Value;
        Assert.Equal(ProviderTypes.DeepSeek, persisted.Type);
        Assert.Null(persisted.Options!.ApiKey);
    }

    /** 兜底路由写回 settings.yaml: 下次启动直接按配置注册, 不必再为"用哪个模型"问一次端点。 */
    [Fact]
    public async Task ZeroConfig_PersistsTheRouteForTheNextStart()
    {
        await using var endpoint = await AccountEndpoint.StartAsync();
        using var home = new TestHome($"""
            plugins:
              "@deepseek-ai/dsh-account":
                platformOrigin: {endpoint.BaseUrl}
                inferenceOrigin: {endpoint.BaseUrl}
                allowLoopbackHttp: true
            """, signedIn: true);
        using (var app = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            await using var fixture = await AgentFixture.StartAsync(app.Ctx);
            Assert.Equal("deepseek-flash", await fixture.RunTurnAsync(TestContext.Current.CancellationToken));
        }

        var settings = HarnessSettings.Load(home.Home);
        var persisted = Assert.Single(settings.Providers, entry => entry.Key == "deepseek-account").Value;
        Assert.Equal(ProviderTypes.DeepSeek, persisted.Type);
        Assert.Equal(endpoint.BaseUrl, persisted.Options!.BaseUrl);
        Assert.Equal(["deepseek-flash", "deepseek-v4-pro"], persisted.Models.Keys.OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal("deepseek-account/deepseek-flash", settings.GlobalDefaultModel);
        Assert.Null(persisted.Options.ApiKey);

        // The persisted route remains usable while model discovery is unavailable.
        endpoint.ModelListingStatus = HttpStatusCode.ServiceUnavailable;
        endpoint.Requests.Clear();
        using var restarted = await HarnessComposer.Compose(new HarnessOptions(home.Home, home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var llm = restarted.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
        Assert.Contains(llm.ListProviders(), provider => provider.Id == "deepseek-account");
        Assert.Equal(["deepseek-flash", "deepseek-v4-pro"], llm.ListModels("deepseek-account").Select(model => model.Id).OrderBy(id => id, StringComparer.Ordinal));
        await endpoint.ModelListingRejected.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("deepseek-account", restarted.Provider);
        Assert.Equal("deepseek-flash", restarted.Model);
        await using var restartedFixture = await AgentFixture.StartAsync(restarted.Ctx);
        Assert.Equal("deepseek-flash", await restartedFixture.RunTurnAsync(
            new AgentOptions(Provider: restarted.Provider, Model: restarted.Model), TestContext.Current.CancellationToken));
        var chats = endpoint.Requests.Where(request => request.Path.EndsWith("/v1/messages", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(chats);
        Assert.All(chats, chat =>
        {
            Assert.Equal("account-token", chat.Header(LlmCredential.DshAuthTokenHeader));
            Assert.Null(chat.Header("Authorization"));
        });
    }

    private static async Task<(string Text, LlmFailure? Failure)> StreamAsync(LlmRuntime llm, string model)
    {
        var options = new GenerateOptions
        {
            Provider = "ds",
            Model = model,
            Messages = [MessageFactory.CreateUserText("hi", new PluginMessageSource("test"))],
        };
        var text = new StringBuilder();
        LlmFailure? failure = null;
        await foreach (var chunk in llm.Stream(options).WithCancellation(TestContext.Current.CancellationToken))
        {
            switch (chunk)
            {
                case StreamChunk.TextDelta delta:
                    text.Append(delta.Text);
                    break;
                case StreamChunk.Finish finish:
                    failure = finish.Reason switch
                    {
                        FinishReason.Error error => error.Failure,
                        FinishReason.Aborted aborted => aborted.Failure,
                        _ => null,
                    };
                    break;
            }
        }
        return (text.ToString(), failure);
    }

    private static async Task WaitForAsync(Func<int> count, int expected)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (count() < expected && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(50, TestContext.Current.CancellationToken);
    }

    /** 独立 home; 需要"已登录"时用生产存储写入一条经纪, 不伪造凭据读取。 */
    private sealed class TestHome : IDisposable
    {
        public TestHome(string settings, bool signedIn)
        {
            Root = Path.Combine(Path.GetTempPath(), $"dsh-account-route-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "settings.yaml"), settings);
            Home = new HarnessHome(Root);
            if (signedIn)
                new AccountStore(Home).WriteGrant(new AccountGrant(1, "account-token", PlatformOrigin(settings)));
        }

        public string Root { get; }

        public HarnessHome Home { get; }

        public void Dispose() => Directory.Delete(Root, true);

        private static string PlatformOrigin(string settings)
            => settings.Split('\n')
                .Select(line => line.Trim())
                .First(line => line.StartsWith("platformOrigin:", StringComparison.Ordinal))["platformOrigin:".Length..]
                .Trim();
    }

    private sealed record RecordedRequest(string Path, IReadOnlyDictionary<string, string> Headers)
    {
        public string? Header(string name) => Headers.GetValueOrDefault(name);
    }

    /** 真实 AgentRegistry/AgentLoop: 用一条用户消息驱动一轮, 观察最终落到哪个模型上。 */
    private sealed class AgentFixture : IAsyncDisposable
    {
        private readonly AgentRegistry _agents;

        private AgentFixture(AgentRegistry agents) => _agents = agents;

        public static async Task<AgentFixture> StartAsync(Context ctx)
        {
            _ = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false) ?? new AgentRegistry(ctx);
            _ = ctx.Get<AgentLoop>(AgentLoop.ServiceName, false) ?? new AgentLoop(ctx);
            await WaitForAccountRouteAsync(ctx);
            return new AgentFixture(ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!);
        }

        /**
         * 等账号路由注册完。它在启动时是后台注册的(AccountRouteFallback.OnAccountChanged 用 Task.Run):
         * 不等就跑一轮, 请求配置里 provider/model 还是空的, 那一轮会在驱动边界被吞掉(见 KickCore 的 catch),
         * 表现为"很快就跑完、请求头是空模型"—— macOS CI 上 0.14s 就失败正是这个。
         * 没有账号服务或未登录时立即返回: 那几条用例本来就该在没有路由的情况下跑。
         */
        private static async Task WaitForAccountRouteAsync(Context ctx)
        {
            var llm = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false);
            if (llm is null || InferenceCredentials.Origin(ctx) is not { } origin)
                return;
            var credentials = ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false);
            if (credentials?.TryGetToken(origin) is not { Length: > 0 })
                return;
            // 账号可能落到自己那条 `deepseek-account`, 也可能落到用户已配的同类 provider 上;
            // 判据统一成"有任一 provider 能列出模型", 不猜它选了哪一条。
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (llm.ListProviders().Any(provider => llm.ListModels(provider.Id).Count > 0))
                    return;
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }
        }

        /** 跑一轮并返回最终请求头里的模型; 失败由调用方从异常里看。 */
        public async Task<string> RunTurnAsync(CancellationToken cancellationToken)
            => await RunTurnAsync(new AgentOptions(), cancellationToken);

        public async Task<string> RunTurnAsync(AgentOptions options, CancellationToken cancellationToken)
        {
            var handle = await _agents.Create(new CreateAgentOptions(AgentOptions: options), cancellationToken);
            using var detach = handle.Dispose;
            handle.Agent.Send(MessageFactory.CreateUserText("hi", new PluginMessageSource("test")), InboxTargets.NextTurn, wakeup: true);
            await handle.Agent.WhenIdle();
            return handle.Agent.Session.RequestHeader()?.Config.Model ?? "";
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /** 只认 GET /models 与 POST /chat/completions 的回环端点, 并记录每个请求的头。 */
    private sealed class AccountEndpoint : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly HttpStatusCode _chatStatus;
        private readonly TaskCompletionSource _modelListingRejected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private AccountEndpoint(HttpStatusCode chatStatus)
        {
            _chatStatus = chatStatus;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _application = builder.Build();
            _application.Run(Serve);
        }

        public static async Task<AccountEndpoint> StartAsync(HttpStatusCode chatStatus = HttpStatusCode.OK)
        {
            var endpoint = new AccountEndpoint(chatStatus);
            try
            {
                await endpoint._application.StartAsync(TestContext.Current.CancellationToken);
                endpoint.Port = new Uri(endpoint._application.Urls.Single()).Port;
                return endpoint;
            }
            catch
            {
                await endpoint.DisposeAsync();
                throw;
            }
        }

        public int Port { get; private set; }

        public string BaseUrl => $"http://127.0.0.1:{Port}";

        public HttpStatusCode ModelListingStatus { get; set; } = HttpStatusCode.OK;

        public Task ModelListingRejected => _modelListingRejected.Task;

        public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

        private async Task Serve(HttpContext context)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in context.Request.Headers)
                headers[header.Key] = header.Value.ToString();
            var path = context.Request.Path.Value ?? "";
            Requests.Enqueue(new RecordedRequest(path, headers));
            if (path.EndsWith("/models", StringComparison.Ordinal))
            {
                var status = ModelListingStatus;
                context.Response.StatusCode = (int)status;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(ListingJson, context.RequestAborted);
                if (status == HttpStatusCode.ServiceUnavailable)
                    _modelListingRejected.TrySetResult();
                return;
            }
            if (!path.EndsWith("/v1/messages", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (_chatStatus != HttpStatusCode.OK)
            {
                context.Response.StatusCode = (int)_chatStatus;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("""{"error":{"message":"invalid dsh token"}}""", context.RequestAborted);
                return;
            }
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(Sse, context.RequestAborted);
        }

        public ValueTask DisposeAsync() => _application.DisposeAsync();
    }
}