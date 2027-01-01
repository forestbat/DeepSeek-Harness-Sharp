using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Dsh.Llm;

/** Result captured from a local loopback OAuth redirect request. */
public sealed record LoopbackOAuthCallback(
    string? Code,
    string? State,
    string? Error = null,
    string? ErrorDescription = null,
    string? IssuedClientId = null)
{
    public bool IsSuccess => Code is { Length: > 0 } && Error is null;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Code = {(Code is null ? "null" : "***")}, State = {(State is null ? "null" : "***")}, Error = {Error}, ErrorDescription = {ErrorDescription}");
        return true;
    }
}

/**
 * Local loopback HTTP callback server backed by TcpListener.
 * Avoids Windows HttpListener URL ACL restrictions, performs constant-time state checks, and shuts down on dispose.
 */
public sealed class LoopbackOAuthServer : IAsyncDisposable
{
    private const int MaxHeaderLines = 64;

    private const int RequestReadTimeoutSeconds = 30;

    private static readonly byte[] DefaultSuccessPage = Encoding.UTF8.GetBytes(
        "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Sign-in Complete</title><body><p>Authentication complete. You may close this tab.</p></body></html>");

    private static readonly byte[] DefaultErrorPage = Encoding.UTF8.GetBytes(
        "<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Sign-in Failed</title><body><p>Authentication failed. Return to the application for details.</p></body></html>");

    private readonly IPAddress _bindAddress;
    private readonly int _preferredPort;
    private readonly bool _fallbackToEphemeral;
    private readonly string _callbackPath;
    private readonly bool _requireState;
    private readonly string _redirectHost;
    private readonly byte[] _successPage;

    private TcpListener? _listener;

    public LoopbackOAuthServer(
        IPAddress? bindAddress = null,
        int preferredPort = 0,
        string callbackPath = "/oauth/callback",
        bool requireState = true,
        string? redirectHost = null,
        string? successHtml = null,
        bool fallbackToEphemeral = true)
    {
        _bindAddress = bindAddress ?? IPAddress.Loopback;
        _preferredPort = preferredPort;
        _callbackPath = callbackPath.StartsWith('/') ? callbackPath : $"/{callbackPath}";
        _requireState = requireState;
        _redirectHost = redirectHost is { Length: > 0 } ? redirectHost : "127.0.0.1";
        _successPage = successHtml is { Length: > 0 } ? Encoding.UTF8.GetBytes(successHtml) : DefaultSuccessPage;
        _fallbackToEphemeral = fallbackToEphemeral;
    }

    public int Port { get; private set; }

    public string RedirectUri => $"http://{_redirectHost}:{Port}{_callbackPath}";

    public void Start()
    {
        if (_listener is not null)
            return;
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(_bindAddress, _preferredPort);
            listener.Start();
        }
        catch (SocketException) when (_preferredPort > 0 && _fallbackToEphemeral)
        {
            listener?.Dispose();
            listener = new TcpListener(_bindAddress, 0);
            listener.Start();
        }
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async Task<LoopbackOAuthCallback?> WaitForCallbackAsync(string? expectedState, CancellationToken cancellationToken)
    {
        if (_listener is null)
            throw new InvalidOperationException("Call Start() before waiting for callbacks.");
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return null;
            }
            using (client)
            {
                var callback = await HandleClientAsync(client, expectedState, cancellationToken).ConfigureAwait(false);
                if (callback is not null)
                    return callback;
            }
        }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        _listener?.Stop();
        _listener?.Dispose();
        _listener = null;
        return ValueTask.CompletedTask;
    }

    private async Task<LoopbackOAuthCallback?> HandleClientAsync(
        TcpClient client,
        string? expectedState,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(RequestReadTimeoutSeconds));
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        try
        {
            var requestLine = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (requestLine is null)
                return null;
            for (var line = 0; line < MaxHeaderLines; line++)
            {
                var header = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(header))
                    break;
            }
            return await ProcessAsync(stream, requestLine, expectedState, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<LoopbackOAuthCallback?> ProcessAsync(
        NetworkStream stream,
        string requestLine,
        string? expectedState,
        CancellationToken cancellationToken)
    {
        var parts = requestLine.Split(' ');
        if (parts.Length != 3 || !string.Equals(parts[0], "GET", StringComparison.Ordinal))
        {
            await RespondAsync(stream, 405, "Method Not Allowed", cancellationToken).ConfigureAwait(false);
            return null;
        }
        var requestUri = TryParseTarget(parts[1]);
        if (requestUri is null || !string.Equals(requestUri.AbsolutePath, _callbackPath, StringComparison.Ordinal))
        {
            await RespondAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
            return null;
        }
        var state = OAuthPkce.TryGetSingleQueryParameter(requestUri.Query, "state");
        var error = OAuthPkce.TryGetSingleQueryParameter(requestUri.Query, "error");
        if (error is not null)
        {
            // error 分支与成功分支同等校验 state: 缺失或不匹配只回 400 并继续等待,
            // 不能让任意本机请求凭一个 error 参数就终止用户正在进行的登录。
            var errorStateMissing = (_requireState || expectedState is not null) && state is null;
            var errorStateMismatch = expectedState is not null && state is not null && !OAuthPkce.FixedTimeEquals(expectedState, state);
            if (errorStateMissing || errorStateMismatch)
            {
                await RespondAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
                return null;
            }
            var description = OAuthPkce.TryGetSingleQueryParameter(requestUri.Query, "error_description");
            await RespondAsync(stream, 400, "Bad Request", cancellationToken, DefaultErrorPage).ConfigureAwait(false);
            return new LoopbackOAuthCallback(null, state, error, description);
        }
        var code = OAuthPkce.TryGetSingleQueryParameter(requestUri.Query, "code");
        var issuedClientId = OAuthPkce.TryGetSingleQueryParameter(requestUri.Query, "client_id");
        var stateMissing = (_requireState || expectedState is not null) && state is null;
        var stateMismatch = expectedState is not null && state is not null && !OAuthPkce.FixedTimeEquals(expectedState, state);
        if (code is null || stateMissing || stateMismatch)
        {
            await RespondAsync(stream, 400, "Bad Request", cancellationToken).ConfigureAwait(false);
            return null;
        }
        await RespondAsync(stream, 200, "OK", cancellationToken, _successPage).ConfigureAwait(false);
        return new LoopbackOAuthCallback(code, state, IssuedClientId: issuedClientId);
    }

    private static Uri? TryParseTarget(string target)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
            return absolute;
        return Uri.TryCreate($"http://127.0.0.1{target}", UriKind.Absolute, out var relative) ? relative : null;
    }

    private static async Task RespondAsync(
        NetworkStream stream,
        int status,
        string reason,
        CancellationToken cancellationToken,
        byte[]? body = null)
    {
        body ??= [];
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n"
            + "Cache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

/** Launches system browsers or host-provided Intent delegates without throwing on missing desktop openers. */
public static class OAuthBrowserLauncher
{
    public static Func<string, bool>? Override { get; set; }

    public static bool Open(string url)
    {
        if (Override is { } open)
            return open(url);
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else
            {
                var info = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open")
                {
                    ArgumentList = { url },
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                var process = Process.Start(info);
                if (process is null)
                    return false;
                process.StandardInput.Close();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }
}

/** Parsed RFC 8628 device authorization challenge. */
public sealed record OAuthDeviceCodePrompt(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string? VerificationUriComplete,
    int ExpiresInSeconds,
    int IntervalSeconds)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"DeviceCode = ***, UserCode = {UserCode}, VerificationUri = {VerificationUri}, ExpiresInSeconds = {ExpiresInSeconds}, IntervalSeconds = {IntervalSeconds}");
        return true;
    }
}

/** Shared RFC 8628 device authorization validation and slow-down aware token poller. */
public static class OAuthDeviceFlow
{
    private const int SlowDownIncrementSeconds = 5;

    private const int MaxPollIntervalSeconds = 60;

    private const int DefaultIntervalSeconds = 5;

    private const int DefaultExpirySeconds = 600;

    public static Uri ValidateEndpoint(string url, string providerId, bool allowLoopbackHttp = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new OAuthException(OAuthFailure.Protocol, providerId, "Invalid OAuth endpoint URL.");
        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        var isLoopbackHttp = allowLoopbackHttp && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
        if (!isHttps && !isLoopbackHttp)
            throw new OAuthException(OAuthFailure.Protocol, providerId, "OAuth endpoints must use HTTPS.");
        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            throw new OAuthException(OAuthFailure.Protocol, providerId, "OAuth endpoint URLs cannot contain userinfo or fragments.");
        return uri;
    }

    public static OAuthDeviceCodePrompt ParseDevicePrompt(JsonElement root, string providerId)
    {
        var deviceCode = ReadString(root, "device_code");
        var userCode = ReadString(root, "user_code");
        var verificationUri = ReadString(root, "verification_uri") ?? ReadString(root, "verification_url");
        if (deviceCode is null || userCode is null || verificationUri is null)
            throw new OAuthException(OAuthFailure.Protocol, providerId, "Incomplete device authorization response.");
        var complete = ReadString(root, "verification_uri_complete");
        var expiresIn = ReadInt(root, "expires_in") ?? DefaultExpirySeconds;
        var interval = ReadInt(root, "interval") ?? DefaultIntervalSeconds;
        return new OAuthDeviceCodePrompt(
            deviceCode,
            userCode,
            verificationUri,
            complete,
            Math.Max(1, expiresIn),
            Math.Max(1, interval));
    }

    public static async Task<JsonElement> PollTokenAsync(
        string providerId,
        OAuthDeviceCodePrompt prompt,
        Func<CancellationToken, Task<HttpResponseMessage>> pollStep,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var deadline = clock.GetUtcNow() + TimeSpan.FromSeconds(prompt.ExpiresInSeconds);
        var intervalSeconds = Math.Max(1, prompt.IntervalSeconds);
        while (clock.GetUtcNow() < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), clock, cancellationToken).ConfigureAwait(false);
            using var response = await pollStep(cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var root = TryParseJsonObject(body);
            if (response.IsSuccessStatusCode && root is { } ok && ReadString(ok, "access_token") is { Length: > 0 })
                return ok;
            var error = root is { } err ? ReadString(err, "error") : null;
            if (string.Equals(error, "authorization_pending", StringComparison.Ordinal))
                continue;
            if (string.Equals(error, "slow_down", StringComparison.Ordinal))
            {
                intervalSeconds = Math.Min(MaxPollIntervalSeconds, intervalSeconds + SlowDownIncrementSeconds);
                continue;
            }
            if (string.Equals(error, "expired_token", StringComparison.Ordinal))
                throw new OAuthException(OAuthFailure.Expired, providerId, "Device code expired before sign-in completed.");
            if (string.Equals(error, "access_denied", StringComparison.Ordinal))
                throw new OAuthException(OAuthFailure.AccessDenied, providerId, "Device authorization was denied.");
            if (response.IsSuccessStatusCode && root is not null && error is null)
                throw new OAuthException(OAuthFailure.Protocol, providerId, "Token endpoint omitted access_token.");
            throw new OAuthException(OAuthFailure.Protocol, providerId, error ?? $"HTTP {(int)response.StatusCode}");
        }
        throw new OAuthException(OAuthFailure.Expired, providerId, "Device code timed out before authorization completed.");
    }

    private static JsonElement? TryParseJsonObject(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? ReadInt(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var value)
            ? value
            : null;
}
