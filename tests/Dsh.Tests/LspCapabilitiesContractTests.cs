using System.Text.Json.Nodes;

namespace Dsh.Tests;

/** capabilities 的对外形状: 语义来源自述为 compiler/server, 工具链逐条说明来源与缺失原因。 */
public sealed class LspCapabilitiesContractTests
{
    [Theory]
    [InlineData("go")]
    [InlineData("java")]
    [InlineData("csharp")]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("rust")]
    [InlineData("powershell")]
    [InlineData("swift")]
    [InlineData("kotlin")]
    [InlineData("xml")]
    public async Task Capabilities_DescribeSemanticsAndToolchains(string language)
    {
        using var graph = new PluginGraph();
        var report = await graph.CapabilitiesAsync(language);

        Assert.Equal(language, report["languageId"]!.GetValue<string>());
        Assert.Null(report["tier"]);

        var semantics = report["semantics"]!;
        Assert.Contains(semantics["value"]!.GetValue<string>(), new[] { "compiler", "server" });
        Assert.False(string.IsNullOrWhiteSpace(semantics["detail"]!.GetValue<string>()));

        var toolchains = report["toolchains"]!.AsArray();
        var roles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in toolchains)
        {
            var role = entry!["role"]!.GetValue<string>();
            Assert.True(roles.Add(role), $"{language} reported the toolchain role '{role}' twice");

            var available = entry["available"]!.GetValue<bool>();
            Assert.Equal(entry["location"] is not null, available);
            if (available)
            {
                Assert.False(string.IsNullOrWhiteSpace(entry["source"]!.GetValue<string>()));
                Assert.Null(entry["missing"]);
                continue;
            }

            Assert.False(string.IsNullOrWhiteSpace(entry["missing"]!.GetValue<string>()));
        }
    }

    /**
     * C# adapter 必须自己注册成功。
     *
     * 历史上它靠宿主在 dsh-lsp 的 Apply 里"内联加载"别人家的 plugin(Dsh.Lsp.CSharp),
     * 该路径一旦因为程序集已被宿主加载而提前返回, 这门语言就只剩 tree-sitter;
     * 现在 adapter 由插件调度器按 Inject 顺序激活, 与其它语言同一条路。
     */
    [Fact]
    public async Task CSharpAdapter_RegistersThroughThePluginScheduler()
    {
        using var graph = new PluginGraph();
        var report = await graph.CapabilitiesAsync("csharp");

        Assert.Contains("csharp-roslyn", report["adapters"]!.AsArray().Select(adapter => adapter!.GetValue<string>()));
        var toolchain = Assert.Single(report["toolchains"]!.AsArray());
        Assert.Equal("csharp-roslyn", toolchain!["role"]!.GetValue<string>());
        Assert.True(toolchain["available"]!.GetValue<bool>(), toolchain["missing"]?.GetValue<string>() ?? "no missing reason");
    }

    /** 常规调用不带服务器的原始能力声明, 并逐工具标出就绪状态。 */
    [Fact]
    public async Task Capabilities_ReportReadinessAndKeepTheRawPayloadOptIn()
    {
        using var graph = new PluginGraph();
        var report = await graph.CapabilitiesAsync("csharp");

        Assert.Null(report["raw"]);
        Assert.True(report["ready"]!.GetValue<bool>());
        Assert.Null(report["pendingProjects"]);
        var tools = report["tools"]!.AsArray();
        Assert.Contains(tools, tool => tool!["name"]!.GetValue<string>() == "csharp_type_members");
        Assert.All(tools, tool =>
        {
            Assert.True(tool!["ready"]!.GetValue<bool>());
            Assert.False(tool["partial"]!.GetValue<bool>());
        });
    }

    /** 一个最小插件图谱: Dsh.Lsp 本体 + 加载得到的语言 adapter。 */
    private sealed class PluginGraph : IDisposable
    {
        private readonly LspTestSurface _surface = LspTestSurface.ForPlugin();

        public async Task<JsonNode> CapabilitiesAsync(string language)
        {
            var root = Path.Combine(AppContext.BaseDirectory, "capability-contract");
            Directory.CreateDirectory(root);
            return await _surface.CallAsync("capabilities", new { language, root });
        }

        public void Dispose() => _surface.Dispose();
    }
}
