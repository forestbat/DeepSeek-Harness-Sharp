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
    int maxConcurrentRequests = 32) : IAsyncDisposable, IDisposable
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShutdownDrainTimeout = TimeSpan.FromSeconds(5);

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

            var listener = new TcpListener(address, port);
            CancellationTokenSource? cts = null;
            try
            {
                listener.Start();
                var boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                var hostLiteral = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
                var baseUri = new Uri($"http://{hostLiteral}:{boundPort}");
                cts = new CancellationTokenSource();
                _listener = listener;
                _lifetime = cts;
                Port = boundPort;
                BaseUri = baseUri;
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
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            listener = _listener;
            cts = _lifetime;
            loop = _acceptLoop;
            _listener = null;
            _lifetime = null;
            _acceptLoop = null;
            Port = 0;
            BaseUri = null;
        }

        if (cts is not null)
            await cts.CancelAsync().ConfigureAwait(false);
        listener?.Stop();
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
        }
        var pending = _inFlight.Keys.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(ShutdownDrainTimeout).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException)
            {
                // Best-effort bounded drain on shutdown.
            }
        }
        cts?.Dispose();
    }

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var task = HandleConnectionAsync(client, cancellationToken);
                _inFlight[task] = 0;
                _ = task.ContinueWith(
                    static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
                    _inFlight,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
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
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        await using (var stream = client.GetStream())
        {
            try
            {
                await _concurrencyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(ReadTimeout);

                var head = await HttpRequestReader.ReadHeadAsync(stream, readCts.Token).ConfigureAwait(false);
                if (head is null)
                    return;

                if (!string.IsNullOrWhiteSpace(authToken) && !IsAuthorized(head.Headers, authToken))
                {
                    await WriteResponseAsync(stream, 401, JsonError("Unauthorized."), cancellationToken).ConfigureAwait(false);
                    return;
                }

                byte[] body;
                try
                {
                    body = await HttpRequestReader.ReadBodyAsync(
                        stream,
                        head,
                        MaxBodyBytes,
                        allowChunked: true,
                        allowExpectContinue: false,
                        readCts.Token).ConfigureAwait(false);
                }
                catch (HttpBodyTooLargeException)
                {
                    await WriteResponseAsync(stream, 413, JsonError("Payload too large."), cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (InvalidDataException error)
                {
                    await WriteResponseAsync(stream, 400, JsonError(error.Message), cancellationToken).ConfigureAwait(false);
                    return;
                }

                using var dispatchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                dispatchCts.CancelAfter(DispatchTimeout);

                var result = await RouteRequestAsync(head.Method, head.Path, head.Headers, body, dispatchCts.Token)
                    .ConfigureAwait(false);
                await WriteResponseAsync(stream, result.StatusCode, result.JsonBody, dispatchCts.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            {
                // Connection closed or cancelled during shutdown.
            }
            catch (FormatException)
            {
                await WriteResponseAsync(stream, 400, JsonError("Malformed HTTP request."), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                await WriteResponseAsync(stream, 500, JsonError(error.Message), CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _concurrencyGate.Release();
            }
        }
    }

    private async Task<WebhookHandleResult> RouteRequestAsync(
        string method,
        string path,
        IReadOnlyDictionary<string, string> headers,
        byte[] body,
        CancellationToken cancellationToken)
    {
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
            && string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
        {
            return new WebhookHandleResult(200, JsonSerializer.Serialize(new WebhookAckResponse(true, "healthy"), DshChannelsJsonContext.Default.WebhookAckResponse));
        }

        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return new WebhookHandleResult(405, JsonError("Method not allowed."));

        return path.ToLowerInvariant() switch
        {
            "/webhooks/github" => await github.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/slack" => await slack.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            "/webhooks/discord" => await discord.HandleInboundAsync(headers, body, cancellationToken).ConfigureAwait(false),
            _ => new WebhookHandleResult(404, JsonError($"Route '{path}' not found.")),
        };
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

    private static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string jsonBody, CancellationToken cancellationToken)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
        var reason = statusCode switch
        {
            200 => "OK",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            405 => "Method Not Allowed",
            413 => "Payload Too Large",
            _ => "Internal Server Error",
        };
        var headers = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string JsonError(string message)
        => JsonSerializer.Serialize(new WebhookAckResponse(false, Error: message), DshChannelsJsonContext.Default.WebhookAckResponse);
}
