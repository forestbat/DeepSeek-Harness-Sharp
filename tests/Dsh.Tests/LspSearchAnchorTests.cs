namespace Dsh.Tests;

/** search 的锚点与结果完整性: 语言作锚点, "还在算"与"被截断"分开报。 */
public sealed class LspSearchAnchorTests
{
    [Fact]
    public async Task Search_WithoutPathOrLanguage_SaysWhatToPass()
    {
        using var surface = LspTestSurface.ForLanguages();
        var root = TempTree.CreateDirectory("lsp-search-anchor");
        try
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(
                () => surface.CallAsync("search", new { query = "Demo", root }));

            Assert.Contains("path or language", error.Message, StringComparison.Ordinal);
            Assert.Contains("\"language\":", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task Search_WithoutPathOrLanguage_DetectsTheLanguageUnderRoot()
    {
        using var surface = LspTestSurface.ForLanguages();
        var root = TempTree.CreateDirectory("lsp-search-anchor");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(root, "Demo.cs"),
                "class Demo { }",
                TestContext.Current.CancellationToken);
            var result = await surface.CallAsync(
                "search",
                new { query = "Demo", scope = "stubs", root });

            Assert.Equal("csharp", result["languageId"]!.GetValue<string>());
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task Search_OnADirectory_AsksForTheLanguage()
    {
        using var surface = LspTestSurface.ForLanguages();
        var root = TempTree.CreateDirectory("lsp-search-anchor");
        try
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(
                () => surface.CallAsync("search", new { path = root, query = "Demo" }));

            Assert.Contains("directory", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** stubs 范围不需要起服务器: 用它固定 metadata 的形状与语言锚点。 */
    [Fact]
    public async Task Search_ReportsPendingAndTruncatedSeparately()
    {
        using var surface = LspTestSurface.ForLanguages();
        var root = TempTree.CreateDirectory("lsp-search-anchor");
        try
        {
            var result = await surface.CallAsync(
                "search",
                new { language = "csharp", scope = "stubs", query = "Demo", root });

            Assert.Equal("csharp", result["languageId"]!.GetValue<string>());
            var metadata = result["metadata"]!;
            Assert.False(metadata["partial"]!.GetValue<bool>());
            Assert.False(metadata["truncated"]!.GetValue<bool>());
            Assert.Null(metadata["pending"]);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task Search_ReportsNoTruncationWhenEverythingFits()
    {
        using var surface = LspTestSurface.ForLanguages();
        var root = TempTree.CreateDirectory("lsp-search-anchor");
        try
        {
            var result = await surface.CallAsync(
                "search",
                new { language = "csharp", scope = "stubs", query = "Demo", root, limit = 1 });

            Assert.Equal(0, result["total"]!.GetValue<int>());
            Assert.False(result["more"]!.GetValue<bool>());
            Assert.False(result["metadata"]!["truncated"]!.GetValue<bool>());
        }
        finally
        {
            TempTree.Delete(root);
        }
    }
}
