using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dsh.Llm;

public enum FilesApiSpec
{
    Anthropic,
    OpenAi,
}

public sealed record ProviderFileObject(
    string Id,
    long Bytes,
    long CreatedAtSeconds,
    string Filename,
    long? ExpiresAtSeconds = null);

public sealed record ProviderFilePage(
    IReadOnlyList<ProviderFileObject> Data,
    string? LastId,
    bool HasMore);

public sealed record ProviderFilesClientOptions(
    string BaseUrl,
    FilesApiSpec Spec,
    LlmCredential? Credential = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    HttpClient? HttpClient = null,
    AppIdentity? ClientIdentity = null,
    string? OpenAiPurpose = ProviderFilesClient.DefaultOpenAiPurpose);

public sealed partial class ProviderFilesException : LlmException
{
    public string Detail { get; }

    public ProviderFilesException(string message, int status, string detail, HttpResponseHeaders? headers = null)
        : base(new LlmFailure(
            message,
            MapCode(status, detail),
            status,
            headers is not null && headers.TryGetValues("retry-after", out var values)
                ? RetryAfterHeader.ParseMs(values.FirstOrDefault(), DateTimeOffset.UtcNow)
                : null))
    {
        Detail = detail;
    }

    public bool IsQuotaError
        => Failure.Status is 400 or 409 or 413 or 429 or 507
           && QuotaPattern().IsMatch(Detail);

    private static string MapCode(int status, string detail) => status switch
    {
        401 or 403 => "AUTH",
        402 => LlmFailureCodes.Quota,
        408 => LlmFailureCodes.Timeout,
        425 => LlmFailureCodes.Transport,
        409 => QuotaPattern().IsMatch(detail) ? LlmFailureCodes.FilesApi : LlmFailureCodes.Transport,
        413 => QuotaPattern().IsMatch(detail) ? LlmFailureCodes.FilesApi : LlmFailureCodes.InvalidRequest,
        429 => !QuotaPattern().IsMatch(detail) && LlmFailureClassifiers.IsQuotaExceededError(detail)
            ? LlmFailureCodes.Quota
            : LlmFailureCodes.RateLimit,
        400 or 422 => !QuotaPattern().IsMatch(detail) && LlmFailureClassifiers.IsQuotaExceededError(detail)
            ? LlmFailureCodes.Quota
            : LlmFailureCodes.FilesApi,
        >= 500 => LlmFailureCodes.Server,
        _ => LlmFailureCodes.FilesApi,
    };

    [GeneratedRegex("""(?:too\s+many\s+(?:stored\s+)?files|(?:storage|file(?:\s+count|\s+storage)?|files(?:\s+api)?|stored\s+files?)\s+(?:(?:limit|quota)\s+)?(?:full|exceeded|reached|exhausted|limit|quota)|exceed(?:ed|s)?\s+(?:the\s+|your\s+)?(?:file|files|storage)\s+(?:limit|quota|count))""", RegexOptions.IgnoreCase)]
    private static partial Regex QuotaPattern();
}

/** Shared multipart/REST client for provider `/v1/files` endpoints across OpenAI and Anthropic specs. */
public sealed class ProviderFilesClient : IDisposable
{
    public const string DefaultOpenAiPurpose = "user_data";
    public const string AnthropicVersion = "2023-06-01";
    public const string AnthropicFilesBeta = "files-api-2025-04-14";
    public const int MinExpirySeconds = 3_600;
    public const int MaxExpirySeconds = 2_592_000;

    private readonly ProviderFilesClientOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    public string RootUrl { get; }

    public ProviderFilesClient(ProviderFilesClientOptions options)
    {
        _options = options;
        RootUrl = Endpoint.VersionedRoot(options.BaseUrl);
        if (options.HttpClient is { } provided)
        {
            _http = provided;
            _ownsHttpClient = false;
        }
        else
        {
            _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttpClient = true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    public async Task<ProviderFileObject> UploadAsync(
        ReadOnlyMemory<byte> data,
        string mediaType,
        string filename,
        int? expiresAfterSeconds,
        CancellationToken cancellationToken = default)
    {
        if (expiresAfterSeconds is { } expiry && (expiry < MinExpirySeconds || expiry > MaxExpirySeconds))
        {
            throw new LlmException(new LlmFailure(
                $"File expiry must be between {MinExpirySeconds} and {MaxExpirySeconds} seconds.",
                LlmFailureCodes.InvalidRequest));
        }

        using var form = new MultipartFormDataContent();
        if (_options.Spec == FilesApiSpec.OpenAi && !string.IsNullOrWhiteSpace(_options.OpenAiPurpose))
            AddFormField(form, "purpose", _options.OpenAiPurpose);
        if (expiresAfterSeconds is { } seconds)
        {
            AddFormField(form, "expires_after[anchor]", "created_at");
            AddFormField(form, "expires_after[seconds]", seconds.ToString(CultureInfo.InvariantCulture));
        }

        var fileContent = new ReadOnlyMemoryContent(data);
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"file\"",
            FileName = $"\"{SanitizeHeaderFilename(filename)}\"",
        };
        form.Add(fileContent);

        using var response = await SendAsync(HttpMethod.Post, "/files", form, cancellationToken).ConfigureAwait(false);
        using var document = await ReadJsonAsync(response, "upload", cancellationToken).ConfigureAwait(false);
        var parsed = ParseFileObject(document.RootElement, "upload");
        var expiresAt = parsed.ExpiresAtSeconds ?? (expiresAfterSeconds is { } exp ? parsed.CreatedAtSeconds + exp : (long?)null);
        return parsed with { ExpiresAtSeconds = expiresAt };
    }

    public async Task<ProviderFilePage> ListAsync(
        string? after = null,
        int? limit = null,
        string? order = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrEmpty(after))
        {
            var cursorParam = _options.Spec == FilesApiSpec.Anthropic ? "after_id" : "after";
            query.Add($"{cursorParam}={Uri.EscapeDataString(after)}");
        }
        if (limit is { } count)
            query.Add($"limit={count.ToString(CultureInfo.InvariantCulture)}");
        if (_options.Spec == FilesApiSpec.OpenAi && !string.IsNullOrWhiteSpace(order))
            query.Add($"order={Uri.EscapeDataString(order)}");
        if (_options.Spec == FilesApiSpec.OpenAi && !string.IsNullOrWhiteSpace(_options.OpenAiPurpose))
            query.Add($"purpose={Uri.EscapeDataString(_options.OpenAiPurpose)}");
        var suffix = query.Count == 0 ? "" : $"?{string.Join('&', query)}";

        using var response = await SendAsync(HttpMethod.Get, $"/files{suffix}", null, cancellationToken).ConfigureAwait(false);
        using var document = await ReadJsonAsync(response, "list", cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var dataProp) || dataProp.ValueKind != JsonValueKind.Array)
            throw InvalidResponse("list");

        var lastId = OptionalString(root, "last_id", "list");
        var hasMore = ReadHasMore(root);
        var items = new List<ProviderFileObject>(dataProp.GetArrayLength());
        foreach (var item in dataProp.EnumerateArray())
            items.Add(ParseFileObject(item, "list"));
        return new ProviderFilePage(items, lastId, hasMore);
    }

    public async Task DeleteAsync(string fileId, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"/files/{Uri.EscapeDataString(fileId)}", null, cancellationToken).ConfigureAwait(false);
        using var document = await ReadJsonAsync(response, "delete", cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw InvalidResponse("delete");
        var id = root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
        if (!string.Equals(id, fileId, StringComparison.Ordinal))
            throw InvalidResponse("delete");

        if (_options.Spec == FilesApiSpec.Anthropic)
        {
            var type = root.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String ? typeProp.GetString() : null;
            if (!string.Equals(type, "file_deleted", StringComparison.Ordinal))
                throw InvalidResponse("delete");
            return;
        }

        var obj = root.TryGetProperty("object", out var objProp) && objProp.ValueKind == JsonValueKind.String ? objProp.GetString() : null;
        var deleted = root.TryGetProperty("deleted", out var deletedProp) && deletedProp.ValueKind == JsonValueKind.True;
        if (!string.Equals(obj, "file", StringComparison.Ordinal) || !deleted)
            throw InvalidResponse("delete");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string pathAndQuery,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        var targetUrl = $"{RootUrl}{pathAndQuery}";
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri))
            throw new LlmException(new LlmFailure($"invalid Files API URL: {targetUrl}", "INVALID_BASE_URL"));

        using var request = new HttpRequestMessage(method, targetUri);
        request.Content = content;
        var identity = _options.ClientIdentity ?? AppIdentity.Default;
        request.Headers.TryAddWithoutValidation("user-agent", identity.UserAgent);
        _options.Credential?.Apply(request);
        if (_options.Headers is { } headers)
        {
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }
        if (_options.Spec == FilesApiSpec.Anthropic)
        {
            request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
            request.Headers.TryAddWithoutValidation("anthropic-beta", AnthropicFilesBeta);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            throw new LlmException(new LlmFailure($"Files API request to {RootUrl} failed: {error.Message}", LlmFailureCodes.Transport), error);
        }

        try
        {
            if ((int)response.StatusCode is >= 300 and < 400
                || (response.RequestMessage?.RequestUri is { } finalUri && !SameOrigin(targetUri, finalUri)))
            {
                throw new LlmException(new LlmFailure($"Files API request to {RootUrl} refused a redirect.", LlmFailureCodes.Transport));
            }

            if (response.IsSuccessStatusCode)
                return response;

            var rawBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var parsed = ProviderJsonError.Parse(rawBody);
            var errorHeaders = response.Headers;
            var status = (int)response.StatusCode;
            var detail = string.IsNullOrEmpty(parsed.Detail) ? rawBody.Trim() : parsed.Detail;
            response.Dispose();
            throw new ProviderFilesException(parsed.Message ?? $"Files API error (HTTP {status})", status, detail, errorHeaders);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private ProviderFileObject ParseFileObject(JsonElement element, string operation)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidResponse(operation);

        var id = RequiredString(element, "id", operation);
        var filename = RequiredString(element, "filename", operation);
        if (_options.Spec == FilesApiSpec.Anthropic)
        {
            if (RequiredString(element, "type", operation) != "file")
                throw InvalidResponse(operation);
            _ = RequiredString(element, "mime_type", operation);
            var sizeBytes = RequiredNonNegativeLong(element, "size_bytes", operation);
            var createdAt = RequiredTimestampSeconds(element, "created_at", operation, acceptInteger: false);
            return new ProviderFileObject(id, sizeBytes, createdAt, filename);
        }

        if (RequiredString(element, "object", operation) != "file")
            throw InvalidResponse(operation);
        var bytes = RequiredNonNegativeLong(element, "bytes", operation);
        var openAiCreated = RequiredTimestampSeconds(element, "created_at", operation, acceptInteger: true);
        long? expiresAt = element.TryGetProperty("expires_at", out var expiresProp) && expiresProp.ValueKind != JsonValueKind.Null
            ? expiresProp.ValueKind == JsonValueKind.Number && expiresProp.TryGetInt64(out var expVal) && expVal >= 0
                ? expVal
                : throw InvalidResponse(operation)
            : null;
        return new ProviderFileObject(id, bytes, openAiCreated, filename, expiresAt);
    }

    private bool ReadHasMore(JsonElement root)
    {
        if (!root.TryGetProperty("has_more", out var hasMoreProp) || hasMoreProp.ValueKind == JsonValueKind.Undefined)
        {
            if (_options.Spec == FilesApiSpec.OpenAi)
                return false;
            throw InvalidResponse("list");
        }
        return hasMoreProp.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? hasMoreProp.GetBoolean()
            : throw InvalidResponse("list");
    }

    private static string RequiredString(JsonElement element, string name, string operation)
    {
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            throw InvalidResponse(operation);
        var value = prop.GetString();
        return string.IsNullOrEmpty(value) ? throw InvalidResponse(operation) : value;
    }

    private static string? OptionalString(JsonElement element, string name, string operation)
    {
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : throw InvalidResponse(operation);
    }

    private static long RequiredNonNegativeLong(JsonElement element, string name, string operation)
    {
        if (!element.TryGetProperty(name, out var prop)
            || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetInt64(out var value)
            || value < 0)
        {
            throw InvalidResponse(operation);
        }
        return value;
    }

    private static long RequiredTimestampSeconds(JsonElement element, string name, string operation, bool acceptInteger)
    {
        if (!element.TryGetProperty(name, out var prop))
            throw InvalidResponse(operation);
        if (acceptInteger && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var unix) && unix >= 0)
            return unix;
        if (prop.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            && parsed.ToUnixTimeSeconds() is >= 0 and var seconds)
        {
            return seconds;
        }
        throw InvalidResponse(operation);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException error)
        {
            throw new LlmException(new LlmFailure(
                $"Files API returned invalid JSON for {operation} (HTTP {(int)response.StatusCode}).",
                LlmFailureCodes.InvalidResponse,
                (int)response.StatusCode), error);
        }
    }

    private static LlmException InvalidResponse(string operation)
        => new(new LlmFailure($"Files API returned an invalid {operation} response.", LlmFailureCodes.InvalidResponse));

    private static bool SameOrigin(Uri expected, Uri actual)
        => string.Equals(expected.Scheme, actual.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(expected.Host, actual.Host, StringComparison.OrdinalIgnoreCase)
            && expected.Port == actual.Port;

    private static void AddFormField(MultipartFormDataContent form, string name, string value)
    {
        var field = new StringContent(value, Encoding.UTF8);
        field.Headers.ContentType = null;
        field.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\"",
        };
        form.Add(field);
    }

    private static string SanitizeHeaderFilename(string filename)
        => filename.Replace("\"", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
}

/** Shared parser for Anthropic/OpenAI-style JSON error envelopes (`error.{message,type,code}`). */
public static class ProviderJsonError
{
    public static (string? Message, string? ErrorType, string? ErrorCode, string Detail) Parse(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return (null, null, null, "");
        try
        {
            using var document = JsonDocument.Parse(rawBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, "");
            }
            var message = OptionalString(error, "message");
            var code = OptionalString(error, "code");
            var type = OptionalString(error, "type");
            var detail = string.Join(' ', new[] { type, code, message }.Where(static part => !string.IsNullOrEmpty(part)));
            return (message, type, code, detail);
        }
        catch (JsonException)
        {
            return (null, null, null, "");
        }
    }

    private static string? OptionalString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
