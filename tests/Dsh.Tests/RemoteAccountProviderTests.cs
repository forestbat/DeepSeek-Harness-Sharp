using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Host;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dsh.Tests;

public sealed class RemoteAccountProviderTests
{
    private const string AccountProvider = "deepseek-account";
    private const string Model = "deepseek-v4-flash";

    private static readonly string[] ChatSse =
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":1,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"hi"}}""",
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
    ];

    /**
     * 账号令牌只活在这一条会话适配器里: 另一个会话拿不到它, 也不会因为一次转发而写进宿主配置。
     * 这是"不把本地登录态持久化到远程"的具体保证 —— 落盘等于这台机器上任何能读 home 的进程都变成已登录。
     */
    [Fact]
    public async Task ForwardedAccountToken_StaysScopedToTheSessionAndIsNeverPersisted()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("remote-account-scope");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, $$"""
                logging:
                  file: false
                providers:
                  {{AccountProvider}}:
                    type: deepseek
                    options:
                      baseUrl: {{endpoint.BaseUrl}}
                    models:
                      {{Model}}: {}
                """, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);
            var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;

            var route = new RemoteModelRoute(AccountProvider, Model);
            var withToken = new RemoteProviderSpec(AccountProvider, "deepseek", endpoint.BaseUrl, AuthToken: "session-token");
            var first = await backend.Session.CreateSessionAsync(root, route, withToken, cancellationToken);
            Assert.Equal(AccountProvider, llm.ResolveModelInfo(AccountProvider, Model, first.Id).Provider);

            // 第二个会话不带令牌: 宿主没有登录态, 建会话时就该明确失败, 而不是静默复用上一个会话的令牌,
            // 也不是建出一个到请求时才 401 的会话。
            var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => backend.Session.CreateSessionAsync(
                root, route, new RemoteProviderSpec(AccountProvider, "deepseek", endpoint.BaseUrl), cancellationToken));
            Assert.Contains("API key is not configured", rejected.Message, StringComparison.Ordinal);

            // 令牌只在第一个会话的适配器内存里: 绝不落到宿主的 settings.yaml。
            Assert.DoesNotContain("session-token", await File.ReadAllTextAsync(home.SettingsFile, cancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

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

        public ConcurrentQueue<(string Path, string? AuthToken, string? Authorization, string Body)> Requests { get; } = new();
        public string BaseUrl { get; private set; } = "";

        public static async Task<StubEndpoint> StartAsync()
        {
            var endpoint = new StubEndpoint();
            await endpoint._application.StartAsync(TestContext.Current.CancellationToken);
            endpoint.BaseUrl = new Uri(endpoint._application.Urls.First()).GetLeftPart(UriPartial.Authority);
            return endpoint;
        }

        private async Task Serve(HttpContext context)
        {
            Requests.Enqueue((context.Request.Path.ToString(),
                context.Request.Headers["x-dsh-auth-token"].FirstOrDefault(),
                context.Request.Headers.Authorization.FirstOrDefault(),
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

    /**
     * 会话里的命令(/reasoning 等)必须按会话解析 provider: 客户端带来的账号 provider 只在会话适配器里,
     * 宿主全局表里没有它 —— 不带会话查就会报 no adapter registered for provider。
     */
    [Fact]
    public async Task AccountProvider_CommandsResolveTheSessionsForwardedProvider()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("remote-account-command");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            await File.WriteAllTextAsync(home.SettingsFile, $$"""
                logging:
                  file: false
                providers:
                  {{AccountProvider}}:
                    type: deepseek
                    options:
                      baseUrl: {{endpoint.BaseUrl}}
                    models:
                      {{Model}}: {}
                """, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);

            var route = new RemoteModelRoute(AccountProvider, Model,
                Metadata: new RemoteModelMetadata(ReasoningEfforts: ["low", "high"], DefaultReasoningEffort: "high"));
            var spec = new RemoteProviderSpec(AccountProvider, "deepseek", endpoint.BaseUrl, AuthToken: "account-token-abc");
            var created = await backend.Session.CreateSessionAsync(root, route, spec, cancellationToken);
            var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(created.Id))!;
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;

            var execution = await commands.Execute(agent, "/reasoning low", cancellationToken);

            var success = Assert.IsType<CommandResult.Success>(execution!.Result);
            Assert.Equal($"reasoning effort set to low for {AccountProvider}/{Model}", success.Text);
            Assert.Equal("low", agent.Session.RequestHeader()!.Config.ReasoningEffort?.Value);
            // 宿主进程级表里确实没有这条 provider(证明解析走的是会话级绑定, 不是被全局兜底蒙混过关)。
            var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
            Assert.Throws<LlmException>(() => llm.ResolveModelInfo(AccountProvider, Model));
            Assert.Contains(llm.ProvidersFor(created.Id), provider => provider.Id == AccountProvider);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task AccountProvider_WithoutApiKey_UsesTheForwardedAccountToken()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("remote-account-repro");
        var home = HarnessHome.Resolve(root);
        await using var endpoint = await StubEndpoint.StartAsync();
        try
        {
            var settings = $$"""
                logging:
                  file: false
                providers:
                  {{AccountProvider}}:
                    type: deepseek
                    options:
                      baseUrl: {{endpoint.BaseUrl}}
                    models:
                      {{Model}}: {}
                """;
            await File.WriteAllTextAsync(home.SettingsFile, settings, cancellationToken);
            using var app = await HarnessComposer.Compose(
                new HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken);

            var route = new RemoteModelRoute(AccountProvider, Model);
            var spec = new RemoteProviderSpec(AccountProvider, "deepseek", endpoint.BaseUrl, AuthToken: "account-token-abc");
            var created = await backend.Session.CreateSessionAsync(root, route, spec, cancellationToken);
            var agent = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(created.Id))!;
            await backend.Session.SendMessageAsync(created.Id, "hello-account", [], cancellationToken);
            await agent.WhenIdle();

            var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
            var conversations = endpoint.Requests
                .Where(r => r.Path.EndsWith("/v1/messages", StringComparison.Ordinal)
                    && r.Body.Contains("hello-account", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(conversations);
            // 账号令牌只走 x-dsh-auth-token: 同时发 Authorization 会让服务端按 API Key 鉴权。
            Assert.All(conversations, conversation => Assert.Equal("account-token-abc", conversation.AuthToken));
            Assert.All(conversations, conversation => Assert.Null(conversation.Authorization));
            Assert.Equal(AccountProvider, llm.ResolveModelInfo(AccountProvider, Model, created.Id).Provider);

            // 令牌只在会话级适配器里, 绝不能落到宿主的 settings.yaml。
            var persisted = await File.ReadAllTextAsync(home.SettingsFile, cancellationToken);
            Assert.DoesNotContain("account-token-abc", persisted, StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }
}



