using System.Diagnostics;
using System.Text;

namespace Dsh.Software.Platform;

public readonly record struct SimpleCommand(string Executable, IReadOnlyList<string> Arguments);

/** Cross-platform shell invocation, quoting, HOME expansion, and PATH executable resolution. */
public static class SoftwareShell
{
    private static readonly string[] WindowsPathExts = [".exe", ".cmd", ".bat", ".com", ".ps1"];
    private static readonly HashSet<string> ShellBuiltinNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "command", "test", "[", "type", "which", "where", "source", ".",
        "export", "unset", "eval", "exec", "if", "for", "while",
        "Get-Command", "Test-Path", "cmd", "cmd.exe", "pwsh", "pwsh.exe",
        "powershell", "powershell.exe", "bash", "bash.exe", "sh",
    };

    public static SimpleCommand? TryParseSimpleCommand(string command, string os)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        foreach (var ch in command)
        {
            if (ch is '|' or '&' or ';' or '>' or '<' or '$' or '(' or ')' or '`'
                or '\'' or '"' or '\n' or '\r' or '*' or '?' or '~' or '='
                or '{' or '}' or '%' or '^')
            {
                return null;
            }
            if (os != "windows" && ch == '\\')
                return null;
        }

        var tokens = command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || ShellBuiltinNames.Contains(tokens[0]))
            return null;

        return new SimpleCommand(tokens[0], tokens[1..]);
    }

    public static string ExpandHome(string path, string homeDir)
    {
        if (path == "~")
            return homeDir;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(homeDir, path[2..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
        return path;
    }

    public static string Quote(string value, string os)
        => os == "windows" ? QuotePowerShell(value) : QuotePosix(value);

    public static string QuotePosix(string value)
    {
        if (value.Length == 0)
            return "''";
        if (IsSafeBarePosix(value))
            return value;
        return $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }

    public static string QuotePowerShell(string value)
    {
        if (value.Length == 0)
            return "''";
        if (IsSafeBarePowerShell(value))
            return value;
        return $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
    }

    public static void ConfigureShellCommand(ProcessStartInfo startInfo, string command, string os)
    {
        if (os == "windows")
        {
            var shellExe = Which("pwsh", startInfo.Environment.TryGetValue("PATH", out var pathVal) ? pathVal : null, os)
                ?? Which("powershell.exe", pathVal, os)
                ?? "powershell.exe";
            startInfo.FileName = shellExe;
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            var wrapped = $"$ErrorActionPreference = 'Stop'; {command}; if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(encoded);
        }
        else
        {
            startInfo.FileName = "/bin/bash";
            if (!File.Exists("/bin/bash"))
                startInfo.FileName = "bash";
            startInfo.ArgumentList.Add("-eo");
            startInfo.ArgumentList.Add("pipefail");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(command);
        }
    }

    public static string BuildEffectivePath(IEnumerable<string> extraDirs, string homeDir, string? basePath = null, string? os = null)
    {
        var resolvedOs = os ?? (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux");
        var sep = resolvedOs == "windows" ? ';' : ':';
        var comparison = resolvedOs == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        List<string> dirs = [];
        HashSet<string> seen = new(comparison);

        void AddDir(string raw)
        {
            var trimmed = raw.Trim().Trim('"');
            if (trimmed.Length == 0)
                return;
            var expanded = ExpandHome(trimmed, homeDir);
            if (seen.Add(expanded))
                dirs.Add(expanded);
        }

        foreach (var dir in extraDirs)
            AddDir(dir);

        var existingPath = basePath ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var segment in existingPath.Split(sep, StringSplitOptions.RemoveEmptyEntries))
            AddDir(segment);

        return string.Join(sep, dirs);
    }

    public static string? Which(string command, string? pathValue = null, string? os = null)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        var resolvedOs = os ?? (OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux");
        if (Path.IsPathRooted(command) || command.Contains('/') || command.Contains('\\'))
            return ResolveCandidateFile(command, resolvedOs);

        var effectivePath = pathValue ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var sep = resolvedOs == "windows" ? ';' : ':';
        foreach (var rawDir in effectivePath.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (dir.Length == 0)
                continue;
            var candidate = ResolveCandidateFile(Path.Combine(dir, command), resolvedOs);
            if (candidate is not null)
                return candidate;
        }
        return null;
    }

    private static string? ResolveCandidateFile(string basePath, string os)
    {
        if (os == "windows")
        {
            if (File.Exists(basePath) && HasExecutableExtension(basePath))
                return basePath;
            foreach (var ext in WindowsPathExts)
            {
                var withExt = basePath + ext;
                if (File.Exists(withExt))
                    return withExt;
            }
            return null;
        }

        if (!File.Exists(basePath))
            return null;
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(basePath);
            const UnixFileMode execBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (mode & execBits) != 0 ? basePath : null;
        }
        return basePath;
    }

    private static bool HasExecutableExtension(string path)
    {
        var ext = Path.GetExtension(path);
        return WindowsPathExts.Any(candidate => candidate.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSafeBarePosix(string value)
    {
        foreach (var ch in value)
        {
            var safe = char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/' or ':' or '=' or '+' or '@' or ',';
            if (!safe)
                return false;
        }
        return true;
    }

    private static bool IsSafeBarePowerShell(string value)
    {
        foreach (var ch in value)
        {
            var safe = char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/' or '\\' or ':' or '=' or '+';
            if (!safe)
                return false;
        }
        return true;
    }
}
