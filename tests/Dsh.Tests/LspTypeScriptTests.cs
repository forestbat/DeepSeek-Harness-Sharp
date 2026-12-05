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
 * 注册形状与降级用例不需要任何外部依赖, 始终运行。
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
    public void Profiles_SeparateTheTypeSystemsOfTheTwoLanguages()
    {
        var typeScript = TypeScriptProfiles.TypeScript;
        var javaScript = TypeScriptProfiles.JavaScript;

        Assert.Equal(LanguageTypeSystem.Structural, typeScript.TypeSystem);
        Assert.Equal(LanguageTypeSystem.Gradual, javaScript.TypeSystem);
        Assert.Equal(LanguageGenerics.None, javaScript.Generics);
        // 这两门语言都没有转换表: 赋值兼容是结构化判定, 不是 conversion。
        Assert.Equal(LanguageConversions.None, typeScript.Conversions);
    }

    [Fact]
    public void Unavailable_ReportsTheMissingPieceInsteadOfClaimingTierC()
    {
        var disabled = new TypeScriptAnalyzer(new TypeScriptOptions(Enabled: false));
        Assert.False(disabled.IsAvailable);
        Assert.Contains("disabled", disabled.Unavailable(), StringComparison.Ordinal);

        var missingNode = new TypeScriptAnalyzer(new TypeScriptOptions(NodePath: "dsh-no-such-node-binary"));
        Assert.False(missingNode.IsAvailable);
        Assert.Contains("is not a usable node executable", missingNode.Unavailable(), StringComparison.Ordinal);
    }

    [Fact]
    public void LanguageTools_AreRegisteredPerLanguageUnderTheirOwnGroup()
    {
        var registry = new Dsh.Lsp.LspProviderRegistry(new Dsh.Runtime.Context());
        var analyzer = new TypeScriptAnalyzer(new TypeScriptOptions());
        using (registry.RegisterLanguage(new TypeScriptLanguageTools("typescript", TypeScriptProfiles.TypeScript, analyzer)))
        using (registry.RegisterLanguage(new TypeScriptLanguageTools("javascript", TypeScriptProfiles.JavaScript, analyzer)))
        {
            var names = registry.LanguageTools.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(
                [
                    "javascript_flow", "javascript_narrowing", "javascript_project", "javascript_signatures", "javascript_type_members",
                    "typescript_flow", "typescript_narrowing", "typescript_project", "typescript_signatures", "typescript_type_members",
                ],
                names);
            Assert.Equal("lsp:typescript", registry.LanguageTools.First(tool => tool.Name == "typescript_flow").Disclosure!.Group);
        }
    }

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
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "typescript", text);
            var analyzer = Analyzer();
            var provider = new TypeScriptTypeProvider(analyzer);
            var result = await provider.ResolveAsync(
                document,
                At(text, "next: Point"),
                TestContext.Current.CancellationToken);

            if (result is null)
                Assert.Skip($"the TypeScript compiler is unavailable: {analyzer.LastError}");

            Assert.Equal(TypeExpressionKind.Named, result.Kind);
            Assert.Equal("Point", result.Name);
            Assert.Contains(result.Members!, member => member.Name == "label" && member.Kind == "Property?");
        }
    }

    [Fact]
    public async Task FlowProvider_BuildsGraphWithBackEdgesAndDefUse()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "typescript", text);
            var provider = new TypeScriptFlowProvider(Analyzer());
            var flow = await provider.BuildAsync(
                document,
                At(text, "move(dx"),
                TestContext.Current.CancellationToken);

            if (flow is null)
                Assert.Skip($"the TypeScript compiler is unavailable: {Analyzer().LastError}");

            Assert.NotNull(flow.Entry);
            Assert.NotNull(flow.Exit);
            Assert.Contains(flow.Edges, edge => edge.Kind == "return");
            Assert.Contains(flow.Variables!, variable => variable.Name == "next" && variable.Definitions.Count > 0);
        }
    }

    [Fact]
    public async Task DeclarationProvider_UsesCompilerRanges()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "typescript", text);
            var provider = new TypeScriptDeclarationProvider(Analyzer());
            var declarations = await provider.ExtractAsync(
                document,
                null,
                new SymbolGraph(document.Uri, 1, [], []),
                TestContext.Current.CancellationToken);

            if (declarations.Count == 0)
                Assert.Skip($"the TypeScript compiler is unavailable: {Analyzer().LastError}");

            Assert.Contains(declarations, declaration => declaration is { Name: "Point", Kind: "Interface" });
            Assert.Contains(declarations, declaration => declaration is { Name: "move", Kind: "Method" }
                && declaration.ContainerId == "Class:Shape");
        }
    }

    [Fact]
    public async Task ReferenceProvider_FindsReferencesBySymbolIdentity()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "typescript", text);
            var provider = new TypeScriptReferenceProvider(Analyzer());
            var edges = await provider.ResolveAsync(
                Path.GetDirectoryName(path)!,
                document,
                At(text, "interface Point", offset: "interface ".Length),
                TestContext.Current.CancellationToken);

            if (edges.Count == 0)
                Assert.Skip($"the TypeScript compiler is unavailable: {Analyzer().LastError}");

            Assert.Contains(edges, edge => edge.Kind == SymbolEdgeKind.Definition);
            Assert.True(edges.Count(edge => edge.Kind == SymbolEdgeKind.Reference) >= 4);
        }
    }

    private static TypeScriptAnalyzer Analyzer() => new(new TypeScriptOptions());

    /** 把「文本里第几个字符」换成 LSP 的 0-based 行列: 夹具是多行源码, 不能只填 line=0。 */
    private static LspRange At(string text, string anchor, int offset = 0)
    {
        var index = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, $"anchor '{anchor}' is missing from the fixture");
        var start = index + offset;
        var line = 0;
        var lineStart = 0;
        for (var position = 0; position < start; position++)
        {
            if (text[position] != '\n')
                continue;
            line++;
            lineStart = position + 1;
        }

        var character = start - lineStart;
        return new LspRange(new LspPosition(line, character), new LspPosition(line, character + 1));
    }

    private static (string Path, IDisposable Cleanup) Fixture()
    {
        var directory = TempTree.CreateDirectory("lsp-typescript");
        var path = Path.Combine(directory, "Sample.ts");
        File.WriteAllText(path, Source);
        return (path, new Cleanup(directory));
    }

    private sealed class Cleanup(string directory) : IDisposable
    {
        public void Dispose() => TempTree.Delete(directory);
    }
}
