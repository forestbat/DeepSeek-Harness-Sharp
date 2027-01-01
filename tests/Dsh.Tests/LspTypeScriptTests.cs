using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.TypeScript;

namespace Dsh.Tests;

/**
 * TypeScript / JavaScript 的 C 档: 类型、签名、收窄、控制流都来自官方编译器。
 *
 * 真语义用例需要 node + typescript 包, 缺席时 Skip 并说明缺什么;
 * 档位声明、工具族清单与工具链缺席的契约在 LspLanguageContractTests 里, 不需要外部依赖。
 */
public sealed class LspTypeScriptTests
{
    private const string Source = """
        interface Point { x: number; y: number; label?: string }

        class Shape {
          constructor(public origin: Point, readonly scale: number = 1) {}
          move(dx: number, dy: number): Point {
            const next: Point = { x: this.origin.x + dx, y: this.origin.y + dy };
            return next;
          }
        }

        function pick(value: string | null): number {
          if (value !== null) {
            return value.length;
          }
          return 0;
        }

        const shape = new Shape({ x: 1, y: 2 });
        const moved = shape.move(3, 4);
        export { pick, moved };
        """;

    [Fact]
    public void LaterRegistration_ReplacesTheFallbackProfileOfTheSameLanguage()
    {
        var registry = new Dsh.Lsp.LspProviderRegistry(new Dsh.Runtime.Context());
        var fallback = registry.RegisterLanguage(
            new Dsh.Lsp.Language.LspLanguageTools(Dsh.Lsp.Language.LspLanguageProfiles.TypeScript, null, null));
        var analyzer = new TypeScriptAnalyzer(new TypeScriptOptions());
        using var adapter = registry.RegisterLanguage(
            new TypeScriptLanguageTools("typescript", TypeScriptProfiles.TypeScript, analyzer));

        Assert.DoesNotContain(registry.LanguageTools, tool => tool.Name == "typescript_type_system");
        Assert.Contains(registry.LanguageTools, tool => tool.Name == "typescript_narrowing");

        adapter.Dispose();
        Assert.Contains(registry.LanguageTools, tool => tool.Name == "typescript_type_system");
        _ = fallback;
    }

    [Fact]
    public async Task TypeProvider_ReturnsTheCompilerTypeWithMembers()
    {
        using var workspace = Workspace();
        var document = workspace.Document("typescript");
        var analyzer = Analyzer();
        var provider = new TypeScriptTypeProvider(analyzer);
        var result = await provider.ResolveAsync(
            document,
            TestLspAnchor.Range(document, "next: Point"),
            TestContext.Current.CancellationToken);

        if (result is null)
            Assert.Skip($"the TypeScript compiler is unavailable: {analyzer.LastError}");

        Assert.Equal(TypeExpressionKind.Named, result.Kind);
        Assert.Equal("Point", result.Name);
        Assert.Contains(result.Members!, member => member.Name == "label" && member.Kind == "Property?");
    }

    [Fact]
    public async Task FlowProvider_BuildsGraphWithBackEdgesAndDefUse()
    {
        using var workspace = Workspace();
        var document = workspace.Document("typescript");
        var analyzer = Analyzer();
        var provider = new TypeScriptFlowProvider(analyzer);
        var flow = await provider.BuildAsync(
            document,
            TestLspAnchor.Range(document, "move(dx"),
            TestContext.Current.CancellationToken);

        if (flow is null)
            Assert.Skip($"the TypeScript compiler is unavailable: {analyzer.LastError}");

        Assert.NotNull(flow.Entry);
        Assert.NotNull(flow.Exit);
        Assert.Contains(flow.Edges, edge => edge.Kind == "return");
        Assert.Contains(flow.Variables!, variable => variable.Name == "next" && variable.Definitions.Count > 0);
    }

    [Fact]
    public async Task DeclarationProvider_UsesCompilerRanges()
    {
        using var workspace = Workspace();
        var document = workspace.Document("typescript");
        var analyzer = Analyzer();
        var provider = new TypeScriptDeclarationProvider(analyzer);
        var declarations = await provider.ExtractAsync(
            document,
            null,
            new SymbolGraph(document.Uri, 1, [], []),
            TestContext.Current.CancellationToken);

        if (declarations.Count == 0)
            Assert.Skip($"the TypeScript compiler is unavailable: {analyzer.LastError}");

        Assert.Contains(declarations, declaration => declaration is { Name: "Point", Kind: "Interface" });
        Assert.Contains(declarations, declaration => declaration is { Name: "move", Kind: "Method" }
            && declaration.ContainerId == "Class:Shape");
    }

    [Fact]
    public async Task ReferenceProvider_FindsReferencesBySymbolIdentity()
    {
        using var workspace = Workspace();
        var document = workspace.Document("typescript");
        var analyzer = Analyzer();
        var provider = new TypeScriptReferenceProvider(analyzer);
        var edges = await provider.ResolveAsync(
            workspace.Root,
            document,
            TestLspAnchor.Range(document, "interface Point", offset: "interface ".Length),
            TestContext.Current.CancellationToken);

        if (edges.Count == 0)
            Assert.Skip($"the TypeScript compiler is unavailable: {analyzer.LastError}");

        Assert.Contains(edges, edge => edge.Kind == SymbolEdgeKind.Definition);
        Assert.True(edges.Count(edge => edge.Kind == SymbolEdgeKind.Reference) >= 4);
    }

    private static TypeScriptAnalyzer Analyzer() => new(new TypeScriptOptions());

    private static TestLspWorkspace Workspace() => TestLspWorkspace.Create("lsp-typescript", "Sample.ts", Source);
}
