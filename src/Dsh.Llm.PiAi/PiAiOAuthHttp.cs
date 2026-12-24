using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/** Captured authorization callback result paired with its origin (loopback vs manual prompt). */
internal sealed record PkceAuthorizationCapture(string Code, string? State, bool FromManualInput, string? ClientId = null);

/** Shared HTTP, PKCE loopback race, and OAuth token response parsing helpers for PiAi OAuth providers. */
internal static class PiAiOAuthHttp
{
    public const string CallbackRedirectHostDefault = "127.0.0.1";

    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    public static HttpClient CreateClient(Func<HttpMessageHandler>? handlerFactory, TimeSpan? timeout = null)
    {
        var handler = handlerFactory?.Invoke() ?? new HttpClientHandler();
        return new HttpClient(handler) { Timeout = timeout ?? DefaultRequestTimeout };
    }

    public static string BuildQueryUrl(string baseUrl, IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        var query = string.Join('&', parameters
            .Where(pair => pair.Value is not null)
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}"));
        return $"{baseUrl}{(baseUrl.Contains('?') ? "&" : "?")}{query}";
    }

    public static async Task<(HttpStatusCode Status, JsonElement? Json, string RawBody)> PostFormAsync(
        HttpClient http,
        string url,
        IEnumerable<KeyValuePair<string, string>> fields,
        string providerId,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyExtraHeaders(request, headers);
        return await SendJsonAsync(http, request, providerId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(HttpStatusCode Status, JsonElement? Json, string RawBody)> PostJsonAsync(
        HttpClient http,
        string url,
        JsonObject payload,
        string providerId,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyExtraHeaders(request, headers);
        return await SendJsonAsync(http, request, providerId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(HttpStatusCode Status, JsonElement? Json, string RawBody)> GetJsonAsync(
        HttpClient http,
        string url,
        string providerId,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ApplyExtraHeaders(request, headers);
        return await SendJsonAsync(http, request, providerId, cancellationToken).ConfigureAwait(false);
    }

    public static JsonElement RequireSuccessJson(
        (HttpStatusCode Status, JsonElement? Json, string RawBody) result,
        string providerId,
        string operation)
    {
        var status = (int)result.Status;
        if (status >= 200 && status < 300)
        {
            return result.Json ?? throw new OAuthException(
                OAuthFailure.Protocol,
                providerId,
                $"OAuth {operation} returned an empty or invalid JSON payload.");
        }
        var error = ReadString(result.Json, "error");
        if (status is 401 or 403 || string.Equals(error, "invalid_grant", StringComparison.Ordinal))
            throw new OAuthException(OAuthFailure.Expired, providerId, $"OAuth {operation} rejected credentials ({status}).");
        throw new OAuthException(OAuthFailure.Protocol, providerId, $"OAuth {operation} failed (HTTP {status}).");
    }

    public static string? ReadString(JsonElement? root, string property)
        => root is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    public static long? ReadLong(JsonElement? root, string property)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(property, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var numeric))
            return numeric;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed))
            return parsed;
        return null;
    }

    public static string RequireString(JsonElement root, string property, string providerId)
    {
        var value = ReadString(root, property);
        return string.IsNullOrWhiteSpace(value)
            ? throw new OAuthException(OAuthFailure.Protocol, providerId, $"OAuth response missing required field '{property}'.")
            : value;
    }

    /** Races a local loopback callback listener against an optional manual code/URL paste prompt. */
    public static async Task<PkceAuthorizationCapture> WaitForPkceAuthorizationAsync(
        string providerId,
        LoopbackOAuthServer? callbackServer,
        string authorizeUrl,
        string? expectedState,
        IOAuthFlowUi ui,
        bool allowManualFallback,
        string manualPromptMessage,
        string? manualPlaceholder,
        CancellationToken cancellationToken)
    {
        ui.ShowAuthorizationUrl(authorizeUrl, callbackServer?.RedirectUri);
        OAuthBrowserLauncher.Open(authorizeUrl);

        using var manualCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var callbackTask = callbackServer is null
            ? Task.FromResult<LoopbackOAuthCallback?>(null)
            : callbackServer.WaitForCallbackAsync(expectedState, cancellationToken);
        var manualTask = allowManualFallback
            ? ui.PromptAsync(manualPromptMessage, placeholder: manualPlaceholder, cancellationToken: manualCts.Token)
            : Task.FromResult<string?>(null);

        if (!allowManualFallback)
        {
            var callback = await callbackTask.ConfigureAwait(false);
            return ValidateLoopbackResult(providerId, callback);
        }

        if (callbackServer is null)
        {
            var pasted = await manualTask.ConfigureAwait(false);
            return ValidateManualResult(providerId, pasted, expectedState);
        }

        var winner = await Task.WhenAny(callbackTask, manualTask).ConfigureAwait(false);
        if (ReferenceEquals(winner, callbackTask))
        {
            await manualCts.CancelAsync().ConfigureAwait(false);
            return ValidateLoopbackResult(providerId, await callbackTask.ConfigureAwait(false));
        }

        var manualInput = await manualTask.ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(manualInput))
            return ValidateManualResult(providerId, manualInput, expectedState);

        // Prompt returned empty without cancelling (e.g. automated loopback test): keep waiting on callback.
        return ValidateLoopbackResult(providerId, await callbackTask.ConfigureAwait(false));
    }

    private static PkceAuthorizationCapture ValidateLoopbackResult(string providerId, LoopbackOAuthCallback? callback)
    {
        if (callback is null)
            throw new OAuthException(OAuthFailure.Cancelled, providerId, "Authorization callback did not complete.");
        if (!callback.IsSuccess)
        {
            var failure = string.Equals(callback.Error, "access_denied", StringComparison.OrdinalIgnoreCase)
                ? OAuthFailure.AccessDenied
                : OAuthFailure.Protocol;
            throw new OAuthException(failure, providerId, callback.ErrorDescription ?? callback.Error ?? "Authorization failed.");
        }
        return new PkceAuthorizationCapture(callback.Code!, callback.State, FromManualInput: false, callback.IssuedClientId);
    }

    private static PkceAuthorizationCapture ValidateManualResult(string providerId, string? input, string? expectedState)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new OAuthException(OAuthFailure.Cancelled, providerId, "Authorization input was empty.");
        var (code, state) = OAuthPkce.ParseAuthorizationInput(input);
        if (expectedState is not null && state is not null && !OAuthPkce.FixedTimeEquals(expectedState, state))
            throw new OAuthException(OAuthFailure.Protocol, providerId, "OAuth state mismatch.");
        if (string.IsNullOrWhiteSpace(code))
            throw new OAuthException(OAuthFailure.Protocol, providerId, "Missing authorization code.");
        string? clientId = null;
        if (Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri))
            clientId = ExtractSingleQuery(uri.Query, "client_id");
        return new PkceAuthorizationCapture(code, state ?? expectedState, FromManualInput: true, clientId);
    }

    internal static string? ExtractSingleQuery(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            if (string.Equals(Uri.UnescapeDataString(pair[..eq]), key, StringComparison.Ordinal))
            {
                var value = Uri.UnescapeDataString(pair[(eq + 1)..]);
                return value.Length > 0 ? value : null;
            }
        }
        return null;
    }

    private static void ApplyExtraHeaders(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
            return;
        foreach (var header in headers)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    private static async Task<(HttpStatusCode Status, JsonElement? Json, string RawBody)> SendJsonAsync(
        HttpClient http,
        HttpRequestMessage request,
        string providerId,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            throw new OAuthException(OAuthFailure.Network, providerId, error.Message);
        }
        using (response)
        {
            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return (response.StatusCode, TryParseObject(raw), raw);
        }
    }

    private static JsonElement? TryParseObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static JsonElement ParseSseJsonFrame(string data, string errorMessage)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new LlmException(new LlmFailure(errorMessage, "MALFORMED_RESPONSE"));
        }
    }

    internal static LlmFailure BuildGoogleHttpFailure(HttpResponseMessage response, string raw, string prefix)
    {
        var status = (int)response.StatusCode;
        var message = $"{prefix} (HTTP {status})";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.TryGetProperty("message", out var mp))
                message = mp.GetString() ?? message;
        }
        catch (JsonException)
        {
        }
        var code = status is 401 or 403 ? LlmFailureCodes.InvalidCredential
            : status == 429 ? LlmFailureCodes.RateLimit
            : LlmFailureClassifiers.IsContextWindowExceededError(message) ? LlmFailureCodes.ContextWindowExceeded
            : status >= 500 ? LlmFailureCodes.Server
            : $"HTTP_{status}";
        return new LlmFailure(message, code, status);
    }
}
