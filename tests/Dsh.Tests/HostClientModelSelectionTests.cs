using System.Collections.Concurrent;
using System.Net;
using System.Text;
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
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, HostPtyDaemonForTests.Unused, cancellationToken);

            var created = await CreateAndAskAsync(app, backend, root, endpoint.BaseUrl, "key-one", "hello-one", cancellationToken);
            // 切模型: 客户端没有新方法可用, 用恢复会话这一个既有方法承载新选择与端点。
            await backend.Session.ResumeSessionAsync(created, new RemoteModelRoute(ProviderId, Model),
                new RemoteProviderSpec(ProviderId, "openai-compatible", endpoint.BaseUrl, "key-two"), cancellationToken);
            var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(created))!;
            await backend.Session.SendMessageAsync(created, "hello-two", [], cancellationToken);
            await agent.WhenIdle();

            var conversations = endpoint.Requests.Where(request => request.Path.EndsWith("/chat/completions", StringComparison.Ordinal)).ToArray();
            Assert.All(conversations.Where(request => request.Body.Contains("hello-one", StringComparison.Ordinal)),
                request => Assert.Equal("Bearer key-one", request.Authorization));
            Assert.All(conversations.Where(request => request.Body.Contains("hello-two", StringComparison.Ordinal)),
                request => Assert.Equal("Bearer key-two", request.Authorization));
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
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, HostPtyDaemonForTests.Unused, cancellationToken);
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