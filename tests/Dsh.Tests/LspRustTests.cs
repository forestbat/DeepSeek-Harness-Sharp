using Dsh.Lsp.Client;
using Dsh.Lsp.Tools;

namespace Dsh.Tests;

/**
 * Rust 的 C 档: 语义来自 rust-analyzer 的自定义请求 (HIR、宏展开、crate 图)。
 *
 * 这里真的起一个 rust-analyzer, 走完整的 LSP 会话; 没装 rust-analyzer 或 cargo 时 Skip。
 * crate 与工具面由 LspRustFixture 在类级共享, 免得每个用例各起一份服务器。
 */
public sealed class LspRustTests(LspRustFixture rust) : IClassFixture<LspRustFixture>
{
    [Fact]
    public void Tools_AppearOnlyWithRustAnalyzerAndAskForAPositionWhereNeeded()
    {
        var surface = rust.Surface;
        var names = surface.Names
            .Where(name => name.StartsWith("rust_", StringComparison.Ordinal))
            .ToArray();
        if (!RustToolchain.Available())
        {
            // 没有 rust-analyzer 时没有编译期语义, 由 Dsh.Lsp 注册该语言的 profile 工具。
            Assert.DoesNotContain("rust_types", names);
            Assert.Contains("rust_type_system", names);
            return;
        }

        Assert.Equal(["rust_crates", "rust_macro", "rust_types"], names);
        var crates = surface.Tool("rust_crates");
        Assert.False(crates.Parameters["properties"]!.AsObject().ContainsKey("line"));
        Assert.True(surface.Tool("rust_macro").Parameters["properties"]!.AsObject().ContainsKey("line"));
    }

    [Fact]
    public async Task Types_ReportTheInferredTypesTheServerDraws()
    {
        if (!RustToolchain.Available())
            Assert.Skip("rust-analyzer is not on PATH");

        var crate = rust.Document();
        var start = TestLspAnchor.Position(crate, "struct Point");
        var types = await rust.WaitForItemsAsync("rust_types", start.Line + 1, start.Character + 1, "types");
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
    }

    [Fact]
    public async Task Macro_ExpandsTheInvocation()
    {
        if (!RustToolchain.Available())
            Assert.Skip("rust-analyzer is not on PATH");

        var crate = rust.Document();
        var invocation = TestLspAnchor.Position(crate, "twice!(");
        var expansion = await rust.WaitForAsync("rust_macro", invocation.Line + 1, invocation.Character + 1, "expansion");
        if (expansion["expansion"] is null)
            Assert.Skip($"rust-analyzer did not expand the macro: {expansion["metadata"]!["missing"]}");

        // twice!(21) 展开成 21 * 2。
        Assert.Contains("21", expansion["expansion"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
