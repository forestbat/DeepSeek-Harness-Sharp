using Dsh.Lsp.Analysis;
using Dsh.Lsp.Clang;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * C / C++ 的 C 档: 类型、去糖类型、成员、引用与控制流都来自 clang 的 AST。
 *
 * 真语义用例需要 clang, 缺席时 Skip; 档位声明与工具链缺席的契约在 LspLanguageContractTests 里。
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
    public async Task TypeProvider_ReportsClangQualType()
    {
        using var workspace = Workspace();
        var document = workspace.Document("cpp");
        var analyzer = new ClangAnalyzer(new ClangOptions());
        var provider = new ClangTypeProvider(analyzer);
        var result = await provider.ResolveAsync(
            document,
            TestLspAnchor.Range(document, "Point next"),
            TestContext.Current.CancellationToken);

        if (!analyzer.IsAvailable)
            Assert.Skip($"clang is unavailable: {analyzer.Unavailable()}");
        Assert.NotNull(result);

        Assert.Equal("Point", result.Display);
        // clang 给出的记录成员里有点的 x 与 y。
        Assert.Contains(result.Members!, member => member.Name == "x");
        Assert.Contains(result.Members!, member => member.Name == "y");
    }

    [Fact]
    public async Task DeclarationProvider_ScopesMembersUnderTheirRecord()
    {
        using var workspace = Workspace();
        var document = workspace.Document("cpp");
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

    [Fact]
    public async Task ReferenceProvider_UsesClangDeclarationIdentity()
    {
        using var workspace = Workspace();
        var document = workspace.Document("cpp");
        var analyzer = new ClangAnalyzer(new ClangOptions());
        var provider = new ClangReferenceProvider(analyzer);
        var edges = await provider.ResolveAsync(
            workspace.Root,
            document,
            TestLspAnchor.Range(document, "total += i"),
            TestContext.Current.CancellationToken);

        if (!analyzer.IsAvailable)
            Assert.Skip($"clang is unavailable: {analyzer.Unavailable()}");

        Assert.Contains(edges, edge => edge.Kind == SymbolEdgeKind.Definition);
        // total 在函数里被声明一次、读取一次、写一次。
        Assert.True(edges.Count(edge => edge.Kind == SymbolEdgeKind.Reference) >= 2, $"got {edges.Count} references");
    }

    [Fact]
    public async Task FlowProvider_BuildsBranchAndLoopEdges()
    {
        using var workspace = Workspace();
        var document = workspace.Document("cpp");
        var analyzer = new ClangAnalyzer(new ClangOptions());
        var provider = new ClangFlowProvider(analyzer);
        var graph = await provider.BuildAsync(
            document,
            TestLspAnchor.Range(document, "if (n < 0)"),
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

    private static TestLspWorkspace Workspace() => TestLspWorkspace.Create("lsp-clang", "shape.cpp", Shape);
}
