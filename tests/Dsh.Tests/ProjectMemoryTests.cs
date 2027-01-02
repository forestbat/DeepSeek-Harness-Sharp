using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Memory;

namespace Dsh.Tests;

public sealed class ProjectMemoryTests
{
    [Fact]
    public async Task RememberCorrectForget_MutateFileAndAudit()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;

        var remembered = await memory.RememberAsync("build.command", "dotnet build", "Commands", "tool", TestContext.Current.CancellationToken);
        Assert.False(remembered.Replaced);
        Assert.Equal("Commands", remembered.Section);

        var corrected = await memory.CorrectAsync("no.force.push", "never force push", "tool", TestContext.Current.CancellationToken);
        Assert.Equal("Corrections", corrected.Section);

        var again = await memory.RememberAsync("build.command", "dotnet build -c Release", "Commands", "tool", TestContext.Current.CancellationToken);
        Assert.True(again.Replaced);

        var text = File.ReadAllText(fixture.MemoryPath);
        Assert.Contains("## Commands", text);
        Assert.Contains("- build.command :: dotnet build -c Release (", text);
        Assert.Contains("## Corrections", text);
        Assert.Contains("- no.force.push :: never force push (", text);

        var forgotten = await memory.ForgetAsync("build.command", "tool", TestContext.Current.CancellationToken);
        Assert.Equal("Commands", forgotten.Section);
        Assert.DoesNotContain("build.command", File.ReadAllText(fixture.MemoryPath));

        var audit = File.ReadAllLines(fixture.AuditPath)
            .Select(line => JsonDocument.Parse(line).RootElement)
            .ToList();
        Assert.Equal(4, audit.Count);
        Assert.Equal("remember", audit[0].GetProperty("action").GetString());
        Assert.Equal("correct", audit[1].GetProperty("action").GetString());
        Assert.Equal("forget", audit[3].GetProperty("action").GetString());
        Assert.Equal("tool", audit[0].GetProperty("source").GetString());
        Assert.Matches(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z", audit[0].GetProperty("at").GetString()!);
    }

    [Fact]
    public async Task Forget_UnknownKey_Throws()
    {
        using var fixture = new Fixture();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Memory.ForgetAsync("missing", "tool", TestContext.Current.CancellationToken));

        Assert.Contains("missing", error.Message);
        Assert.False(File.Exists(fixture.AuditPath));
    }

    [Fact]
    public async Task BuildIndex_OrdersCorrectionsFirstAndIncludesDigests()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;
        await memory.RememberAsync("f1", "a fact", "Facts", "tool", TestContext.Current.CancellationToken);
        await memory.CorrectAsync("c1", "a correction", "tool", TestContext.Current.CancellationToken);
        await memory.RememberAsync("d1", "a decision", "Decisions", "tool", TestContext.Current.CancellationToken);
        await memory.WriteDigestAsync(SessionId.Create("s-1"), "topic", "did work", TestContext.Current.CancellationToken);

        var index = await memory.BuildIndexAsync(cancellationToken: TestContext.Current.CancellationToken);

        var correctionsAt = index.IndexOf("## Corrections", StringComparison.Ordinal);
        var decisionsAt = index.IndexOf("## Decisions", StringComparison.Ordinal);
        var factsAt = index.IndexOf("## Facts", StringComparison.Ordinal);
        var digestsAt = index.IndexOf("## Session digests", StringComparison.Ordinal);
        Assert.True(correctionsAt >= 0 && correctionsAt < decisionsAt);
        Assert.True(decisionsAt < factsAt);
        Assert.True(factsAt < digestsAt);
        Assert.Contains("- [topic] did work (", index);
    }

    [Fact]
    public async Task BuildIndex_ShowsNewestRecordOfEachSectionWithinBudget()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.MemoryPath, """
            ## Corrections
            - c.old :: old correction (2026-01-01T00:00:00Z)
            - c.new :: new correction (2026-06-01T00:00:00Z)

            ## Facts
            - f.old :: old fact (2026-01-01T00:00:00Z)
            - f.new :: new fact (2026-06-01T00:00:00Z)

            """, TestContext.Current.CancellationToken);

        var index = await fixture.Memory.BuildIndexAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(index.IndexOf("- c.new ::", StringComparison.Ordinal) < index.IndexOf("- c.old ::", StringComparison.Ordinal));
        Assert.True(index.IndexOf("- f.new ::", StringComparison.Ordinal) < index.IndexOf("- f.old ::", StringComparison.Ordinal));
        Assert.True(index.IndexOf("- c.new ::", StringComparison.Ordinal) < index.IndexOf("- f.new ::", StringComparison.Ordinal));
        Assert.Contains("## Facts (2)", index);
    }

    [Fact]
    public async Task BuildIndex_DoesNotLetOneSectionStarveTheOthers()
    {
        using var fixture = new Fixture();
        var lines = new List<string> { "## Corrections" };
        for (var index = 0; index < 40; index++)
            lines.Add($"- c{index:00} :: correction number {index}: {new string('x', 200)} (2026-06-01T00:00:00Z)");
        lines.Add("");
        lines.Add("## Facts");
        lines.Add("- f.only :: the only fact (2026-06-01T00:00:00Z)");
        await File.WriteAllLinesAsync(fixture.MemoryPath, lines, TestContext.Current.CancellationToken);

        var built = await fixture.Memory.BuildIndexAsync(budgetBytes: 1024, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("- f.only ::", built);
        Assert.Contains("truncated", built);
        Assert.Contains("memory_read", built);
        Assert.True(Encoding.UTF8.GetByteCount(built) <= 1024);
    }

    [Fact]
    public async Task BuildIndex_TruncatedLineStillNamesItsKey()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.MemoryPath,
            $"## Facts\n- long.record :: {new string('y', 2000)} (2026-06-01T00:00:00Z)\n",
            TestContext.Current.CancellationToken);

        var index = await fixture.Memory.BuildIndexAsync(budgetBytes: 512, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("- long.record ::", index);
        Assert.Contains("…", index);
        Assert.True(Encoding.UTF8.GetByteCount(index) <= 512);
    }

    [Fact]
    public async Task Find_MatchesKeysTextNewestFirstAndHonorsLimit()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.MemoryPath, """
            ## Facts
            - build.command :: dotnet build the solution (2026-01-01T00:00:00Z)
            - build.test :: dotnet test the solution (2026-06-01T00:00:00Z)

            ## Commands
            - release.build :: publish the build output (2026-03-01T00:00:00Z)

            """, TestContext.Current.CancellationToken);

        var byKey = await fixture.Memory.FindAsync("build", null, TestContext.Current.CancellationToken);
        Assert.Equal(["build.test", "release.build", "build.command"], [.. byKey.Select(match => match.Key)]);

        var byTerms = await fixture.Memory.FindAsync("dotnet test", null, TestContext.Current.CancellationToken);
        Assert.Equal("build.test", Assert.Single(byTerms).Key);
        Assert.NotNull(byTerms[0].UpdatedAt);

        var limited = await fixture.Memory.FindAsync("build", null, TestContext.Current.CancellationToken, limit: 2);
        Assert.Equal(2, limited.Count);

        var scoped = await fixture.Memory.FindAsync("build", "Commands", TestContext.Current.CancellationToken);
        Assert.Equal("release.build", Assert.Single(scoped).Key);
    }

    [Fact]
    public async Task ReadKey_ReturnsEverySectionWithThatKey()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.MemoryPath, """
            ## Facts
            - same.key :: fact version (2026-01-01T00:00:00Z)

            ## Corrections
            - same.key :: correction version (2026-06-01T00:00:00Z)

            """, TestContext.Current.CancellationToken);

        var matches = await fixture.Memory.ReadKeyAsync("SAME.KEY", TestContext.Current.CancellationToken);

        Assert.Equal(2, matches.Count);
        Assert.Equal(["Corrections", "Facts"], [.. matches.Select(match => match.Section)]);
        Assert.Empty(await fixture.Memory.ReadKeyAsync("missing.key", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Catalog_ListsSectionCountsAndRecentKeys()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.MemoryPath, """
            ## Corrections
            - c.old :: old correction (2026-01-01T00:00:00Z)
            - c.new :: new correction (2026-06-01T00:00:00Z)

            ## Commands
            - build.command :: dotnet build (2026-02-01T00:00:00Z)

            """, TestContext.Current.CancellationToken);
        await fixture.Memory.WriteDigestAsync(SessionId.Create("s-1"), "topic", "summary text", TestContext.Current.CancellationToken);

        var catalog = await fixture.Memory.CatalogAsync(recentPerSection: 1, recentDigests: 1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, catalog.TotalRecords);
        Assert.Equal(["Corrections", "Commands"], [.. catalog.Sections.Select(section => section.Section)]);
        Assert.Equal(2, catalog.Sections[0].Count);
        Assert.Equal("c.new", Assert.Single(catalog.Sections[0].Recent).Key);
        Assert.Equal("s-1", Assert.Single(catalog.Digests).Id.Value);
    }

    [Fact]
    public async Task Apply_WritesBatchOnceAndSkipsInvalidOps()
    {
        using var fixture = new Fixture();
        var store = new CountingStore(fixture.MemoryPath);
        var memory = new ProjectMemory(store, Path.Combine(Path.GetDirectoryName(fixture.MemoryPath)!, ".dsh-memory"));

        var applied = await memory.ApplyAsync(
            [
                new MemoryOp("upsert", "Commands", "build.command", "dotnet build"),
                new MemoryOp("upsert", "Facts", "repo.layout", "src holds the preset plugin packages"),
                new MemoryOp("upsert", null, "bad::key", "never stored"),
                new MemoryOp("remove", null, "build.command", null),
                new MemoryOp("noop", null, null, null),
            ],
            "capture",
            TestContext.Current.CancellationToken);

        Assert.Equal(3, applied);
        Assert.Equal(1, store.Writes);
        var text = File.ReadAllText(fixture.MemoryPath);
        Assert.Contains("- repo.layout :: src holds the preset plugin packages (", text);
        Assert.DoesNotContain("build.command", text);
        var audit = File.ReadAllLines(fixture.AuditPath);
        Assert.Equal(3, audit.Length);
    }

    private sealed class CountingStore(string path) : IMemoryStore
    {
        private readonly FileMemoryStore _inner = new(path);

        public string Description => _inner.Description;

        public int Writes { get; private set; }

        public Task<string?> GetAsync(CancellationToken cancellationToken = default, ToolRunContext? run = null)
            => _inner.GetAsync(cancellationToken, run);

        public Task SetAsync(string text, CancellationToken cancellationToken = default, ToolRunContext? run = null)
        {
            Writes++;
            return _inner.SetAsync(text, cancellationToken, run);
        }
    }

    [Fact]
    public async Task BuildIndex_EmptyMemory_ReportsEmpty()
    {
        using var fixture = new Fixture();

        var index = await fixture.Memory.BuildIndexAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("is empty", index);
    }

    [Fact]
    public async Task BuildIndex_TruncatesToBudgetKeepingPriorityAndNewestRecords()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;
        const string correction = "Keep the critical project deployment correction.";
        var facts = Enumerable.Range(0, 30)
            .Select(index => $"Ordinary project fact number {index}: {new string('x', 100)}")
            .ToArray();
        await memory.CorrectAsync("c1", correction, "tool", TestContext.Current.CancellationToken);
        for (var index = 0; index < facts.Length; index++)
            await memory.RememberAsync($"f{index}", facts[index], "Facts", "tool", TestContext.Current.CancellationToken);

        var result = await memory.BuildIndexAsync(budgetBytes: 512, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(Encoding.UTF8.GetByteCount(result) <= 512 + 32);
        Assert.Contains(correction, result);
        Assert.Contains("f29 ::", result);
        Assert.DoesNotContain("f0 ::", result);
    }

    [Fact]
    public async Task RecentDigests_NewestFirst()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;
        await memory.WriteDigestAsync(SessionId.Create("s-old"), "old", "old summary", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(fixture.DigestPath("s-old"), DateTime.UtcNow.AddDays(-1));
        await memory.WriteDigestAsync(SessionId.Create("s-new"), "new", "new summary", TestContext.Current.CancellationToken);

        var digests = memory.RecentDigests(5);

        Assert.Equal(2, digests.Count);
        Assert.Equal("s-new", digests[0].Id.Value);
        Assert.Equal("new summary", digests[0].Summary);
        Assert.Equal("s-old", digests[1].Id.Value);
        Assert.NotNull(digests[0].UpdatedAt);
    }

    [Fact]
    public async Task Show_ListsContentAndDigests()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;
        await memory.RememberAsync("a", "1", null, "tool", TestContext.Current.CancellationToken);
        await memory.WriteDigestAsync(SessionId.Create("s-1"), "t", "s", TestContext.Current.CancellationToken);

        var show = await memory.ShowAsync(TestContext.Current.CancellationToken);

        Assert.Contains(fixture.MemoryPath, show);
        Assert.Contains("- a :: 1 (", show);
        Assert.Contains("s-1", show);
    }

    [Fact]
    public async Task ForgetByQueryAndSection_DryRunThenDelete()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;
        await memory.RememberAsync("build.command", "dotnet build", "Commands", "tool", TestContext.Current.CancellationToken);
        await memory.RememberAsync("build.test", "dotnet test", "Commands", "tool", TestContext.Current.CancellationToken);
        await memory.RememberAsync("notes", "dotnet is the toolchain", "Facts", "tool", TestContext.Current.CancellationToken);

        var preview = await memory.ForgetAsync(new MemoryForgetRequest(null, "dotnet", "Commands", true), "cli", TestContext.Current.CancellationToken);

        Assert.Equal(2, preview.Count);
        Assert.True(preview.DryRun);
        Assert.Contains("dotnet build", File.ReadAllText(fixture.MemoryPath));

        var removed = await memory.ForgetAsync(new MemoryForgetRequest(null, "dotnet", "Commands", false), "cli", TestContext.Current.CancellationToken);

        Assert.Equal(["build.command", "build.test"], removed.Keys);
        Assert.Equal(["Commands"], removed.Sections);
        var text = File.ReadAllText(fixture.MemoryPath);
        Assert.DoesNotContain("build.command", text);
        Assert.DoesNotContain("build.test", text);
        Assert.Contains("dotnet is the toolchain", text);
    }

    [Fact]
    public async Task Find_ReturnsMatchesWithoutMutating()
    {
        using var fixture = new Fixture();
        var memory = fixture.Memory;
        await memory.RememberAsync("build.command", "dotnet build", "Commands", "tool", TestContext.Current.CancellationToken);
        await memory.RememberAsync("other", "unrelated", "Facts", "tool", TestContext.Current.CancellationToken);

        var matches = await memory.FindAsync("dotnet", null, TestContext.Current.CancellationToken);

        var match = Assert.Single(matches);
        Assert.Equal("build.command", match.Key);
        Assert.Equal("Commands", match.Section);
        Assert.Contains("build.command", File.ReadAllText(fixture.MemoryPath));
    }

    [Fact]
    public async Task ForgetByQuery_ShortQuery_Throws()
    {
        using var fixture = new Fixture();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Memory.ForgetAsync(new MemoryForgetRequest(null, "d", null, false), "cli", TestContext.Current.CancellationToken));
    }

    /** 阈值来自插件配置: 索引预算、摘要条数与最短查询长度都跟着配置走, 不是写死的常量。 */
    [Fact]
    public async Task ConfiguredLimits_DriveBudgetDigestsAndQueryMinimum()
    {
        using var fixture = new Fixture(new MemoryPluginConfig
        {
            IndexBudgetBytes = 400,
            RecentDigests = 1,
            ShowDigestsLimit = 1,
            MinQueryLength = 4,
        }.ToLimits());
        await File.WriteAllTextAsync(fixture.MemoryPath, $"""
            ## Facts
            - long.record :: {new string('z', 600)} (2026-06-01T00:00:00Z)

            """, TestContext.Current.CancellationToken);
        await fixture.Memory.WriteDigestAsync(SessionId.Create("s-old"), "old", "old summary", TestContext.Current.CancellationToken);
        File.SetLastWriteTimeUtc(fixture.DigestPath("s-old"), DateTime.UtcNow.AddDays(-1));
        await fixture.Memory.WriteDigestAsync(SessionId.Create("s-new"), "new", "new summary", TestContext.Current.CancellationToken);

        var index = await fixture.Memory.BuildIndexAsync(cancellationToken: TestContext.Current.CancellationToken);
        var shown = await fixture.Memory.ShowAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Memory.FindAsync("abc", null, TestContext.Current.CancellationToken));

        Assert.True(Encoding.UTF8.GetByteCount(index) <= 400);
        Assert.Contains("- s-new", shown);
        Assert.DoesNotContain("- s-old", shown);
        Assert.Contains("at least 4 characters", error.Message);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        public Fixture(MemoryLimits? limits = null)
        {
            _root = TempTree.CreateDirectory("dsh-pmem");
            Directory.CreateDirectory(_root);
            MemoryPath = Path.Combine(_root, ".dsh-memory.md");
            var sidecar = Path.Combine(_root, ".dsh-memory");
            AuditPath = Path.Combine(sidecar, "decisions.jsonl");
            Memory = new ProjectMemory(new FileMemoryStore(MemoryPath), sidecar, limits);
        }

        public ProjectMemory Memory { get; }

        public string MemoryPath { get; }

        public string AuditPath { get; }

        public string DigestPath(string sessionId) => Path.Combine(_root, ".dsh-memory", "sessions", $"{sessionId}.md");

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }
}
