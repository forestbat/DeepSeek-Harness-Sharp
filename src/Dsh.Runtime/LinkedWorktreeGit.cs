using System.Text;

namespace Dsh.Runtime;

/** Verified paths of a Git linked worktree checkout and its shared repository git directory. */
public readonly record struct LinkedWorktreePaths(string CheckoutRoot, string GitDir, string CommonDir);

/** Resolves and validates Git linked worktree metadata directories without trusting writable grants. */
public static class LinkedWorktreeGit
{
    public const int MaxMetadataBytes = 8192;
    private const string GitDirectoryName = ".git";
    private const string GitDirPrefix = "gitdir:";
    private const string WorktreesSegment = "worktrees";

    public static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool IsWithin(string root, string path)
    {
        var normalizedRoot = NormalizePath(root);
        var normalizedPath = NormalizePath(path);
        if (normalizedRoot is null || normalizedPath is null)
            return false;
        var relative = Path.GetRelativePath(normalizedRoot, normalizedPath);
        return relative == "."
            || !(Path.IsPathRooted(relative)
                || relative == ".."
                || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    /** Resolves verified linked worktree paths for directory (or an ancestor checkout), returning null on invalid or forgeable links. */
    public static LinkedWorktreePaths? Resolve(string? directory, IReadOnlyList<string>? writableGrants = null)
    {
        var checkout = FindCheckoutRoot(directory);
        if (checkout is null)
            return null;
        var dotGit = Path.Combine(checkout, GitDirectoryName);
        if (!IsRegularNonLinkFile(dotGit))
            return null;
        var rawGitDir = ReadGitDirPointer(dotGit);
        if (rawGitDir is null)
            return null;
        return ValidateLinkedWorktree(checkout, dotGit, rawGitDir, writableGrants);
    }

    private static LinkedWorktreePaths? ValidateLinkedWorktree(
        string checkout,
        string dotGit,
        string rawGitDir,
        IReadOnlyList<string>? writableGrants)
    {
        var gitDirCandidate = ResolvePath(rawGitDir, checkout);
        if (gitDirCandidate is null || !Directory.Exists(gitDirCandidate) || IsReparsePoint(gitDirCandidate))
            return null;
        var gitDir = CanonicalFilePath.Canonicalize(gitDirCandidate);
        var commonFromStructure = CommonDirFromWorktreeAdminDir(gitDir);
        if (commonFromStructure is null)
            return null;

        var commondirFile = Path.Combine(gitDir, "commondir");
        var backlinkFile = Path.Combine(gitDir, "gitdir");
        if (!IsRegularNonLinkFile(commondirFile) || !IsRegularNonLinkFile(backlinkFile))
            return null;

        var commonDir = ResolveVerifiedCommonDir(gitDir, commondirFile, commonFromStructure);
        if (commonDir is null || !HasValidBacklink(gitDir, backlinkFile, dotGit))
            return null;

        var canonicalCheckout = CanonicalFilePath.Canonicalize(checkout);
        if (IsWithin(commonDir, canonicalCheckout) || IsWithin(canonicalCheckout, commonDir))
            return null;
        if (!HasRegularRepositoryLayout(commonDir))
            return null;
        if (IsForgeableUnderGrants(commondirFile, gitDir, commonDir, writableGrants))
            return null;
        return new LinkedWorktreePaths(canonicalCheckout, gitDir, commonDir);
    }

    private static string? FindCheckoutRoot(string? directory)
    {
        var current = NormalizePath(directory);
        if (current is null || !Directory.Exists(current))
            return null;
        while (current is not null)
        {
            var dotGit = Path.Combine(current, GitDirectoryName);
            if (Directory.Exists(dotGit))
                return null;
            if (File.Exists(dotGit) || IsReparsePoint(dotGit))
                return current;
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    private static string? CommonDirFromWorktreeAdminDir(string gitDir)
    {
        var worktreeName = Path.GetFileName(gitDir);
        if (string.IsNullOrEmpty(worktreeName) || worktreeName is "." or "..")
            return null;
        var worktreesDir = Path.GetDirectoryName(gitDir);
        if (worktreesDir is null
            || !string.Equals(Path.GetFileName(worktreesDir), WorktreesSegment, StringComparison.Ordinal)
            || IsReparsePoint(worktreesDir))
            return null;
        var common = Path.GetDirectoryName(worktreesDir);
        if (common is null || !Directory.Exists(common) || IsReparsePoint(common))
            return null;
        return CanonicalFilePath.Canonicalize(common);
    }

    private static string? ResolveVerifiedCommonDir(string gitDir, string commondirFile, string expectedCommon)
    {
        var rawCommon = ReadSinglePathLine(commondirFile);
        var resolved = rawCommon is null ? null : ResolvePath(rawCommon, gitDir);
        if (resolved is null || !Directory.Exists(resolved) || IsReparsePoint(resolved))
            return null;
        var canonicalCommon = CanonicalFilePath.Canonicalize(resolved);
        return string.Equals(canonicalCommon, expectedCommon, PathComparison) ? canonicalCommon : null;
    }

    private static bool HasValidBacklink(string gitDir, string backlinkFile, string dotGit)
    {
        var rawBacklink = ReadSinglePathLine(backlinkFile);
        var resolved = rawBacklink is null ? null : ResolvePath(rawBacklink, gitDir);
        if (resolved is null || !File.Exists(resolved) || IsReparsePoint(resolved))
            return false;
        return string.Equals(
            CanonicalFilePath.Canonicalize(resolved),
            CanonicalFilePath.Canonicalize(dotGit),
            PathComparison);
    }

    private static bool HasRegularRepositoryLayout(string commonDir)
        => IsRegularNonLinkFile(Path.Combine(commonDir, "HEAD"))
            && IsRegularNonLinkDirectory(Path.Combine(commonDir, "objects"))
            && IsRegularNonLinkDirectory(Path.Combine(commonDir, "refs"));

    private static bool IsForgeableUnderGrants(
        string commondirFile,
        string gitDir,
        string commonDir,
        IReadOnlyList<string>? writableGrants)
    {
        if (writableGrants is null || writableGrants.Count == 0)
            return false;
        var canonicalGrants = new List<string>(writableGrants.Count);
        foreach (var grant in writableGrants)
        {
            if (string.IsNullOrWhiteSpace(grant))
                continue;
            try
            {
                canonicalGrants.Add(CanonicalFilePath.Canonicalize(grant));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        var commondirWritable = canonicalGrants.Any(grant => IsWithin(grant, commondirFile) || IsWithin(grant, gitDir));
        return commondirWritable && !canonicalGrants.Any(grant => IsWithin(grant, commonDir));
    }

    private static string? ReadGitDirPointer(string dotGitPath)
    {
        var line = ReadSinglePathLine(dotGitPath);
        if (line is null || !line.StartsWith(GitDirPrefix, StringComparison.Ordinal))
            return null;
        var value = line[GitDirPrefix.Length..].Trim();
        return value.Length > 0 ? value : null;
    }

    private static string? ReadSinglePathLine(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxMetadataBytes + 1];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                    break;
                totalRead += read;
            }
            if (totalRead == 0 || totalRead > MaxMetadataBytes)
                return null;
            var text = Encoding.UTF8.GetString(buffer, 0, totalRead).TrimStart('\uFEFF').TrimEnd('\r', '\n');
            if (text.Length == 0 || text.Contains('\0') || text.Contains('\n') || text.Contains('\r'))
                return null;
            return text;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsRegularNonLinkFile(string path)
        => File.Exists(path) && !Directory.Exists(path) && !IsReparsePoint(path);

    private static bool IsRegularNonLinkDirectory(string path)
        => Directory.Exists(path) && !IsReparsePoint(path);

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.LinkTarget is not null
                || ((info.Attributes != (FileAttributes)(-1)) && (info.Attributes & FileAttributes.ReparsePoint) != 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? ResolvePath(string raw, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0'))
            return null;
        try
        {
            var combined = Path.IsPathRooted(raw) ? raw : Path.GetFullPath(raw, baseDirectory);
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
