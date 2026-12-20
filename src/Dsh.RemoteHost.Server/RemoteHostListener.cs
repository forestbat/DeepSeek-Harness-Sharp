using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using Dsh.Transport;

namespace Dsh.RemoteHost;

/**
 * loopback 监听: Unix domain socket(非 Windows) 或 TCP loopback + 端口文件(Windows); 逐连接服务。
 * Every connection must open with the daemon's LocalEndpointToken before any JSON-RPC frame; the stdio bridge presents it on behalf of the SSH client.
 * TCP port files are immutable snapshots: publish a complete sibling by rename; readers allow replacement while holding the old snapshot.
 */
public static class RemoteHostListener
{
    private static readonly TimeSpan ConnectionDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PostAbortDrainTimeout = TimeSpan.FromMilliseconds(500);


    public static async Task ServeLoopbackAsync(
        RemoteHostServer server,
        string? root,
        CancellationToken cancellationToken)
    {
        // The token is issued into the owner-only run directory before the endpoint becomes reachable.
        using var token = LocalEndpointToken.Issue(RemoteHostEndpoint.EndpointFile(root));
        if (OperatingSystem.IsWindows())
            await ServeTcpAsync(server, root, token, cancellationToken).ConfigureAwait(false);
        else
            await ServeUnixAsync(server, root, token, cancellationToken).ConfigureAwait(false);
    }

    /**
     * 非回环监听必须带令牌: 一条裸 TCP 端口就能拿到这个宿主的全部会话与工具能力。
     * 调用方没给令牌时现生成一个, 回环监听则允许不带。
     */
    public static string? ResolveExposedToken(IPEndPoint endpoint, string? requested, bool requireToken = false)
        => requested is { Length: > 0 }
            ? requested
            : !requireToken && endpoint.Address.Equals(IPAddress.Loopback)
                ? null
                : Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /**
     * 局域网监听(手机等外部客户端): 直接服务 JSON-RPC, 令牌由 RemoteHostServer 在握手里校验,
     * 因此不写 run 目录的端口文件、也不读连接前的裸令牌前缀。
     */
    public static async Task ServeEndpointAsync(
        RemoteHostServer server,
        IPEndPoint endpoint,
        Func<IPEndPoint, Task>? ready,
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(endpoint);
        listener.Start();
        Dictionary<Task, (Stream Stream, IDisposable Owner)> connections = [];
        Lock gate = new();
        try
        {
            if (ready is not null)
                await ready((IPEndPoint)listener.LocalEndpoint).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (cancellationToken.IsCancellationRequested
                    && error is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    break;
                }
                var stream = new NetworkStream(client.Client, ownsSocket: true);
                TrackConnection(connections, gate, stream, client, ServeExposedConnectionAsync(server, stream, client, cancellationToken));
            }
        }
        finally
        {
            listener.Stop();
            await DrainConnectionsAsync(connections, gate).ConfigureAwait(false);
        }
    }

    private static async Task ServeExposedConnectionAsync(RemoteHostServer server, Stream stream, IDisposable owner, CancellationToken cancellationToken)
    {
        using (owner)
        await using (stream)
        {
            try
            {
                await server.ServeAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task ServeTcpAsync(RemoteHostServer server, string? root, LocalEndpointToken token, CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var portFile = RemoteHostEndpoint.PortFile(root);
        var temporary = $"{portFile}.{Guid.NewGuid():N}.tmp";
        Dictionary<Task, (Stream Stream, IDisposable Owner)> connections = [];
        Lock gate = new();
        try
        {
            await File.WriteAllTextAsync(temporary, ((IPEndPoint)listener.LocalEndpoint).Port.ToString(), cancellationToken).ConfigureAwait(false);
            if (File.Exists(portFile))
                File.Replace(temporary, portFile, destinationBackupFileName: null);
            else
                File.Move(temporary, portFile);
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (cancellationToken.IsCancellationRequested
                    && error is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // 取消时底层可能以 SocketException(而非 OperationCanceledException)结束挂起的 accept。
                    break;
                }

                // 每条连接独立服务: 一个半开/卡住的连接不能阻塞后续连接。
                var stream = new NetworkStream(client.Client, ownsSocket: true);
                TrackConnection(connections, gate, stream, client, ServeConnectionAsync(server, stream, client, token, cancellationToken));
            }
        }
        finally
        {
            listener.Stop();
            TryDelete(temporary);
            TryDelete(portFile);
            await DrainConnectionsAsync(connections, gate).ConfigureAwait(false);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static async Task ServeUnixAsync(RemoteHostServer server, string? root, LocalEndpointToken token, CancellationToken cancellationToken)
    {
        var socketPath = RemoteHostEndpoint.SocketPath(root);
        using var listener = OwnerOnlyFiles.ListenUnixSocket(socketPath, 8);
        Dictionary<Task, (Stream Stream, IDisposable Owner)> connections = [];
        Lock gate = new();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (cancellationToken.IsCancellationRequested
                    && error is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // 取消时底层可能以 SocketException(而非 OperationCanceledException)结束挂起的 accept。
                    break;
                }

                // 每条连接独立服务: 一个半开/卡住的连接不能阻塞后续连接。
                var stream = new NetworkStream(socket, ownsSocket: true);
                TrackConnection(connections, gate, stream, socket, ServeConnectionAsync(server, stream, socket, token, cancellationToken));
            }
        }
        finally
        {
            TryDelete(socketPath);
            await DrainConnectionsAsync(connections, gate).ConfigureAwait(false);
        }
    }

    private static void TrackConnection(
        Dictionary<Task, (Stream Stream, IDisposable Owner)> active,
        Lock gate,
        Stream stream,
        IDisposable owner,
        Task connection)
    {
        if (connection.IsCompleted)
            return;
        lock (gate)
            active[connection] = (stream, owner);
        _ = connection.ContinueWith(
            static (completed, state) =>
            {
                var (map, sync) = ((Dictionary<Task, (Stream Stream, IDisposable Owner)>, Lock))state!;
                lock (sync)
                    map.Remove(completed);
            },
            (active, gate),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /**
     * 尽力等待活跃连接收尾; 超时后主动关闭仍未结束的连接流以解除阻塞的读写。
     * Non-cancellable backend work that ignores cancellation and stream abort cannot be forcibly killed, so post-abort wait stays bounded.
     */
    private static async Task DrainConnectionsAsync(Dictionary<Task, (Stream Stream, IDisposable Owner)> active, Lock gate)
    {
        KeyValuePair<Task, (Stream Stream, IDisposable Owner)>[] pending;
        lock (gate)
            pending = [.. active];
        if (pending.Length == 0)
            return;
        var all = Task.WhenAll(pending.Select(static entry => entry.Key));
        // Observe Task.WhenAll faults even when WaitAsync times out and stops awaiting it.
        _ = all.ContinueWith(
            static faulted => _ = faulted.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        try
        {
            await all.WaitAsync(ConnectionDrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            foreach (var (task, (stream, owner)) in pending)
            {
                if (task.IsCompleted)
                    continue;
                try { stream.Dispose(); } catch (Exception) { }
                try { owner.Dispose(); } catch (Exception) { }
            }
            try
            {
                await all.WaitAsync(PostAbortDrainTimeout).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        catch (Exception)
        {
            // Connection-level faults are observed above and must not mask listener shutdown.
        }
    }

    /**
     * 服务一条连接; 任何连接级异常只终结该连接, 不影响监听循环。
     * A connection without the matching token is closed before the host serves it.
     */
    private static async Task ServeConnectionAsync(RemoteHostServer server, Stream stream, IDisposable owner, LocalEndpointToken token, CancellationToken cancellationToken)
    {
        using (owner)
        await using (stream)
        {
            try
            {
                if (await PresentsTokenAsync(stream, token, cancellationToken).ConfigureAwait(false))
                    await server.ServeAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    /** Reads exactly the token's length, so no byte of the JSON-RPC stream behind it is consumed; an early EOF surfaces as EndOfStreamException. */
    private static async Task<bool> PresentsTokenAsync(Stream stream, LocalEndpointToken token, CancellationToken cancellationToken)
    {
        var preamble = new byte[LocalEndpointToken.ValueLength];
        await stream.ReadExactlyAsync(preamble, cancellationToken).ConfigureAwait(false);
        return token.Matches(Encoding.UTF8.GetString(preamble));
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

}
