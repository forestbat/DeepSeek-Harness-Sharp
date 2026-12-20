using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dsh.Runtime;

/** Shared PATH, PATHEXT, and executable-bit lookup for host, LSP, agent adapters, and software management. */
public static class ExecutableLookup
{
    private const string DefaultWindowsPathExt = ".EXE;.CMD;.BAT;.COM;.PS1";

    public static string? Resolve(
        string command,
        string? pathValue = null,
        string? osOverride = null,
        bool requireExecuteBit = true,
        bool includeExtensionlessFallback = false)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var trimmed = command.Trim();
        var windows = IsWindowsTarget(osOverride);
        if (HasDirectorySeparator(trimmed))
            return ResolveFile(trimmed, windows, osOverride, requireExecuteBit, includeExtensionlessFallback);

        var effectivePath = pathValue ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var separator = windows ? ';' : ':';
        foreach (var rawDir in effectivePath.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0)
                continue;
            if (ResolveFile(Path.Combine(dir, trimmed), windows, osOverride, requireExecuteBit, includeExtensionlessFallback) is { } match)
                return match;
        }
        return null;
    }

    public static string? ResolveIn(
        IEnumerable<string> directories,
        string command,
        string? osOverride = null,
        bool requireExecuteBit = true,
        bool includeExtensionlessFallback = false)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var trimmed = command.Trim();
        var windows = IsWindowsTarget(osOverride);
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            if (ResolveFile(Path.Combine(directory, trimmed), windows, osOverride, requireExecuteBit, includeExtensionlessFallback) is { } match)
                return match;
        }
        return null;
    }

    public static IEnumerable<string> WithSuffixes(string name, string? osOverride = null)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            yield break;
        if (Path.HasExtension(trimmed) && !trimmed.EndsWith('.'))
        {
            yield return trimmed;
            yield break;
        }

        if (IsWindowsTarget(osOverride))
        {
            foreach (var ext in WindowsExtensions())
                yield return $"{trimmed}{ext}";
        }
        yield return trimmed;
    }

    public static string? ResolveFile(
        string basePath,
        bool windows,
        string? osOverride = null,
        bool requireExecuteBit = true,
        bool includeExtensionlessFallback = false)
    {
        if (windows)
        {
            var exts = WindowsExtensions();
            if (File.Exists(basePath) && (includeExtensionlessFallback || HasExecutableExtension(basePath, exts)))
                return basePath;
            foreach (var ext in exts)
            {
                var candidate = basePath + ext;
                if (File.Exists(candidate))
                    return candidate;
            }
            return includeExtensionlessFallback && File.Exists(basePath) ? basePath : null;
        }

        return requireExecuteBit
            ? (IsUnixExecutableFile(basePath, osOverride) ? basePath : null)
            : (File.Exists(basePath) ? basePath : null);
    }

    public static bool HasDirectorySeparator(string value)
        => Path.IsPathRooted(value)
            || value.Contains('/')
            || value.Contains('\\');

    public static string[] WindowsExtensions(string? pathExtOverride = null)
    {
        var raw = pathExtOverride ?? Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(raw))
            raw = DefaultWindowsPathExt;
        return [.. raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static ext => ext.StartsWith('.') ? ext.ToLowerInvariant() : $".{ext.ToLowerInvariant()}")
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool HasExecutableExtension(string path, string[] extensions)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext))
            return false;
        foreach (var candidate in extensions)
        {
            if (candidate.Equals(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsUnixExecutableFile(string path, string? osOverride)
    {
        if (!File.Exists(path))
            return false;
        if (OperatingSystem.IsWindows() || string.Equals(osOverride, "windows", StringComparison.OrdinalIgnoreCase))
            return true;
        const UnixFileMode execBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return (File.GetUnixFileMode(path) & execBits) != 0;
    }

    private static bool IsWindowsTarget(string? osOverride)
        => osOverride is null
            ? OperatingSystem.IsWindows() || RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            : string.Equals(osOverride, "windows", StringComparison.OrdinalIgnoreCase);
}
