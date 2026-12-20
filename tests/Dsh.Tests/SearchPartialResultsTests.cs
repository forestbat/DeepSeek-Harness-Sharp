using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tools;

namespace Dsh.Tests;

public sealed class SearchPartialResultsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _lockedDirectories = [];
    private readonly List<string> _lockedFiles = [];

    public SearchPartialResultsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-search-partial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (var dir in _lockedDirectories)
        {
            try
            {
                if (!OperatingSystem.IsWindows() && Directory.Exists(dir))
                    File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (IOException)
            {
            }
        }
        foreach (var file in _lockedFiles)
        {
            try
            {
                if (!OperatingSystem.IsWindows() && File.Exists(file))
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (IOException)
            {
            }
        }
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task GlobAndGrep_ReturnPartialHitsWithIncompleteFooter_WhenSubdirectoryIsUnreadable()
    {
        var workspace = Path.Combine(_tempDir, "ws");
        var readableDir = Path.Combine(workspace, "ok");
        var lockedDir = Path.Combine(workspace, "locked");
        Directory.CreateDirectory(readableDir);
        Directory.CreateDirectory(lockedDir);
        await File.WriteAllTextAsync(Path.Combine(readableDir, "match.txt"), "findme line\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(lockedDir, "hidden.txt"), "findme secret\n", TestContext.Current.CancellationToken);
        LockDirectoryOrSkip(lockedDir);

        var (_, tools, agent) = CreateFixture(workspace);

        var globResult = await ExecuteTool(tools, agent, GlobTool.ToolName, new JsonObject { ["pattern"] = "**/*.txt" });
        Assert.False(globResult.IsError, TextOf(globResult));
        var globText = TextOf(globResult);
        Assert.Contains("ok/match.txt", globText);
        Assert.Contains("Incomplete result:", globText);
        Assert.Contains("locked", globText);

        var grepResult = await ExecuteTool(tools, agent, GrepTool.ToolName, new JsonObject { ["pattern"] = "findme" });
        Assert.False(grepResult.IsError, TextOf(grepResult));
        var grepText = TextOf(grepResult);
        Assert.Contains("ok/match.txt", grepText);
        Assert.Contains("Incomplete result:", grepText);
        Assert.Contains("locked", grepText);
    }

    [Fact]
    public async Task Grep_SkipsUnreadableFile_AndReportsIncompleteResult()
    {
        var workspace = Path.Combine(_tempDir, "ws-file");
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(Path.Combine(workspace, "good.txt"), "needle here\n", TestContext.Current.CancellationToken);
        var lockedFile = Path.Combine(workspace, "secret.txt");
        await File.WriteAllTextAsync(lockedFile, "needle blocked\n", TestContext.Current.CancellationToken);
        LockFileOrSkip(lockedFile);

        var (_, tools, agent) = CreateFixture(workspace);

        var result = await ExecuteTool(tools, agent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle" });
        Assert.False(result.IsError, TextOf(result));
        var text = TextOf(result);
        Assert.Contains("good.txt", text);
        Assert.Contains("Incomplete result:", text);
        Assert.Contains("secret.txt", text);
    }

    [Fact]
    public async Task GlobAndGrep_RecordNonRootSafetyDenialAsIncompleteResult()
    {
        var homeDir = Path.Combine(_tempDir, "safety-home");
        var workspace = Path.Combine(_tempDir, "safety-ws");
        var deniedDir = Path.Combine(workspace, "blocked");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(deniedDir);
        await File.WriteAllTextAsync(Path.Combine(workspace, "public.txt"), "needle public\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(deniedDir, "private.txt"), "needle private\n", TestContext.Current.CancellationToken);

        var home = HarnessHome.Resolve(homeDir);
        File.WriteAllText(home.SettingsFile, "safety:\n  autoApprove: true\n");
        HarnessSettings.Update(home, settings =>
        {
            settings.Safety!.Blacklist["block-subdir"] = new() { Path = deniedDir, Intent = "read" };
            return true;
        });

        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        ctx.SetOwn("harnessOptions", new HarnessOptions(home, workspace));
        _ = new SafetyPolicySource(ctx, HarnessSettings.CreatePolicyReader(home, HarnessSettings.Load(home)));
        GlobTool.Register(ctx);
        GrepTool.Register(ctx);
        var agent = new FakeAgent(ctx, workspace);

        var globResult = await ExecuteTool(tools, agent, GlobTool.ToolName, new JsonObject { ["pattern"] = "**/*.txt" });
        Assert.False(globResult.IsError, TextOf(globResult));
        var globText = TextOf(globResult);
        Assert.Contains("public.txt", globText);
        Assert.Contains("Incomplete result:", globText);

        var grepResult = await ExecuteTool(tools, agent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle" });
        Assert.False(grepResult.IsError, TextOf(grepResult));
        var grepText = TextOf(grepResult);
        Assert.Contains("public.txt", grepText);
        Assert.Contains("Incomplete result:", grepText);
    }

    [Fact]
    public async Task GlobAndGrep_AuthorizeAndAuditSearchRootOnce_AndProtectUnauthorizedRoots()
    {
        var homeDir = Path.Combine(_tempDir, "root-auth-home");
        var workspace = Path.Combine(_tempDir, "root-auth-ws");
        var filePath = Path.Combine(workspace, "item.txt");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(workspace);
        await File.WriteAllTextAsync(filePath, "needle item\n", TestContext.Current.CancellationToken);

        var home = HarnessHome.Resolve(homeDir);
        File.WriteAllText(home.SettingsFile, "safety:\n  autoApprove: false\n");
        var canonicalWorkspace = CanonicalFilePath.Canonicalize(workspace);
        var canonicalFile = CanonicalFilePath.Canonicalize(filePath);
        HarnessSettings.Update(home, settings =>
        {
            settings.Safety!.Whitelist["allow-ws"] = new() { Path = canonicalWorkspace, Intent = "read" };
            settings.Safety!.Whitelist["allow-file"] = new() { Path = canonicalFile, Intent = "read" };
            return true;
        });

        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        ctx.SetOwn("harnessOptions", new HarnessOptions(home, workspace));
        _ = new SafetyPolicySource(ctx, HarnessSettings.CreatePolicyReader(home, HarnessSettings.Load(home)));
        GlobTool.Register(ctx);
        GrepTool.Register(ctx);
        var agent = new FakeAgent(ctx, workspace);

        var globAllowed = await ExecuteTool(tools, agent, GlobTool.ToolName, new JsonObject { ["pattern"] = "*.txt" });
        Assert.False(globAllowed.IsError, TextOf(globAllowed));
        var globAudits = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<SafetyDecisionAuditPayload>().ToList();
        Assert.Single(globAudits, audit => audit.Tool == GlobTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalWorkspace));
        Assert.Single(globAudits, audit => audit.Tool == GlobTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalFile));

        var grepFileAllowed = await ExecuteTool(tools, agent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle", ["path"] = filePath });
        Assert.False(grepFileAllowed.IsError, TextOf(grepFileAllowed));
        var grepFileAudits = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<SafetyDecisionAuditPayload>()
            .Where(audit => audit.Tool == GrepTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalFile))
            .ToList();
        Assert.Single(grepFileAudits);

        var grepDirAgent = new FakeAgent(ctx, workspace);
        var grepDirAllowed = await ExecuteTool(tools, grepDirAgent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle" });
        Assert.False(grepDirAllowed.IsError, TextOf(grepDirAllowed));
        var grepDirAudits = grepDirAgent.Session.SnapshotEvents().Select(e => e.Data).OfType<SafetyDecisionAuditPayload>().ToList();
        Assert.Single(grepDirAudits, audit => audit.Tool == GrepTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalWorkspace));
        Assert.Single(grepDirAudits, audit => audit.Tool == GrepTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalFile));

        HarnessSettings.Update(home, settings =>
        {
            settings.Safety!.Whitelist.Clear();
            settings.Safety!.Blacklist["deny-ws"] = new() { Path = canonicalWorkspace, Intent = "read" };
            return true;
        });

        var deniedAgent = new FakeAgent(ctx, workspace);
        var globDenied = await ExecuteTool(tools, deniedAgent, GlobTool.ToolName, new JsonObject { ["pattern"] = "*.txt" });
        Assert.True(globDenied.IsError);
        Assert.Contains("Blocked by safety.blacklist rule", TextOf(globDenied));
        Assert.Single(
            deniedAgent.Session.SnapshotEvents().Select(e => e.Data).OfType<SafetyDecisionAuditPayload>(),
            audit => audit.Tool == GlobTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalWorkspace));

        var grepDenied = await ExecuteTool(tools, deniedAgent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle" });
        Assert.True(grepDenied.IsError);
        Assert.Contains("Blocked by safety.blacklist rule", TextOf(grepDenied));
        Assert.Single(
            deniedAgent.Session.SnapshotEvents().Select(e => e.Data).OfType<SafetyDecisionAuditPayload>(),
            audit => audit.Tool == GrepTool.ToolName && audit.Path is not null && CanonicalFilePath.SameFile(audit.Path, canonicalWorkspace));
    }

    [Fact]
    public async Task GlobAndGrep_FailWithSearchFailed_WhenUnreadableRootYieldsZeroResults()
    {
        var workspace = Path.Combine(_tempDir, "ws-unreadable-root");
        var lockedRoot = Path.Combine(workspace, "empty-locked");
        Directory.CreateDirectory(lockedRoot);
        await File.WriteAllTextAsync(Path.Combine(lockedRoot, "inside.txt"), "needle\n", TestContext.Current.CancellationToken);
        LockDirectoryOrSkip(lockedRoot);

        var (_, tools, agent) = CreateFixture(workspace);

        var globError = await ExecuteTool(tools, agent, GlobTool.ToolName, new JsonObject { ["pattern"] = "*", ["path"] = lockedRoot });
        Assert.True(globError.IsError);
        var globFailure = Assert.IsType<ToolExecutionResult.Failure>(globError);
        Assert.Equal("SEARCH_FAILED", globFailure.Error.Info?.Code);

        var grepError = await ExecuteTool(tools, agent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle", ["path"] = lockedRoot });
        Assert.True(grepError.IsError);
        var grepFailure = Assert.IsType<ToolExecutionResult.Failure>(grepError);
        Assert.Equal("SEARCH_FAILED", grepFailure.Error.Info?.Code);

        // Single unreadable file as grep root also fails with SEARCH_FAILED.
        var lockedFile = Path.Combine(workspace, "root-file.txt");
        await File.WriteAllTextAsync(lockedFile, "needle\n", TestContext.Current.CancellationToken);
        LockFileOrSkip(lockedFile);
        var fileError = await ExecuteTool(tools, agent, GrepTool.ToolName, new JsonObject { ["pattern"] = "needle", ["path"] = lockedFile });
        Assert.True(fileError.IsError);
        Assert.Equal("SEARCH_FAILED", Assert.IsType<ToolExecutionResult.Failure>(fileError).Error.Info?.Code);
    }

    [Fact]
    public void IncompleteFooter_SurvivesRenderTruncationAndToolResultSpill()
    {
        const string incomplete = "Incomplete result: skipped 1 unreadable or denied path: locked (Permission denied)";
        var paths = Enumerable.Range(1, 300).Select(i => $"dir/file-{i:D4}-{new string('x', 24)}.txt").ToArray();
        var globRendered = GlobTool.RenderGlobPaths(
            new GlobResultValue(".", paths, ScannedFiles: 300, StoppedEarly: false, Incomplete: incomplete),
            new GlobToolCaps { MaxResults = 5 });
        Assert.Contains("Showing 5 of 300 paths", globRendered);
        Assert.EndsWith(incomplete, globRendered);

        var matches = Enumerable.Range(1, 300)
            .Select(i => new GrepMatchValue($"dir/file-{i:D4}.txt", i, $"line {i} {new string('y', 60)}"))
            .ToArray();
        var retained = GrepTool.RetainGrepMatches(matches, maxMatches: 5, maxLineBytes: 200);
        var grepRendered = GrepTool.FormatRetainedGrep(
            retained,
            new GrepResultValue(matches, ScannedFiles: 300, StoppedEarly: true, Incomplete: incomplete));
        Assert.Contains("Found 5 of 300 matches", grepRendered);
        Assert.EndsWith(incomplete, grepRendered);

        var spillRoot = Path.Combine(_tempDir, "spill-root");
        var ctx = new Context();
        ctx.SetOwn(DshPaths.PropName, new DshPaths(
            spillRoot,
            new Dictionary<string, string> { [DshPaths.ToolResults] = Path.Combine(spillRoot, "tool-results") }));
        var spill = new ToolResultSpill(ctx, new ToolResultSpillOptions(MaxBytes: 1024));
        var hugePayload = $"{string.Join('\n', Enumerable.Range(1, 200).Select(i => $"hit-{i:D4}.txt"))}\n\n{incomplete}";
        var spilled = spill.Spill(hugePayload, "call-partial");
        Assert.Contains("spilled to", spilled);
        Assert.Contains(incomplete, spilled);
    }

    private void LockDirectoryOrSkip(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix chmod 000 directory permissions do not block owner reads on Windows.");
            return;
        }
        File.SetUnixFileMode(directory, UnixFileMode.None);
        _lockedDirectories.Add(directory);
        try
        {
            _ = Directory.GetFileSystemEntries(directory);
            Assert.Skip("Current process privilege ignores chmod 000 on directories (for example running as root).");
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void LockFileOrSkip(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix chmod 000 file permissions do not block owner reads on Windows.");
            return;
        }
        File.SetUnixFileMode(file, UnixFileMode.None);
        _lockedFiles.Add(file);
        try
        {
            using (File.OpenRead(file)) { }
            Assert.Skip("Current process privilege ignores chmod 000 on files (for example running as root).");
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static (Context Ctx, ToolRuntime Tools, IAgent Agent) CreateFixture(string workspace)
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        GlobTool.Register(ctx);
        GrepTool.Register(ctx);
        return (ctx, tools, new FakeAgent(ctx, workspace));
    }

    [Fact]
    public void SearchDiagnostics_CapsPreviewListAndDeduplicatesByPlatformComparer()
    {
        var diagnostics = new SearchDiagnostics(_tempDir);
        for (var i = 0; i < 4200; i++)
            diagnostics.Record(Path.Combine(_tempDir, $"dir-{i}", "secret.txt"), new UnauthorizedAccessException("denied"));

        var formatted = diagnostics.FormatIncomplete();
        Assert.NotNull(formatted);
        Assert.Contains("skipped 4200 unreadable or denied paths:", formatted, StringComparison.Ordinal);
        Assert.Contains("(+4197 more)", formatted, StringComparison.Ordinal);

        var dedupDiagnostics = new SearchDiagnostics(_tempDir);
        dedupDiagnostics.Record(Path.Combine(_tempDir, "dup", "File.txt"), new UnauthorizedAccessException("denied"));
        dedupDiagnostics.Record(Path.Combine(_tempDir, "DUP", "file.txt"), new UnauthorizedAccessException("denied"));
        var dedupText = dedupDiagnostics.FormatIncomplete();
        Assert.NotNull(dedupText);
        if (OperatingSystem.IsWindows())
            Assert.StartsWith("Incomplete result: skipped 1 unreadable or denied path:", dedupText, StringComparison.Ordinal);
        else
            Assert.StartsWith("Incomplete result: skipped 2 unreadable or denied paths:", dedupText, StringComparison.Ordinal);
    }

    private static Task<ToolExecutionResult> ExecuteTool(ToolRuntime tools, IAgent agent, string name, JsonObject args)
        => tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = name,
            Arguments = JsonDocument.Parse(args.ToJsonString()).RootElement,
            Agent = agent,
            Signal = TestContext.Current.CancellationToken,
        });

    private static string TextOf(ToolExecutionResult result)
        => string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));

    private sealed class FakeAgent(Context ctx, string cwd) : IAgent
    {
        public SessionId Id => Session.Id;
        public AgentId AgentId => AgentId.Create(Id.Value);

        public Session Session { get; } = CreateTestSession(cwd);

        private static Session CreateTestSession(string cwd)
        {
            var id = SessionId.Create($"session-{Guid.NewGuid():N}");
            return Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = id,
                CreatedAt = 0,
                Cwd = cwd,
                IsSeeded = false,
            });
        }

        public ScopeKey ScopeKey { get; } = new();
        public Context Ctx { get; } = ctx;
        public AgentStatus Status => AgentStatus.Idle;
        public AgentOptions Options { get; } = new();
        public void Cancel(AgentCancelCause cause, bool keepInbox = false) { }
        public Task WhenIdle() => Task.CompletedTask;
        public void Send(UserMessage message, string target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
    }
}
