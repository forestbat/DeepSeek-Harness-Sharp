using System.Diagnostics;
using Dsh.RemoteHost;
using Dsh.Transport;

namespace Dsh.Fleet;

/**
 * One established transport to a machine's host: a local loopback connection, or an ssh process carrying the stdio bridge.
 * Exited completes when the ssh process ends; local links have no process and rely on the heartbeat.
 */
internal sealed class HostLink(RemoteHostClient client, SshHostLauncher.Connection? ssh) : IAsyncDisposable
{
    /** How many 100 ms connection attempts a freshly started local host gets to compose its plugins and bind its socket. */
    private const int StartedHostConnectAttempts = 300;

    /** 本地端点可能是残留进程: 握手超过这个时间就当作不可用, 交给重连循环。 */
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    public RemoteHostClient Client { get; } = client;

    public Process? Process => ssh?.Process;

    public Task Exited => ssh?.Process.WaitForExitAsync() ?? Client.WhenClosed;

    /** Connects to the local host of the machine's harness home, starting it first through startHost when it is not reachable. */
    public static async Task<HostLink> OpenLocalAsync(MachineSpec machine, FleetOptions options, CancellationToken cancellationToken)
    {
        var root = LocalRoot(machine);
        var attempts = 1;
        if (options.StartLocalHost is { } startHost)
        {
            if (await RemoteHostConnector.TryConnectClientAsync(root, null, options.ClientName, cancellationToken).ConfigureAwait(false) is { } existing)
                return new HostLink(existing, null);
            cancellationToken.ThrowIfCancellationRequested();
            await startHost(machine, cancellationToken).ConfigureAwait(false);
            attempts = StartedHostConnectAttempts;
        }

        var stream = await RemoteHostConnector.ConnectAsync(root, cancellationToken, attempts).ConfigureAwait(false);
        RemoteHostClient connected;
        try
        {
            // 端口文件可能还指向一个残留对端: TCP 连得上不等于它是宿主, 握手必须有上限。
            connected = await RemoteHostClient.ConnectAsync(stream, null, options.ClientName, cancellationToken)
                .WaitAsync(HandshakeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new IOException("the local host did not answer the handshake in time", error);
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new IOException("the local host did not answer the handshake in time", error);
        }

        return new HostLink(connected, null);
    }

    public static async Task<HostLink> OpenRemoteAsync(MachineSpec machine, string? commandPath, FleetOptions options, CancellationToken cancellationToken)
        => machine.IsWsl
            ? await OpenWslAsync(machine, commandPath, options, cancellationToken).ConfigureAwait(false)
            : await OpenSshAsync(machine, commandPath, options, cancellationToken).ConfigureAwait(false);

    public static async Task<HostLink> OpenSshAsync(MachineSpec machine, string? commandPath, FleetOptions options, CancellationToken cancellationToken)
    {
        var connection = await SshHostLauncher.ConnectAsync(machine, commandPath, options.ClientName, cancellationToken, options.SshTransportAdapter).ConfigureAwait(false);
        return new HostLink(connection.Client, connection);
    }

    private static async Task<HostLink> OpenWslAsync(MachineSpec machine, string? commandPath, FleetOptions options, CancellationToken cancellationToken)
    {
        var channel = new WslTransport(machine, options.WslExecutablePath).OpenCommand(SshHostLauncher.HarnessCommand(machine, commandPath));
        var connection = await SshHostLauncher.ConnectChannelAsync(channel, $"wsl {machine.Target} 失败", options.ClientName, cancellationToken).ConfigureAwait(false);
        return new HostLink(connection.Client, connection);
    }

    /** The endpoint root of a local machine: its configured harness home, or the default one (DSH_HOME or ~/.dsh, following .storage-root). */
    public static string LocalRoot(MachineSpec machine)
        => string.IsNullOrWhiteSpace(machine.HarnessHome) ? LocalEndpointRoot.Resolve() : LocalEndpointRoot.FollowMarker(machine.HarnessHome);

    public async ValueTask DisposeAsync()
    {
        if (ssh is not null)
            await ssh.DisposeAsync().ConfigureAwait(false);
        else
            await Client.DisposeAsync().ConfigureAwait(false);
    }
}
