using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

/** lsp_capabilities 的对外形状: 语义来源自述为 compiler/server, 工具链逐条说明来源与缺失原因。 */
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

    /** 一个最小插件图谱: Dsh.Lsp 本体 + 加载得到的语言 adapter。 */
    private sealed class PluginGraph : IDisposable
    {
        private readonly ToolRuntime _runtime;
        private readonly IDisposable _registration;

        public PluginGraph()
        {
            var ctx = new Context();
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            _runtime = new ToolRuntime(ctx);
            _registration = new Dsh.Lsp.Plugin().Apply(ctx, null);
        }

        public async Task<JsonNode> CapabilitiesAsync(string language)
        {
            var root = Path.Combine(AppContext.BaseDirectory, "capability-contract");
            Directory.CreateDirectory(root);
            var args = JsonSerializer.Serialize(new { language, root });
            var result = await _runtime.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
                Name = "lsp_capabilities",
                Arguments = JsonDocument.Parse(args).RootElement,
                Signal = TestContext.Current.CancellationToken,
            });
            var text = string.Concat(result.Content?.OfType<TextBlock>().Select(block => block.Text) ?? []);
            Assert.False(string.IsNullOrWhiteSpace(text), "lsp_capabilities returned no content");
            return JsonNode.Parse(text)!;
        }

        public void Dispose() => _registration.Dispose();
    }
}
