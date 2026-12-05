using Dsh.Lsp.Analysis;
using Dsh.Lsp.Clang;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * C / C++ 的 C 档: 类型、去糖类型、成员、引用与控制流都来自 clang 的 AST。
 *
 * 真语义用例需要 clang, 缺席时 Skip; 档位声明与降级用例不需要外部依赖。
 */
public sealed class LspClangTests
{
    private const string Shape = """
        struct Point {
            int x;
            int y;
        };

        struct Shape {
            Point origin;
            double scale;

            Point move(int dx, int dy) {
                Point next{origin.x + dx, origin.y + dy};
                if (dx > 0) {
                    next.x += 1;
                }
                return next;
            }
        };

        int classify(int n) {
            if (n < 0) {
                return -1;
            }
            int total = 0;
            for (int i = 0; i < n; i++) {
                total += i;
            }
            return total;
        }
        """;

    [Fact]
    public void Profiles_SeparateCFromCpp()
    {
        var c = ClangProfiles.C;
        var cpp = ClangProfiles.Cpp;

        Assert.Equal(LanguageGenerics.None, c.Generics);
        Assert.Equal(LanguageOverloads.None, c.Overloads);
        Assert.Equal(LanguageGenerics.Invariant, cpp.Generics);
        Assert.Equal(LanguageOverloads.FullResolution, cpp.Overloads);
        // C++ 有用户定义转换 (转换运算符), C 没有。
        Assert.True(cpp.Conversions.HasFlag(LanguageConversions.UserDefined));
        Assert.False(c.Conversions.HasFlag(LanguageConversions.UserDefined));
    }

    [Fact]
    public void Unavailable_ReportsTheMissingCompiler()
    {
        var missing = new ClangAnalyzer(new ClangOptions(ClangPath: "dsh-no-such-clang-binary"));
        Assert.False(missing.IsAvailable);
        Assert.Contains("clang", missing.Unavailable(), StringComparison.Ordinal);

        var disabled = new ClangAnalyzer(new ClangOptions(Enabled: false));
        Assert.False(disabled.IsAvailable);
        Assert.Contains("disabled", disabled.Unavailable(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeProvider_ReportsClangQualType()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "cpp", text);
            var analyzer = new ClangAnalyzer(new ClangOptions());
            var provider = new ClangTypeProvider(analyzer);
            var result = await provider.ResolveAsync(
                document,
                At(text, "Point next"),
                TestContext.Current.CancellationToken);

            if (!analyzer.IsAvailable)
                Assert.Skip($"clang is unavailable: {analyzer.Unavailable()}");
            Assert.NotNull(result);

            Assert.Equal("Point", result.Display);
            // clang 给出的记录成员里有点的 x 与 y。
            Assert.Contains(result.Members!, member => member.Name == "x");
            Assert.Contains(result.Members!, member => member.Name == "y");
        }
    }

    [Fact]
    public async Task DeclarationProvider_ScopesMembersUnderTheirRecord()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "cpp", text);
            var analyzer = new ClangAnalyzer(new ClangOptions());
            var provider = new ClangDeclarationProvider(analyzer);
            var declarations = await provider.ExtractAsync(
                document,
                null,
                new SymbolGraph(document.Uri, 1, [], []),
                TestContext.Current.CancellationToken);

            if (!analyzer.IsAvailable)
                Assert.Skip($"clang is unavailable: {analyzer.Unavailable()}");
            Assert.NotEmpty(declarations);

            Assert.Contains(declarations, declaration => declaration is { Name: "Point", Kind: "CXXRecordDecl" });
            Assert.Contains(declarations, declaration => declaration is { Name: "move", Kind: "CXXMethodDecl" }
                && declaration.ContainerId == "CXXRecordDecl:Shape");
            Assert.Contains(declarations, declaration => declaration is { Name: "classify", Kind: "FunctionDecl" });
        }
    }

    [Fact]
    public async Task ReferenceProvider_UsesClangDeclarationIdentity()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "cpp", text);
            var analyzer = new ClangAnalyzer(new ClangOptions());
            var provider = new ClangReferenceProvider(analyzer);
            var edges = await provider.ResolveAsync(
                Path.GetDirectoryName(path)!,
                document,
                At(text, "total += i"),
                TestContext.Current.CancellationToken);

            if (!analyzer.IsAvailable)
                Assert.Skip($"clang is unavailable: {analyzer.Unavailable()}");

            Assert.Contains(edges, edge => edge.Kind == SymbolEdgeKind.Definition);
            // total 在函数里被声明一次、读取一次、写一次。
            Assert.True(edges.Count(edge => edge.Kind == SymbolEdgeKind.Reference) >= 2, $"got {edges.Count} references");
        }
    }

    [Fact]
    public async Task FlowProvider_BuildsBranchAndLoopEdges()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "cpp", text);
            var analyzer = new ClangAnalyzer(new ClangOptions());
            var provider = new ClangFlowProvider(analyzer);
            var graph = await provider.BuildAsync(
                document,
                At(text, "if (n < 0)"),
                TestContext.Current.CancellationToken);

            if (!analyzer.IsAvailable)
                Assert.Skip($"clang is unavailable: {analyzer.Unavailable()}");
            Assert.NotNull(graph);

            Assert.Equal(0, graph.Entry);
            Assert.True(graph.Exit > 0);
            Assert.Contains(graph.Nodes, node => node.Kind == "Branch");
            Assert.Contains(graph.Nodes, node => node.Kind == "Exit");
            Assert.Contains(graph.Variables!, variable => variable.Name == "total");
        }
    }

    private static LspRange At(string text, string anchor, int offset = 0)
    {
        var index = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, $"anchor '{anchor}' is missing from the fixture");
        index += offset;
        var line = 0;
        var lineStart = 0;
        for (var position = 0; position < index; position++)
        {
            if (text[position] != '\n')
                continue;
            line++;
            lineStart = position + 1;
        }

        var character = index - lineStart;
        return new LspRange(new LspPosition(line, character), new LspPosition(line, character + 1));
    }

    private static (string Path, IDisposable Cleanup) Fixture()
    {
        var directory = TempTree.CreateDirectory("lsp-clang");
        var path = Path.Combine(directory, "shape.cpp");
        File.WriteAllText(path, Shape);
        return (path, new Cleanup(directory));
    }

    private sealed class Cleanup(string directory) : IDisposable
    {
        public void Dispose() => TempTree.Delete(directory);
    }
}
