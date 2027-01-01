using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Go;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * Go 的 C 档: 类型、转换、控制流、引用都来自 go/types 与 go/cfg。
 *
 * 真语义用例需要 go 工具链, 缺席时 Skip; 档位声明与工具链缺席的契约在 LspLanguageContractTests 里。
 */
public sealed class LspGoTests
{
    private const string Shape = """
        package fixture

        import "fmt"

        type Point struct {
        	X int
        	Y int
        }

        type Shape struct {
        	Origin Point
        	Scale  float64
        }

        func (s Shape) Move(dx, dy int) Point {
        	next := Point{X: s.Origin.X + dx, Y: s.Origin.Y + dy}
        	fmt.Println(next)
        	return next
        }

        func Classify(n int) string {
        	if n < 0 {
        		return "negative"
        	}
        	total := 0
        	for i := 0; i < n; i++ {
        		total += i
        	}
        	return "positive"
        }
        """;

    private const string Module = """
        module fixture

        go 1.26
        """;

    [Fact]
    public void ByteColumn_TurnsUtf16ColumnsIntoByteColumns()
    {
        var document = LspDocument.Create("file:///a.go", "go", "ab界c\nx\n");

        Assert.Equal(0, SourceColumns.ToBytes(document, new LspPosition(0, 0)));
        Assert.Equal(2, SourceColumns.ToBytes(document, new LspPosition(0, 2)));
        // 「界」占 3 字节、1 个 UTF-16 单元。
        Assert.Equal(5, SourceColumns.ToBytes(document, new LspPosition(0, 3)));
        Assert.Equal(6, SourceColumns.ToBytes(document, new LspPosition(0, 4)));
        Assert.Equal(0, SourceColumns.ToBytes(document, new LspPosition(1, 0)));
    }

    [Fact]
    public void LspPosition_TurnsByteColumnsIntoUtf16Columns()
    {
        var document = LspDocument.Create("file:///a.go", "go", "ab界c\nx\n");

        Assert.Equal(2, SourceColumns.ToPosition(document, 0, 2).Character);
        Assert.Equal(3, SourceColumns.ToPosition(document, 0, 5).Character);
        Assert.Equal(4, SourceColumns.ToPosition(document, 0, 6).Character);
        Assert.Equal(0, SourceColumns.ToPosition(document, 1, 0).Character);
    }

    [Fact]
    public async Task TypeProvider_ResolvesStructMembers()
    {
        using var workspace = Workspace();
        var document = workspace.Document("go");
        var analyzer = new GoAnalyzer(new GoOptions());
        var provider = new GoTypeProvider(analyzer);
        var result = await provider.ResolveAsync(
            document,
            TestLspAnchor.Range(document, "next := Point"),
            TestContext.Current.CancellationToken);

        if (result is null)
            Assert.Skip($"the Go toolchain is unavailable: {analyzer.LastError}");

        Assert.Equal(TypeExpressionKind.Named, result.Kind);
        Assert.Equal("Point", result.Name);
        Assert.Equal(["X", "Y"], result.Members!.Select(member => member.Name));
        // Point 只有 int 字段: go/types 的 ConvertibleTo 里只有 any。
        Assert.Equal(["any"], result.Conversions!);
    }

    [Fact]
    public async Task FlowProvider_UsesTheToolchainControlFlowGraph()
    {
        using var workspace = Workspace();
        var document = workspace.Document("go");
        var analyzer = new GoAnalyzer(new GoOptions());
        var provider = new GoFlowProvider(analyzer);
        var graph = await provider.BuildAsync(
            document,
            TestLspAnchor.Range(document, "if n < 0"),
            TestContext.Current.CancellationToken);

        if (graph is null)
            Assert.Skip($"the Go toolchain is unavailable: {analyzer.LastError}");

        Assert.Equal(0, graph.Entry);
        Assert.True(graph.Exit > 0);
        // if 与 for 都产生分支: 至少有一个基本块带两条出边。
        Assert.Contains(graph.Edges.GroupBy(edge => edge.From), group => group.Count() >= 2);
        Assert.Contains(graph.Variables!, variable => variable is { Name: "total" } && variable.Definitions.Count == 1);
        Assert.DoesNotContain(graph.Variables!, variable => variable.Name is "Classify" or "fmt");
    }

    [Fact]
    public async Task DeclarationProvider_ScopesMethodsUnderTheirReceiver()
    {
        using var workspace = Workspace();
        var document = workspace.Document("go");
        var analyzer = new GoAnalyzer(new GoOptions());
        var provider = new GoDeclarationProvider(analyzer);
        var declarations = await provider.ExtractAsync(
            document,
            null,
            new SymbolGraph(document.Uri, 1, [], []),
            TestContext.Current.CancellationToken);

        if (declarations.Count == 0)
            Assert.Skip($"the Go toolchain is unavailable: {analyzer.LastError}");

        Assert.Contains(declarations, declaration => declaration is { Name: "Point", Kind: "Type", Visibility: "exported" });
        Assert.Contains(declarations, declaration => declaration is { Name: "Move", Kind: "Method", ContainerId: "/Type:Shape" });
        Assert.Contains(declarations, declaration => declaration is { Name: "dy", Kind: "Parameter" });
    }

    [Fact]
    public async Task ReferenceProvider_UsesObjectIdentity()
    {
        using var workspace = Workspace();
        var document = workspace.Document("go");
        var analyzer = new GoAnalyzer(new GoOptions());
        var provider = new GoReferenceProvider(analyzer);
        var edges = await provider.ResolveAsync(
            workspace.Root,
            document,
            TestLspAnchor.Range(document, "type Shape", offset: "type ".Length),
            TestContext.Current.CancellationToken);

        if (edges.Count == 0)
            Assert.Skip($"the Go toolchain is unavailable: {analyzer.LastError}");

        Assert.Contains(edges, edge => edge.Kind == SymbolEdgeKind.Definition);
        // Shape 出现在声明与方法接收者两处。
        Assert.True(edges.Count(edge => edge.Kind == SymbolEdgeKind.Reference) >= 2);
    }

    private static TestLspWorkspace Workspace()
        => TestLspWorkspace.Create("lsp-go", "shape.go", Shape, ("go.mod", Module));
}
