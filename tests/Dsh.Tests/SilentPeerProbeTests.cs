using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dsh.Fleet;
using Dsh.RemoteHost;
using Dsh.Transport;

namespace Dsh.Tests;

/**
 * 端点被一个"只 accept、从不回包"的对端占住时的行为:
 * 探针必须在 HostProbeTimeout 内放弃, 否则 dsharp session list 之类的本地客户端会永久卡住.
 */
[Collection(SerialProcessCollection.Name)]
public sealed class SilentPeerProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Probe_GivesUpWhenThePeerNeverAnswersTheHandshake()
    {
        // 套接字路径必须短: 这棵树要放下 <home>/run/host.sock。
        var home = TempTree.CreateSocketDirectory("sp");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        Directory.CreateDirectory(Path.Combine(home, "run"));
        await File.WriteAllTextAsync(RemoteHostEndpoint.PortFile(home), port.ToString(), Ct);
        using var tokenFile = LocalEndpointToken.Issue(RemoteHostEndpoint.EndpointFile(home));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var keeping = KeepAcceptingAsync(listener, stop.Token);
        try
        {
            var watch = Stopwatch.StartNew();
            var client = await RemoteHostConnector.TryConnectClientAsync(home, null, "probe", Ct)
                .WaitAsync(TimeSpan.FromSeconds(20), Ct);
            watch.Stop();
            Assert.Null(client);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12), $"probe took {watch.Elapsed}");
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await keeping;
            TempTree.Delete(home);
        }
    }

    [Fact]
    public async Task Handshake_HonoursTheCallersCancellation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint!).Port;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var keeping = KeepAcceptingAsync(listener, stop.Token);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, Ct);
            await using var stream = tcp.GetStream();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cancel.CancelAfter(TimeSpan.FromSeconds(2));
            var watch = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RemoteHostClient.ConnectAsync(stream, null, "probe", cancel.Token)).WaitAsync(TimeSpan.FromSeconds(15), Ct);
            watch.Stop();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"handshake took {watch.Elapsed}");
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await keeping;
        }
    }

    private static async Task KeepAcceptingAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        var held = new List<TcpClient>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
                held.Add(await listener.AcceptTcpClientAsync(cancellationToken));
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            foreach (var client in held)
                client.Dispose();
        }
    }
}

