using System.Diagnostics;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;

namespace Dsh.Fleet;

/** Connects the host protocol over an SSH stdio command; SSH authentication and process ownership live in SshTransport. */
public static class SshHostLauncher
{
    /** 远端没有任何可执行的 dsharp 时, 启动脚本写在 stderr 上的那一行。 */
    internal const string MissingMarker = "dsh-fleet: no dsharp";

    private const int MissingExitCode = 127;

    /** 握手失败后等 ssh 退出的上限: 让远端写在 stderr 上的那一行有时间落地。 */
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(2);

    /** 还不知道远端是什么 shell 时先试 POSIX, 再试 Windows。 */
    private static readonly RemoteDialect[] UnknownDialects = [RemoteDialect.Posix, RemoteDialect.Windows];

    public sealed class Connection : IAsyncDisposable
    {
        private readonly SshCommandChannel _channel;
        public RemoteHostClient Client { get; }
        public RemoteDialect Dialect { get; }
        public Process Process => _channel.Process;

        internal Connection(RemoteHostClient client, SshCommandChannel channel, RemoteDialect dialect)
        {
            Client = client;
            _channel = channel;
            Dialect = dialect;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Client.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _channel.Dispose();
            }
        }
    }

    /** dialect 为 null 表示还不知道远端的 shell: 先按 POSIX 启动, 失败再按 Windows 启动; 成功的那一种写回 Connection.Dialect。 */
    public static async Task<Connection> ConnectAsync(MachineSpec machine, string? hostCommandPath, string clientName, CancellationToken cancellationToken, ISshTransportAdapter? adapter = null, HostShareHelloAuth? shareAuth = null, RemoteDialect? dialect = null)
    {
        if (!string.IsNullOrEmpty(hostCommandPath))
            return await OpenAsync(machine, LegacyCommand(machine, hostCommandPath), clientName, cancellationToken, adapter, shareAuth, dialect ?? RemoteDialect.Posix).ConfigureAwait(false);
        IOException? failure = null;
        foreach (var candidate in dialect is { } known ? [known] : UnknownDialects)
        {
            try
            {
                return await OpenAsync(machine, LaunchCommand(machine, candidate), clientName, cancellationToken, adapter, shareAuth, candidate).ConfigureAwait(false);
            }
            // 缺 dsharp 与协议不匹配跟方言无关, 换一种写法也一样要报出来。
            catch (IOException error) when (error is not (RemoteDsharpMissingException or HostProtocolMismatchException) && !cancellationToken.IsCancellationRequested)
            {
                failure = error;
            }
        }
        throw failure!;
    }

    private static async Task<Connection> OpenAsync(MachineSpec machine, string command, string clientName, CancellationToken cancellationToken, ISshTransportAdapter? adapter, HostShareHelloAuth? shareAuth, RemoteDialect dialect)
    {
        var channel = new SshTransport(machine, adapter).OpenCommand(command);
        try
        {
            var client = await RemoteHostClient.ConnectAsync(channel.Stream, token: null, clientName, shareAuth, cancellationToken).ConfigureAwait(false);
            channel.AuthenticationCompleted();
            return new Connection(client, channel, dialect);
        }
        // 用户取消不是连接失败: 原样抛出去, 界面才会显示"已取消"而不是一条红色报错。
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            channel.Dispose();
            throw;
        }
        catch (HostProtocolMismatchException mismatch)
        {
            var mismatchDetail = channel.ErrorOutput;
            channel.Dispose();
            throw new HostProtocolMismatchException(mismatch.LocalVersion, mismatch.RemoteVersion,
                mismatchDetail.Length == 0 ? mismatch.Message : mismatchDetail);
        }
        catch (Exception error)
        {
            var detail = await DetailAsync(channel).ConfigureAwait(false);
            channel.Dispose();
            if (detail.Contains(MissingMarker, StringComparison.Ordinal))
                throw new RemoteDsharpMissingException($"{machine.Target} 上没有可用的 dsharp: 点“部署”上传, 或在设置里打开自动部署", error);
            if (detail.Length == 0)
                detail = error.Message;
            throw new IOException($"ssh {machine.Target} 失败（认证方式 {machine.Auth}）: {detail}", error);
        }
    }

    /** 等 ssh 退出(最多一小会儿)再读 stderr: 远端脚本留下的标记与 ssh 自己的报错都在那里。 */
    private static async Task<string> DetailAsync(SshCommandChannel channel)
    {
        await Task.WhenAny(channel.Process.WaitForExitAsync(CancellationToken.None), Task.Delay(ExitWait)).ConfigureAwait(false);
        return channel.ErrorOutput;
    }

    private static string LaunchCommand(MachineSpec machine, RemoteDialect dialect)
        => dialect == RemoteDialect.Windows ? WindowsDsharp.Launch(machine) : ResolutionCommand(machine);

    /** 在同一条 ssh 里找 dsharp 并 exec; 一个都没有就退出 127 并打出标记, 客户端据此去部署。 */
    private static string ResolutionCommand(MachineSpec machine)
        => RemoteShell.Prelude(machine)
            + RemoteShell.FindDsharp(machine)
            + $"[ -n \"$c\" ] && exec \"$c\" host --serve --stdio; echo '{MissingMarker}' >&2; exit {MissingExitCode}";

    /** 直接跑给定的绝对路径, 或跑 PATH 上(或远端目录里)的 dsharp。 */
    private static string LegacyCommand(MachineSpec machine, string? hostCommandPath)
    {
        var environment = RemoteShell.HomeAssignment(machine.HarnessHome);
        if (!string.IsNullOrEmpty(hostCommandPath))
        {
            // Absolute paths may target Windows: quote whitespace in a form accepted by cmd and POSIX shells.
            var command = hostCommandPath.Any(char.IsWhiteSpace) ? $"\"{hostCommandPath}\"" : hostCommandPath;
            return $"{environment}{command} host --serve --stdio";
        }
        var launcher = string.IsNullOrEmpty(machine.RemotePath) ? "dsharp" : "./dsharp";
        var prefix = string.IsNullOrEmpty(machine.RemotePath) ? "" : $"cd {RemoteShell.Quote(machine.RemotePath)} && ";
        return $"{prefix}{environment}{launcher} host --serve --stdio";
    }
}

/** 远端找不到可执行的 dsharp: 自动部署据此决定是否上传, 关闭自动部署时直接把它报给用户。 */
public sealed class RemoteDsharpMissingException(string message, Exception inner) : IOException(message, inner);
