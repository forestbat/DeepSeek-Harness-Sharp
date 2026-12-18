using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Runtime;
using Dsh.Transport;

namespace Dsh.Channels;

public sealed class ChannelWebhookListener : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxBodyBytes = 25 * 1024 * 1024;
    private const int MaxEarlyCloseDrainBytes = 16 * 1024;
    private static readonly TimeSpan GateAcquireTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EarlyCloseLingerTimeout = TimeSpan.FromMilliseconds(250);

    private readonly Dictionary<string, IWebhookInboundAdapter> _routes = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _authToken;
    private readonly List<IPNetwork> _allowedCidrs = [];
    private readonly int _maxBodyBytes;
    private readonly Logger? _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<Task, byte> _inFlight = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _lifetime;
    private Task? _acceptLoop;

    internal ChannelWebhookListener(
        IEnumerable<IWebhookInboundAdapter> adapters,
        string? authToken = null,
        IReadOnlyList<string>? allowedCidrs = null,
        int maxConcurrentRequests = 32,
        int maxBodyBytes = DefaultMaxBodyBytes,
        Logger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        if (maxConcurrentRequests < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentRequests));
        if (maxBodyBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes));

        _authToken = authToken;
        _maxBodyBytes = maxBodyBytes;
        _logger = logger;
        _concurrencyGate = new SemaphoreSlim(maxConcurrentRequests, maxConcurrentRequests);

        foreach (var adapter in adapters)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            foreach (var route in adapter.Routes)
            {
                var normalized = NormalizeRoute(route);
                if (!_routes.TryAdd(normalized, adapter))
                    throw new ArgumentException($"Duplicate webhook route '{normalized}'.", nameof(adapters));
            }
        }

        if (allowedCidrs is not null)
        {
            foreach (var raw in allowedCidrs)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                    _allowedCidrs.Add(ParseCidr(raw));
            }
        }
    }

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
            if (!IPAddress.IsLoopback(address) && string.IsNullOrWhiteSpace(_authToken) && _allowedCidrs.Count == 0)
                throw new InvalidOperationException("Non-loopback webhook listener requires either authToken or allowedCidrs.");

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
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException or SocketException)
        {
            // Best-effort bounded drain on shutdown.
        }
        catch (Exception error)
        {
            _logger?.Warn($"In-flight webhook request faulted during listener shutdown: {error.Message}");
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
            if (AuthorizeRequest(socket.RemoteEndPoint, head.Headers) is { } denial)
            {
                await WriteResponseAsync(stream, denial.StatusCode, JsonError(denial.Message), ChannelAdapterSupport.JsonContentType, cancellationToken).ConfigureAwait(false);
                await HalfCloseAndDrainAsync(socket, stream, cancellationToken).ConfigureAwait(false);
                return;
            }

            var body = await TryReadBodyAsync(socket, stream, head, _maxBodyBytes, readCts.Token, cancellationToken).ConfigureAwait(false);
            if (body is null)
                return;

            using var dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dispatchCts.CancelAfter(DispatchTimeout);
            var queryParams = ParseQueryParams(head.Query);
            var result = await RouteRequestAsync(head.Method, head.Path, queryParams, head.Headers, body, dispatchCts.Token).ConfigureAwait(false);
            await WriteResponseAsync(stream, result.StatusCode, result.Body, result.ContentType, dispatchCts.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
        {
            // Connection closed or cancelled during shutdown.
        }
        catch (FormatException)
        {
            await TryWriteErrorResponseAsync(stream, 400, "Malformed HTTP request.").ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _logger?.Error($"Unhandled webhook listener error ({error.GetType().Name}): {error.Message}");
            await TryWriteErrorResponseAsync(stream, 500, "Internal server error.").ConfigureAwait(false);
        }
    }

    private (int StatusCode, string Message)? AuthorizeRequest(EndPoint? remoteEndPoint, IReadOnlyDictionary<string, string> headers)
    {
        var hasToken = !string.IsNullOrWhiteSpace(_authToken);
        var hasCidrs = _allowedCidrs.Count > 0;
        if (!hasToken && !hasCidrs)
            return null;
        if (hasToken && IsAuthorized(headers, _authToken!))
            return null;
        if (hasCidrs && IsRemoteIpAllowed(remoteEndPoint, _allowedCidrs))
            return null;
        return hasToken
            ? (401, "Unauthorized.")
            : (403, "Remote IP address is not in allowedCidrs.");
    }

    private static async Task TryWriteErrorResponseAsync(NetworkStream stream, int statusCode, string message)
    {
        try
        {
            await WriteResponseAsync(stream, statusCode, JsonError(message), ChannelAdapterSupport.JsonContentType, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Ignore write errors if the client already disconnected.
        }
    }

    private static async Task<byte[]?> TryReadBodyAsync(
        Socket socket,
        NetworkStream stream,
        HttpRequestHead head,
        int maxBodyBytes,
        CancellationToken readToken,
        CancellationToken shutdownToken)
    {
        try
        {
            return await HttpRequestReader.ReadBodyAsync(
                stream,
                head,
                maxBodyBytes,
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
        var routePath = NormalizeRoute(path);
        if (routePath == "/health")
        {
            return string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                ? new WebhookHandleResult(200, JsonSerializer.Serialize(new WebhookAckResponse(true, "healthy"), DshChannelsJsonContext.Default.WebhookAckResponse))
                : ChannelAdapterSupport.MethodNotAllowed();
        }

        if (_routes.TryGetValue(routePath, out var adapter))
            return await adapter.HandleHttpAsync(method, queryParams, headers, body, cancellationToken).ConfigureAwait(false);

        return new WebhookHandleResult(404, JsonError($"Route '{path}' not found."));
    }

    private static string NormalizeRoute(string path)
        => path.Length > 1 ? path.TrimEnd('/').ToLowerInvariant() : path.ToLowerInvariant();

    private static IPNetwork ParseCidr(string raw)
    {
        var trimmed = raw.Trim();
        if (IPNetwork.TryParse(trimmed, out var network))
            return network;
        if (IPAddress.TryParse(trimmed, out var singleIp))
            return new IPNetwork(singleIp, singleIp.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
        throw new ArgumentException($"Invalid CIDR or IP address in allowedCidrs: '{raw}'.");
    }

    private static bool IsRemoteIpAllowed(EndPoint? remoteEndPoint, List<IPNetwork> allowedCidrs)
    {
        if (remoteEndPoint is not IPEndPoint ipEndPoint)
            return false;
        var address = ipEndPoint.Address;
        foreach (var network in allowedCidrs)
        {
            if (network.Contains(address))
                return true;
            if (address.IsIPv4MappedToIPv6 && network.Contains(address.MapToIPv4()))
                return true;
        }
        return false;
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
            var key = Uri.UnescapeDataString(pair[..equals]);
            var value = Uri.UnescapeDataString(pair[(equals + 1)..]);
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
            403 => "Forbidden",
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
