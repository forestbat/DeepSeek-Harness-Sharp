using System.Diagnostics;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;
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

    public static async Task<HostLink> OpenSshAsync(MachineSpec machine, string? commandPath, FleetOptions options, CancellationToken cancellationToken)
    {
        var connection = await SshHostLauncher
            .ConnectAsync(machine, commandPath, options.ClientName, cancellationToken, options.SshTransportAdapter, handshakeTimeout: options.HandshakeTimeout)
            .ConfigureAwait(false);
        return new HostLink(connection.Client, connection);
    }

    /**
     * 以受控身份进入: 传输仍是 ssh/iroh, 握手时带上按 space 签的 hello(首次带邀请 token)。
     * 之后调用的还是同一批 host.* 方法, 作用域(能力位/exposed roots/吊销)由对端的连接作用域执行。
     */
    public static async Task<HostLink> OpenShareAsync(MachineSpec machine, string? commandPath, FleetOptions options, CancellationToken cancellationToken)
    {
        var identity = HostShareIdentity.LoadOrCreate(ShareIdentityDirectory(options.LocalHome?.Root ?? LocalEndpointRoot.Resolve()));
        var auth = HostShareIdentity.SignHelloAuth(identity, machine.ShareSpaceId ?? "", machine.ShareInviteToken);
        var connection = await SshHostLauncher
            .ConnectAsync(machine, commandPath, options.ClientName, cancellationToken, options.SshTransportAdapter, auth, options.HandshakeTimeout)
            .ConfigureAwait(false);
        return new HostLink(connection.Client, connection);
    }

    /** 本机对外身份所在的目录: 每家 harness home 一份, 与宿主自己的 share 状态分开。 */
    public static string ShareIdentityDirectory(string harnessHomeRoot) => Path.Combine(harnessHomeRoot, "share-guest");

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
