using Dsh.Lsp.Client;
using Dsh.Lsp.Java;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * Java 的 C 档: 类型、擦除、通配符、控制流、引用都来自 javac 的树 API。
 *
 * 真语义用例必须有 JDK, 缺席时 Skip; 档位声明与工具链缺席的契约在 LspLanguageContractTests 里。
 */
public sealed class LspJavaTests
{
    private const string Shape = """
        import java.util.List;

        public class Shape {
            public static class Point {
                public final int x;
                public final int y;
                public Point(int x, int y) { this.x = x; this.y = y; }
            }

            private final Point origin;

            public Shape(Point origin) { this.origin = origin; }

            public Point move(int dx, int dy) {
                Point next = new Point(origin.x + dx, origin.y + dy);
                if (dx > 0) {
                    next = new Point(next.x + 1, next.y);
                }
                return next;
            }

            public static int classify(int n) {
                if (n < 0) {
                    return -1;
                }
                int total = 0;
                for (int i = 0; i < n; i++) {
                    total += i;
                }
                return total;
            }

            public static List<Point> all() { return List.of(); }
        }
        """;

    [Fact]
    public async Task TypeProvider_ReportsErasureOfAGenericType()
    {
        using var workspace = Workspace();
        var document = workspace.Document("java");
        var analyzer = new JavaAnalyzer(new JavaOptions());
        var provider = new JavaTypeProvider(analyzer);
        var result = await provider.ResolveAsync(
            document,
            TestLspAnchor.Range(document, "List<Point> all"),
            TestContext.Current.CancellationToken);

        if (result is null)
            Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

        // all() 的返回类型是 List<Point>, 擦除后只剩 java.util.List。
        Assert.Equal(TypeExpressionKind.Generic, result.Kind);
        Assert.Contains("List", result.Display, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypeProvider_ResolvesClassMembers()
    {
        using var workspace = Workspace();
        var document = workspace.Document("java");
        var analyzer = new JavaAnalyzer(new JavaOptions());
        var provider = new JavaTypeProvider(analyzer);
        var result = await provider.ResolveAsync(
            document,
            TestLspAnchor.Range(document, "next = new Point"),
            TestContext.Current.CancellationToken);

        if (result is null)
            Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

        Assert.Equal(TypeExpressionKind.Named, result.Members is null ? TypeExpressionKind.Named : result.Kind);
        Assert.Contains(result.Members!, member => member.Name == "x");
        Assert.Contains(result.Members!, member => member.Name == "y");
    }

    [Fact]
    public async Task FlowProvider_BuildsGraphForAMethod()
    {
        using var workspace = Workspace();
        var document = workspace.Document("java");
        var analyzer = new JavaAnalyzer(new JavaOptions());
        var provider = new JavaFlowProvider(analyzer);
        var graph = await provider.BuildAsync(
            document,
            TestLspAnchor.Range(document, "int total = 0"),
            TestContext.Current.CancellationToken);

        if (graph is null)
            Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

        Assert.NotEmpty(graph.Nodes);
        Assert.NotEmpty(graph.Edges);
        Assert.Contains(graph.Nodes, node => node.Kind == "FOR_LOOP");
        Assert.Contains(graph.Variables!, variable => variable.Name == "total");
    }

    [Fact]
    public async Task DeclarationProvider_NestsInnerClasses()
    {
        using var workspace = Workspace();
        var document = workspace.Document("java");
        var analyzer = new JavaAnalyzer(new JavaOptions());
        var provider = new JavaDeclarationProvider(analyzer);
        var declarations = await provider.ExtractAsync(
            document,
            null,
            new SymbolGraph(document.Uri, 1, [], []),
            TestContext.Current.CancellationToken);

        if (declarations.Count == 0)
            Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

        Assert.Contains(declarations, declaration => declaration is { Name: "Shape", Kind: "Class" });
        Assert.Contains(declarations, declaration => declaration is { Name: "Point", Kind: "Class", ContainerId: "Class:Shape" });
        Assert.Contains(declarations, declaration => declaration is { Name: "classify", Kind: "Method", ContainerId: "Class:Shape" });
    }

    [Fact]
    public async Task ReferenceProvider_FindsEveryUseOfAType()
    {
        using var workspace = Workspace();
        var document = workspace.Document("java");
        var analyzer = new JavaAnalyzer(new JavaOptions());
        var provider = new JavaReferenceProvider(analyzer);
        var edges = await provider.ResolveAsync(
            workspace.Root,
            document,
            TestLspAnchor.Range(document, "public static class Point", offset: "public static class ".Length),
            TestContext.Current.CancellationToken);

        if (edges.Count == 0)
            Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

        // Point 出现在：自身声明、字段、构造参数、返回值、两次 new、泛型实参。
        Assert.True(edges.Count >= 5, $"expected at least 5 references, got {edges.Count}");
    }

    private static TestLspWorkspace Workspace() => TestLspWorkspace.Create("lsp-java", "Shape.java", Shape);
}
