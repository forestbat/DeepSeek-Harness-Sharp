using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Transport;

namespace Dsh.Channels;

public sealed class ChannelWebhookListener(
    WebhookChannelAdapter github,
    SlackChannelAdapter slack,
    DiscordChannelAdapter discord,
    string? authToken = null,
    int maxConcurrentRequests = 32,
    FeishuChannelAdapter? feishu = null,
    DingTalkChannelAdapter? dingtalk = null,
    WeComChannelAdapter? wecom = null) : IAsyncDisposable, IDisposable
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;
    private const int MaxEarlyCloseDrainBytes = 16 * 1024;
    private static readonly TimeSpan GateAcquireTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EarlyCloseLingerTimeout = TimeSpan.FromMilliseconds(250);

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _concurrencyGate = new(
        maxConcurrentRequests >= 1 ? maxConcurrentRequests : throw new ArgumentOutOfRangeException(nameof(maxConcurrentRequests)),
        maxConcurrentRequests);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private Task? _acceptLoop;

    public int Port { get; private set; }
    public Uri? BaseUri { get; private set; }
    public bool IsListening
    {
        get
        {
            lock (_gate)
                return _listener is not null;
        }
    }

    public Task<int> StartListenerAsync(int port = 0, string host = "127.0.0.1", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_listener is not null)
                return Task.FromResult(Port);

            var address = string.IsNullOrWhiteSpace(host) || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                ? IPAddress.Loopback
                : IPAddress.Parse(host);
            if (!IPAddress.IsLoopback(address) && string.IsNullOrWhiteSpace(authToken))
                throw new InvalidOperationException("Non-loopback webhook listener requires an authToken.");

            return StartBoundListenerLocked(address, port);
        }
    }

    public async Task StopAsync()
    {
        var (listener, cts, loop) = DetachListenerState();
        if (cts is not null)
            await cts.CancelAsync().ConfigureAwait(false);
        listener?.Stop();
        await AwaitAcceptLoopAsync(loop).ConfigureAwait(false);
        await DrainInFlightAsync().ConfigureAwait(false);
        cts?.Dispose();
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private Task<int> StartBoundListenerLocked(IPAddress address, int port)
    {
        var listener = new TcpListener(address, port);
        CancellationTokenSource? cts = null;
        try
        {
            listener.Start();
            var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var hostLiteral = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
            cts = new CancellationTokenSource();
            _listener = listener;
            _lifetime = cts;
            Port = boundPort;
            BaseUri = new Uri($"http://{hostLiteral}:{boundPort}");
            _acceptLoop = AcceptLoopAsync(listener, cts.Token);
            return Task.FromResult(boundPort);
        }
        catch
        {
            cts?.Dispose();
            listener.Stop();
            throw;
        }
    }

    private (TcpListener? Listener, CancellationTokenSource? Cts, Task? Loop) DetachListenerState()
    {
        lock (_gate)
        {
            var state = (_listener, _lifetime, _acceptLoop);
            _listener = null;
            _lifetime = null;
            _acceptLoop = null;
            Port = 0;
            BaseUri = null;
            return state;
        }
    }

    private static async Task AwaitAcceptLoopAsync(Task? loop)
    {
        if (loop is null)
            return;
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private async Task DrainInFlightAsync()
    {
        var pending = _inFlight.Keys.ToArray();
        if (pending.Length == 0)
            return;
        try
        {
            await Task.WhenAll(pending).WaitAsync(ShutdownDrainTimeout).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            // Best-effort bounded drain on shutdown.
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await AcceptNextClientAsync(listener, cancellationToken).ConfigureAwait(false);
                if (client is null)
                    break;
                TrackConnection(HandleConnectionAsync(client, cancellationToken));
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            ClearListenerIfCurrent(listener);
        }
    }

    private static async Task<TcpClient?> AcceptNextClientAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                return await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (SocketException)
            {
                if (cancellationToken.IsCancellationRequested)
                    return null;
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
        return null;
    }

    private void TrackConnection(Task task)
    {
        _inFlight[task] = 0;
        _ = task.ContinueWith(
            static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
            _inFlight,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ClearListenerIfCurrent(TcpListener listener)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_listener, listener))
            {
                _listener = null;
                Port = 0;
                BaseUri = null;
            }
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            if (!await TryEnterConcurrencyGateAsync(client.Client, stream, cancellationToken).ConfigureAwait(false))
                return;
            try
            {
                await ProcessConnectionStreamAsync(client.Client, stream, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _concurrencyGate.Release();
            }
        }
    }

    private async Task<bool> TryEnterConcurrencyGateAsync(Socket socket, NetworkStream stream, CancellationToken cancellationToken)
    {
        bool acquired;
        try
        {
            acquired = await _concurrencyGate.WaitAsync(GateAcquireTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        if (acquired)
            return true;

        if (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await WriteResponseAsync(
                    stream,
                    503,
                    JsonError("Too many concurrent webhook requests."),
                    ChannelAdapterSupport.JsonContentType,
                    cancellationToken).ConfigureAwait(false);
                await HalfCloseAndDrainAsync(socket, stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                // Client disconnected before reading 503 response.
            }
        }
        return false;
    }

    private async Task ProcessConnectionStreamAsync(Socket socket, NetworkStream stream, CancellationToken cancellationToken)
    {
        try
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readCts.CancelAfter(ReadTimeout);
            var head = await HttpRequestReader.ReadHeadAsync(stream, readCts.Token).ConfigureAwait(false);
            if (head is null)
                return;
            if (!string.IsNullOrWhiteSpace(authToken) && !IsAuthorized(head.Headers, authToken))
            {
                await WriteResponseAsync(stream, 401, JsonError("Unauthorized."), ChannelAdapterSupport.JsonContentType, cancellationToken).ConfigureAwait(false);
                await HalfCloseAndDrainAsync(socket, stream, cancellationToken).ConfigureAwait(false);
                return;
            }

            var body = await TryReadBodyAsync(socket, stream, head, readCts.Token, cancellationToken).ConfigureAwait(false);
            if (body is null)
                return;

            using var dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dispatchCts.CancelAfter(DispatchTimeout);
            var queryParams = ParseQueryParams(head.Query);
            var result = await RouteRequestAsync(head.Method, head.Path, queryParams, head.Headers, body, dispatchCts.Token).ConfigureAwait(false);
            await WriteResponseAsync(stream, result.StatusCode, result.JsonBody, result.ContentType, dispatchCts.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
        {
            // Connection closed or cancelled during shutdown.
        }
        catch (FormatException)
        {
            await WriteResponseAsync(stream, 400, JsonError("Malformed HTTP request."), ChannelAdapterSupport.JsonContentType, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await WriteResponseAsync(stream, 500, JsonError(error.Message), ChannelAdapterSupport.JsonContentType, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]?> TryReadBodyAsync(
        Socket socket,
        NetworkStream stream,
        HttpRequestHead head,
        CancellationToken readToken,
        CancellationToken shutdownToken)
    {
        try
        {
            return await HttpRequestReader.ReadBodyAsync(
                stream,
                head,
                MaxBodyBytes,
                allowChunked: true,
                allowExpectContinue: false,
                readToken).ConfigureAwait(false);
        }
        catch (HttpBodyTooLargeException)
        {
            await WriteResponseAsync(stream, 413, JsonError("Payload too large."), ChannelAdapterSupport.JsonContentType, shutdownToken).ConfigureAwait(false);
            await HalfCloseAndDrainAsync(socket, stream, shutdownToken).ConfigureAwait(false);
            return null;
        }
        catch (InvalidDataException error)
        {
            await WriteResponseAsync(stream, 400, JsonError(error.Message), ChannelAdapterSupport.JsonContentType, shutdownToken).ConfigureAwait(false);
            await HalfCloseAndDrainAsync(socket, stream, shutdownToken).ConfigureAwait(false);
            return null;
        }
    }

    // Half-close write first and drain unread request bytes so Windows Winsock does not emit RST while the client reads the response.
    private static async Task HalfCloseAndDrainAsync(Socket socket, NetworkStream stream, CancellationToken cancellationToken)
    {
        try { socket.Shutdown(SocketShutdown.Send); }
        catch (SocketException) { return; }
        catch (ObjectDisposedException) { return; }

        using var lingerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lingerCts.CancelAfter(EarlyCloseLingerTimeout);
        var buffer = new byte[1024];
        var drained = 0;
        try
        {
            while (drained < MaxEarlyCloseDrainBytes)
            {
                var read = await stream.ReadAsync(buffer, lingerCts.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                drained += read;
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task<WebhookHandleResult> RouteRequestAsync(
        string method,
        string path,
        IReadOnlyDictionary<string, string> queryParams,
        IReadOnlyDictionary<string, string> headers,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var routePath = path.ToLowerInvariant();
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            if (routePath == "/health")
                return new WebhookHandleResult(200, JsonSerializer.Serialize(new WebhookAckResponse(true, "healthy"), DshChannelsJsonContext.Default.WebhookAckResponse));
            if (routePath == "/webhooks/wecom" && wecom is not null)
                return await wecom.HandleVerificationAsync(headers, queryParams).ConfigureAwait(false);
            if (routePath == "/webhooks/wecom")
                return new WebhookHandleResult(404, JsonError($"Route '{path}' not found."));
            return new WebhookHandleResult(405, JsonError("Method not allowed."));
        }

        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return new WebhookHandleResult(405, JsonError("Method not allowed."));

        return routePath switch
        {
            "/webhooks/github" => await github.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/slack" => await slack.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/discord" => await discord.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/feishu" or "/webhooks/lark" when feishu is not null => await feishu.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/dingtalk" when dingtalk is not null => await dingtalk.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/wecom" when wecom is not null => await wecom.HandleInboundAsync(headers, queryParams, body, cancellationToken).ConfigureAwait(false),
            _ => new WebhookHandleResult(404, JsonError($"Route '{path}' not found.")),
        };
    }

    private static Dictionary<string, string> ParseQueryParams(string rawQuery)
    {
        var queryParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(rawQuery))
            return queryParams;
        foreach (var pair in rawQuery.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
                continue;
            var key = Uri.UnescapeDataString(pair[..equals].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
            queryParams[key] = value;
        }
        return queryParams;
    }

    private static bool IsAuthorized(IReadOnlyDictionary<string, string> headers, string expectedToken)
    {
        string? supplied = null;
        if (headers.TryGetValue("Authorization", out var authHeader)
            && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            supplied = authHeader[7..].Trim();
        }
        else if (headers.TryGetValue("X-Webhook-Auth", out var customHeader))
        {
            supplied = customHeader.Trim();
        }
        if (string.IsNullOrEmpty(supplied))
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string body,
        string contentType,
        CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            503 => "Service Unavailable",
            _ => "Internal Server Error",
        };
        var headers = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string JsonError(string message)
        => JsonSerializer.Serialize(new WebhookAckResponse(false, Error: message), DshChannelsJsonContext.Default.WebhookAckResponse);
}
