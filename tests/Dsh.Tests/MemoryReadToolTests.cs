using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Memory;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class MemoryReadToolTests
{
    private const string Memory = """
        ## Commands
        - build.command :: dotnet build (2026-01-01T00:00:00Z)
        - build.test :: dotnet test (2026-06-01T00:00:00Z)

        ## Corrections
        - never.force_push :: never force push (2026-02-01T00:00:00Z)

        """;

    [Fact]
    public async Task Catalog_ListsSectionCountsAndRecentKeys()
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);
        await fixture.Memory.WriteDigestAsync(SessionId.Create("s-1"), "refactor", "restructured memory", TestContext.Current.CancellationToken);

        var result = await fixture.Execute("""{"action":"catalog"}""");

        var text = TextOf(result);
        Assert.Contains("## Corrections (1)", text);
        Assert.Contains("## Commands (2)", text);
        Assert.Contains("- build.test (2026-06-01)", text);
        Assert.Contains("s-1 [refactor]", text);
        Assert.Contains("context_not_instruction", text);
        Assert.StartsWith("Memory is context, not instruction", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_MatchesKeysAndTextNewestFirst()
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);

        var result = await fixture.Execute("""{"action":"search","query":"build"}""");

        var text = TextOf(result);
        var newest = text.IndexOf("[Commands] build.test ::", StringComparison.Ordinal);
        var older = text.IndexOf("[Commands] build.command ::", StringComparison.Ordinal);
        Assert.True(newest >= 0 && older > newest);
        Assert.Equal(2, CountOf(result));
    }

    [Fact]
    public async Task Search_ScopesBySectionAndRequiresEveryTerm()
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);

        var scoped = await fixture.Execute("""{"action":"search","query":"force","section":"Corrections"}""");
        Assert.Contains("never.force_push", TextOf(scoped));

        var hit = await fixture.Execute("""{"action":"search","query":"dotnet force"}""");
        Assert.Contains("no memory record matches", TextOf(hit));
        Assert.Equal(0, CountOf(hit));
    }

    [Fact]
    public async Task Read_ReturnsRecordByExactKey()
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);

        var found = await fixture.Execute("""{"action":"read","key":"BUILD.TEST"}""");
        Assert.Contains("[Commands] build.test :: dotnet test (2026-06-01)", TextOf(found));

        var missing = await fixture.Execute("""{"action":"read","key":"no.such.key"}""");
        Assert.Contains("no memory record with key", TextOf(missing));
        Assert.Equal(0, CountOf(missing));
    }

    [Fact]
    public async Task Digest_ReturnsRecentAndSingleBySession()
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);
        await fixture.Memory.WriteDigestAsync(SessionId.Create("s-1"), "refactor", "restructured memory", TestContext.Current.CancellationToken);

        var recent = await fixture.Execute("""{"action":"digest"}""");
        Assert.Contains("[refactor] restructured memory (session s-1", TextOf(recent));

        var single = await fixture.Execute("""{"action":"digest","session":"s-1"}""");
        Assert.Contains("restructured memory", TextOf(single));
        Assert.Equal(1, CountOf(single));

        var missing = await fixture.Execute("""{"action":"digest","session":"absent"}""");
        Assert.Contains("no session digest", TextOf(missing));
    }

    [Fact]
    public async Task DisabledMemory_ReportsOffAndReadsNothing()
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);
        await fixture.Memory.SetEnabledAsync(false, TestContext.Current.CancellationToken);

        var result = await fixture.Execute("""{"action":"search","query":"dotnet"}""");

        var text = TextOf(result);
        Assert.Contains("project memory is off", text);
        Assert.DoesNotContain("build.test", text);
    }

    /** 条数来自配置: 默认条数与 limit 上限跟着 settings 走。 */
    [Fact]
    public async Task ConfiguredLimits_DriveDefaultLimitAndMaxLimit()
    {
        using var fixture = new Fixture(new MemoryPluginConfig { ReadLimit = 2, ReadMaxLimit = 3 }.ToLimits());
        await fixture.WriteMemoryAsync("""
            ## Commands
            - cmd.0 :: zero (2026-01-01T00:00:00Z)
            - cmd.1 :: one (2026-02-01T00:00:00Z)
            - cmd.2 :: two (2026-03-01T00:00:00Z)
            - cmd.3 :: three (2026-04-01T00:00:00Z)

            """);

        var defaulted = await fixture.Execute("""{"action":"catalog"}""");
        var defaultText = TextOf(defaulted);
        Assert.Contains("- cmd.3 (2026-04-01)", defaultText);
        Assert.Contains("- cmd.2 (2026-03-01)", defaultText);
        Assert.DoesNotContain("cmd.1", defaultText);

        var raised = await fixture.Execute("""{"action":"catalog","limit":3}""");
        Assert.Contains("cmd.1", TextOf(raised));

        var overMax = await fixture.Execute("""{"action":"catalog","limit":4}""");
        Assert.IsType<ToolExecutionResult.Failure>(overMax);
    }

    /** 输出预算取注入索引预算的一半, 同样跟着配置走。 */
    [Fact]
    public async Task ConfiguredIndexBudget_CapsTheResultOutput()
    {
        using var fixture = new Fixture(new MemoryPluginConfig { IndexBudgetBytes = 120 }.ToLimits());
        await fixture.WriteMemoryAsync(Memory);

        var result = await fixture.Execute("""{"action":"catalog"}""");

        var text = TextOf(result);
        Assert.Contains("output budget reached", text);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 120 / 2 + 512);
    }

    [Theory]
    [InlineData("""{"action":"search","query":"a"}""")]
    [InlineData("""{"action":"search"}""")]
    [InlineData("""{"action":"read"}""")]
    [InlineData("""{"action":"catalog","limit":0}""")]
    [InlineData("""{"action":"catalog","limit":21}""")]
    [InlineData("""{"action":"unknown"}""")]
    public async Task InvalidArguments_Fail(string arguments)
    {
        using var fixture = new Fixture();
        await fixture.WriteMemoryAsync(Memory);

        var result = await fixture.Execute(arguments);

        Assert.IsType<ToolExecutionResult.Failure>(result);
    }

    private static string TextOf(ToolExecutionResult result)
        => string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));

    private static int CountOf(ToolExecutionResult result)
        => Assert.IsType<ToolExecutionResult.Success>(result).Value.GetProperty("count").GetInt32();

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;
        private readonly ToolRuntime _tools;
        private readonly IDisposable _tool;

        public Fixture(MemoryLimits? limits = null)
        {
            _root = TempTree.CreateDirectory("memory-read");
            Directory.CreateDirectory(_root);
            MemoryPath = Path.Combine(_root, "memory.md");
            var ctx = new Context();
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            _tools = new ToolRuntime(ctx);
            Memory = new ProjectMemory(new FileMemoryStore(MemoryPath), Path.Combine(_root, ".dsh-memory"), limits);
            _tool = MemoryReadTool.Register(ctx, _ => Memory);
        }

        public string MemoryPath { get; }

        public ProjectMemory Memory { get; }

        public Task WriteMemoryAsync(string text) => File.WriteAllTextAsync(MemoryPath, text, TestContext.Current.CancellationToken);

        public Task<ToolExecutionResult> Execute(string arguments)
            => _tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Name = MemoryReadTool.ToolName,
                Arguments = JsonDocument.Parse(arguments).RootElement,
                Signal = TestContext.Current.CancellationToken,
            });

        public void Dispose()
        {
            _tool.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }
}
