using System.Net;
using System.Net.Sockets;
using Dsh.Boot;
using Dsh.Lsp;
using Dsh.Agent;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 端到端: settings.yaml 的 mcp 段登记 lsp 端点之后, 工具真的进到 agent 的工具运行时。
 *
 * 与其它 MCP server 完全同一条路径(按 URL 连 streamable-http → 列工具 → 逐个注册),
 * 所以这里断言的是模型侧看到的 mcp_lsp_* 名字。
 */
public sealed class LspMcpSettingsTests
{
    private const string ServerName = "lsp";

    [Fact(Timeout = 180000)]
    public async Task SettingsRegisteredLspEndpoint_RegistersItsToolsWithTheAgent()
    {
        var directory = TempTree.CreateDirectory("lsp-mcp-settings");
        var port = FreePort();
        try
        {
            var home = HarnessHome.Resolve(Path.Combine(directory, "home"));
            Directory.CreateDirectory(home.Root);
            // 服务端由用例自己起(插件路径另有覆盖), 这里只验"按 URL 登记的 MCP server 会进工具运行时"。
            await File.WriteAllTextAsync(home.SettingsFile, $"""
                logging:
                  file: false
                plugins:
                  "@deepseek-ai/dsh-lsp":
                    mcp_enabled: false
                mcp:
                  {ServerName}:
                    transport: streamable-http
                    url: "{LspMcpServer.Url("127.0.0.1", port)}"
                    enabled: true
                """, TestContext.Current.CancellationToken);
            using var endpoint = new Dsh.Lsp.Plugin().Apply(new Context(), new Dictionary<string, object?>
            {
                ["mcp_port"] = (long)port,
            });
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: directory),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            // MCP 连接在后台完成: 等到该 server 的工具真的出现, 再断言形状。
            var names = await WaitForToolsAsync(tools, "mcp_lsp_outline");

            // 语言无关的工具全部到场, 名字带 MCP 客户端前缀: 服务端的 "outline" → mcp_lsp_outline。
            Assert.Contains("mcp_lsp_outline", names);
            Assert.Contains("mcp_lsp_refactor", names);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    private static async Task<string[]> WaitForToolsAsync(ToolRuntime tools, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (true)
        {
            var names = tools.All().Select(tool => tool.Name).ToArray();
            if (names.Contains(expected, StringComparer.Ordinal) || DateTime.UtcNow > deadline)
                return names;
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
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
