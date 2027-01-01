using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp;
using Dsh.Lsp.CSharp;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Tests;

/**
 * 坐标基准与"空结果"的含义: 这两件事弄错时, 答案看起来是对的。
 *
 * 清单来自在 BuildBoneyard 仓库里做死字段审计的那一次:
 * references 在坐标没落在符号上时返回 total: 0, 差点据此删掉一个有 46 处使用的属性。
 */
public sealed class LspCoordinateContractTests
{
    /** 拿不到编译期语义时也要能验坐标: 这一层不依赖服务器。 */
    private const string Sample = """
        namespace Demo;

        public sealed class Widget
        {
            public int Count { get; init; }
        }
        """;

    [Fact]
    public void Range_IsOneBasedLikeTheInputs()
    {
        // 内部一律 0-based: 第 3 行第 5 列是 index 2/4。
        var range = LspToolSupport.Range(new LspRange(new LspPosition(2, 4), new LspPosition(2, 9)));

        Assert.Equal(3, range["start"]!["line"]!.GetValue<int>());
        Assert.Equal(5, range["start"]!["character"]!.GetValue<int>());
        Assert.Equal(3, range["end"]!["line"]!.GetValue<int>());
        Assert.Equal(10, range["end"]!["character"]!.GetValue<int>());
    }

    [Fact]
    public void Anchor_WithoutCharacter_SkipsModifiersAndLandsOnTheDeclaredName()
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", Sample);

        var position = LspToolSupport.Anchor(Args(new { line = 5 }), document);

        Assert.Equal(4, position.Line);
        // 第 5 行是 "    public int Count { get; init; }": 修饰符 public 与类型名 int 都不是被声明的名字。
        Assert.Equal(15, position.Character);
        Assert.True(LspToolSupport.OnName(document, position));
    }

    /** 声明行的第一个标识符通常是修饰符或声明关键字: 缺省列号要落到真正被声明的名字上。 */
    [Theory]
    [InlineData("public sealed class Widget", "Widget")]
    [InlineData("public final class JsonObject", "JsonObject")]
    [InlineData("type Command struct {", "Command")]
    [InlineData("export interface ZodType<", "ZodType")]
    public void Anchor_SkipsDeclarationKeywordsAndLandsOnTheDeclaredName(string line, string name)
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", line);

        var position = LspToolSupport.Anchor(Args(new { line = 1 }), document);

        Assert.Equal(line.IndexOf(name, StringComparison.Ordinal), position.Character);
    }

    [Fact]
    public void Anchor_WithoutLine_SaysWhichParameterIsMissing()
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", Sample);

        var error = Assert.Throws<ArgumentException>(() => LspToolSupport.Anchor(Args(new { }), document));

        Assert.Contains("line is required", error.Message, StringComparison.Ordinal);
    }

    /** 这一次误判的直接原因: 列号落在空白或括号上, 服务器答"没有引用"。 */
    [Fact]
    public void RequireName_RejectsAPositionThatIsNotOnAnIdentifier()
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", Sample);

        // 第 5 行第 1 列上是缩进: 那正是缺省列号曾经落到的位置。
        var error = LspToolSupport.RequireName(document, new LspPosition(4, 0), "references");

        Assert.Contains("line 5 character 1", error, StringComparison.Ordinal);
        Assert.Contains("Pass the 1-based column", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RequireName_AcceptsAPositionInsideAnIdentifier()
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", Sample);

        Assert.Empty(LspToolSupport.RequireName(document, new LspPosition(4, 15), "references"));
    }

    /**
     * 端到端的那条: 不存在的相对路径必须在启动服务器之前就点名 root。
     *
     * 报错只说"文件不存在"会把排查方向引到文件本身, 而真正的原因是用的是别人的工作区根。
     */
    [Fact]
    public void Resolve_WhenThePathIsMissingUnderTheDefaultRoot_NamesTheRoot()
    {
        var call = new LspToolCall(Path.GetTempPath(), TestContext.Current.CancellationToken);

        var error = Assert.Throws<FileNotFoundException>(
            () => call.Resolve(Args(new { path = "src/DoesNotExist.cs" }), "path"));

        Assert.Contains("does not exist under root", error.Message, StringComparison.Ordinal);
        Assert.Contains("pass root (or an absolute path)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_KeepsAbsolutePathsUntouched()
    {
        var call = new LspToolCall(Path.GetTempPath(), TestContext.Current.CancellationToken);
        var missing = Path.Combine(Path.GetTempPath(), $"dsh-lsp-missing-{Guid.NewGuid():N}.cs");

        Assert.Equal(Path.GetFullPath(missing), call.Resolve(Args(new { path = missing }), "path"));
    }

    /** 清单里唯一的 P0: 同一份 schema 必须说清 line 是必填, 并且点查询都要它。 */
    [Fact]
    public void PointQueryTools_RequireTheLineParameter()
    {
        using var surface = LspTestSurface.ForLanguages();
        foreach (var name in new[] { "symbol", "references", "node", "hierarchy", "refactor" })
        {
            var required = surface.Tool(name).Parameters["required"]!.AsArray()
                .Select(item => item!.GetValue<string>())
                .ToArray();
            Assert.Contains("line", required);
        }
    }

    /** 输出坐标是 1-based: 拿 references 的 range.start 原样调 symbol 必须落在同一个符号上。 */
    [Fact]
    public void Coordinates_RoundTripThroughAReturnedRange()
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", Sample);
        var reported = LspToolSupport.Range(new LspRange(new LspPosition(4, 10), new LspPosition(4, 16)));
        var line = reported["start"]!["line"]!.GetValue<int>();
        var character = reported["start"]!["character"]!.GetValue<int>();

        var position = LspToolSupport.Anchor(Args(new { line, character }), document);

        // 原样传回来必须落在同一个位置: 之前这里会偏移一行, 链式调用天然错位。
        Assert.Equal(new LspPosition(4, 10), position);
    }

    /** 输出坐标是 1-based: 拿 references 的 range.start 原样调 symbol 必须落在同一个符号上。 */
    [Fact]
    public void CoordinateDescription_StatesTheSharedBase()
    {
        Assert.Contains("1-based", LspToolSupport.CoordinateDescription, StringComparison.Ordinal);
        Assert.Contains("passed straight back in", LspToolSupport.CoordinateDescription, StringComparison.Ordinal);
    }

    /** 语言族的点查询工具也要声明 line 必填, 否则缺参数会得到与"没有结果"同形的答案。 */
    [Fact]
    public void LanguagePointQueryTools_RequireTheLineParameter()
    {
        using var surface = LspTestSurface.ForLanguages(new CSharpLanguageTools(
            new CSharpTypeProvider(),
            new CSharpFlowProvider()));
        foreach (var name in new[] { "csharp_type_members", "csharp_conversions", "csharp_flow" })
        {
            var required = surface.Tool(name).Parameters["required"]!.AsArray()
                .Select(item => item!.GetValue<string>())
                .ToArray();
            Assert.Contains("line", required);
            // character 保持可选: 缺省时落到该行第一个名字上。
            Assert.DoesNotContain("character", required);
            Assert.True(surface.Tool(name).Parameters["properties"]!.AsObject().ContainsKey("character"));
        }
    }

    /** 语言族每个点查询工具的 character 都必须仍然可选, 否则"只给行号"这条路会被 schema 关掉。 */
    [Fact]
    public void LanguagePointQueryTools_KeepCharacterOptional()
    {
        using var surface = LspTestSurface.ForPlugin();
        var pointQueries = surface.Surface.Tools
            .Where(tool => tool.Parameters["required"] is { } required
                && required.AsArray().Any(item => item!.GetValue<string>() == "line"))
            .ToArray();
        Assert.NotEmpty(pointQueries);
        Assert.All(pointQueries, tool =>
        {
            Assert.DoesNotContain(
                "character",
                tool.Parameters["required"]!.AsArray().Select(item => item!.GetValue<string>()));
            Assert.True(tool.Parameters["properties"]!.AsObject().ContainsKey("character"), tool.Name);
        });
    }

    private static JsonElement Args(object value)
        => JsonSerializer.SerializeToElement(value);

    /** 同一个 JsonNode 只能有一个父节点: 把内层命中同时挂到 innermost 与 path 会抛 "The node already has a parent."。 */
    [Fact]
    public void NodeCst_RendersInnermostAndTheWholePath()
    {
        var inner = new CstNode(
            "identifier",
            null,
            true,
            false,
            false,
            40,
            45,
            new LspRange(new LspPosition(2, 8), new LspPosition(2, 13)),
            []);
        var outer = new CstNode(
            "method_declaration",
            null,
            true,
            false,
            false,
            30,
            60,
            new LspRange(new LspPosition(2, 4), new LspPosition(2, 30)),
            [inner]);
        var snapshot = new SyntaxSnapshot("file:///sample.cs", 1, "csharp", [], [], [], [], Cst: outer);

        var cst = LspNodeTool.Cst(snapshot, new LspPosition(2, 9));

        Assert.Equal("identifier", cst!["innermost"]!["type"]!.GetValue<string>());
        var path = cst["path"]!.AsArray();
        Assert.Equal(2, path.Count);
        Assert.Equal("identifier", path[0]!["type"]!.GetValue<string>());
        Assert.Equal("method_declaration", path[1]!["type"]!.GetValue<string>());
    }

    /** 会报 pending 的工具都用同一组开关: wait_ms 等加载, capabilities 用 raw 显式要完整载荷。 */
    [Fact]
    public void WaitingAndRawPayload_AreExplicitOnTheSchema()
    {
        using var surface = LspTestSurface.ForLanguages();
        foreach (var name in new[] { "outline", "node", "symbol", "references", "hierarchy", "search", "refactor", "diagnostics", "types" })
        {
            Assert.True(surface.Tool(name).Parameters["properties"]!.AsObject().ContainsKey("wait_ms"), name);
        }
        Assert.True(surface.Tool("capabilities").Parameters["properties"]!.AsObject().ContainsKey("raw"));
    }

    /** 层级只展开一层: schema 不能留一个被忽略的 depth 开关。 */
    [Fact]
    public void Hierarchy_DoesNotAdvertiseAnUnusedDepthSwitch()
    {
        using var surface = LspTestSurface.ForLanguages();

        Assert.False(surface.Tool("hierarchy").Parameters["properties"]!.AsObject().ContainsKey("depth"));
    }

    /** character 只在有 line 的点查询上有意义: 整文件工具不该挂一个没人读的列号。 */
    [Fact]
    public void LanguageTools_DoNotAdvertiseCharacterWithoutLine()
    {
        using var surface = LspTestSurface.ForPlugin();
        var offenders = surface.Surface.Tools
            .Where(tool => tool.Parameters["properties"] is { } properties
                && properties.AsObject().ContainsKey("character")
                && !properties.AsObject().ContainsKey("line"))
            .Select(tool => tool.Name)
            .ToArray();

        Assert.Empty(offenders);
    }

    /** TypeScript / JavaScript 的 flow 只按起始位置定位函数: 不能再强制传被忽略的 end_*。 */
    [Fact]
    public void FlowTools_DoNotRequireUnusedRangeEnds()
    {
        using var surface = LspTestSurface.ForPlugin();
        var flows = surface.Surface.Tools
            .Where(tool => tool.Name.EndsWith("_flow", StringComparison.Ordinal))
            .ToArray();
        if (flows.Length == 0)
            Assert.Skip("no language adapter exposes a flow tool");

        foreach (var name in new[] { "typescript_flow", "javascript_flow" })
        {
            if (!surface.Names.Contains(name))
                continue;
            var required = surface.Tool(name).Parameters["required"]!.AsArray()
                .Select(item => item!.GetValue<string>())
                .ToArray();
            Assert.DoesNotContain("end_line", required);
            Assert.DoesNotContain("end_character", required);
        }
    }
}
