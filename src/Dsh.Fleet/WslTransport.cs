using System.Diagnostics;
using System.Text;
using Dsh.Runtime;

namespace Dsh.Fleet;

/** Local Windows WSL transport executing `/bin/sh -c` and streaming uploads via `wsl.exe --cd ~ --exec`. */
public sealed class WslTransport(MachineSpec machine, string? executablePath = null) : IRemoteMachineTransport
{
    private static readonly TimeSpan ListDistrosTimeout = TimeSpan.FromSeconds(30);
    // Must exceed RemoteDsharpInstaller.ServerDownloadMaxSeconds (900s) + curl retries so slow server downloads complete before transport timeout.
    internal static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(20);
    private const int UploadBufferSize = 81920;

    private readonly string? _executablePath = string.IsNullOrWhiteSpace(executablePath) ? null : executablePath;

    public MachineSpec Machine => machine;

    public static async Task<IReadOnlyList<string>> ListDistrosAsync(CancellationToken cancellationToken, string? executablePath = null)
    {
        var startInfo = NewStartInfo(WslExecutable.Require(executablePath));
        startInfo.ArgumentList.Add("--list");
        startInfo.ArgumentList.Add("--quiet");
        var result = NormalizeFailure(await SshTransport.CaptureProcessAsync(startInfo, cancellationToken, timeout: ListDistrosTimeout).ConfigureAwait(false));
        if (result.ExitCode != 0)
            throw new IOException($"wsl --list 失败: {result.FailureDetail}");
        return WslExecutable.DecodeListOutput(result.StdOut);
    }

    internal static IRemoteMachineTransport Create(MachineSpec machine, FleetOptions options) => machine.Kind switch
    {
        MachineKinds.Wsl => new WslTransport(machine, options.WslExecutablePath),
        MachineKinds.Ssh or MachineKinds.Iroh => new SshTransport(machine, options.SshTransportAdapter),
        _ => throw new NotSupportedException($"No remote transport is supported for machine kind \"{machine.Kind}\"."),
    };

    public static RemoteDsharpInstaller CreateInstaller(MachineSpec machine, FleetOptions options)
        => new(Create(machine, options), machine.IsWsl ? null : options.SshTransportAdapter);

    internal SshCommandChannel OpenCommand(string command)
    {
        var startInfo = BuildStartInfo(command);
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("failed to start wsl.exe");
        var stderr = new StringBuilder();
        _ = SshTransport.DrainAsync(process.StandardError, stderr);
        return new SshCommandChannel(process, askPass: null, () => SshTransport.Describe(stderr));
    }

    public async Task<RemoteProcessResult> CaptureAsync(string command, CancellationToken cancellationToken)
        => NormalizeFailure(await SshTransport.CaptureProcessAsync(BuildStartInfo(command), cancellationToken, timeout: DefaultCommandTimeout).ConfigureAwait(false));

    public async Task<string> RunAsync(string command, CancellationToken cancellationToken)
    {
        var result = await CaptureAsync(command, cancellationToken).ConfigureAwait(false);
        return result.ExitCode == 0
            ? result.StdOut
            : throw new IOException($"{machine.Target} wsl 命令失败: {result.FailureDetail}");
    }

    public async Task UploadAsync(string localPath, string remotePath, CancellationToken cancellationToken)
    {
        var startInfo = BuildStartInfo($"mkdir -p \"$(dirname {RemoteShell.Quote(remotePath)})\" && cat > {RemoteShell.Quote(remotePath)}");
        var result = NormalizeFailure(await SshTransport.CaptureProcessAsync(
            startInfo,
            cancellationToken,
            (destination, token) => CopyLocalFileAsync(localPath, destination, token),
            DefaultCommandTimeout).ConfigureAwait(false));
        if (result.ExitCode != 0)
            throw new IOException($"{machine.Target} wsl 上传失败: {result.FailureDetail}");
    }

    public string CommandLine(string command)
    {
        var executable = _executablePath ?? WslExecutable.ExecutableName;
        return string.Join(' ', BuildArguments(command).Prepend(executable).Select(argument => WindowsCommandLine.QuoteArgument(argument)));
    }

    private ProcessStartInfo BuildStartInfo(string command)
    {
        machine.ValidateTransportSettings();
        var startInfo = NewStartInfo(WslExecutable.Require(_executablePath));
        foreach (var argument in BuildArguments(command))
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private string[] BuildArguments(string command)
    {
        List<string> arguments = [];
        if (!string.IsNullOrWhiteSpace(machine.WslDistro))
        {
            arguments.Add("-d");
            arguments.Add(machine.WslDistro);
        }
        if (!string.IsNullOrWhiteSpace(machine.User))
        {
            arguments.Add("-u");
            arguments.Add(machine.User);
        }
        // UploadAsync relative paths and deployment scripts assume cwd starts at the Linux home directory (~).
        arguments.Add("--cd");
        arguments.Add("~");
        // Transport intentionally runs non-login `/bin/sh -c` (unlike WslTool's `bash -lc`) so login banners do not corrupt framed stdio.
        arguments.Add("--exec");
        arguments.Add("/bin/sh");
        arguments.Add("-c");
        arguments.Add(command);
        return [.. arguments];
    }

    private static ProcessStartInfo NewStartInfo(string executable)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.Environment[WslExecutable.Utf8MessagesName] = WslExecutable.Enabled;
        return startInfo;
    }

    private static async Task CopyLocalFileAsync(string localPath, Stream destination, CancellationToken cancellationToken)
    {
        await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, UploadBufferSize, useAsync: true);
        await source.CopyToAsync(destination, UploadBufferSize, cancellationToken).ConfigureAwait(false);
    }

    /** `wsl.exe` itself often writes service errors to stdout and exits with an HRESULT/negative status while stderr stays empty. */
    private static RemoteProcessResult NormalizeFailure(RemoteProcessResult result)
    {
        // `wsl.exe` returns negative HRESULT codes (e.g. -1) on Windows host/service failures, whereas 255 can be a normal guest command exit code.
        var transportFailed = result.ExitCode < 0;
        var stdErr = result.StdErr;
        if (result.ExitCode != 0 && string.IsNullOrWhiteSpace(stdErr) && !string.IsNullOrWhiteSpace(result.StdOut))
            stdErr = result.StdOut;
        if (result.ExitCode != 0
            && stdErr.Contains("Invalid command line option", StringComparison.OrdinalIgnoreCase)
            && stdErr.Contains("--cd", StringComparison.Ordinal))
        {
            stdErr = $"{stdErr.TrimEnd()} (WSL 2.0+ is required; update with `wsl.exe --update` from an elevated prompt)";
        }
        return new RemoteProcessResult(result.ExitCode, result.StdOut, stdErr, transportFailed);
    }
}
