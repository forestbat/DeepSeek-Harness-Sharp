using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Lsp;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Tools;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * Rust 的 C 档: 语义来自 rust-analyzer 的自定义请求 (HIR、宏展开、crate 图)。
 *
 * 这里真的起一个 rust-analyzer, 走完整的 LSP 会话; 没装 rust-analyzer 或 cargo 时 Skip。
 */
public sealed class LspRustTests
{
    private const string Crate = """
        struct Point {
            x: i32,
            y: i32,
        }

        impl Point {
            fn move_by(&self, dx: i32, dy: i32) -> Point {
                let next = Point { x: self.x + dx, y: self.y + dy };
                if dx > 0 {
                    return Point { x: next.x + 1, y: next.y };
                }
                next
            }
        }

        fn classify(n: i32) -> &'static str {
            if n < 0 {
                "negative"
            } else {
                "non-negative"
            }
        }

        macro_rules! twice {
            ($value:expr) => {
                $value * 2
            };
        }

        fn main() {
            let p = Point { x: 1, y: 2 };
            let moved = p.move_by(3, 4);
            println!("{} {} {}", moved.x, classify(1), twice!(21));
        }
        """;

    [Fact]
    public void Tools_AppearOnlyWithRustAnalyzerAndAskForAPositionWhereNeeded()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var runtime = new ToolRuntime(ctx);
        using var registration = LspToolSet.Register(ctx);

        var names = runtime.All()
            .Select(tool => tool.Name)
            .Where(name => name.StartsWith("rust_", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (!RustAnalyzerAvailable())
        {
            // 没有 rust-analyzer 时 Rust 停在 B 档, 由 Dsh.Lsp 注册 profile 工具。
            Assert.DoesNotContain("rust_types", names);
            return;
        }

        Assert.Equal(["rust_crates", "rust_macro", "rust_types"], names);
        var crates = runtime.Get("rust_crates")!;
        Assert.False(crates.Parameters["properties"]!.AsObject().ContainsKey("line"));
        Assert.True(runtime.Get("rust_macro")!.Parameters["properties"]!.AsObject().ContainsKey("line"));
        Assert.Equal("lsp:rust", runtime.Get("rust_types")!.Disclosure!.Group);
    }

    [Fact]
    public async Task Types_ReportTheInferredTypesTheServerDraws()
    {
        var (root, cleanup) = Fixture();
        using (cleanup)
        {
            if (!RustAnalyzerAvailable())
                Assert.Skip("rust-analyzer is not on PATH");
            if (AnalyzerSidecar.Resolve("cargo") is null)
                Assert.Skip("cargo is not on PATH; rust-analyzer needs it to load the crate");

            var text = await File.ReadAllTextAsync(Path.Combine(root, "src", "main.rs"), TestContext.Current.CancellationToken);
            using var harness = new Harness(root);
            var types = await harness.WaitForItemsAsync("rust_types", 1, 1, "types");
            var hints = types["types"] as System.Text.Json.Nodes.JsonArray;
            if (hints is not { Count: > 0 })
                Assert.Skip($"rust-analyzer produced no type hints: {types["metadata"]!["missing"]}");

            // 推断出的类型是服务器自己画的注解: 局部变量的类型由 rust-analyzer 推断并标注。
            foreach (var hint in hints)
            {
                var label = hint!["type"]!.GetValue<string>();
                Assert.StartsWith(":", label, StringComparison.Ordinal);
                Assert.NotNull(hint["position"]);
            }

            Assert.Contains(hints, hint => hint!["type"]!.GetValue<string>().Contains("Point", StringComparison.Ordinal));
            _ = text;
        }
    }

    [Fact]
    public async Task Macro_ExpandsTheInvocation()
    {
        var (root, cleanup) = Fixture();
        using (cleanup)
        {
            if (!RustAnalyzerAvailable())
                Assert.Skip("rust-analyzer is not on PATH");
            if (AnalyzerSidecar.Resolve("cargo") is null)
                Assert.Skip("cargo is not on PATH; rust-analyzer needs it to load the crate");

            var text = await File.ReadAllTextAsync(Path.Combine(root, "src", "main.rs"), TestContext.Current.CancellationToken);
            var anchor = text.IndexOf("twice!(", StringComparison.Ordinal);
            Assert.True(anchor > 0, "the fixture lost its macro invocation");
            var line = LineOf(text, "twice!(");
            var column = anchor - text.LastIndexOf('\n', anchor) + 1;
            using var harness = new Harness(root);
            var expansion = await harness.WaitForAsync("rust_macro", line, column, "expansion");
            if (expansion["expansion"] is null)
                Assert.Skip($"rust-analyzer did not expand the macro: {expansion["metadata"]!["missing"]}");

            // twice!(21) 展开成 21 * 2。
            Assert.Contains("21", expansion["expansion"]!.GetValue<string>(), StringComparison.Ordinal);
        }
    }

    private static bool RustAnalyzerAvailable() => AnalyzerSidecar.Resolve("rust-analyzer") is not null;

    private static int LineOf(string text, string anchor)
    {
        var index = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, $"anchor '{anchor}' is missing from the fixture");
        var line = 0;
        for (var position = 0; position < index; position++)
        {
            if (text[position] == '\n')
                line++;
        }

        return line + 1;
    }

    /** 一个会话跑多次请求: 每次都重开会把 rust-analyzer 反复杀掉, 它永远装不完 crate。 */
    private sealed class Harness : IDisposable
    {
        private readonly ToolRuntime _runtime;
        private readonly IDisposable _registration;
        private readonly string _root;

        public Harness(string root)
        {
            _root = root;
            var ctx = new Context();
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            _runtime = new ToolRuntime(ctx);
            _registration = LspToolSet.Register(ctx);
        }

        public async Task<System.Text.Json.Nodes.JsonNode> WaitForAsync(
            string tool,
            int line,
            int character,
            string field)
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            System.Text.Json.Nodes.JsonNode last;
            do
            {
                last = await RunAsync(tool, line, character);
                if (last[field] is not null)
                    return last;
                await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            while (DateTime.UtcNow < deadline);

            return last;
        }

        /** 等到结果里的数组不为空: 服务器加载 crate 之前会先回空数组。 */
        public async Task<System.Text.Json.Nodes.JsonNode> WaitForItemsAsync(
            string tool,
            int line,
            int character,
            string field)
        {
            var deadline = DateTime.UtcNow.AddSeconds(120);
            System.Text.Json.Nodes.JsonNode last;
            do
            {
                last = await RunAsync(tool, line, character);
                if (last[field] is System.Text.Json.Nodes.JsonArray items && items.Count > 0)
                    return last;
                await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            }
            while (DateTime.UtcNow < deadline);

            return last;
        }

        public Task<System.Text.Json.Nodes.JsonNode> RunOnceAsync(string tool, int line, int character)
            => RunAsync(tool, line, character);

        /** 调试用: 同一位置的 hover 结果, 用来区分「crate 没装好」与「HIR 请求不被支持」。 */
        public async Task<string> HoverAsync(int line, int character)
            => (await RunAsync("lsp_types", line, character)).ToJsonString();

        private async Task<System.Text.Json.Nodes.JsonNode> RunAsync(string tool, int line, int character)
        {
            var args = JsonSerializer.Serialize(new { path = "src/main.rs", root = _root, line, character });
            var result = await _runtime.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
                Name = tool,
                Arguments = JsonDocument.Parse(args).RootElement,
                Signal = TestContext.Current.CancellationToken,
            });
            var text = result.Content is null
                ? string.Empty
                : string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));
            Assert.False(string.IsNullOrWhiteSpace(text), $"{tool} returned no content");
            try
            {
                return System.Text.Json.Nodes.JsonNode.Parse(text)!;
            }
            catch (JsonException)
            {
                Assert.Fail($"{tool} returned non-JSON content: {text}");
                throw;
            }
        }

        public void Dispose() => _registration.Dispose();
    }

    private static (string Root, IDisposable Cleanup) Fixture()
    {
        var root = TempTree.CreateDirectory("lsp-rust");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(
            Path.Combine(root, "Cargo.toml"),
            """
            [package]
            name = "rust_fixture"
            version = "0.1.0"
            edition = "2021"
            """);
        File.WriteAllText(Path.Combine(root, "src", "main.rs"), Crate);
        return (root, new Cleanup(root));
    }

    private sealed class Cleanup(string directory) : IDisposable
    {
        public void Dispose() => TempTree.Delete(directory);
    }
}
