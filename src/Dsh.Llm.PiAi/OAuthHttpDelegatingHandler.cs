using System.Net;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/**
 * Delegating HTTP handler providing live OAuth bearer injection, dynamic base URL rewriting,
 * single-flight 401 token refresh retries, and 429 multi-account cooldown rotation.
 */
public sealed class OAuthHttpDelegatingHandler(
    string providerId,
    IAuthFlowService authFlows,
    HttpMessageHandler innerHandler,
    string? defaultBaseUrl = null,
    Action<HttpRequestMessage, OAuthAccountSlot>? configureRequest = null,
    TimeProvider? timeProvider = null,
    Func<byte[], OAuthAccountSlot, byte[]?>? rewriteBody = null,
    Action<string>? logWarn = null) : DelegatingHandler(innerHandler)
{
    private const int MaxAccountRotations = 8;

    private static readonly byte[] ProjectPlaceholderBytes =
        System.Text.Encoding.UTF8.GetBytes(PiAiCloudCodeAssistAdapter.ProjectPlaceholder);

    private static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(1);

    private readonly string _providerId = providerId;
    private readonly IAuthFlowService _authFlows = authFlows;
    private readonly Uri? _defaultBaseUri = TryParseUri(defaultBaseUrl);
    private readonly Action<HttpRequestMessage, OAuthAccountSlot>? _configureRequest = configureRequest;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Action<string>? _logWarn = logWarn;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var slot = await ResolveInitialSlotAsync(cancellationToken).ConfigureAwait(false);
        var initialSlot = slot;
        var bufferedContent = await BufferContentAsync(request.Content, cancellationToken).ConfigureAwait(false);
        var triedAccounts = new HashSet<string>(StringComparer.Ordinal);
        var refreshAttempted = new HashSet<string>(StringComparer.Ordinal);

        for (var attempt = 0; attempt < MaxAccountRotations; attempt++)
        {
            using var outbound = CloneRequest(request, bufferedContent, slot, initialSlot);
            var response = await base.SendAsync(outbound, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized
                && slot.RefreshToken is { Length: > 0 }
                && refreshAttempted.Add(slot.AccountKey))
            {
                _logWarn?.Invoke($"OAuth provider '{_providerId}' got HTTP 401; refreshing the token and retrying once.");
                response.Dispose();
                slot = await RefreshAfterUnauthorizedAsync(slot, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                triedAccounts.Add(slot.AccountKey);
                var cooldown = ResolveCooldown(response);
                var rotated = await _authFlows.RotateRateLimitedAsync(_providerId, slot.AccountKey, cooldown, cancellationToken)
                    .ConfigureAwait(false);
                if (rotated is null || triedAccounts.Contains(rotated.AccountKey))
                    return response;
                _logWarn?.Invoke($"OAuth provider '{_providerId}' got HTTP 429; cooling down the account and rotating to another signed-in account.");
                response.Dispose();
                slot = rotated;
                continue;
            }

            return response;
        }

        throw new LlmException(new LlmFailure(
            $"OAuth account rotation budget exceeded for '{_providerId}'.",
            LlmFailureCodes.RateLimit));
    }

    private async Task<OAuthAccountSlot> ResolveInitialSlotAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _authFlows.ResolveValidCredentialAsync(_providerId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false)
                ?? throw new LlmException(new LlmFailure(
                    $"No active OAuth credential is available for '{_providerId}'.",
                    LlmFailureCodes.AccountSignInRequired));
        }
        catch (OAuthException error)
        {
            throw MapOAuthFailure(error);
        }
    }

    private async Task<OAuthAccountSlot> RefreshAfterUnauthorizedAsync(
        OAuthAccountSlot current,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _authFlows.ResolveValidCredentialAsync(
                    _providerId,
                    forceRefresh: true,
                    failingAccessToken: current.AccessToken,
                    accountKey: current.AccountKey,
                    cancellationToken: cancellationToken).ConfigureAwait(false)
                ?? throw new LlmException(new LlmFailure(
                    $"OAuth credential for '{_providerId}' expired; sign in again.",
                    LlmFailureCodes.AccountSignInRequired));
        }
        catch (OAuthException error)
        {
            throw MapOAuthFailure(error);
        }
    }

    private LlmException MapOAuthFailure(OAuthException error)
    {
        var code = error.Failure is OAuthFailure.Expired or OAuthFailure.AccessDenied or OAuthFailure.Configuration
            ? LlmFailureCodes.AccountSignInRequired
            : LlmFailureCodes.Transport;
        return new LlmException(new LlmFailure(error.Message, code), error);
    }

    private HttpRequestMessage CloneRequest(
        HttpRequestMessage original,
        BufferedPayload? buffered,
        OAuthAccountSlot slot,
        OAuthAccountSlot initialSlot)
    {
        var clone = new HttpRequestMessage(original.Method, RewriteUri(original.RequestUri, slot.BaseUrl));
        foreach (var header in original.Headers)
        {
            if (IsCredentialHeader(header.Key))
                continue;
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        if (buffered is not null)
        {
            // 请求体是适配器用首个 slot 构建的; 只有账号轮换/刷新换了 slot 才需要改写,
            // 避免每个请求都整份解析 JSON 请求体只为比较一个字段。
            var bodyBytes = rewriteBody is not null
                && (!string.Equals(slot.AccountKey, initialSlot.AccountKey, StringComparison.Ordinal)
                    || buffered.Bytes.AsSpan().IndexOf(ProjectPlaceholderBytes) >= 0)
                ? rewriteBody(buffered.Bytes, slot) ?? buffered.Bytes
                : buffered.Bytes;
            var content = new ByteArrayContent(bodyBytes);
            foreach (var header in buffered.Headers)
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            clone.Content = content;
        }
        if (slot.DpopKey is { } dpopKey && clone.RequestUri is { } requestUri)
        {
            // DPoP-bound token(RFC 9449): 资源请求必须带证明并绑定 access token(ath),
            // 不能降级成裸 Bearer。nonce 取槽位里持久化的最新值。
            string? dpopNonce = null;
            slot.Extra?.TryGetValue("dpop_nonce", out dpopNonce);
            clone.Headers.TryAddWithoutValidation("Authorization", $"DPoP {slot.AccessToken}");
            clone.Headers.TryAddWithoutValidation("DPoP", OAuthDpop.CreateProof(
                dpopKey,
                clone.Method.Method,
                requestUri.GetLeftPart(UriPartial.Path),
                nonce: dpopNonce,
                accessToken: slot.AccessToken,
                issuedAt: _clock.GetUtcNow()));
        }
        else
        {
            var credential = new LlmCredential(slot.AccessToken, LlmCredentialScheme.Bearer);
            credential.Apply(clone);
        }
        _configureRequest?.Invoke(clone, slot);
        return clone;
    }

    private Uri? RewriteUri(Uri? requestUri, string? slotBaseUrl)
    {
        if (requestUri is null || string.IsNullOrWhiteSpace(slotBaseUrl) || !Uri.TryCreate(slotBaseUrl, UriKind.Absolute, out var targetBase))
            return requestUri;
        // 重写目标来自凭据槽位里持久化的 BaseUrl: 只许 https(本地回环除外),
        // 否则 bearer token 与用户内容会明文发往 http 端点。scheme 不合规时不重写,
        // 请求仍发往适配器配置的默认端点。
        var isHttps = string.Equals(targetBase.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isLoopbackHttp = string.Equals(targetBase.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && targetBase.IsLoopback;
        if (!isHttps && !isLoopbackHttp)
        {
            _logWarn?.Invoke($"OAuth provider '{_providerId}' stored base URL is not https; ignoring it for request routing.");
            return requestUri;
        }
        // 请求发往适配器默认端点时, 路由跟随槽位里发现的端点(如 antigravity 发现的
        // cloudcode-pa 覆盖 preset 的 sandbox); 判断的是请求 host 与默认 host, 不是槽位 host。
        if (_defaultBaseUri is not null
            && string.Equals(requestUri.Scheme, _defaultBaseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(requestUri.Host, _defaultBaseUri.Host, StringComparison.OrdinalIgnoreCase)
            && requestUri.Port == _defaultBaseUri.Port)
        {
            var defaultPath = _defaultBaseUri.AbsolutePath.TrimEnd('/');
            var requestPath = requestUri.AbsolutePath;
            // 按路径段比对: /v1 只能切 /v1/... 的前缀, 不能把 /v10/xxx 当同前缀切掉。
            var relativePath = defaultPath.Length > 0
                && (string.Equals(requestPath, defaultPath, StringComparison.Ordinal)
                    || requestPath.StartsWith($"{defaultPath}/", StringComparison.Ordinal))
                    ? requestPath[defaultPath.Length..]
                    : requestPath;
            var targetBasePath = targetBase.AbsolutePath.TrimEnd('/');
            var builder = new UriBuilder(requestUri)
            {
                Scheme = targetBase.Scheme,
                Host = targetBase.Host,
                Port = targetBase.IsDefaultPort ? -1 : targetBase.Port,
                Path = $"{targetBasePath}{relativePath}",
            };
            return builder.Uri;
        }
        return requestUri;
    }

    private TimeSpan ResolveCooldown(HttpResponseMessage response)
    {
        var retryHeader = response.Headers.TryGetValues("retry-after", out var values)
            ? values.FirstOrDefault()
            : null;
        var parsedMs = RetryAfterHeader.ParseMs(retryHeader, _clock.GetUtcNow());
        return parsedMs is { } ms && ms > 0 ? TimeSpan.FromMilliseconds(ms) : DefaultCooldown;
    }

    private static bool IsCredentialHeader(string name)
        => string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, LlmCredential.ApiKeyHeaderName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, LlmCredential.DshAuthTokenHeader, StringComparison.OrdinalIgnoreCase);

    private static Uri? TryParseUri(string? url)
        => string.IsNullOrWhiteSpace(url) ? null : Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;

    private static async Task<BufferedPayload?> BufferContentAsync(HttpContent? content, CancellationToken cancellationToken)
    {
        if (content is null)
            return null;
        var bytes = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var headers = new List<KeyValuePair<string, IEnumerable<string>>>();
        foreach (var header in content.Headers)
            headers.Add(new KeyValuePair<string, IEnumerable<string>>(header.Key, [.. header.Value]));
        return new BufferedPayload(bytes, headers);
    }

    private sealed record BufferedPayload(byte[] Bytes, IReadOnlyList<KeyValuePair<string, IEnumerable<string>>> Headers);
}
