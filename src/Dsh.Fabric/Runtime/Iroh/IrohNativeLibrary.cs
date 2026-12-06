using System.Runtime.InteropServices;

namespace Dsh.Fabric.Runtime.Iroh;

/** Resolves and caches the official `iroh-c-ffi` native library handle across dev, test, and published layouts. */
internal static class IrohNativeLibrary
{
    private static readonly Lock Gate = new();
    private static nint _handle;
    private static string? _loadedPath;

    public static bool IsAvailable(string? explicitPath = null)
        => TryResolveHandle(explicitPath, out _);

    public static nint RequireHandle(string? explicitPath = null)
        => TryResolveHandle(explicitPath, out var handle)
            ? handle
            : throw new DllNotFoundException(
                $"The bundled native iroh-c-ffi library ({LibraryFileName()}) is missing from the application directory ({AppContext.BaseDirectory}). Reinstall the application, or when building from source run scripts/fetch-iroh-c-ffi.sh (Linux/macOS) or scripts/fetch-iroh-c-ffi.ps1 (Windows).");

    internal static bool TryResolveHandle(string? explicitPath, out nint handle)
    {
        lock (Gate)
        {
            if (_handle != 0 && (explicitPath is null || string.Equals(_loadedPath, explicitPath, StringComparison.Ordinal)))
            {
                handle = _handle;
                return true;
            }
            foreach (var candidate in CandidatePaths(explicitPath))
            {
                if (NativeLibrary.TryLoad(candidate, out handle))
                {
                    _handle = handle;
                    _loadedPath = candidate;
                    return true;
                }
            }
            if (explicitPath is null && NativeLibrary.TryLoad(LibraryBaseName(), typeof(IrohNativeLibrary).Assembly, DllImportSearchPath.SafeDirectories, out handle))
            {
                _handle = handle;
                _loadedPath = LibraryBaseName();
                return true;
            }
            handle = 0;
            return false;
        }
    }

    private static IEnumerable<string> CandidatePaths(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            yield return Path.GetFullPath(explicitPath);
            yield break;
        }
        var file = LibraryFileName();
        var rid = RuntimeIdentifier();
        var nextToAssembly = Path.Combine(AppContext.BaseDirectory, file);
        if (File.Exists(nextToAssembly))
            yield return nextToAssembly;
        if (rid is not null)
        {
            var bundledRid = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", file);
            if (File.Exists(bundledRid))
                yield return bundledRid;
            foreach (var root in SearchRoots())
            {
                var artifact = Path.Combine(root, "artifacts", "iroh-c-ffi", rid, file);
                if (File.Exists(artifact))
                    yield return artifact;
            }
        }
    }

    private static IEnumerable<string> SearchRoots()
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var seed in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;
            for (var dir = new DirectoryInfo(Path.GetFullPath(seed)); dir is not null; dir = dir.Parent)
            {
                if (seen.Add(dir.FullName))
                    yield return dir.FullName;
            }
        }
    }

    private static string LibraryBaseName()
        => OperatingSystem.IsWindows() ? "iroh_c_ffi" : "libiroh_c_ffi";

    private static string LibraryFileName() => OperatingSystem.IsWindows()
        ? "iroh_c_ffi.dll"
        : OperatingSystem.IsMacOS() ? "libiroh_c_ffi.dylib" : "libiroh_c_ffi.so";

    private static string? RuntimeIdentifier() => (OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture) switch
    {
        (true, _, _, Architecture.X64) => "win-x64",
        (true, _, _, Architecture.Arm64) => "win-arm64",
        (_, true, _, Architecture.X64) => "osx-x64",
        (_, true, _, Architecture.Arm64) => "osx-arm64",
        (_, _, true, Architecture.X64) => "linux-x64",
        (_, _, true, Architecture.Arm64) => "linux-arm64",
        _ => null,
    };
}
