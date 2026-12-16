using System.Runtime.CompilerServices;
using Dsh.GitInspect;
using Dsh.Runtime;

namespace Dsh.Core;

/** A logged change of the session's effective working directory; the header cwd is never rewritten. */
public sealed record WorkingDirectoryChangedPayload(string Cwd) : SessionEventPayload
{
    public override string Type => SessionEventTypes.WorkingDirectoryChange;
}

/**
 * Session working directory and write permission root.
 * The effective directory (Session.WorkingDirectory) is the base for relative paths and the default directory of newly started processes.
 * The header cwd is the write permission root and does not follow directory changes.
 * Verified linked worktree common git directories are granted dynamically only while the session targets that worktree.
 */
public static class SessionWorkingDirectory
{
    public const string OutsideRootReason = "目标路径在权限根之外";

    private static readonly ConditionalWeakTable<Session, WorktreeGrantState> WorktreeGrants = new();

    private enum GrantMode
    {
        Unregistered,
        Tracked,
        Released,
    }

    private sealed class WorktreeGrantState
    {
        public readonly object Sync = new();
        public readonly HashSet<object> Scopes = [];
        public GrantMode Mode = GrantMode.Unregistered;
        public bool Hooked;
        public string? ResolvedForCwd;
        public string? CommonDir;
        public Action<Session, SessionEvent>? Handler;
    }

    /** Resolves requested against the current directory, requires an existing directory and logs the change. */
    public static string Change(Session session, string requested)
    {
        var current = session.WorkingDirectory ?? Environment.CurrentDirectory;
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested, current));
        if (!Directory.Exists(target))
            throw new DirectoryNotFoundException($"not an existing directory: {target}");
        if (!string.Equals(target, session.WorkingDirectory, StringComparison.Ordinal))
            session.Append(new WorkingDirectoryChangedPayload(target));
        return target;
    }

    public static bool IsWithin(string root, string path)
        => CanonicalFilePath.IsWithin(root, path);

    /** Tracks linked-worktree git common dir grants for the lifetime of an agent or scope on session. */
    public static void TrackLinkedWorktree(Session session, object scopeKey)
    {
        var state = WorktreeGrants.GetOrCreateValue(session);
        lock (state.Sync)
        {
            state.Mode = GrantMode.Tracked;
            state.Scopes.Add(scopeKey);
            EnsureHookedLocked(session, state);
            RefreshLocked(session, state, session.WorkingDirectory);
        }
    }

    /** Releases a scope's linked-worktree registration and revokes active grants once all scopes detach. */
    public static void UntrackLinkedWorktree(Session session, object scopeKey)
    {
        if (!WorktreeGrants.TryGetValue(session, out var state))
            return;
        lock (state.Sync)
        {
            state.Scopes.Remove(scopeKey);
            if (state.Scopes.Count > 0)
                return;
            ClearGrantLocked(session, state, GrantMode.Released);
        }
    }

    /** Revokes all tracked linked-worktree grants when a session detaches from the store. */
    public static void ReleaseLinkedWorktree(Session session)
    {
        if (!WorktreeGrants.TryGetValue(session, out var state))
            return;
        lock (state.Sync)
        {
            state.Scopes.Clear();
            ClearGrantLocked(session, state, GrantMode.Released);
        }
    }

    /** Returns any currently granted linked-worktree common git directory for session. */
    public static IReadOnlyList<string> LinkedWorktreeWritableRoots(Session session)
        => ActiveCommonDir(session) is { } commonDir ? [commonDir] : [];

    /** Approval reason naming the first target outside the write permission root; null when every target is inside or the session has no root. */
    public static string? OutsideRootApprovalReason(Session session, IEnumerable<string> targets)
    {
        if (session.Header.Cwd is not { } root)
            return null;
        var commonDir = ActiveCommonDir(session);
        var outside = targets.FirstOrDefault(target => !IsPermittedTarget(root, commonDir, target));
        return outside is null ? null : $"{OutsideRootReason}：{outside}（权限根：{root}）";
    }

    private static bool IsPermittedTarget(string root, string? commonDir, string target)
    {
        if (IsWithin(root, target))
            return true;
        if (commonDir is null)
            return false;
        return CanonicalFilePath.IsWithin(commonDir, CanonicalFilePath.Canonicalize(target));
    }

    private static string? ActiveCommonDir(Session session)
    {
        if (session.Header.Cwd is null)
            return null;
        var state = WorktreeGrants.GetOrCreateValue(session);
        lock (state.Sync)
        {
            if (state.Mode == GrantMode.Released)
                return null;
            EnsureHookedLocked(session, state);
            var currentCwd = session.WorkingDirectory;
            if (!string.Equals(state.ResolvedForCwd, currentCwd, CanonicalFilePath.PathComparison))
                RefreshLocked(session, state, currentCwd);
            return state.CommonDir;
        }
    }

    private static void EnsureHookedLocked(Session session, WorktreeGrantState state)
    {
        if (state.Hooked)
            return;
        state.Handler ??= (sender, sessionEvent) =>
        {
            if (sessionEvent.Data is not WorkingDirectoryChangedPayload change)
                return;
            lock (state.Sync)
            {
                if (state.Mode == GrantMode.Released)
                    return;
                RefreshLocked(sender, state, change.Cwd);
            }
        };
        session.Appended += state.Handler;
        state.Hooked = true;
    }

    private static void ClearGrantLocked(Session session, WorktreeGrantState state, GrantMode nextMode)
    {
        state.Mode = nextMode;
        state.CommonDir = null;
        state.ResolvedForCwd = null;
        if (state.Hooked && state.Handler is not null)
        {
            session.Appended -= state.Handler;
            state.Hooked = false;
        }
    }

    private static void RefreshLocked(Session session, WorktreeGrantState state, string? directory)
    {
        state.ResolvedForCwd = directory;
        if (session.Header.Cwd is not { } root)
        {
            state.CommonDir = null;
            return;
        }
        state.CommonDir = LinkedWorktreeGit.Resolve(directory, [root])?.CommonDir;
    }
}
