using System.Diagnostics;
using Dsh.Boot;
using Dsh.Pty;
using Dsh.RemoteHost;

namespace Dsh.Host;

/** 按需启动独立 Host, GUI 或 stdio 桥接退出不终止其会话; 服务监管由用户自行配置。 */
public static class HostAutostart
{
    /** Kept open before composition and registry loading, so competing starts cannot replace a live endpoint or read a stale registry. */
    public static FileStream? TryAcquireInstance(HarnessHome home)
    {
        Directory.CreateDirectory(home.RunPath);
        try
        {
            return new FileStream(Path.Combine(home.RunPath, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
    /** 当前 dsharp 跑 `host serve` 的命令行: 框架依赖部署时进程是 dotnet, 要带上入口 dll。 */
    public static (string Executable, IReadOnlyList<string> Arguments) ServeCommand(string? token = null)
    {
        var executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("failed to resolve the current executable to start the host daemon");
        List<string> arguments = [];
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            arguments.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        if (token is { Length: > 0 })
            arguments.AddRange(["--token", token]);
        arguments.AddRange(["host", "serve"]);
        return (executable, arguments);
    }

    /** 按需启动 Host，并在启动进程存活时等待真实监听就绪。 */
    public static async Task EnsureRunningAsync(HarnessHome home, string? token, CancellationToken cancellationToken = default)
    {
        await using (var existing = await RemoteHostConnector.TryConnectClientAsync(home.Root, token, clientName: null, cancellationToken).ConfigureAwait(false))
        {
            if (existing is not null)
                return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var (executable, arguments) = ServeCommand(token);
        Dictionary<string, string?> environment = new() { [HarnessHome.HomeEnv] = home.Root };
        var startupLifetime = BackgroundProcess.Start(executable, arguments, Directory.GetCurrentDirectory(), environment);
        await WaitForHostAsync(home, token, startupLifetime, cancellationToken).ConfigureAwait(false);
    }

    /** 启动后最多等这么久(含握手失败的探针)。 */
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(60);

    /** 启动进程刚退出时先给端口文件一点时间落盘, 再判定它没能起来。 */
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(1);

    /** 每次探测的上限: 起宿主的等待是轮询, 不该按完整探针超时来等残留端点。 */
    private static readonly TimeSpan ProbeAttemptTimeout = TimeSpan.FromSeconds(1);

    /** 只认完成握手的连接: 端点可能被残留进程占着(TCP 能连上但从不回 hello), 那不是可用的宿主。 */
    private static async Task WaitForHostAsync(HarnessHome home, string? token, Task startupLifetime, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        while (!cancellationToken.IsCancellationRequested)
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probe.CancelAfter(ProbeAttemptTimeout);
            try
            {
                if (await RemoteHostConnector.TryConnectClientAsync(home.Root, token, clientName: null, probe.Token).ConfigureAwait(false) is { } client)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 这一轮探测超时: 继续等宿主改写端口文件。
            }
            if (startupLifetime.IsCompleted && watch.Elapsed > StartupGrace)
                throw new IOException("host daemon exited before it accepted a connection");
            if (watch.Elapsed > StartupDeadline)
                throw new IOException("host daemon did not accept a connection in time");
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }
}
