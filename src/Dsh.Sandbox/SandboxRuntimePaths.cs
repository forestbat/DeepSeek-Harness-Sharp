using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Dsh.Sandbox;

/// <summary>Read-only code and runtime directory roots used by sandboxed processes.</summary>
public static class SandboxRuntimePaths
{
    private static readonly Lazy<IReadOnlyList<string>> CurrentHost = new(BuildCurrentHost);
    private static readonly string? UserHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home
        ? Path.TrimEndingDirectorySeparator(global::Dsh.Runtime.CanonicalFilePath.Canonicalize(home)) : null;

    public static IReadOnlyList<string> ForCurrentHost() => CurrentHost.Value;

    public static IReadOnlyList<string> ForExecutable(string executable)
    {
        var full = Path.GetFullPath(executable);
        var resolved = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
        if (TryGetDotnetTool(full, out _, out var toolName, out var storeDirectory))
        {
            var toolPaths = NewSet();
            toolPaths.Add(full);
            toolPaths.Add(resolved);
            AddDirectory(toolPaths, storeDirectory);
            AddDotnet(toolPaths, DotnetRootForTool(storeDirectory, toolName), includeSdk: true);
            AddSystemPaths(toolPaths);
            return toolPaths.ToArray();
        }
        var paths = NewSet();
        paths.UnionWith(ForCurrentHost());
        paths.Add(full);
        paths.Add(resolved);
        var muxer = Path.GetFileNameWithoutExtension(resolved).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        if (!muxer)
        {
            AddDirectory(paths, Path.GetDirectoryName(full));
            AddDirectory(paths, Path.GetDirectoryName(resolved));
        }
        var dotnet = muxer ? Path.GetDirectoryName(resolved) : DotnetRootForExecutable(executable);
        AddDotnet(paths, dotnet, includeSdk: true);
        return paths.ToArray();
    }

    public static string? DotnetRootForExecutable(string executable)
    {
        var full = Path.GetFullPath(executable);
        if (TryGetDotnetTool(full, out _, out var toolName, out var storeDirectory))
            return DotnetRootForTool(storeDirectory, toolName);
        var runtimeConfig = Path.Combine(Path.GetDirectoryName(full) ?? string.Empty,
            Path.GetFileNameWithoutExtension(full) + ".runtimeconfig.json");
        return DotnetRootForRequirement(RuntimeVersionFromConfig(runtimeConfig) ?? HostRuntimeVersion());
    }

    public static string? HostDotnetRoot()
        => DotnetRootForRequirement(HostRuntimeVersion());

    private static bool TryGetDotnetTool(string executable, out string toolsDirectory, out string toolName,
        out string storeDirectory)
    {
        toolsDirectory = Path.GetDirectoryName(executable) ?? string.Empty;
        toolName = Path.GetFileNameWithoutExtension(executable);
        storeDirectory = string.IsNullOrEmpty(toolsDirectory) || string.IsNullOrEmpty(toolName)
            ? string.Empty
            : Path.Combine(toolsDirectory, ".store", toolName);
        return Directory.Exists(storeDirectory);
    }

    private static string? DotnetRootForTool(string storeDirectory, string toolName)
        => DotnetRootForRequirement(RuntimeVersion(storeDirectory, toolName));

    private static string? DotnetRootForRequirement(Version? required)
    {
        if (!OperatingSystem.IsWindows() || required is null)
            return DotnetRoot();
        var systemRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
        if (Directory.Exists(systemRoot))
        {
            var runtimeDirectory = Path.Combine(systemRoot, "shared", "Microsoft.NETCore.App");
            if (Directory.Exists(runtimeDirectory)
                && Directory.EnumerateDirectories(runtimeDirectory)
                    .Select(static path => Path.GetFileName(path))
                    .Any(name => Version.TryParse(name, out var version)
                        && version.Major == required.Major && version >= required))
                return systemRoot;
        }
        return DotnetRoot();
    }

    private static Version? RuntimeVersion(string storeDirectory, string toolName)
    {
        var exact = Path.Combine(storeDirectory, toolName + ".runtimeconfig.json");
        var runtimeConfig = File.Exists(exact)
            ? exact
            : Directory.EnumerateFiles(storeDirectory, "*.runtimeconfig.json", SearchOption.AllDirectories).FirstOrDefault();
        if (runtimeConfig is null)
            return null;
        return RuntimeVersionFromConfig(runtimeConfig);
    }

    private static Version? RuntimeVersionFromConfig(string runtimeConfig)
    {
        if (!File.Exists(runtimeConfig))
            return null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(runtimeConfig));
            if (!document.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions))
                return null;
            if (runtimeOptions.TryGetProperty("framework", out var framework)
                && framework.TryGetProperty("version", out var version)
                && Version.TryParse(version.GetString(), out var parsed))
                return parsed;
            if (runtimeOptions.TryGetProperty("frameworks", out var frameworks))
            foreach (var item in frameworks.EnumerateArray())
                if (item.TryGetProperty("version", out var itemVersion)
                    && Version.TryParse(itemVersion.GetString(), out parsed))
                    return parsed;
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static Version? HostRuntimeVersion()
    {
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        return Version.TryParse(runtime.Name, out var version) ? version : null;
    }

    private static IReadOnlyList<string> BuildCurrentHost()
    {
        var paths = NewSet();
        if (Environment.ProcessPath is { } executable)
            paths.Add(Path.GetFullPath(executable));
        AddDirectory(paths, AppContext.BaseDirectory);
        var dotnetRoot = HostDotnetRoot();
        if (string.Equals(dotnetRoot, DotnetRoot(), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            AddDirectory(paths, RuntimeEnvironment.GetRuntimeDirectory());
        AddDotnet(paths, dotnetRoot, includeSdk: false);
        AddSystemPaths(paths);
        if (SandboxedProcess.BackendExecutablePath is { } backend)
            paths.Add(backend);
        return paths.ToArray();
    }

    private static void AddSystemPaths(HashSet<string> paths)
    {
        if (OperatingSystem.IsWindows())
            return;
        foreach (var path in new[] { "/bin", "/usr/bin", "/sbin", "/usr/sbin", "/lib", "/lib64", "/usr/lib", "/usr/lib64" })
            AddDirectory(paths, path);
        if (OperatingSystem.IsMacOS())
        {
            AddDirectory(paths, "/System/Library/Frameworks");
            AddDirectory(paths, "/System/Library/PrivateFrameworks");
            if (File.Exists("/usr/lib/dyld"))
                paths.Add("/usr/lib/dyld");
        }
    }

    private static void AddDotnet(HashSet<string> paths, string? root, bool includeSdk)
    {
        if (root is null)
            return;
        // Apphost checks the DOTNET_ROOT directory itself before loading hostfxr from its children.
        AddDirectory(paths, root);
        foreach (var child in includeSdk ? new[] { "host", "shared", "sdk", "packs", "sdk-manifests" } : new[] { "host", "shared" })
            AddDirectory(paths, Path.Combine(root, child));
        var muxer = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (File.Exists(muxer))
            paths.Add(muxer);
    }

    private static void AddDirectory(HashSet<string> paths, string? directory)
    {
        if (directory is null || !Directory.Exists(directory))
            return;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var canonical = global::Dsh.Runtime.CanonicalFilePath.Canonicalize(full);
        if (paths.Comparer.Equals(canonical, Path.GetPathRoot(canonical))
            || UserHome is not null && paths.Comparer.Equals(canonical, UserHome))
            return;
        paths.Add(full);
    }

    public static string? DotnetRoot()
    {
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return null;
        var runtime = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        return runtime.Parent is { Name: "Microsoft.NETCore.App", Parent: { Name: "shared", Parent: { } root } }
            ? root.FullName : null;
    }

    private static HashSet<string> NewSet()
        => new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
}
