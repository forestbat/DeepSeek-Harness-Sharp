using System.Diagnostics;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;

namespace Dsh.Fleet;

/** Connects the host protocol over an SSH stdio command; SSH authentication and process ownership live in SshTransport. */
public static class SshHostLauncher
{
    public sealed class Connection : IAsyncDisposable
    {
        private readonly SshCommandChannel _channel;
        public RemoteHostClient Client { get; }
        public Process Process => _channel.Process;

        internal Connection(RemoteHostClient client, SshCommandChannel channel)
        {
            Client = client;
            _channel = channel;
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

    public static async Task<Connection> ConnectAsync(MachineSpec machine, string? hostCommandPath, string clientName, CancellationToken cancellationToken, ISshTransportAdapter? adapter = null, HostShareHelloAuth? shareAuth = null, TimeSpan? handshakeTimeout = null)
    {
        var channel = new SshTransport(machine, adapter).OpenCommand(HarnessCommand(machine, hostCommandPath));
        try
        {
            var handshake = RemoteHostClient.ConnectAsync(channel.Stream, token: null, clientName, shareAuth, cancellationToken);
            var client = handshakeTimeout is { } timeout
                ? await handshake.WaitAsync(timeout, cancellationToken).ConfigureAwait(false)
                : await handshake.ConfigureAwait(false);
            channel.AuthenticationCompleted();
            return new Connection(client, channel);
        }
        // 用户取消不是连接失败: 原样抛出去, 界面才会显示"已取消"而不是一条红色报错。
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            channel.Dispose();
            throw;
        }
        catch (TimeoutException error)
        {
            // ssh 认证过了但宿主一直不回话: 单独报出来, 别把它混进 ssh 认证失败里。
            var detail = channel.ErrorOutput;
            channel.Dispose();
            throw new IOException(
                $"ssh {machine.Target} 已连上但 {(handshakeTimeout ?? TimeSpan.Zero).TotalSeconds:F0}s 内没有回应握手{(detail.Length == 0 ? "" : $": {detail}")}", error);
        }
        catch (Exception error)
        {
            var detail = channel.ErrorOutput;
            if (detail.Length == 0)
                detail = error.Message;
            channel.Dispose();
            if (error is HostProtocolMismatchException mismatch)
                throw new HostProtocolMismatchException(mismatch.LocalVersion, mismatch.RemoteVersion, detail);
            throw new IOException($"ssh {machine.Target} 失败（认证方式 {machine.Auth}）: {detail}", error);
        }
    }

    private static string HarnessCommand(MachineSpec machine, string? hostCommandPath)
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
