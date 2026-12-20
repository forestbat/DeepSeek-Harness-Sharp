using System.Text.Json.Nodes;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Tests;

/**
 * 空结果的含义: "这个符号没有引用"与"这个坐标上没有符号"必须是两个答案。
 *
 * 清单里唯一的 P0 就出在这里: 审计时把 total: 0 读成"零调用, 可以删",
 * 而那个属性实际有 46 处使用。所以这里让"没落在名字上"和"服务器答不出"都走错误路径,
 * 只有真的没有引用时才返回 total: 0。
 */
public sealed class LspEmptyResultContractTests
{
    /** 缩进 + 方括号: 缺省列号曾经落到的位置, 服务器在那里答"没有符号"。 */
    [Fact]
    public void ReferenceError_NamesTheLineColumnAndWhatWasThere()
    {
        var document = Dsh.Lsp.Client.LspDocument.Create(
            "file:///sample.cs",
            "csharp",
            "    [Obsolete] public int Count { get; init; }");
        var position = new LspPosition(0, 3);

        var message = LspToolSupport.RequireName(document, position, "references");

        Assert.Contains("line 1 character 4", message, StringComparison.Ordinal);
        Assert.Contains("[Obsolete]", message, StringComparison.Ordinal);
    }

    /**
     * 不传 character 时锚点落在名字上, 所以"只给行号"这条路不会静默变成零引用。
     *
     * 清单里那次调用只给了 line: 现在它会锚到该行第一个标识符。
     */
    [Fact]
    public void Anchor_OnAnAttributeLine_StillLandsOnAName()
    {
        var document = Dsh.Lsp.Client.LspDocument.Create(
            "file:///sample.cs",
            "csharp",
            "    [Obsolete] public int Count { get; init; }");

        var position = LspToolSupport.Anchor(Args(new { line = 1 }), document);

        Assert.True(LspToolSupport.OnName(document, position));
        Assert.Equal("Obsolete", document.Text[document.OffsetAt(position)..].Split(']')[0]);
    }

    /** 加载中是有意义的状态, 不能与"这个符号不存在"落在同一个 symbol: null 上。 */
    [Fact]
    public void Metadata_ReportsPendingSeparatelyFromMissing()
    {
        var loading = LspToolSupport.Metadata("roslyn", "正在加载 6 个项目...", truncated: false);

        Assert.True(loading["partial"]!.GetValue<bool>());
        Assert.Equal("正在加载 6 个项目...", loading["pending"]!.GetValue<string>());
        Assert.Equal("正在加载 6 个项目...", loading["missing"]!.GetValue<string>());
    }

    [Fact]
    public void Metadata_WithoutPending_LeavesTheStateFieldsNull()
    {
        var complete = LspToolSupport.Metadata("roslyn");

        Assert.False(complete["partial"]!.GetValue<bool>());
        Assert.Null(complete["pending"]);
        Assert.False(complete["truncated"]!.GetValue<bool>());
        Assert.Null(complete["missing"]);
    }

    /** 服务器答不出与"确实没有"也要分开: 失败进 missing, 但不算被截断。 */
    [Fact]
    public void Metadata_ReportsFailureWithoutCallingItTruncation()
    {
        var failed = LspToolSupport.Metadata("lsp:references", pending: null, truncated: false, failure: "gopls said no");

        Assert.True(failed["partial"]!.GetValue<bool>());
        Assert.False(failed["truncated"]!.GetValue<bool>());
        Assert.Equal("gopls said no", failed["missing"]!.GetValue<string>());
    }

    private static System.Text.Json.JsonElement Args(object value)
        => System.Text.Json.JsonSerializer.SerializeToElement(value);
}
