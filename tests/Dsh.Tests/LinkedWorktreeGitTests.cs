using Dsh.Agent;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Sandbox;

namespace Dsh.Tests;

public sealed class LinkedWorktreeGitTests : IDisposable
{
    private readonly string _tempDir;

    public LinkedWorktreeGitTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-wt-git-{Guid.NewGuid():N}");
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
    public void SessionStartedDirectlyInLinkedWorktree_PermitsCommonGitWrites_AndDeniesUnrelatedOutside()
    {
        var (commonGitDir, worktreeRoot) = CreateValidLinkedWorktree("repo-direct", "wt-direct");
        var worktreeAdminDir = Path.Combine(commonGitDir, "worktrees", "wt-direct");
        var unrelated = Path.Combine(_tempDir, "outside-secret.txt");
        var session = CreateSession(worktreeRoot);

        Assert.Null(SessionWorkingDirectory.OutsideRootApprovalReason(
            session,
            [
                Path.Combine(worktreeAdminDir, "COMMIT_EDITMSG"),
                Path.Combine(commonGitDir, "refs", "heads", "main"),
                Path.Combine(commonGitDir, "objects", "pack", "tmp"),
                Path.Combine(commonGitDir, "logs", "HEAD"),
                Path.Combine(commonGitDir, "packed-refs"),
                Path.Combine(commonGitDir, "HEAD"),
            ]));

        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(commonGitDir, "hooks", "pre-commit")]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(commonGitDir, "config")]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(commonGitDir, "modules", "sub", "config")]));

        var deniedReason = SessionWorkingDirectory.OutsideRootApprovalReason(session, [unrelated]);
        Assert.NotNull(deniedReason);
        Assert.Contains(SessionWorkingDirectory.OutsideRootReason, deniedReason);
    }

    [Fact]
    public void SessionStartedInLinkedWorktreeSubdirectory_PermitsCommonGitWrites()
    {
        var (commonGitDir, worktreeRoot) = CreateValidLinkedWorktree("repo-sub", "wt-sub");
        var worktreeAdminDir = Path.Combine(commonGitDir, "worktrees", "wt-sub");
        var nestedDir = Path.Combine(worktreeRoot, "src", "module");
        Directory.CreateDirectory(nestedDir);
        var session = CreateSession(nestedDir);

        Assert.Null(SessionWorkingDirectory.OutsideRootApprovalReason(
            session,
            [Path.Combine(worktreeAdminDir, "index.lock"), Path.Combine(commonGitDir, "refs", "heads", "main")]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(commonGitDir, "hooks", "post-commit")]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(commonGitDir, "config")]));
        var resolved = LinkedWorktreeGit.Resolve(nestedDir, [nestedDir]);
        Assert.NotNull(resolved);
        Assert.Equal(CanonicalFilePath.Canonicalize(commonGitDir), resolved.Value.CommonDir);
    }

    [Fact]
    public void CdIntoAndOutOfLinkedWorktree_GrantsOnlyScopedWorktree_AndDeniesUnrelatedRepoWorktree()
    {
        var startingDir = Path.Combine(_tempDir, "start");
        var elsewhereDir = Path.Combine(_tempDir, "elsewhere");
        Directory.CreateDirectory(startingDir);
        Directory.CreateDirectory(elsewhereDir);
        var commonGitDir = CreateCommonGitRepository("repo-cd");
        var insideWorktree = Path.Combine(startingDir, ".worktrees", "wt-cd");
        CreateLinkedWorktreeFiles(commonGitDir, insideWorktree, "wt-cd");
        var (unrelatedCommon, unrelatedWorktree) = CreateValidLinkedWorktree("repo-unrelated", "wt-outside");
        var commonHead = Path.Combine(commonGitDir, "HEAD");
        var insideAdminLock = Path.Combine(commonGitDir, "worktrees", "wt-cd", "index.lock");
        var commonHook = Path.Combine(commonGitDir, "hooks", "pre-commit");
        var commonConfig = Path.Combine(commonGitDir, "config");

        var session = CreateSession(startingDir);
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [commonHead]));

        // Entering a worktree nested under the session write root opens narrow git metadata writes.
        SessionWorkingDirectory.Change(session, insideWorktree);
        Assert.Null(SessionWorkingDirectory.OutsideRootApprovalReason(session, [commonHead, insideAdminLock, Path.Combine(commonGitDir, "refs", "heads", "main")]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [commonHook]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [commonConfig]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(_tempDir, "unrelated.txt")]));

        // Changing into an unrelated linked worktree outside the permission root never grants its shared .git directory.
        SessionWorkingDirectory.Change(session, unrelatedWorktree);
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(unrelatedCommon, "HEAD")]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [Path.Combine(unrelatedCommon, "refs", "heads", "main")]));

        SessionWorkingDirectory.Change(session, elsewhereDir);
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [commonHead]));
    }

    [Fact]
    public async Task AgentLoopAgentDispose_AndSessionDetach_RevokeTrackedCommonGitGrant()
    {
        var (commonGitDir, worktreeRoot) = CreateValidLinkedWorktree("repo-agent", "wt-agent");
        var commonTarget = Path.Combine(commonGitDir, "HEAD");

        var ctx = new Context();
        var sessions = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        _ = new AgentRegistry(ctx);
        var loop = new AgentLoop(ctx);

        var agent = await loop.CreateAgent(
            ctx,
            new CreateAgentOptions(Cwd: worktreeRoot),
            TestContext.Current.CancellationToken);
        try
        {
            Assert.Null(SessionWorkingDirectory.OutsideRootApprovalReason(agent.Session, [commonTarget]));
        }
        finally
        {
            ((IDisposable)agent).Dispose();
        }

        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(agent.Session, [commonTarget]));

        // Direct detach cleanup also releases grants cleanly.
        var secondSession = CreateSession(worktreeRoot);
        var scopeKey = new ScopeKey();
        SessionWorkingDirectory.TrackLinkedWorktree(secondSession, scopeKey);
        Assert.Null(SessionWorkingDirectory.OutsideRootApprovalReason(secondSession, [commonTarget]));
        sessions.Release(secondSession.Id);
        SessionWorkingDirectory.ReleaseLinkedWorktree(secondSession);
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(secondSession, [commonTarget]));
    }

    [Fact]
    public void Resolve_RejectsMalformedForgedAndContainmentViolatingMetadata()
    {
        // Normal repository with .git directory is not a linked worktree.
        var normalRepo = CreateCommonGitRepository("normal-repo");
        Assert.Null(LinkedWorktreeGit.Resolve(normalRepo));

        // Oversized .git file (> 8192 bytes).
        var oversizedCheckout = Path.Combine(_tempDir, "oversized");
        Directory.CreateDirectory(oversizedCheckout);
        File.WriteAllText(
            Path.Combine(oversizedCheckout, ".git"),
            $"gitdir: {new string('a', LinkedWorktreeGit.MaxMetadataBytes + 32)}\n");
        Assert.Null(LinkedWorktreeGit.Resolve(oversizedCheckout));

        // Asymmetric backlink (gitdir points somewhere else).
        var (commonA, wtAsymmetric) = CreateValidLinkedWorktree("repo-asym", "wt-asym");
        var wrongTarget = Path.Combine(_tempDir, "wrong.git");
        File.WriteAllText(wrongTarget, "gitdir: invalid\n");
        File.WriteAllText(Path.Combine(commonA, "worktrees", "wt-asym", "gitdir"), $"{wrongTarget}\n");
        Assert.Null(LinkedWorktreeGit.Resolve(wtAsymmetric));

        // Missing regular HEAD/objects/refs in common git dir.
        var (commonMissingHead, wtMissingHead) = CreateValidLinkedWorktree("repo-no-head", "wt-no-head");
        File.Delete(Path.Combine(commonMissingHead, "HEAD"));
        Assert.Null(LinkedWorktreeGit.Resolve(wtMissingHead));

        // Forgeable commondir under a writable grant without covering commonDir is rejected.
        var (commonForged, wtForged) = CreateValidLinkedWorktree("repo-forged", "wt-forged");
        var worktreeAdminDir = Path.Combine(commonForged, "worktrees", "wt-forged");
        Assert.NotNull(LinkedWorktreeGit.Resolve(wtForged, [wtForged]));
        Assert.Null(LinkedWorktreeGit.Resolve(wtForged, [worktreeAdminDir]));

        // When a writable grant covers the whole parent repository (like create_worktree inside Header.Cwd), it remains valid.
        var repoRoot = Path.GetDirectoryName(commonForged)!;
        var nestedWt = Path.Combine(repoRoot, ".agents", "worktrees", "wt-nested");
        CreateLinkedWorktreeFiles(commonForged, nestedWt, "wt-nested");
        Assert.NotNull(LinkedWorktreeGit.Resolve(nestedWt, [repoRoot]));

        // Containment violation: commonDir cannot live inside checkout.
        var parentCheckout = Path.Combine(_tempDir, "self-contained");
        var innerCommon = CreateCommonGitRepository(Path.Combine("self-contained", ".git-store"));
        var innerAdmin = Path.Combine(innerCommon, "worktrees", "wt-self");
        Directory.CreateDirectory(innerAdmin);
        File.WriteAllText(Path.Combine(parentCheckout, ".git"), $"gitdir: {innerAdmin}\n");
        File.WriteAllText(Path.Combine(innerAdmin, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(innerAdmin, "gitdir"), $"{Path.Combine(parentCheckout, ".git")}\n");
        Assert.Null(LinkedWorktreeGit.Resolve(parentCheckout));
    }

    [Fact]
    public void Resolve_RejectsSymlinkedGitAndCommonMetadata()
    {
        var (commonGit, worktreeRoot) = CreateValidLinkedWorktree("repo-symlink", "wt-sym");
        var realTarget = Path.Combine(worktreeRoot, "real-git-pointer");
        File.WriteAllText(realTarget, File.ReadAllText(Path.Combine(worktreeRoot, ".git")));
        var symWorktree = Path.Combine(_tempDir, "sym-checkout");
        Directory.CreateDirectory(symWorktree);

        var dotGitLink = Path.Combine(symWorktree, ".git");
        TryCreateSymbolicLink(dotGitLink, realTarget);
        File.WriteAllText(Path.Combine(commonGit, "worktrees", "wt-sym", "gitdir"), $"{dotGitLink}\n");
        Assert.Null(LinkedWorktreeGit.Resolve(symWorktree));

        // Symlinked HEAD inside commonDir is rejected too.
        var (commonSymHead, wtSymHead) = CreateValidLinkedWorktree("repo-sym-head", "wt-sym-head");
        var targetHead = Path.Combine(_tempDir, "external-head");
        File.WriteAllText(targetHead, "ref: refs/heads/main\n");
        var headPath = Path.Combine(commonSymHead, "HEAD");
        File.Delete(headPath);
        TryCreateSymbolicLink(headPath, targetHead);
        Assert.Null(LinkedWorktreeGit.Resolve(wtSymHead));
    }

    [Fact]
    public void SubprocessSandboxOptions_GrantsReadOnlyCommonDirOrNarrowWritableSubdirsOnNonWindows()
    {
        var (commonGitDir, worktreeRoot) = CreateValidLinkedWorktree("repo-sandbox", "wt-sandbox");
        File.WriteAllText(Path.Combine(commonGitDir, "config"), "[core]\n\tbare = false\n");
        Directory.CreateDirectory(Path.Combine(commonGitDir, "hooks"));
        File.WriteAllText(Path.Combine(commonGitDir, "hooks", "pre-commit"), "#!/bin/sh\nexit 0\n");

        var scratch = Path.Combine(_tempDir, "scratch");
        Directory.CreateDirectory(scratch);
        var executable = OperatingSystem.IsWindows() ? Environment.ProcessPath! : "/bin/sh";
        var spec = new SubprocessSpawnSpec
        {
            Argv = [executable, "-c", "true"],
            Cwd = worktreeRoot,
        };

        var canonicalCommon = CanonicalFilePath.Canonicalize(commonGitDir);
        var canonicalGitDir = CanonicalFilePath.Canonicalize(Path.Combine(commonGitDir, "worktrees", "wt-sandbox"));
        var canonicalObjects = CanonicalFilePath.Canonicalize(Path.Combine(commonGitDir, "objects"));
        var canonicalRefs = CanonicalFilePath.Canonicalize(Path.Combine(commonGitDir, "refs"));
        var canonicalHead = CanonicalFilePath.Canonicalize(Path.Combine(commonGitDir, "HEAD"));
        var canonicalConfig = CanonicalFilePath.Canonicalize(Path.Combine(commonGitDir, "config"));
        var canonicalHooks = CanonicalFilePath.Canonicalize(Path.Combine(commonGitDir, "hooks"));

        var writable = SubprocessSandboxOptions.Create(spec, executable, scratch, allowRead: true, allowWrite: true, allowNetwork: false);
        var readOnly = SubprocessSandboxOptions.Create(spec, executable, scratch, allowRead: true, allowWrite: false, allowNetwork: false);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(canonicalCommon, writable.WritablePaths, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(canonicalGitDir, writable.WritablePaths, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(canonicalCommon, readOnly.ReadOnlyPaths, StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            // Writable sandboxes grant only worktree admin, objects, and refs while keeping HEAD/config read-only and hooks ungranted.
            Assert.DoesNotContain(canonicalCommon, writable.WritablePaths, StringComparer.Ordinal);
            Assert.DoesNotContain(canonicalHooks, writable.WritablePaths, StringComparer.Ordinal);
            Assert.DoesNotContain(canonicalConfig, writable.WritablePaths, StringComparer.Ordinal);
            Assert.Contains(canonicalGitDir, writable.WritablePaths, StringComparer.Ordinal);
            Assert.Contains(canonicalObjects, writable.WritablePaths, StringComparer.Ordinal);
            Assert.Contains(canonicalRefs, writable.WritablePaths, StringComparer.Ordinal);
            Assert.Contains(canonicalHead, writable.ReadOnlyPaths, StringComparer.Ordinal);
            Assert.Contains(canonicalConfig, writable.ReadOnlyPaths, StringComparer.Ordinal);

            // Read-only sandboxes expose the common git directory only through ReadOnlyPaths.
            Assert.DoesNotContain(canonicalCommon, readOnly.WritablePaths, StringComparer.Ordinal);
            Assert.DoesNotContain(canonicalGitDir, readOnly.WritablePaths, StringComparer.Ordinal);
            Assert.Contains(canonicalCommon, readOnly.ReadOnlyPaths, StringComparer.Ordinal);
        }

        // If commondir lies inside an AdditionalWritablePath or temporaryDirectory, it is not escalated outside it.
        var forgedSpec = new SubprocessSpawnSpec
        {
            Argv = [executable, "-c", "true"],
            Cwd = worktreeRoot,
            AdditionalWritablePaths = [Path.Combine(commonGitDir, "worktrees", "wt-sandbox")],
        };
        var forgedOptions = SubprocessSandboxOptions.Create(forgedSpec, executable, scratch, allowRead: true, allowWrite: true, allowNetwork: false);
        Assert.DoesNotContain(canonicalCommon, forgedOptions.WritablePaths);
        Assert.DoesNotContain(canonicalObjects, forgedOptions.WritablePaths);
        Assert.DoesNotContain(canonicalCommon, forgedOptions.ReadOnlyPaths);
    }

    [Fact]
    public void SymlinkedHeaderCwdAndWorktreeRoot_PermitsScopedGitWrites_WhenBothCanonicalizeToSameCheckout()
    {
        var realBase = Directory.CreateDirectory(Path.Combine(_tempDir, "real-base")).FullName;
        var commonGitDir = CreateCommonGitRepository(Path.Combine("real-base", "repo-sym-root"));
        var realWorktreeRoot = Path.Combine(realBase, "wt-sym-root");
        CreateLinkedWorktreeFiles(commonGitDir, realWorktreeRoot, "wt-sym-root");

        var symlinkParent = Path.Combine(_tempDir, "var-alias");
        TryCreateSymbolicLink(symlinkParent, realBase, isDirectory: true);
        var symlinkedCwd = Path.Combine(symlinkParent, "wt-sym-root");

        var session = CreateSession(symlinkedCwd);
        var adminLock = Path.Combine(commonGitDir, "worktrees", "wt-sym-root", "index.lock");
        var headFile = Path.Combine(commonGitDir, "HEAD");
        var hooksFile = Path.Combine(commonGitDir, "hooks", "pre-commit");

        Assert.Null(SessionWorkingDirectory.OutsideRootApprovalReason(session, [adminLock, headFile]));
        Assert.NotNull(SessionWorkingDirectory.OutsideRootApprovalReason(session, [hooksFile]));
    }

    private Session CreateSession(string cwd)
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

    private string CreateCommonGitRepository(string relativeRepoName)
    {
        var repoRoot = Path.Combine(_tempDir, relativeRepoName);
        var commonGit = Path.Combine(repoRoot, ".git");
        Directory.CreateDirectory(Path.Combine(commonGit, "objects"));
        Directory.CreateDirectory(Path.Combine(commonGit, "refs"));
        Directory.CreateDirectory(Path.Combine(commonGit, "worktrees"));
        File.WriteAllText(Path.Combine(commonGit, "HEAD"), "ref: refs/heads/main\n");
        return commonGit;
    }

    private (string CommonGitDir, string WorktreeRoot) CreateValidLinkedWorktree(string repoName, string worktreeName)
    {
        var commonGit = CreateCommonGitRepository(repoName);
        var worktreeRoot = Path.Combine(_tempDir, $"{worktreeName}-checkout");
        CreateLinkedWorktreeFiles(commonGit, worktreeRoot, worktreeName);
        return (commonGit, worktreeRoot);
    }

    private static void CreateLinkedWorktreeFiles(string commonGitDir, string worktreeRoot, string worktreeName)
    {
        Directory.CreateDirectory(worktreeRoot);
        var adminDir = Path.Combine(commonGitDir, "worktrees", worktreeName);
        Directory.CreateDirectory(adminDir);
        var dotGit = Path.Combine(worktreeRoot, ".git");
        File.WriteAllText(dotGit, $"gitdir: {adminDir}\n");
        File.WriteAllText(Path.Combine(adminDir, "commondir"), "../..\n");
        File.WriteAllText(Path.Combine(adminDir, "gitdir"), $"{dotGit}\n");
    }

    private static void TryCreateSymbolicLink(string linkPath, string targetPath, bool isDirectory = false)
    {
        try
        {
            if (isDirectory)
                Directory.CreateSymbolicLink(linkPath, targetPath);
            else
                File.CreateSymbolicLink(linkPath, targetPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (OperatingSystem.IsWindows())
                Assert.Skip($"Symbolic links require elevated privilege on Windows: {error.Message}");
            throw;
        }
    }
}
