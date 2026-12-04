using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Dsh.Runtime;

/** Locates and probes Windows's inbox `wsl.exe` entrypoint consistently across tools and fleet transport. */
public static class WslExecutable
{
    public const string ExecutableName = "wsl.exe";
    public const string Utf8MessagesName = "WSL_UTF8";
    public const string Enabled = "1";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    public static string DefaultPath => Path.Combine(Environment.SystemDirectory, ExecutableName);

    public static bool IsAvailable(string? executablePath = null)
        => Probe(executablePath).Available;

    public static string Resolve(string? executablePath = null)
        => string.IsNullOrWhiteSpace(executablePath) ? DefaultPath : executablePath;

    public static string Require(string? executablePath = null, string? guidanceSuffix = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath) && !OperatingSystem.IsWindows())
            throw new InvalidOperationException("WSL machines are only supported on Windows clients.");
        var path = Resolve(executablePath);
        return File.Exists(path)
            ? path
            : throw new InvalidOperationException(
                $"WSL is not installed ({path} not found); install it with `wsl.exe --install` from an elevated prompt{guidanceSuffix ?? "."}");
    }

    /** Actually invokes `wsl.exe --list --quiet` so an inbox stub or missing distribution does not advertise WSL as usable. */
    public static (bool Available, string? Reason) Probe(string? executablePath = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath) && !OperatingSystem.IsWindows())
            return (false, "WSL machines are only supported on Windows clients.");

        var path = Resolve(executablePath);
        if (!File.Exists(path))
            return (false, $"WSL is not installed ({path} not found); install it with `wsl.exe --install` from an elevated prompt.");

        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("--list");
        startInfo.ArgumentList.Add("--quiet");
        startInfo.Environment[Utf8MessagesName] = Enabled;

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return (false, $"Failed to start WSL executable ({path}).");

            using var timeout = new CancellationTokenSource(ProbeTimeout);
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            process.StandardInput.Close();
            try
            {
                process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                return (false, "WSL is not ready: `wsl.exe --list --quiet` timed out.");
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
                return (false, detail.Length > 0
                    ? $"WSL is not ready: {detail}"
                    : $"WSL is not ready (`wsl.exe --list --quiet` exited with code {process.ExitCode}).");
            }

            if (DecodeListOutput(stdout).Length == 0)
                return (false, "WSL is not ready: no installed distributions found; install one with `wsl.exe --install` from an elevated prompt.");

            return (true, null);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return (false, $"WSL is not ready: {error.Message}");
        }
    }

    /** `wsl.exe --list --quiet` historically writes UTF-16LE with a BOM even when read as UTF-8, leaving NUL/BOM bytes between characters. */
    public static string[] DecodeListOutput(string output)
    {
        var normalized = output.Replace("\0", "", StringComparison.Ordinal).Replace("\uFEFF", "", StringComparison.Ordinal);
        return [.. normalized
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0)];
    }
}
