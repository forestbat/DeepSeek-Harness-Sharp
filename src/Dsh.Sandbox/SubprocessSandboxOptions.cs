using Dsh.GitInspect;
using Dsh.Runtime;
using Dsh.Transport;

namespace Dsh.Sandbox;

/// <summary>Builds child process options only for launchers that explicitly request an OS sandbox.</summary>
public static class SubprocessSandboxOptions
{
    private static readonly string[] CommonGitWritableSubdirs = ["objects", "refs", "logs"];
    private static readonly string[] CommonGitWritableFiles = ["packed-refs"];
    private static readonly string[] CommonGitReadOnlyMetadata = ["HEAD", "config", "description", "shallow", "info"];

    public static SandboxProcessOptions Create(SubprocessSpawnSpec spec, string executable, string temporaryDirectory,
        bool allowRead, bool allowWrite, bool allowNetwork, string? deniedWritePath = null)
    {
        if (!allowRead && allowWrite)
            throw new NotSupportedException("scripts.permissions read=false/write=true cannot be enforced by this filesystem backend; use mediated write tools instead.");
        var home = Path.Combine(temporaryDirectory, "home");
        OwnerOnlyFiles.EnsureDirectory(home);
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "SystemRoot", "WINDIR", "PATHEXT", "ProgramFiles", "ProgramData" })
            if (System.Environment.GetEnvironmentVariable(name) is { } value)
                environment[name] = value;
        if (spec.Env is not null)
            foreach (var (name, value) in spec.Env)
            {
                if (SandboxEnvironment.IsLoaderInjection(name, overridingRuntime: true))
                    throw new InvalidOperationException("Sandboxed process environment cannot override runtime loader configuration.");
                environment[name] = value;
            }
        // Child-only technical paths do not alter the operator's environment.
        foreach (var name in SandboxEnvironment.PrivateDirectoryNames)
            // Windows redirects LOCALAPPDATA to the AppContainer profile created by CreateAppContainerProfile;
            // overriding it with a private directory leaves the redirected Packages folder and its Temp absent.
            if (name != "XDG_STATE_HOME" && !(OperatingSystem.IsWindows() && name == "LOCALAPPDATA"))
                environment[name] = name is "TMPDIR" or "TMP" or "TEMP" ? temporaryDirectory : home;
        environment["DOTNET_CLI_HOME"] = home;
        // Sandboxed AppContainers cannot read the user registry entries that first-run telemetry probes.
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        environment["DOTNET_NOLOGO"] = "1";
        environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        if (SandboxRuntimePaths.DotnetRootForExecutable(executable) is { } frameworkRoot)
        {
            environment["DOTNET_ROOT"] = frameworkRoot;
            environment["PATH"] = environment.TryGetValue("PATH", out var currentPath) && !string.IsNullOrEmpty(currentPath)
                ? frameworkRoot + Path.PathSeparator + currentPath : frameworkRoot;
        }
        var runtimePaths = new HashSet<string>(SandboxRuntimePaths.ForExecutable(executable),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!OperatingSystem.IsWindows())
            foreach (var path in new[] { "/etc/ssl/certs", "/usr/share/ca-certificates", "/etc/ld.so.cache", "/etc/resolv.conf", "/etc/hosts", "/etc/nsswitch.conf" })
                if (Directory.Exists(path) || File.Exists(path))
                    runtimePaths.Add(path);
        var baseWritable = BuildBaseWritablePaths(spec, temporaryDirectory, allowWrite);
        var worktree = allowRead && !OperatingSystem.IsWindows()
            ? LinkedWorktreeGit.Resolve(spec.Cwd, baseWritable)
            : null;
        var writablePaths = BuildWritablePaths(baseWritable, worktree, allowWrite, deniedWritePath);
        var readOnlyPaths = BuildReadOnlyPaths(spec, worktree, writablePaths, allowRead, allowWrite);
        return new SandboxProcessOptions
        {
            Executable = executable,
            Arguments = spec.Argv.Skip(1).ToArray(),
            WorkingDirectory = spec.Cwd,
            GuestOnlyWorkingDirectory = !allowRead && !allowWrite,
            RuntimePaths = runtimePaths.ToArray(),
            ReadOnlyPaths = readOnlyPaths,
            WritablePaths = writablePaths,
            DeniedWritePaths = deniedWritePath is null ? [] : [deniedWritePath],
            AllowNetwork = allowNetwork,
            AllowChildProcesses = true,
            Environment = environment,
        };
    }

    private static List<string> BuildBaseWritablePaths(
        SubprocessSpawnSpec spec,
        string temporaryDirectory,
        bool allowWrite)
    {
        var paths = new List<string>();
        if (allowWrite)
            paths.Add(spec.Cwd);
        paths.Add(temporaryDirectory);
        paths.AddRange(spec.AdditionalWritablePaths);
        return paths;
    }

    private static string[] BuildWritablePaths(
        List<string> baseWritable,
        LinkedWorktreePaths? worktree,
        bool allowWrite,
        string? deniedWritePath)
    {
        var paths = new List<string>(baseWritable);
        if (allowWrite && worktree is { GitDir: var gitDir, CommonDir: var commonDir })
        {
            var deniedCanonical = string.IsNullOrWhiteSpace(deniedWritePath)
                ? null
                : CanonicalFilePath.Canonicalize(deniedWritePath);
            TryAddWritableTarget(paths, gitDir, isDirectory: true, deniedCanonical);
            foreach (var subdir in CommonGitWritableSubdirs)
                TryAddWritableTarget(paths, Path.Combine(commonDir, subdir), isDirectory: true, deniedCanonical);
            foreach (var file in CommonGitWritableFiles)
                TryAddWritableTarget(paths, Path.Combine(commonDir, file), isDirectory: false, deniedCanonical);
        }
        return [.. paths.Distinct(CanonicalFilePath.PathComparer)];
    }

    private static string[] BuildReadOnlyPaths(
        SubprocessSpawnSpec spec,
        LinkedWorktreePaths? worktree,
        string[] writablePaths,
        bool allowRead,
        bool allowWrite)
    {
        var paths = new List<string>();
        if (allowRead && !allowWrite)
            paths.Add(spec.Cwd);
        paths.AddRange(spec.AdditionalReadOnlyPaths);
        if (worktree is { CommonDir: var commonDir })
        {
            var writableCanonical = writablePaths
                .Select(static path => CanonicalFilePath.Canonicalize(path))
                .ToArray();
            if (!allowWrite)
            {
                if (!OverlapsAny(writableCanonical, commonDir))
                    paths.Add(commonDir);
            }
            else
            {
                foreach (var entry in CommonGitReadOnlyMetadata)
                {
                    var candidate = Path.Combine(commonDir, entry);
                    if ((File.Exists(candidate) || Directory.Exists(candidate))
                        && !FilePathAccess.IsReparsePoint(candidate)
                        && !OverlapsAny(writableCanonical, candidate))
                    {
                        paths.Add(CanonicalFilePath.Canonicalize(candidate));
                    }
                }
            }
        }
        return [.. paths.Distinct(CanonicalFilePath.PathComparer)];
    }

    private static void TryAddWritableTarget(
        List<string> paths,
        string candidate,
        bool isDirectory,
        string? deniedCanonical)
    {
        var exists = isDirectory ? Directory.Exists(candidate) : File.Exists(candidate);
        if (!exists || FilePathAccess.IsReparsePoint(candidate))
            return;
        var canonical = CanonicalFilePath.Canonicalize(candidate);
        if (deniedCanonical is not null && Overlaps(deniedCanonical, canonical))
            return;
        paths.Add(canonical);
    }

    private static bool OverlapsAny(string[] grants, string candidate)
    {
        var canonical = CanonicalFilePath.Canonicalize(candidate);
        foreach (var grant in grants)
        {
            if (Overlaps(grant, canonical))
                return true;
        }
        return false;
    }

    private static bool Overlaps(string first, string second)
        => CanonicalFilePath.IsWithin(first, second) || CanonicalFilePath.IsWithin(second, first);

}
