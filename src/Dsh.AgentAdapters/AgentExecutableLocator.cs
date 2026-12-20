using System.ComponentModel;
using System.Diagnostics;
using Dsh.Runtime;

namespace Dsh.AgentAdapters;

/** Whether an adapter can run on this machine; Version is the raw first line of `--version` from the interactive executable. */
public sealed record AgentAvailability(string Kind, string? InteractivePath, string? AcpPath, string? Version)
{
    public bool CanRunInteractive => InteractivePath is not null;

    public bool CanRunAcp => AcpPath is not null;
}

/** Finds agent executables on PATH the way a shell would, without starting a shell. */
public static class AgentExecutableLocator
{
    public static readonly TimeSpan VersionProbeTimeout = TimeSpan.FromSeconds(15);

    /** Absolute path of Executable: returned as is when it already contains a directory, otherwise searched on PATH (with PATHEXT on Windows). */
    public static string? Resolve(string executable)
        => ExecutableLookup.Resolve(executable) is { } found ? Path.GetFullPath(found) : null;

    /** Resolves both commands of Adapter and reads the interactive executable's version (null when it fails or times out). */
    public static async Task<AgentAvailability> ProbeAsync(AgentAdapter adapter, CancellationToken cancellationToken = default)
    {
        var interactive = adapter.Interactive is { } command ? Resolve(command.Executable) : null;
        var acp = adapter.Acp is { } acpCommand ? Resolve(acpCommand.Executable) : null;
        var version = interactive is null ? null : await ReadVersionAsync(interactive, cancellationToken);
        return new AgentAvailability(adapter.Kind, interactive, acp, version);
    }

    private static async Task<string?> ReadVersionAsync(string executable, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(VersionProbeTimeout);
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(executable, "--version")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        try
        {
            process.Start();
            process.StandardInput.Close();
            var errorDrain = process.StandardError.ReadToEndAsync(timeout.Token);
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errorDrain;
            return process.ExitCode == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return null;
        }
    }

}
