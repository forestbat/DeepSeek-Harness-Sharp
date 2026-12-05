using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Dsh.Runtime;

/** Locates, probes, and lists installed distributions from Windows's inbox `wsl.exe` entrypoint. */
public static class WslExecutable
{
    public const string ExecutableName = "wsl.exe";
    public const string Utf8MessagesName = "WSL_UTF8";
    public const string Enabled = "1";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);

    public static string DefaultPath => Path.Combine(Environment.SystemDirectory, ExecutableName);

    public static bool IsAvailable(string? executablePath = null)
        => Probe(executablePath).Available;

    public static string Resolve(string? executablePath = null)
        => string.IsNullOrWhiteSpace(executablePath) ? DefaultPath : executablePath;

    public static string Require(string? executablePath = null, string? guidanceSuffix = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath) && !OperatingSystem.IsWindows())
            throw new InvalidOperationException("WSL is only supported on Windows.");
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
            return (false, "WSL is only supported on Windows.");

        var path = Resolve(executablePath);
        if (!File.Exists(path))
            return (false, $"WSL is not installed ({path} not found); install it with `wsl.exe --install` from an elevated prompt.");

        try
        {
            var (exitCode, stdout, stderr) = RunListAsync(path, CancellationToken.None, ProbeTimeout, "WSL is not ready: `wsl.exe --list --quiet` timed out.")
                .GetAwaiter().GetResult();
            if (exitCode != 0)
                return (false, FormatFailure(exitCode, stdout, stderr));
            return DecodeListOutput(stdout).Length > 0
                ? (true, null)
                : (false, "WSL is not ready: no installed distributions found; install one with `wsl.exe --install` from an elevated prompt.");
        }
        catch (TimeoutException error)
        {
            return (false, error.Message);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            return (false, $"WSL is not ready: {error.Message}");
        }
    }

    /** Lists installed WSL distributions using `wsl.exe --list --quiet` without starting any Linux VM. */
    public static async Task<IReadOnlyList<string>> ListDistrosAsync(CancellationToken cancellationToken, string? executablePath = null)
    {
        var path = Require(executablePath);
        try
        {
            var (exitCode, stdout, stderr) = await RunListAsync(path, cancellationToken, ListTimeout, "Listing WSL distributions timed out.")
                .ConfigureAwait(false);
            if (exitCode != 0)
                throw new InvalidOperationException(FormatFailure(exitCode, stdout, stderr));
            return DecodeListOutput(stdout);
        }
        catch (TimeoutException error)
        {
            throw new InvalidOperationException(error.Message, error);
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

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunListAsync(
        string path, CancellationToken cancellationToken, TimeSpan timeout, string timedOutMessage)
    {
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

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start WSL executable ({path}).");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException(timedOutMessage);
        }

        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static string FormatFailure(int exitCode, string stdout, string stderr)
    {
        var detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        return detail.Length > 0
            ? $"WSL is not ready: {detail}"
            : $"WSL is not ready (`wsl.exe --list --quiet` exited with code {exitCode}).";
    }
}
