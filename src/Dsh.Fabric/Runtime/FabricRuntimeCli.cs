using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Dsh.Pty;

namespace Dsh.Fabric.Runtime;

/** Lifecycle CLI entrypoint for `dsharp fabric --state-dir <path> <start|stop|restart|serve|status>`. */
public static class FabricRuntimeCli
{
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan StopDeadline = TimeSpan.FromSeconds(10);

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        string? stateDir = null;
        string? operation = null;
        var daemon = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "-h" or "--help")
            {
                await Console.Out.WriteLineAsync("Usage: dsharp fabric --state-dir <path> <start|stop|restart|serve|status>").ConfigureAwait(false);
                return 0;
            }
            if (arg == "--daemon")
            {
                daemon = true;
                continue;
            }
            if (arg == "--state-dir" && i + 1 < args.Length)
            {
                stateDir = args[++i];
                continue;
            }
            if (operation is null && !arg.StartsWith('-'))
            {
                operation = arg;
                continue;
            }
            await Console.Error.WriteLineAsync($"Unknown Fabric argument: {arg}").ConfigureAwait(false);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(stateDir) || string.IsNullOrWhiteSpace(operation))
        {
            await Console.Error.WriteLineAsync("Both --state-dir and an operation (start|stop|restart|serve|status) are required.").ConfigureAwait(false);
            return 2;
        }

        var fullStateDir = Path.GetFullPath(stateDir);
        return operation switch
        {
            "serve" => await ServeAsync(fullStateDir, daemon, cancellationToken).ConfigureAwait(false),
            "start" => await StartAsync(fullStateDir, cancellationToken).ConfigureAwait(false),
            "stop" => await StopAsync(fullStateDir, cancellationToken).ConfigureAwait(false),
            "restart" => await RestartAsync(fullStateDir, cancellationToken).ConfigureAwait(false),
            "status" => await StatusAsync(fullStateDir, cancellationToken).ConfigureAwait(false),
            _ => await FailUnknownOperationAsync(operation).ConfigureAwait(false),
        };
    }

    private static async Task<int> ServeAsync(string stateDir, bool daemon, CancellationToken cancellationToken)
    {
        if (daemon)
        {
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
        }
        await using var host = await FabricRuntimeHost.StartAsync(stateDir, cancellationToken).ConfigureAwait(false);

        using var sigTerm = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => host.RequestShutdown());
        ConsoleCancelEventHandler ctrlC = (_, e) =>
        {
            e.Cancel = true;
            host.RequestShutdown();
        };
        Console.CancelKeyPress += ctrlC;
        try
        {
            using var cancelReg = cancellationToken.Register(() => host.RequestShutdown());
            await host.ShutdownTask.ConfigureAwait(false);
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= ctrlC;
        }
    }

    private static async Task<int> StartAsync(string stateDir, CancellationToken cancellationToken)
    {
        if (await IsHealthyAsync(stateDir, cancellationToken).ConfigureAwait(false))
            return 0;

        Directory.CreateDirectory(stateDir);
        CleanupStaleSocket(stateDir);

        var (fileName, arguments) = BuildServeCommand(stateDir);
        var daemonLifetime = BackgroundProcess.Start(
            fileName, arguments, Directory.GetCurrentDirectory(), new Dictionary<string, string?>());

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < StartupDeadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsHealthyAsync(stateDir, cancellationToken).ConfigureAwait(false))
                return 0;
            if (daemonLifetime.IsCompleted)
            {
                await Console.Error.WriteLineAsync("Fabric serve exited prematurely.").ConfigureAwait(false);
                return 1;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        await Console.Error.WriteLineAsync("Timed out waiting for Fabric runtime to become ready.").ConfigureAwait(false);
        if (TryReadPid(stateDir) is { } pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
        }
        return 1;
    }

    private static async Task<int> StopAsync(string stateDir, CancellationToken cancellationToken)
    {
        var pid = TryReadPid(stateDir);
        if (await IsHealthyAsync(stateDir, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                var client = new FabricClient(stateDir);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                _ = await client.CallAsync(new JsonObject
                {
                    ["operation"] = "graceful_shutdown",
                    ["request_id"] = Guid.NewGuid().ToString("N"),
                }, cts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        if (pid is { } targetPid)
        {
            await WaitForProcessExitAsync(targetPid, cancellationToken).ConfigureAwait(false);
        }

        CleanupStaleSocket(stateDir);
        var pidPath = PidPath(stateDir);
        if (File.Exists(pidPath))
            try { File.Delete(pidPath); } catch { }
        return 0;
    }

    private static async Task<int> RestartAsync(string stateDir, CancellationToken cancellationToken)
    {
        var stopCode = await StopAsync(stateDir, cancellationToken).ConfigureAwait(false);
        if (stopCode != 0)
            return stopCode;
        return await StartAsync(stateDir, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> StatusAsync(string stateDir, CancellationToken cancellationToken)
    {
        var client = new FabricClient(stateDir);
        var response = await client.CallAsync(new JsonObject { ["operation"] = "status" }, cancellationToken).ConfigureAwait(false);
        await Console.Out.WriteLineAsync(response.GetRawText()).ConfigureAwait(false);
        return 0;
    }

    private static async Task<bool> IsHealthyAsync(string stateDir, CancellationToken cancellationToken)
    {
        try
        {
            var client = new FabricClient(stateDir);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            _ = await client.CallAsync(new JsonObject { ["operation"] = "status" }, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (string FileName, IReadOnlyList<string> Arguments) BuildServeCommand(string stateDir)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine current executable path.");
        List<string> arguments = [];
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = Environment.GetCommandLineArgs().FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(entryDll))
                arguments.Add(entryDll);
        }
        arguments.AddRange(["fabric", "--state-dir", stateDir, "--daemon", "serve"]);
        return (executable, arguments);
    }

    private static int? TryReadPid(string stateDir)
    {
        var pidPath = PidPath(stateDir);
        if (!File.Exists(pidPath))
            return null;
        return int.TryParse(File.ReadAllText(pidPath).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
            ? pid
            : null;
    }

    private static async Task WaitForProcessExitAsync(int pid, CancellationToken cancellationToken)
    {
        Process? process = null;
        try { process = Process.GetProcessById(pid); }
        catch { return; }

        using (process)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < StopDeadline)
            {
                if (process.HasExited)
                    return;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                process.Refresh();
            }
            if (!process.HasExited)
                try { process.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static void CleanupStaleSocket(string stateDir)
    {
        if (OperatingSystem.IsWindows())
            return;
        var sock = Path.Combine(stateDir, "run-v1", "control.sock");
        if (File.Exists(sock))
            try { File.Delete(sock); } catch { }
    }

    private static string PidPath(string stateDir) => Path.Combine(stateDir, "run-v1", "runtime.pid");

    private static async Task<int> FailUnknownOperationAsync(string operation)
    {
        await Console.Error.WriteLineAsync($"Unknown Fabric operation: {operation}").ConfigureAwait(false);
        return 2;
    }
}
