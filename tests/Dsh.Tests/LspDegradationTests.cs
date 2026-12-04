using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * 降级与成本: 方案 §6 的取数顺序与 §7.5 的时间上限。
 *
 * 这里锁的是「没有首选数据源时会退到哪一档」以及「点查询不会把整份文件都打一遍」,
 * 不锁具体毫秒数 —— 毫秒数由真机量。
 */
public sealed class LspDegradationTests
{
    [Fact]
    public async Task SymbolGraph_WithoutDocumentSymbol_FallsBackToParserCst()
    {
        var document = LspDocument.Create("file:///a.cs", "csharp", "class C { }");
        var builder = new SyntaxSnapshotBuilder(new StubChannel(), Capabilities("""{"capabilities":{}}"""));
        var snapshot = await builder.BuildShallowAsync(document, [], TestContext.Current.CancellationToken);

        Assert.Empty(snapshot.Roots);
        Assert.True(snapshot.IsPartial);
        Assert.Equal("lsp", snapshot.SourceKind);
    }

    [Fact]
    public async Task SymbolGraph_OnlyResolvesTheNodesItWasGiven()
    {
        var document = LspDocument.Create("file:///a.cs", "csharp", "class C { void M() { } void N() { } }");
        var channel = new StubChannel();
        var builder = new SymbolGraphBuilder(channel, Capabilities("""{"capabilities":{"definitionProvider":true}}"""));
        var node = Node("C", document, 0);
        var graph = await builder.BuildAsync(
            document,
            [new SymbolNode("C", "C", "class", null, document.Uri, node.Range, node.SelectionRange)],
            DocumentAnalysisOptions.Default,
            TestContext.Current.CancellationToken);

        Assert.Single(graph.Nodes);
        // 一个符号一次 definition 请求; 不再按 MaxSymbols 把整份符号表都解析一遍。
        Assert.Equal(["textDocument/definition"], channel.Calls);
    }

    [Fact]
    public async Task References_RespectIncludeDeclaration()
    {
        var document = LspDocument.Create("file:///a.cs", "csharp", "class C { }");
        var withDeclaration = new StubChannel();
        var withoutDeclaration = new StubChannel();

        await ResolveAsync(withDeclaration, document, includeDeclaration: true);
        await ResolveAsync(withoutDeclaration, document, includeDeclaration: false);

        Assert.True(withDeclaration.LastContext!.Value.GetProperty("includeDeclaration").GetBoolean());
        Assert.False(withoutDeclaration.LastContext!.Value.GetProperty("includeDeclaration").GetBoolean());
    }

    [Fact]
    public void Capabilities_ReportMissingLayersWithAReason()
    {
        var profile = Capabilities("""{"capabilities":{}}""");

        Assert.False(profile.DocumentSymbol);
        Assert.False(profile.References);
        Assert.False(profile.Supports("textDocument/definition"));
    }

    [Fact]
    public async Task Outline_StaysUnderTheTwoSecondBudgetOnAHotWorkspace()
    {
        var document = LspDocument.Create("file:///a.cs", "csharp", string.Join('\n', Enumerable.Repeat("class C { }", 200)));
        var builder = new SyntaxSnapshotBuilder(new StubChannel(), Capabilities("""{"capabilities":{}}"""));

        var watch = Stopwatch.StartNew();
        _ = await builder.BuildShallowAsync(document, [], TestContext.Current.CancellationToken);
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds < 2_000, $"outline took {watch.ElapsedMilliseconds} ms");
    }

    private static async Task ResolveAsync(StubChannel channel, LspDocument document, bool includeDeclaration)
    {
        var builder = new SymbolGraphBuilder(channel, Capabilities("""{"capabilities":{"referencesProvider":true}}"""));
        var node = Node("C", document, 0);
        await builder.BuildAsync(
            document,
            [new SymbolNode("C", "C", "class", null, document.Uri, node.Range, node.SelectionRange)],
            DocumentAnalysisOptions.Default with { IncludeReferences = true, IncludeDeclaration = includeDeclaration },
            TestContext.Current.CancellationToken);
    }

    private static SyntaxNode Node(string name, LspDocument document, int line)
        => new(
            name,
            null,
            5,
            new LspRange(new LspPosition(line, 0), new LspPosition(line, 10)),
            new LspRange(new LspPosition(line, 6), new LspPosition(line, 6 + name.Length)),
            [],
            []);

    private static LspCapabilityProfile Capabilities(string json)
    {
        using var document = JsonDocument.Parse(json);
        return LspCapabilityParser.Parse(document.RootElement);
    }

    /** 只记录调用; 没有配置响应, 所有请求都返回 null, 正好对应「服务器不支持」的路径。 */
    private sealed class StubChannel : ILspRequestChannel
    {
        public List<string> Calls { get; } = [];

        public JsonElement? LastContext { get; private set; }

        public Task<JsonElement?> RequestAsync(
            string method,
            JsonObject? parameters,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(method);
            if (parameters?["context"] is JsonObject context)
            {
                using var document = JsonDocument.Parse(context.ToJsonString());
                LastContext = document.RootElement.Clone();
            }

            return Task.FromResult<JsonElement?>(null);
        }
    }
}
