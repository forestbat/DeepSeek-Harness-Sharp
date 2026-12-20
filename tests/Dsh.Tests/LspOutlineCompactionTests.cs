using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Tests;

/** outline 的默认视图: 一行一条声明, 成员级细节按 kinds 或 verbose 取。 */
public sealed class LspOutlineCompactionTests
{
    [Fact]
    public void Summarize_KeepsTypesAndMethodsAndCountsTheRest()
    {
        var roots = new[]
        {
            Node("Demo", 5, 1, 40,
                Node("Run", 6, 3, 5),
                Node("_count", 8, 7, 7),
                Node("Name", 7, 9, 11)),
        };

        var (declarations, hidden) = LspOutlineTool.Summarize(roots, [], depth: 0);

        // 行号按入参的 1-based 基准输出: 写着 L2-L41 的行就是 line 2 到 line 41。
        Assert.Equal(["L2-41 class Demo", "L4-6 method Run"], declarations);
        Assert.Equal(1, hidden["field"]);
        Assert.Equal(1, hidden["property"]);
    }

    [Fact]
    public void Summarize_ListsTheKindsTheCallerAsksFor()
    {
        var roots = new[] { Node("Demo", 5, 1, 9, Node("_count", 8, 3, 3)) };

        var (declarations, hidden) = LspOutlineTool.Summarize(roots, ["field"], depth: 0);

        Assert.Equal(["L4 field _count"], declarations);
        Assert.Equal(1, hidden["class"]);
    }

    [Fact]
    public void Summarize_HonoursDepth()
    {
        var roots = new[] { Node("Demo", 5, 1, 9, Node("Run", 6, 3, 5)) };

        var (shallow, _) = LspOutlineTool.Summarize(roots, [], depth: 1);

        Assert.Equal(["L2-10 class Demo"], shallow);
    }

    [Fact]
    public void Summarize_PrintsOneLineForSingleLineDeclarations()
    {
        var (declarations, _) = LspOutlineTool.Summarize([Node("_count", 8, 7, 7)], ["field"], depth: 0);

        Assert.Equal(["L8 field _count"], declarations);
    }

    private static SyntaxNode Node(string name, int kind, int startLine, int endLine, params SyntaxNode[] children)
        => new(
            name,
            null,
            kind,
            new LspRange(new LspPosition(startLine, 0), new LspPosition(endLine, 1)),
            new LspRange(new LspPosition(startLine, 4), new LspPosition(startLine, 4 + name.Length)),
            [],
            children);
}
