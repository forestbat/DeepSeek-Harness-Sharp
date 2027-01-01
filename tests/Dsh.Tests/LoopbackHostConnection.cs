using System.Net;
using System.Net.Sockets;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/**
 * 进程内的一对 loopback TCP 连接: 服务端那一端跑真实 host 服务(或 stdio 桥), 这一端接成真实的 RemoteHostClient。
 * 两端都走真实传输与协议栈, 只是不经过 ssh 或套接字端点; 析构时关掉两端、取消并等 serve 收尾。
 */
internal sealed class LoopbackHostConnection : IAsyncDisposable
{
    private readonly TcpClient _serverTcp;
    private readonly TcpClient _clientTcp;
    private readonly CancellationTokenSource _serving;
    private readonly Task _serve;

    private LoopbackHostConnection(RemoteHostClient client, TcpClient clientTcp, TcpClient serverTcp, CancellationTokenSource serving, Task serve)
    {
        Client = client;
        _clientTcp = clientTcp;
        _serverTcp = serverTcp;
        _serving = serving;
        _serve = serve;
    }

    public RemoteHostClient Client { get; }

    /** serve 在服务端那一端处理这条连接; 握手失败时它同样被取消并等到收尾, 再把原异常抛给调用方。 */
    public static async Task<LoopbackHostConnection> CreateAsync(
        Func<Stream, CancellationToken, Task> serve,
        string? token = null,
        string? clientName = null,
        HostShareHelloAuth? shareAuth = null,
        CancellationToken cancellationToken = default)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        TcpClient clientTcp;
        TcpClient serverTcp;
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accepting = listener.AcceptTcpClientAsync(cancellationToken);
            clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            serverTcp = await accepting;
        }
        finally
        {
            listener.Stop();
        }

        var serving = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var serveTask = Task.Run(() => serve(serverTcp.GetStream(), serving.Token), CancellationToken.None);
        try
        {
            var client = await RemoteHostClient.ConnectAsync(clientTcp.GetStream(), token, clientName, shareAuth, cancellationToken);
            return new LoopbackHostConnection(client, clientTcp, serverTcp, serving, serveTask);
        }
        catch
        {
            clientTcp.Dispose();
            serverTcp.Dispose();
            await serving.CancelAsync();
            try
            {
                await serveTask;
            }
            catch (OperationCanceledException)
            {
            }

            serving.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        _clientTcp.Dispose();
        _serverTcp.Dispose();
        await _serving.CancelAsync();
        try
        {
            await _serve;
        }
        catch (OperationCanceledException)
        {
        }

        _serving.Dispose();
    }
}
