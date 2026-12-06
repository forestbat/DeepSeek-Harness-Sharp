using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using Dsh.Runtime;

namespace Dsh.RemoteHost.Share;

/** Enforces Space capability, root/symlink confinement, permission rules, and child environment scrubbing. */
public sealed class HostShareGuard
{
    private const int MaxLinkHops = 40;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly PermissionRules DefaultRules = new() { AutoApprove = true };
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly HostShareStore? _store;
    private readonly Func<HostShareStore>? _storeAccessor;
    private readonly Func<PermissionRules>? _rulesProvider;

    public HostShareGuard(HostShareStore store, Func<PermissionRules>? rulesProvider = null)
    {
        _store = store;
        _rulesProvider = rulesProvider;
    }

    public HostShareGuard(Func<HostShareStore> storeAccessor, Func<PermissionRules>? rulesProvider = null)
    {
        _storeAccessor = storeAccessor;
        _rulesProvider = rulesProvider;
    }

    private HostShareStore CurrentStore => _storeAccessor?.Invoke() ?? _store!;
    private PermissionRules CurrentRules() => _rulesProvider?.Invoke() ?? DefaultRules;

    /** Verifies active Space membership and required capability flags for an incoming peer operation. */
    public HostShareMember AuthorizeCapability(HostShareSpace space, HostShareMember fallbackMember, HostShareCapabilities required)
    {
        var active = CurrentStore.GetAuthorizedMember(space.SpaceId, fallbackMember.NodeId)
            ?? throw new UnauthorizedAccessException($"Peer {fallbackMember.NodeId} is no longer authorized in space {space.SpaceId}.");
        if ((active.Capabilities & required) != required)
            throw new UnauthorizedAccessException($"Peer {active.NodeId} lacks required capability {required} in space {space.SpaceId}.");
        return active;
    }

    /** Resolves and confines a filesystem path strictly inside the peer's authorized exposed roots. */
    public string ResolvePath(HostShareMember member, string path, string intent, bool followLastSymlink = true, bool demandOrdinaryFile = false)
    {
        if (member.ExposedRoots.Count == 0)
            throw new UnauthorizedAccessException($"Peer {member.NodeId} has no exposed filesystem roots in this space.");
        var canonicalRoots = member.ExposedRoots.Select(CanonicalizeRoot).ToArray();
        var expanded = ExpandPath(path, canonicalRoots[0]);
        CanonicalFilePath.DemandFilePath(expanded);

        var resolved = followLastSymlink ? CanonicalFilePath.Canonicalize(expanded) : ResolveEntryPath(expanded);
        if (!IsAllowedInRoots(resolved, canonicalRoots))
            throw new UnauthorizedAccessException($"Path lies outside exposed roots for peer {member.NodeId}: {path}");

        if (demandOrdinaryFile)
            FilePathAccess.DemandOrdinaryFile(resolved, allowMissing: intent == "write");
        else if (!OperatingSystem.IsWindows())
            DemandOrdinaryAncestor(resolved);

        AuthorizeFilePermission(resolved, intent, canonicalRoots[0]);
        return resolved;
    }

    /** Resolves and authorizes an optional working directory and command line against PermissionRules. */
    public string AuthorizeCommand(HostShareMember member, string commandLine, string? workingDirectory)
    {
        string resolvedCwd;
        if (member.ExposedRoots.Count > 0)
        {
            resolvedCwd = string.IsNullOrWhiteSpace(workingDirectory)
                ? CanonicalizeRoot(member.ExposedRoots[0])
                : ResolvePath(member, workingDirectory, "read", followLastSymlink: true, demandOrdinaryFile: false);
            if (!Directory.Exists(resolvedCwd))
                throw new DirectoryNotFoundException($"Working directory does not exist: {resolvedCwd}");
        }
        else
        {
            resolvedCwd = string.IsNullOrWhiteSpace(workingDirectory)
                ? Directory.GetCurrentDirectory()
                : throw new UnauthorizedAccessException($"Peer {member.NodeId} has no exposed filesystem roots for working directory {workingDirectory}.");
        }

        var rules = CurrentRules();
        var args = JsonSerializer.SerializeToElement(new HostShareCommandPermissionArgs(commandLine), HostShareServiceJsonContext.Default.HostShareCommandPermissionArgs);
        EvaluateTools(
            rules,
            [
                ("host_share_exec", ShellDialect.Posix),
                ("bash", ShellDialect.Posix),
                (OperatingSystem.IsWindows() ? "powershell" : "bash", OperatingSystem.IsWindows() ? ShellDialect.PowerShell : ShellDialect.Posix),
            ],
            args,
            resolvedCwd,
            resolvedCwd,
            "spawn");
        return resolvedCwd;
    }

    /** Verifies whether an already resolved path lies inside the peer's exposed roots. */
    public static bool IsWithinExposedRoots(HostShareMember member, string resolvedPath)
    {
        if (member.ExposedRoots.Count == 0) return false;
        var roots = member.ExposedRoots.Select(CanonicalizeRoot).ToArray();
        return IsAllowedInRoots(resolvedPath, roots);
    }

    /** Clears sensitive host variables from ProcessStartInfo and filters untrusted overrides. */
    public static void ScrubProcessStartInfo(ProcessStartInfo startInfo, IReadOnlyDictionary<string, string?>? requestedEnv = null)
    {
        foreach (var key in startInfo.Environment.Keys.OfType<string>().Where(IsSensitiveEnvVariable).ToArray())
            startInfo.Environment.Remove(key);
        if (requestedEnv is null) return;
        foreach (var (key, value) in requestedEnv)
        {
            if (string.IsNullOrWhiteSpace(key) || IsSensitiveEnvVariable(key)) continue;
            if (value is null) startInfo.Environment.Remove(key);
            else startInfo.Environment[key] = value;
        }
    }

    /** Builds a PTY environment override dictionary clearing all sensitive inherited variables. */
    public static IReadOnlyDictionary<string, string?> BuildScrubbedPtyEnvironment(IReadOnlyDictionary<string, string?>? requestedEnv = null)
    {
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor",
            ["PAGER"] = "cat",
            ["GIT_PAGER"] = "cat",
        };
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && IsSensitiveEnvVariable(name))
                overrides[name] = null;
        }
        if (requestedEnv is not null)
        {
            foreach (var (key, value) in requestedEnv)
            {
                if (string.IsNullOrWhiteSpace(key) || IsSensitiveEnvVariable(key)) continue;
                overrides[key] = value;
            }
        }
        return overrides;
    }

    /** Returns true for host runtime, MSBuild/dotnet, and credential environment variable names. */
    public static bool IsSensitiveEnvVariable(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var upper = name.ToUpperInvariant();
        return upper.StartsWith("DSH_", StringComparison.Ordinal)
            || upper.StartsWith("MSBUILD_", StringComparison.Ordinal)
            || upper.StartsWith("DOTNET_", StringComparison.Ordinal)
            || upper.Contains("KEY", StringComparison.Ordinal)
            || upper.Contains("TOKEN", StringComparison.Ordinal)
            || upper.Contains("SECRET", StringComparison.Ordinal)
            || upper.Contains("PASSWORD", StringComparison.Ordinal);
    }

    private void AuthorizeFilePermission(string resolvedPath, string intent, string workingDirectory)
    {
        var rules = CurrentRules();
        var args = JsonSerializer.SerializeToElement(new HostSharePathPermissionArgs(resolvedPath), HostShareServiceJsonContext.Default.HostSharePathPermissionArgs);
        EvaluateTools(
            rules,
            [("host_share_files", null), (intent == "read" ? "read" : "write", null)],
            args,
            workingDirectory,
            resolvedPath,
            intent);
    }

    private static void EvaluateTools(
        PermissionRules rules,
        IReadOnlyList<(string Tool, ShellDialect? Dialect)> candidates,
        JsonElement args,
        string workingDirectory,
        string resolvedPath,
        string intent)
    {
        var anyAllowed = rules.AutoApprove || rules.Whitelist.Count == 0;
        foreach (var (tool, dialect) in candidates)
        {
            var input = new PermissionInput(tool, args, workingDirectory, resolvedPath, intent, dialect, PathIsCanonical: true);
            var decision = PermissionEngine.Decide(rules, input, static path => CanonicalFilePath.Canonicalize(path));
            if (decision.Decision == "deny")
                throw new UnauthorizedAccessException($"Blocked by permission blacklist rule \"{decision.Match!.RuleId}\".");
            if (decision.Decision == "allow")
                anyAllowed = true;
        }
        if (!anyAllowed)
            throw new UnauthorizedAccessException("Operation is not permitted by configured permission whitelist rules.");
    }

    private static string CanonicalizeRoot(string root)
    {
        var expanded = ExpandPath(root, Environment.CurrentDirectory);
        CanonicalFilePath.DemandFilePath(expanded);
        return CanonicalFilePath.Canonicalize(expanded);
    }

    private static string ExpandPath(string path, string baseDirectory)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0 || trimmed == "~") return Home;
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(Home, trimmed[2..]);
        return Path.IsPathRooted(trimmed) ? Path.GetFullPath(trimmed) : Path.GetFullPath(trimmed, baseDirectory);
    }

    private static string ResolveEntryPath(string expanded)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(expanded);
        var parent = Path.GetDirectoryName(trimmed);
        if (parent is null) return CanonicalFilePath.Canonicalize(trimmed);
        var name = Path.GetFileName(trimmed);
        var entry = Path.Combine(CanonicalFilePath.Canonicalize(parent), name);
        return OperatingSystem.IsWindows() ? entry.ToUpperInvariant() : entry;
    }

    private static bool IsAllowedInRoots(string resolvedPath, IReadOnlyList<string> canonicalRoots)
    {
        var candidate = TrimTrailingSeparator(resolvedPath);
        foreach (var root in canonicalRoots)
        {
            var trimmedRoot = TrimTrailingSeparator(root);
            if (string.Equals(candidate, trimmedRoot, PathComparison)) return true;
            if (candidate.StartsWith($"{trimmedRoot}{Path.DirectorySeparatorChar}", PathComparison)) return true;
            if (Path.GetPathRoot(trimmedRoot) == trimmedRoot && candidate.StartsWith(trimmedRoot, PathComparison)) return true;
        }
        return false;
    }

    private static string TrimTrailingSeparator(string path)
        => Path.GetPathRoot(path) == path ? path : Path.TrimEndingDirectorySeparator(path);

    private static void DemandOrdinaryAncestor(string resolvedPath)
    {
        var probe = File.Exists(resolvedPath) || Directory.Exists(resolvedPath)
            ? resolvedPath
            : Path.GetDirectoryName(resolvedPath);
        for (var hops = 0; probe is not null && hops < MaxLinkHops && !Directory.Exists(probe) && !File.Exists(probe); hops++)
            probe = Path.GetDirectoryName(probe);
        if (probe is not null)
            LinuxMountTable.DemandOrdinaryPath(probe);
    }
}
