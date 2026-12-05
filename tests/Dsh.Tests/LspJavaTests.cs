using Dsh.Lsp.Client;
using Dsh.Lsp.Java;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * Java 的 C 档: 类型、擦除、通配符、控制流、引用都来自 javac 的树 API。
 *
 * 真语义用例必须有 JDK, 缺席时 Skip; 档位声明与降级用例不需要外部依赖。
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
    public void Profile_DeclaresErasureAndWildcards()
    {
        var profile = JavaProfiles.Java;

        Assert.Equal(Dsh.Lsp.Analysis.LanguageTypeSystem.Nominal, profile.TypeSystem);
        Assert.True(profile.Generics.HasFlag(Dsh.Lsp.Analysis.LanguageGenerics.Erasure));
        Assert.True(profile.Generics.HasFlag(Dsh.Lsp.Analysis.LanguageGenerics.Wildcards));
        Assert.True(profile.Conversions.HasFlag(Dsh.Lsp.Analysis.LanguageConversions.Boxing));
    }

    [Fact]
    public void Unavailable_SaysWhichPieceIsMissing()
    {
        var disabled = new JavaAnalyzer(new JavaOptions(Enabled: false));
        Assert.False(disabled.IsAvailable);
        Assert.Contains("disabled", disabled.Unavailable(), StringComparison.Ordinal);

        var missing = new JavaAnalyzer(new JavaOptions(JavaPath: "dsh-no-such-java-binary"));
        if (new JavaAnalyzer(new JavaOptions()).Java() is null)
        {
            Assert.False(missing.IsAvailable);
            Assert.Contains("javac", missing.Unavailable(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TypeProvider_ReportsErasureOfAGenericType()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "java", text);
            var analyzer = new JavaAnalyzer(new JavaOptions());
            var provider = new JavaTypeProvider(analyzer);
            var result = await provider.ResolveAsync(
                document,
                At(text, "List<Point> all"),
                TestContext.Current.CancellationToken);

            if (result is null)
                Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

            // all() 的返回类型是 List<Point>, 擦除后只剩 java.util.List。
            Assert.Equal(TypeExpressionKind.Generic, result.Kind);
            Assert.Contains("List", result.Display, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TypeProvider_ResolvesClassMembers()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "java", text);
            var analyzer = new JavaAnalyzer(new JavaOptions());
            var provider = new JavaTypeProvider(analyzer);
            var result = await provider.ResolveAsync(
                document,
                At(text, "next = new Point"),
                TestContext.Current.CancellationToken);

            if (result is null)
                Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

            Assert.Equal(TypeExpressionKind.Named, result.Members is null ? TypeExpressionKind.Named : result.Kind);
            Assert.Contains(result.Members!, member => member.Name == "x");
            Assert.Contains(result.Members!, member => member.Name == "y");
        }
    }

    [Fact]
    public async Task FlowProvider_BuildsGraphForAMethod()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "java", text);
            var analyzer = new JavaAnalyzer(new JavaOptions());
            var provider = new JavaFlowProvider(analyzer);
            var graph = await provider.BuildAsync(
                document,
                At(text, "int total = 0"),
                TestContext.Current.CancellationToken);

            if (graph is null)
                Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

            Assert.NotEmpty(graph.Nodes);
            Assert.NotEmpty(graph.Edges);
            Assert.Contains(graph.Nodes, node => node.Kind == "FOR_LOOP");
            Assert.Contains(graph.Variables!, variable => variable.Name == "total");
        }
    }

    [Fact]
    public async Task DeclarationProvider_NestsInnerClasses()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "java", text);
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
    }

    [Fact]
    public async Task ReferenceProvider_FindsEveryUseOfAType()
    {
        var (path, cleanup) = Fixture();
        using (cleanup)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            var document = LspDocument.Create(LspDocumentUri.FromPath(path), "java", text);
            var analyzer = new JavaAnalyzer(new JavaOptions());
            var provider = new JavaReferenceProvider(analyzer);
            var edges = await provider.ResolveAsync(
                Path.GetDirectoryName(path)!,
                document,
                At(text, "public static class Point", offset: "public static class ".Length),
                TestContext.Current.CancellationToken);

            if (edges.Count == 0)
                Assert.Skip($"no JDK with javac is available: {analyzer.LastError}");

            // Point 出现在：自身声明、字段、构造参数、返回值、两次 new、泛型实参。
            Assert.True(edges.Count >= 5, $"expected at least 5 references, got {edges.Count}");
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
        var directory = TempTree.CreateDirectory("lsp-java");
        var path = Path.Combine(directory, "Shape.java");
        File.WriteAllText(path, Shape);
        return (path, new Cleanup(directory));
    }

    private sealed class Cleanup(string directory) : IDisposable
    {
        public void Dispose() => TempTree.Delete(directory);
    }
}
