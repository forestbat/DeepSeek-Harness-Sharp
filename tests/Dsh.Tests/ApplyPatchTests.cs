using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Safety;
using Dsh.Tools;

namespace Dsh.Tests;

public sealed class ApplyPatchTests : IDisposable
{
    private readonly string _tempDir;

    public ApplyPatchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-apply-patch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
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
    public void PatchParser_ParsesHeredocEnvelopeAndAllHunkKinds()
    {
        const string patch = """
            <<'EOF'
            *** Begin Patch
            *** Add File: created.txt
            +hello
            +world
            *** Update File: old.txt
            *** Move to: renamed.txt
            @@ class Demo
             keep
            -remove
            +added
            *** End of File
            *** Delete File: obsolete.txt
            *** End Patch
            EOF
            """;

        var hunks = PatchParser.Parse(patch);
        Assert.Equal(3, hunks.Count);

        var add = Assert.IsType<PatchAddFile>(hunks[0]);
        Assert.Equal("created.txt", add.Path);
        Assert.Equal("hello\nworld\n", add.Contents);

        var update = Assert.IsType<PatchUpdateFile>(hunks[1]);
        Assert.Equal("old.txt", update.Path);
        Assert.Equal("renamed.txt", update.MovePath);
        var chunk = Assert.Single(update.Chunks);
        Assert.Equal("class Demo", chunk.ChangeContext);
        Assert.True(chunk.IsEndOfFile);

        var delete = Assert.IsType<PatchDeleteFile>(hunks[2]);
        Assert.Equal("obsolete.txt", delete.Path);
    }

    [Fact]
    public void PatchParser_RejectsEnvironmentIdAndMalformedEnvelopes()
    {
        const string withEnv = """
            *** Begin Patch
            *** Environment ID: local-box
            *** Add File: a.txt
            +x
            *** End Patch
            """;
        var envError = Assert.Throws<HarnessException>(() => PatchParser.Parse(withEnv));
        Assert.Equal("PATCH_INVALID", envError.Code);

        var emptyError = Assert.Throws<HarnessException>(() => PatchParser.Parse("*** Begin Patch\n*** End Patch"));
        Assert.Equal("PATCH_EMPTY", emptyError.Code);
    }

    [Fact]
    public void PatchApplier_SupportsFourPassFuzzyMatching_EofTailAnchor_AndSentinelRetry()
    {
        // Pass 1 exact wins over earlier fuzzy indentation match; pass 4 matches Unicode punctuation; EOF tail anchors to end.
        const string original = "  target()\nexact\n  call(\u201Chello\u201D \u2014 world)\ndup\nkeep\ndup\n";
        var chunks = new[]
        {
            new PatchUpdateChunk(null, ["exact", "call(\"hello\" - world)"], ["exact", "replaced()"], IsEndOfFile: false),
            new PatchUpdateChunk(null, ["dup"], ["tail-dup"], IsEndOfFile: true),
        };
        var updated = PatchApplier.Apply(original, chunks, "sample.txt");
        Assert.Equal("  target()\nexact\nreplaced()\ndup\nkeep\ntail-dup\n", updated);

        // Sentinel retry matches trailing blank sentinel at EOF when original has no final newline.
        const string noTrailingNewline = "alpha\nbeta";
        var sentinelChunk = new[]
        {
            new PatchUpdateChunk(null, ["beta", ""], ["BETA", ""], IsEndOfFile: true),
        };
        Assert.Equal("alpha\nBETA", PatchApplier.Apply(noTrailingNewline, sentinelChunk, "no-eol.txt"));
    }

    [Fact]
    public async Task Execute_AppliesAddUpdateMoveDelete_RecordsChanges_AndProducesDiffMeta()
    {
        var workspace = Path.Combine(_tempDir, "ws-e2e");
        Directory.CreateDirectory(workspace);
        var updatePath = Path.Combine(workspace, "mod.txt");
        var moveOldPath = Path.Combine(workspace, "before.txt");
        var deletePath = Path.Combine(workspace, "gone.txt");
        await File.WriteAllTextAsync(updatePath, "one\ntwo\nthree\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(moveOldPath, "alpha\nbeta\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(deletePath, "obsolete\nline\n", TestContext.Current.CancellationToken);

        var (_, tools, agent) = CreateFixture(workspace);
        const string input = """
            *** Begin Patch
            *** Add File: added/new.txt
            +first
            +second
            *** Update File: mod.txt
            @@
             one
            -two
            +TWO
             three
            *** Update File: before.txt
            *** Move to: moved/after.txt
            @@
             alpha
            -beta
            +BETA
            *** Delete File: gone.txt
            *** End Patch
            """;

        var result = await ExecutePatch(tools, agent, input);
        Assert.False(result.IsError, TextOf(result));

        var text = TextOf(result);
        Assert.Contains("A added/new.txt", text);
        Assert.Contains("M mod.txt", text);
        Assert.Contains("M before.txt -> moved/after.txt", text);
        Assert.Contains("D gone.txt", text);

        Assert.Equal("first\nsecond\n", await File.ReadAllTextAsync(Path.Combine(workspace, "added", "new.txt"), TestContext.Current.CancellationToken));
        Assert.Equal("one\nTWO\nthree\n", await File.ReadAllTextAsync(updatePath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(moveOldPath));
        Assert.Equal("alpha\nBETA\n", await File.ReadAllTextAsync(Path.Combine(workspace, "moved", "after.txt"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(deletePath));

        var changedPaths = agent.Session.SnapshotEvents()
            .Select(e => e.Data)
            .OfType<FileChangedPayload>()
            .Select(p => p.Path)
            .ToArray();
        Assert.Contains(Path.Combine(workspace, "added", "new.txt"), changedPaths);
        Assert.Contains(updatePath, changedPaths);
        Assert.Contains(moveOldPath, changedPaths);
        Assert.Contains(Path.Combine(workspace, "moved", "after.txt"), changedPaths);
        Assert.Contains(deletePath, changedPaths);

        // Structured diff presentation metadata covers updates and deletes.
        Assert.NotNull(result.Meta);
        var card = DiffCardExtractor.TryExtract(ApplyPatchTool.ToolName, JsonSerializer.Serialize(new { input }), result.Meta, text);
        Assert.NotNull(card);
        Assert.Equal("meta", card.Source);
        Assert.Contains(card.Lines, l => l.Kind == DiffLineKind.Add && l.Text == "TWO");
        Assert.Contains(card.Lines, l => l.Kind == DiffLineKind.Delete && l.Text == "obsolete");
    }

    [Fact]
    public async Task Execute_AbortsWholePatchInPreflightWithZeroWrites_OnBadContextOrSameTarget()
    {
        var workspace = Path.Combine(_tempDir, "ws-preflight");
        Directory.CreateDirectory(workspace);
        var existing = Path.Combine(workspace, "keep.txt");
        await File.WriteAllTextAsync(existing, "hello\n", TestContext.Current.CancellationToken);

        var (_, tools, agent) = CreateFixture(workspace);
        const string badPatch = """
            *** Begin Patch
            *** Add File: should-not-exist.txt
            +created
            *** Update File: keep.txt
            @@
            -missing line
            +never
            *** End Patch
            """;

        var failed = await ExecutePatch(tools, agent, badPatch);
        Assert.True(failed.IsError);
        Assert.Equal("PATCH_CONTEXT_NOT_FOUND", Assert.IsType<ToolExecutionResult.Failure>(failed).Error.Info?.Code);
        Assert.False(File.Exists(Path.Combine(workspace, "should-not-exist.txt")));
        Assert.Equal("hello\n", await File.ReadAllTextAsync(existing, TestContext.Current.CancellationToken));

        const string selfMovePatch = """
            *** Begin Patch
            *** Add File: untouched.txt
            +created
            *** Update File: keep.txt
            *** Move to: ./keep.txt
            @@
            -hello
            +world
            *** End Patch
            """;
        var sameTargetFailed = await ExecutePatch(tools, agent, selfMovePatch);
        Assert.True(sameTargetFailed.IsError);
        Assert.Equal("FS_SAME_TARGET", Assert.IsType<ToolExecutionResult.Failure>(sameTargetFailed).Error.Info?.Code);
        Assert.False(File.Exists(Path.Combine(workspace, "untouched.txt")));
        Assert.Equal("hello\n", await File.ReadAllTextAsync(existing, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AddFile_ExistingTarget_Throws()
    {
        var workspace = Path.Combine(_tempDir, "ws-add-exists");
        Directory.CreateDirectory(workspace);
        var existing = Path.Combine(workspace, "existing.txt");
        await File.WriteAllTextAsync(existing, "original\n", TestContext.Current.CancellationToken);

        var (_, tools, agent) = CreateFixture(workspace);
        var overwritePatch = """
            *** Begin Patch
            *** Add File: companion.txt
            +should not be created
            *** Add File: existing.txt
            +overwritten
            *** End Patch
            """;

        var result = await ExecutePatch(tools, agent, overwritePatch);
        Assert.True(result.IsError);
        Assert.Equal("PATCH_INVALID", Assert.IsType<ToolExecutionResult.Failure>(result).Error.Info?.Code);
        Assert.Equal("original\n", await File.ReadAllTextAsync(existing, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(workspace, "companion.txt")));

        // Duplicate Add File for the same new path within one patch is also rejected in preflight.
        const string duplicateAddPatch = """
            *** Begin Patch
            *** Add File: dup.txt
            +first
            *** Add File: dup.txt
            +second
            *** End Patch
            """;
        var duplicateResult = await ExecutePatch(tools, agent, duplicateAddPatch);
        Assert.True(duplicateResult.IsError);
        Assert.Equal("PATCH_INVALID", Assert.IsType<ToolExecutionResult.Failure>(duplicateResult).Error.Info?.Code);
        Assert.False(File.Exists(Path.Combine(workspace, "dup.txt")));
    }

    [Fact]
    public async Task Execute_BoundsDiffMeta_ForLargeFilesAndDeletes()
    {
        var workspace = Path.Combine(_tempDir, "ws-bounded-meta");
        Directory.CreateDirectory(workspace);
        var middleFile = Path.Combine(workspace, "large-edit.txt");
        var hugeDeleteFile = Path.Combine(workspace, "large-delete.txt");

        var lines = Enumerable.Range(1, 4000).Select(i => $"line-{i:D4}-{new string('a', 40)}").ToArray();
        await File.WriteAllTextAsync(middleFile, $"{string.Join('\n', lines)}\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(hugeDeleteFile, new string('z', 200_000), TestContext.Current.CancellationToken);

        var (_, tools, agent) = CreateFixture(workspace);
        var patch = $"""
            *** Begin Patch
            *** Update File: large-edit.txt
            @@
             {lines[1999]}
            -{lines[2000]}
            +line-2001-UPDATED
             {lines[2001]}
            *** Delete File: large-delete.txt
            *** End Patch
            """;

        var result = await ExecutePatch(tools, agent, patch);
        Assert.False(result.IsError, TextOf(result));
        Assert.NotNull(result.Meta);
        var metaJson = result.Meta.Value.GetRawText();
        Assert.True(metaJson.Length <= ToolResultSpillOptions.DefaultMaxBytes, $"Expected bounded Meta <= {ToolResultSpillOptions.DefaultMaxBytes}, got {metaJson.Length}");

        var card = DiffCardExtractor.TryExtract(ApplyPatchTool.ToolName, JsonSerializer.Serialize(new { input = patch }), result.Meta, TextOf(result));
        Assert.NotNull(card);
        Assert.Equal("meta", card.Source);
        Assert.Contains(card.Lines, l => l.Kind == DiffLineKind.Delete && l.Text == lines[2000]);
        Assert.Contains(card.Lines, l => l.Kind == DiffLineKind.Add && l.Text == "line-2001-UPDATED");
        Assert.Contains(card.Lines, l => l.Kind == DiffLineKind.Delete && l.Text.Contains("chars truncated", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_RejectsSymlinkSourceAndTarget()
    {
        var workspace = Path.Combine(_tempDir, "ws-sym");
        Directory.CreateDirectory(workspace);
        var realFile = Path.Combine(workspace, "real.txt");
        await File.WriteAllTextAsync(realFile, "line1\n", TestContext.Current.CancellationToken);
        var symPath = Path.Combine(workspace, "link.txt");
        TryCreateSymbolicLink(symPath, realFile);

        var (_, tools, agent) = CreateFixture(workspace);

        const string deleteSymlinkPatch = """
            *** Begin Patch
            *** Delete File: link.txt
            *** End Patch
            """;
        var deleteResult = await ExecutePatch(tools, agent, deleteSymlinkPatch);
        Assert.True(deleteResult.IsError);
        Assert.Equal("PATCH_SYMLINK_SOURCE", Assert.IsType<ToolExecutionResult.Failure>(deleteResult).Error.Info?.Code);
        Assert.True(File.Exists(realFile));

        const string updateSymlinkPatch = """
            *** Begin Patch
            *** Update File: link.txt
            @@
            -line1
            +changed
            *** End Patch
            """;
        var updateResult = await ExecutePatch(tools, agent, updateSymlinkPatch);
        Assert.True(updateResult.IsError);
        Assert.Equal("PATCH_SYMLINK_SOURCE", Assert.IsType<ToolExecutionResult.Failure>(updateResult).Error.Info?.Code);
        Assert.Equal("line1\n", await File.ReadAllTextAsync(realFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Execute_GatesOutsideRootTargets_AndReportsPartialSequentialCommit()
    {
        var homeDir = Path.Combine(_tempDir, "gate-home");
        var workspace = Path.Combine(_tempDir, "gate-ws");
        var outsideDir = Path.Combine(_tempDir, "gate-outside");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outsideDir);

        var insideFile = Path.Combine(workspace, "inside.txt");
        var blockedFile = Path.Combine(workspace, "blocked.txt");
        var skippedFile = Path.Combine(workspace, "skipped.txt");
        var outsideFile = Path.Combine(outsideDir, "escaped.txt");
        await File.WriteAllTextAsync(insideFile, "a\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(blockedFile, "b\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(skippedFile, "c\n", TestContext.Current.CancellationToken);

        var home = HarnessHome.Resolve(homeDir);
        File.WriteAllText(home.SettingsFile, "safety:\n  autoApprove: false\n");
        HarnessSettings.Update(home, settings =>
        {
            settings.Safety!.Blacklist["deny-write-blocked"] = new() { Path = blockedFile, Intent = "write" };
            return true;
        });

        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        ctx.SetOwn("harnessOptions", new HarnessOptions(home, workspace));
        _ = new SafetyPolicySource(ctx, HarnessSettings.CreatePolicyReader(home, HarnessSettings.Load(home)));
        _ = ApprovalService.Register(ctx);
        ApplyPatchTool.Register(ctx);
        var agent = new FakeAgent(ctx, workspace);
        agent.Session.Append(new TurnStartPayload(1));

        // Outside-root target (even when mixed with an inside-root file) asks via WriteRootGate and writes nothing when denied.
        var outsidePatch = $"""
            *** Begin Patch
            *** Add File: inside-new.txt
            +x
            *** Add File: {outsideFile}
            +outside
            *** End Patch
            """;
        using (ApprovalAnswerers.DenyAll(ctx))
        {
            var denied = await ExecutePatch(tools, agent, outsidePatch);
            Assert.True(denied.IsError);
            Assert.False(File.Exists(Path.Combine(workspace, "inside-new.txt")));
            Assert.False(File.Exists(outsideFile));
            var asked = Assert.Single(agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ApprovalAskedPayload>());
            Assert.Contains(SessionWorkingDirectory.OutsideRootReason, asked.Reason);
        }

        // After approval, outside-root patch proceeds.
        using (ApprovalAnswerers.AutoApprove(ctx))
        {
            var allowed = await ExecutePatch(tools, agent, outsidePatch);
            Assert.False(allowed.IsError, TextOf(allowed));
            Assert.True(File.Exists(outsideFile));
        }

        // Partial commit: hunk 1 succeeds, hunk 2 fails write safety blacklist, hunk 3 is skipped and reported.
        const string partialPatch = """
            *** Begin Patch
            *** Update File: inside.txt
            @@
            -a
            +A
            *** Update File: blocked.txt
            @@
            -b
            +B
            *** Update File: skipped.txt
            @@
            -c
            +C
            *** End Patch
            """;
        ToolExecutionResult partialResult;
        using (ApprovalAnswerers.AutoApprove(ctx))
            partialResult = await ExecutePatch(tools, agent, partialPatch);
        Assert.False(partialResult.IsError);
        var partialText = TextOf(partialResult);
        Assert.Contains("M inside.txt", partialText);
        Assert.Contains("Stopped at blocked.txt:", partialText);
        Assert.Contains("Skipped: skipped.txt", partialText);
        Assert.Equal("A\n", await File.ReadAllTextAsync(insideFile, TestContext.Current.CancellationToken));
        Assert.Equal("b\n", await File.ReadAllTextAsync(blockedFile, TestContext.Current.CancellationToken));
        Assert.Equal("c\n", await File.ReadAllTextAsync(skippedFile, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Execute_BoundsMetaAndCommittedValuesByUtf8JsonBytes_ForCjkAndHtmlEscapes()
    {
        var workspace = Path.Combine(_tempDir, "ws-cjk-bytes");
        Directory.CreateDirectory(workspace);

        var cjkLine = string.Concat(Enumerable.Repeat("中文泛型<T>&>测试", 25));
        var patchBuilder = new StringBuilder();
        patchBuilder.AppendLine("*** Begin Patch");
        for (var fileIndex = 0; fileIndex < 4; fileIndex++)
        {
            var fileName = $"unicode-{fileIndex}.txt";
            var lines = Enumerable.Range(1, 260).Select(line => $"{line:D3}:{cjkLine}").ToArray();
            await File.WriteAllTextAsync(Path.Combine(workspace, fileName), $"{string.Join('\n', lines)}\n", TestContext.Current.CancellationToken);
            patchBuilder.AppendLine($"*** Update File: {fileName}");
            patchBuilder.AppendLine("@@");
            patchBuilder.AppendLine($" 120:{cjkLine}");
            patchBuilder.AppendLine($"-121:{cjkLine}");
            patchBuilder.AppendLine($"+121:更新<R>&>{cjkLine}");
            patchBuilder.AppendLine($" 122:{cjkLine}");
        }
        var hugeCjkDelete = string.Concat(Enumerable.Repeat("删除文档<Node>&值", 1800));
        await File.WriteAllTextAsync(Path.Combine(workspace, "huge-cjk-delete.txt"), hugeCjkDelete, TestContext.Current.CancellationToken);
        patchBuilder.AppendLine("*** Delete File: huge-cjk-delete.txt");
        patchBuilder.AppendLine("*** End Patch");

        var (_, tools, agent) = CreateFixture(workspace);
        var result = await ExecutePatch(tools, agent, patchBuilder.ToString());
        Assert.False(result.IsError, TextOf(result));
        Assert.NotNull(result.Meta);

        var metaUtf8Bytes = Encoding.UTF8.GetByteCount(result.Meta.Value.GetRawText());
        Assert.True(metaUtf8Bytes <= ToolResultSpillOptions.DefaultMaxBytes,
            $"Expected Meta UTF-8 byte count <= {ToolResultSpillOptions.DefaultMaxBytes}, got {metaUtf8Bytes}");

        var value = Assert.IsType<ToolExecutionResult.Success>(result).Value;
        Assert.NotEqual(JsonValueKind.Undefined, value.ValueKind);
        var valueUtf8Bytes = Encoding.UTF8.GetByteCount(value.GetRawText());
        Assert.True(valueUtf8Bytes <= ToolResultSpillOptions.DefaultMaxBytes,
            $"Expected Value UTF-8 byte count <= {ToolResultSpillOptions.DefaultMaxBytes}, got {valueUtf8Bytes}");
    }

    [Fact]
    public async Task Preflight_RejectsOversizedUpdateFile_AndDeletesLargeFileWithoutFullRead()
    {
        var workspace = Path.Combine(_tempDir, "ws-preflight-bounds");
        Directory.CreateDirectory(workspace);

        var oversizedUpdate = Path.Combine(workspace, "too-big.txt");
        await using (var stream = File.Create(oversizedUpdate))
            stream.SetLength(9 * 1024 * 1024);

        var (_, tools, agent) = CreateFixture(workspace);
        const string updateTooBigPatch = """
            *** Begin Patch
            *** Update File: too-big.txt
            @@
            -missing
            +replacement
            *** End Patch
            """;
        var updateResult = await ExecutePatch(tools, agent, updateTooBigPatch);
        Assert.True(updateResult.IsError);
        Assert.Equal("PATCH_TOO_LARGE", Assert.IsType<ToolExecutionResult.Failure>(updateResult).Error.Info?.Code);

        var hugeDelete = Path.Combine(workspace, "huge-sparse-delete.txt");
        await using (var stream = File.Create(hugeDelete))
        {
            await stream.WriteAsync("HEAD_MARKER\n"u8.ToArray(), TestContext.Current.CancellationToken);
            stream.Seek(9 * 1024 * 1024, SeekOrigin.Begin);
            await stream.WriteAsync("\nTAIL_MARKER\n"u8.ToArray(), TestContext.Current.CancellationToken);
        }
        const string deleteHugePatch = """
            *** Begin Patch
            *** Delete File: huge-sparse-delete.txt
            *** End Patch
            """;
        var deleteResult = await ExecutePatch(tools, agent, deleteHugePatch);
        Assert.False(deleteResult.IsError, TextOf(deleteResult));
        Assert.False(File.Exists(hugeDelete));
        Assert.NotNull(deleteResult.Meta);
        var metaBytes = Encoding.UTF8.GetByteCount(deleteResult.Meta.Value.GetRawText());
        Assert.True(metaBytes <= ToolResultSpillOptions.DefaultMaxBytes);
    }

    private static (Context Ctx, ToolRuntime Tools, IAgent Agent) CreateFixture(string workspace)
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        ApplyPatchTool.Register(ctx);
        return (ctx, tools, new FakeAgent(ctx, workspace));
    }

    private static Task<ToolExecutionResult> ExecutePatch(ToolRuntime tools, IAgent agent, string input)
        => tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = ApplyPatchTool.ToolName,
            Arguments = JsonDocument.Parse(new JsonObject { ["input"] = input }.ToJsonString()).RootElement,
            Agent = agent,
            Signal = TestContext.Current.CancellationToken,
        });

    private static string TextOf(ToolExecutionResult result)
        => string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));

    private static void TryCreateSymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (OperatingSystem.IsWindows())
                Assert.Skip($"Symbolic links require elevated privilege on Windows: {error.Message}");
            throw;
        }
    }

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
