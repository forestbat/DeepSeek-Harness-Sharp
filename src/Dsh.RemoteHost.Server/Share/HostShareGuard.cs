using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.RemoteHost.Share;

public readonly record struct HostShareAccessRequest(
    HostShareCapabilities RequiredCapability = HostShareCapabilities.None,
    string? Path = null,
    string? SecondaryPath = null,
    string Intent = "read",
    bool FollowLastSymlink = true,
    bool DemandOrdinaryFile = false,
    string? CommandLine = null,
    bool OwnerOnly = false,
    string? PtyId = null,
    string? SessionCwd = null,
    HostAction Action = HostAction.HostRead)
{
    public static HostShareAccessRequest OwnerRequired => new(OwnerOnly: true, Action: HostAction.Admin);
}

public sealed record HostShareAccessGrant(
    bool IsScoped,
    HostShareMember? Member,
    HostPathPolicy? ScopedPathPolicy,
    string? ResolvedPath,
    string? ResolvedSecondaryPath)
{
    public static HostShareAccessGrant Unscoped { get; } = new(false, null, null, null, null);
}

/** Per-connection authorization scope binding one RemoteHostServer connection to a HostShare lease. */
internal sealed class HostShareConnectionScope(HostShareRuntime runtime, HostShareGuard guard, HostShareAuthorizedLease authorized)
{
    private sealed record CachedScopePolicy(string[] RawRoots, string[] CanonicalRoots, HostPathPolicy Policy);

    private readonly ConcurrentDictionary<string, byte> _ptyIds = new(StringComparer.Ordinal);
    private readonly Lock _policyGate = new();
    private CachedScopePolicy? _cachedPolicy;

    public HostShareSpace Space => authorized.Space;
    public string PeerNodeId => authorized.Member.NodeId;
    public HostShareLease Lease => authorized.Lease;

    public HostShareAccessGrant Authorize(in HostShareAccessRequest access)
    {
        if (authorized.Lease.Token.IsCancellationRequested)
            throw new UnauthorizedAccessException("HostShare access lease was revoked or expired.");
        if (access.PtyId is { } ptyId && !_ptyIds.ContainsKey(ptyId))
            throw new UnauthorizedAccessException($"Peer {PeerNodeId} cannot access PTY {ptyId} outside its HostShare lease.");
        var active = guard.AuthorizeCapability(authorized.Space, authorized.Member, access.RequiredCapability);
        if (access.OwnerOnly || access.Action is HostAction.Admin or HostAction.MutateSession)
            throw new UnauthorizedAccessException("HostShare scoped connections cannot perform host-owner operations.");
        if (access.RequiredCapability == HostShareCapabilities.Agent && access.Action == HostAction.HostRead)
            throw new UnauthorizedAccessException("Scoped Agent operations must declare an explicit agent HostAction.");
        if (access.SessionCwd is { } sessionCwd && !IsPathAllowed(active, sessionCwd))
            throw new UnauthorizedAccessException($"Session workspace lies outside exposed roots for peer {PeerNodeId}.");

        string? resolvedPath = null;
        string? resolvedSecondaryPath = null;
        CachedScopePolicy? cachedPolicy;
        try
        {
            if (access.CommandLine is { } cmd)
                resolvedPath = guard.AuthorizeCommand(active, cmd, access.Path);
            else if (access.Path is { } path)
                resolvedPath = guard.ResolvePath(active, path, access.Intent, access.FollowLastSymlink, access.DemandOrdinaryFile);
            if (access.SecondaryPath is { } second)
                resolvedSecondaryPath = guard.ResolvePath(active, second, access.Intent, access.FollowLastSymlink, demandOrdinaryFile: false);
            cachedPolicy = ScopePolicyFor(active.ExposedRoots);
        }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException or (IOException and not DirectoryNotFoundException))
        {
            throw new UnauthorizedAccessException($"Path access rejected for peer {PeerNodeId}: {error.Message}", error);
        }

        runtime.Store.TouchPeer(PeerNodeId);
        return new(true, active, cachedPolicy?.Policy, resolvedPath, resolvedSecondaryPath);
    }

    public bool IsPathAllowed(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var active = guard.AuthorizeCapability(authorized.Space, authorized.Member, HostShareCapabilities.None);
            return IsPathAllowed(active, path);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsPathAllowed(HostShareMember active, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            if (ScopePolicyFor(active.ExposedRoots) is not { CanonicalRoots.Length: > 0 } cached)
                return false;
            var resolved = CanonicalFilePath.Canonicalize(HostPathPolicy.Expand(path));
            return HostShareGuard.IsAllowedInRoots(resolved, cached.CanonicalRoots);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or ArgumentException or PathTooLongException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    public HostShareCapabilities TryGetCurrentCapabilities()
    {
        if (authorized.Lease.Token.IsCancellationRequested)
            return HostShareCapabilities.None;
        try
        {
            return guard.AuthorizeCapability(authorized.Space, authorized.Member, HostShareCapabilities.None).Capabilities;
        }
        catch (UnauthorizedAccessException)
        {
            return HostShareCapabilities.None;
        }
    }

    public void TrackPty(string ptyId) => _ptyIds[ptyId] = 0;
    public IReadOnlyList<string> TrackedPtyIds() => [.. _ptyIds.Keys];

    private CachedScopePolicy? ScopePolicyFor(IReadOnlyList<string> exposedRoots)
    {
        if (exposedRoots.Count == 0)
            return null;
        lock (_policyGate)
        {
            if (_cachedPolicy is { } current && current.RawRoots.SequenceEqual(exposedRoots, StringComparer.Ordinal))
                return current;
        }
        var raw = exposedRoots.ToArray();
        var canonicalRoots = raw.Select(HostShareGuard.CanonicalizeRoot).ToArray();
        var created = new CachedScopePolicy(raw, canonicalRoots, new HostPathPolicy(canonicalRoots, static () => []));
        lock (_policyGate)
            _cachedPolicy = created;
        return created;
    }
}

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
        var primaryRoot = ExpandPath(member.ExposedRoots[0], Environment.CurrentDirectory);
        var expanded = ExpandPath(path, primaryRoot);
        CanonicalFilePath.DemandFilePath(expanded);

        var canonical = followLastSymlink ? CanonicalFilePath.Canonicalize(expanded) : ResolveEntryPath(expanded);
        if (!IsAllowedInRoots(canonical, canonicalRoots))
            throw new UnauthorizedAccessException($"Path lies outside exposed roots for peer {member.NodeId}: {path}");

        if (demandOrdinaryFile)
            FilePathAccess.DemandOrdinaryFile(canonical, allowMissing: intent == "write");
        else if (OperatingSystem.IsLinux())
            DemandOrdinaryAncestor(canonical);

        AuthorizeFilePermission(canonical, intent, canonicalRoots[0]);
        return OperatingSystem.IsWindows() ? ResolvePreservingCaseOnWindows(expanded, followLastSymlink) : canonical;
    }

    /** Resolves and authorizes an optional working directory and command line against PermissionRules. */
    public string AuthorizeCommand(HostShareMember member, string commandLine, string? workingDirectory)
    {
        string resolvedCwd;
        if (member.ExposedRoots.Count > 0)
        {
            resolvedCwd = ResolvePath(
                member,
                string.IsNullOrWhiteSpace(workingDirectory) ? member.ExposedRoots[0] : workingDirectory,
                "read",
                followLastSymlink: true,
                demandOrdinaryFile: false);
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
        var args = JsonSerializer.SerializeToElement(new HostShareCommandPermissionArgs(commandLine), HostShareJsonContext.Default.HostShareCommandPermissionArgs);
        EvaluateTools(
            rules,
            [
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
        var args = JsonSerializer.SerializeToElement(new HostSharePathPermissionArgs(resolvedPath), HostShareJsonContext.Default.HostSharePathPermissionArgs);
        EvaluateTools(
            rules,
            [(intent == "read" ? "read" : "write", null)],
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

    internal static string CanonicalizeRoot(string root)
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

    internal static bool IsAllowedInRoots(string resolvedPath, IReadOnlyList<string> canonicalRoots)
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

    /** Probes the nearest existing ancestor via LinuxMountTable (Linux-only; Darwin struct statfs exceeds its 256-byte buffer). */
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

    private static string ResolvePreservingCaseOnWindows(string expanded, bool followLastSymlink)
    {
        var current = Path.GetFullPath(NormalizeWindowsNamespace(expanded));
        for (var hops = 0; hops <= MaxLinkHops; hops++)
        {
            var root = Path.GetPathRoot(current) ?? "";
            var parts = current[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var walked = root;
            string? redirected = null;
            for (var index = 0; index < parts.Length; index++)
            {
                walked = Path.Combine(walked, parts[index]);
                if (!followLastSymlink && index == parts.Length - 1) continue;
                FileSystemInfo entry = Directory.Exists(walked) ? new DirectoryInfo(walked) : new FileInfo(walked);
                if (entry.LinkTarget is not { } link) continue;
                if (hops == MaxLinkHops) throw new IOException("The file path exceeds the symbolic-link resolution limit.");
                var target = Path.GetFullPath(link, Path.GetDirectoryName(walked)!);
                var remaining = index + 1 < parts.Length ? Path.Combine(parts[(index + 1)..]) : "";
                redirected = remaining.Length > 0 ? Path.Combine(target, remaining) : target;
                break;
            }
            if (redirected is null) return current;
            current = Path.GetFullPath(NormalizeWindowsNamespace(redirected));
        }
        throw new IOException("The file path exceeds the symbolic-link resolution limit.");
    }

    private static string NormalizeWindowsNamespace(string path)
    {
        const string extendedPrefix = @"\\?\", uncPrefix = @"\\?\UNC\";
        if (path.Length < extendedPrefix.Length
            || path[0] is not ('\\' or '/') || path[1] is not ('\\' or '/')
            || path[2] != '?' || path[3] is not ('\\' or '/'))
            return path;
        if (path.StartsWith("//?/", StringComparison.Ordinal))
            path = path.Replace('/', '\\');
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
            return $@"\\{path.AsSpan(uncPrefix.Length)}";
        if (path.Length >= extendedPrefix.Length + 3 && char.IsAsciiLetter(path[extendedPrefix.Length]) && path[extendedPrefix.Length + 1] == ':' && path[extendedPrefix.Length + 2] == '\\')
            return path[extendedPrefix.Length..];
        return path;
    }
}
