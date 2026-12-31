using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Llm;
using Dsh.Lsp;
using Dsh.Mcp;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Runtime.Composition;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Dsh.Tests;

/**
 * lsp 的 MCP 端点: streamable-http 上真的把工具列出来并调用得到, 以及插件按配置自己起监听。
 *
 * 用真实的 MCP 客户端(harness 同款 SDK)打真实的 HTTP 端点, 不经任何 in-process 捷径。
 */
public sealed class LspMcpServerTests
{
    [Fact(Timeout = 180000)]
    public async Task Plugin_ServesTheLspToolsOverStreamableHttp()
    {
        var directory = TempTree.CreateDirectory("lsp-mcp-http");
        try
        {
            var port = FreePort();
            // 走插件自己的装配路径: 能力 + 端点都由它建, 测试只负责连上去。
            var context = new Context();
            using var registration = new Dsh.Lsp.Plugin().Apply(context, Endpoint(port, enabled: true));
            await using var client = await ClientAsync(port);

            var names = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken))
                .Select(tool => tool.Name)
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Contains("outline", names);
            Assert.Contains("refactor", names);
            Assert.Contains("capabilities", names);

            var capabilities = await client.CallToolAsync(
                "capabilities",
                new Dictionary<string, object?> { ["language"] = "csharp" },
                cancellationToken: TestContext.Current.CancellationToken);
            var text = string.Concat(capabilities.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.NotEqual(true, capabilities.IsError);
            Assert.Equal("csharp", JsonNode.Parse(text)!["languageId"]!.GetValue<string>());

            // 工具自己的失败要作为 MCP 的工具错误回到客户端, 而不是断掉连接。
            var failure = await client.CallToolAsync(
                "outline",
                new Dictionary<string, object?> { ["path"] = Path.Combine(directory, "no-such-file.ts") },
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(failure.IsError);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    /** settings.yaml 的 plugins."@deepseek-ai/dsh-lsp" 参数要经 Plugin.Apply 进入工具面的容量上限。 */
    [Fact(Timeout = 180000)]
    public async Task CapacityLimits_ComeFromSettingsParameters()
    {
        var port = FreePort();
        var context = new Context();
        var config = PluginSettingsSection.ParseDocument($"""
            plugins:
              "@deepseek-ai/dsh-lsp":
                mcp_enabled: true
                mcp_host: 127.0.0.1
                mcp_port: {port}
                max_live_workspaces: 2
                max_live_sessions: 3
            """)[LspCapability.PackageName].Parameters;
        using var registration = new Dsh.Lsp.Plugin().Apply(context, config);
        await using var client = await ClientAsync(port);

        var capabilities = await client.CallToolAsync(
            "capabilities",
            new Dictionary<string, object?> { ["language"] = "csharp" },
            cancellationToken: TestContext.Current.CancellationToken);
        var text = string.Concat(capabilities.Content.OfType<TextContentBlock>().Select(block => block.Text));
        var limits = JsonNode.Parse(text)!["limits"]!;
        Assert.Equal(2, limits["maxLiveWorkspaces"]!.GetValue<int>());
        Assert.Equal(3, limits["maxLiveSessions"]!.GetValue<int>());
    }

    /** adapter 插件晚于端点装配是常态: 它的注册必须出现在 tools/list 里。 */
    [Fact(Timeout = 180000)]
    public async Task ToolsFollowTheRegistryThePluginsUse()
    {
        var port = FreePort();
        var context = new Context();
        using var registration = new Dsh.Lsp.Plugin().Apply(context, Endpoint(port, enabled: true));
        await using var client = await ClientAsync(port);
        Assert.DoesNotContain("fixture_members", await NamesAsync(client));

        var providers = context.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)!;
        using (providers.RegisterLanguage(new FakeLanguageTools()))
            Assert.Contains("fixture_members", await NamesAsync(client));
    }

    [Fact(Timeout = 60000)]
    public async Task DisabledEndpoint_DoesNotListen()
    {
        var port = FreePort();
        var context = new Context();
        using var registration = new Dsh.Lsp.Plugin().Apply(context, Endpoint(port, enabled: false));
        await Assert.ThrowsAnyAsync<Exception>(() => ClientAsync(port))
            .WaitAsync(TestContext.Current.CancellationToken);
    }

    /** UI 等非会话归属进程组合插件时不监听端点: 否则它一关闭, 还在跑的宿主就只剩连接被拒。 */
    [Fact(Timeout = 60000)]
    public async Task NonOwnerProcess_ComposesWithoutListeningOnTheEndpoint()
    {
        var port = FreePort();
        var context = new Context();
        context.SetOwn(SessionOwnership.PropName, false);
        using var registration = new Dsh.Lsp.Plugin().Apply(context, Endpoint(port, enabled: true));
        await Assert.ThrowsAnyAsync<Exception>(() => ClientAsync(port))
            .WaitAsync(TestContext.Current.CancellationToken);
    }

    /** 端口被旧进程暂占时端点不放弃: 对方让出端口后自动重新监听, 不再留下连接被拒。 */
    [Fact(Timeout = 180000)]
    public async Task Endpoint_TakesOverThePortOnceThePreviousListenerReleasesIt()
    {
        var port = FreePort();
        var blocker = new HttpListener();
        blocker.Prefixes.Add($"{LspMcpServer.Url("127.0.0.1", port)}/");
        blocker.Start();
        try
        {
            var context = new Context();
            using var registration = new Dsh.Lsp.Plugin().Apply(context, Endpoint(port, enabled: true));
            blocker.Close();
            await using var client = await ClientUntilReadyAsync(port, TestContext.Current.CancellationToken);
            Assert.Contains("outline", await NamesAsync(client));
        }
        finally
        {
            blocker.Close();
        }
    }

    /**
     * 端点开着时插件必须经调度器真的激活。
     *
     * 注册表是本插件在 Apply 里提供的, 此刻它自己还没到 Active: 用严格查找会把自己的注册表判成不可注入,
     * 插件随即失败、adapter 全部停在 Pending、端口不起。只有走真实调度器才会暴露这条路径。
     */
    [Fact(Timeout = 180000)]
    public async Task EnabledEndpoint_ActivatesThroughTheScheduler()
    {
        var port = FreePort();
        var composition = Compose(port);
        try
        {
            var plugin = Assert.Single(composition.Activations, item => item.Name == LspCapability.PackageName);
            Assert.Equal(ActivationState.Active, plugin.State);
            Assert.Contains(
                composition.Activations,
                item => item.Name.StartsWith($"{LspCapability.PackageName}-", StringComparison.Ordinal)
                    && item.State == ActivationState.Active);

            await using var client = await ClientAsync(port);
            var names = await NamesAsync(client);
            Assert.Contains("outline", names);
            // 语言专属工具族来自 adapter 插件: 它们在这个端点之后激活, 也必须出现在清单里。
            Assert.Contains("csharp_type_members", names);
        }
        finally
        {
            composition.DeactivateAll();
        }
    }

    /** 与入口同一条路: 编译进来的 dsh-lsp* 插件交给调度器按 Inject 排序, 只有本体开着端点。 */
    private static Composition Compose(int port)
    {
        var host = new PluginHost();
        host.RegisterCompiledIn();
        var entries = host.Catalog.PackageNames
            .Where(name => name.StartsWith(LspCapability.PackageName, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(name => host.Catalog.TryCreateDefinition(name, out var definition)
                ? new PluginEntry(definition!, name == LspCapability.PackageName ? Endpoint(port, enabled: true) : null)
                : null)
            .OfType<PluginEntry>()
            .ToArray();
        return Composition.StartAsync(new Context(), entries).GetAwaiter().GetResult();
    }

    /**
     * 会话看到的就是这份工具面: 端点在真实端口上, 由 dsh-mcp 的 McpService 连上去注册进 ToolRuntime。
     *
     * 用 ToolRuntime 代替"起一个 agent 会话": 模型看到的工具清单就是这个, 而这里不需要模型, 也不会卡在工具审批上。
     */
    [Fact(Timeout = 180000)]
    public async Task SessionToolRuntime_ContainsTheLspTools()
    {
        var port = FreePort();
        var home = TempTree.CreateDirectory("lsp-mcp-session");
        try
        {
            var context = new Context();
            using var capability = new Dsh.Lsp.Plugin().Apply(context, Endpoint(port, enabled: true));
            context.SetOwn("dshHomePath", home);
            _ = new SystemPrompt(context, new SystemPromptConfig());
            var tools = new ToolRuntime(context);
            await using var service = new McpService(context);
            await service.ConnectAsync(
                [new McpServerConfig("lsp", "streamable-http", Url: LspMcpServer.Url("127.0.0.1", port))],
                TestContext.Current.CancellationToken);

            var names = tools.All().Select(tool => tool.Name).ToArray();
            Assert.Contains("mcp_lsp_outline", names);
            Assert.Contains("mcp_lsp_capabilities", names);
            Assert.Contains("mcp_lsp_refactor", names);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    private static Dictionary<string, object?> Endpoint(int port, bool enabled) => new()
    {
        ["mcp_host"] = "127.0.0.1",
        ["mcp_port"] = (long)port,
        ["mcp_enabled"] = enabled,
    };

    private static async Task<string[]> NamesAsync(McpClient client)
        => (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken))
            .Select(tool => tool.Name)
            .ToArray();

    /** 极简语言族: 只用来验证"后注册的语言族出现在工具清单里"。 */
    private sealed class FakeLanguageTools : Dsh.Lsp.Analysis.ILanguageToolProvider
    {
        public Dsh.Lsp.Analysis.LanguageInfoProfile Profile { get; } = new(
            "fixture",
            Dsh.Lsp.Analysis.LanguageTypeSystem.Nominal,
            Dsh.Lsp.Analysis.LanguageGenerics.Invariant,
            Dsh.Lsp.Analysis.LanguageNullability.None,
            Dsh.Lsp.Analysis.LanguageOverloads.FullResolution,
            Dsh.Lsp.Analysis.LanguageConversions.Implicit,
            Dsh.Lsp.Analysis.LanguageMemberKinds.Method,
            Dsh.Lsp.Analysis.LanguageFlowFeatures.None);

        public IReadOnlyList<Dsh.Lsp.Tools.LspTool> CreateTools() =>
        [
            new()
            {
                Name = "fixture_members",
                Description = "List members.",
                Parameters = Dsh.Lsp.Tools.LspToolSupport.Parameters(
                    new JsonObject { ["path"] = Dsh.Lsp.Tools.LspToolSupport.PathParameter() }, "path"),
                Execute = (_, _) => Task.FromResult<object?>(new JsonObject()),
            },
        ];
    }

    private static async Task<McpClient> ClientAsync(int port) => await McpClient.CreateAsync(
        new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = "lsp",
            Endpoint = new Uri(LspMcpServer.Url("127.0.0.1", port)),
            TransportMode = HttpTransportMode.StreamableHttp,
        }),
        new McpClientOptions(),
        NullLoggerFactory.Instance,
        TestContext.Current.CancellationToken);

    private static async Task<McpClient> ClientUntilReadyAsync(int port, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            try
            {
                return await ClientAsync(port);
            }
            catch (Exception error) when (DateTime.UtcNow < deadline)
            {
                _ = error;
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            }
        }
    }

    /** 让内核挑一个空闲端口: 先绑 0 再放开, 避免用例之间抢固定端口。 */
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }
}
