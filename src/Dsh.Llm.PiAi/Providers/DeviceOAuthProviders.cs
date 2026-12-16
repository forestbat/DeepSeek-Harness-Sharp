using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/** GitHub Copilot RFC 8628 device flow with enterprise domain support, proxy-ep endpoint discovery, and model policy activation. */
public sealed class GitHubCopilotOAuthProvider(
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null,
    bool allowLoopbackHttp = false) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.GitHubCopilotId;

    private const string ClientId = "Iv1.b507a08c87ecfe98";
    private const string UserAgent = "GitHubCopilotChat/0.35.0";
    private const string EditorVersion = "vscode/1.107.0";
    private const string EditorPluginVersion = "copilot-chat/0.35.0";
    private const string IntegrationId = "vscode-chat";
    private const string ApiVersion = "2026-06-01";
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    internal static readonly IReadOnlyDictionary<string, string> CopilotHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["User-Agent"] = UserAgent,
        ["Editor-Version"] = EditorVersion,
        ["Editor-Plugin-Version"] = EditorPluginVersion,
        ["Copilot-Integration-Id"] = IntegrationId,
    };

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "GitHub Copilot",
        OAuthFlowKind.DeviceCode,
        SupportsMultiAccount: true,
        BuiltInClientCredentials: true,
        DefaultBaseUrl: "https://api.individual.githubcopilot.com");

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var domain = NormalizeDomain(request.ProjectId) ?? "github.com";
        var deviceUrl = OAuthDeviceFlow.ValidateEndpoint($"https://{domain}/login/device/code", ProviderId, allowLoopbackHttp).AbsoluteUri;
        var tokenUrl = OAuthDeviceFlow.ValidateEndpoint($"https://{domain}/login/oauth/access_token", ProviderId, allowLoopbackHttp).AbsoluteUri;

        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var startResult = await PiAiOAuthHttp.PostFormAsync(
            http,
            deviceUrl,
            [new("client_id", ClientId), new("scope", "read:user")],
            ProviderId,
            cancellationToken,
            new Dictionary<string, string> { ["User-Agent"] = UserAgent }).ConfigureAwait(false);
        var startJson = PiAiOAuthHttp.RequireSuccessJson(startResult, ProviderId, "device authorization");
        var prompt = OAuthDeviceFlow.ParseDevicePrompt(startJson, ProviderId);
        OAuthDeviceFlow.ValidateEndpoint(prompt.VerificationUri, ProviderId, allowLoopbackHttp);

        ui.ShowDeviceCode(
            prompt.UserCode,
            prompt.VerificationUri,
            _clock.GetUtcNow().AddSeconds(prompt.ExpiresInSeconds),
            prompt.VerificationUriComplete);

        var tokenJson = await OAuthDeviceFlow.PollTokenAsync(
            ProviderId,
            prompt,
            async ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, tokenUrl)
                {
                    Content = new FormUrlEncodedContent(
                    [
                        new KeyValuePair<string, string>("client_id", ClientId),
                        new KeyValuePair<string, string>("device_code", prompt.DeviceCode),
                        new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                    ]),
                };
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                return await http.SendAsync(req, ct).ConfigureAwait(false);
            },
            _clock,
            cancellationToken).ConfigureAwait(false);

        var githubAccessToken = PiAiOAuthHttp.RequireString(tokenJson, "access_token", ProviderId);
        ui.ReportProgress("Fetching Copilot API token and enabled models...");
        var refreshed = await ExchangeCopilotTokenAsync(
            http,
            githubAccessToken,
            domain == "github.com" ? null : domain,
            request.AccountKey,
            request.Label,
            cancellationToken).ConfigureAwait(false);

        var enabledModels = await DiscoverAndEnableModelsAsync(http, refreshed.AccessToken, refreshed.BaseUrl!, cancellationToken)
            .ConfigureAwait(false);
        var extra = new Dictionary<string, string>(StringComparer.Ordinal);
        if (domain != "github.com")
            extra["enterprise_domain"] = domain;
        if (enabledModels.Count > 0)
            extra["models"] = string.Join('\n', enabledModels);
        return refreshed with { Extra = extra };
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing GitHub access token.");
        string? enterpriseDomain = null;
        slot.Extra?.TryGetValue("enterprise_domain", out enterpriseDomain);
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        return await ExchangeCopilotTokenAsync(http, slot.RefreshToken, enterpriseDomain, slot.AccountKey, slot.Label, cancellationToken)
            .ConfigureAwait(false);
    }

    public static string ResolveBaseUrlFromToken(string copilotToken, string? enterpriseDomain = null)
    {
        foreach (var part in copilotToken.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "proxy-ep=";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var proxyHost = part[prefix.Length..].Trim();
                var apiHost = proxyHost.StartsWith("proxy.", StringComparison.OrdinalIgnoreCase)
                    ? $"api.{proxyHost["proxy.".Length..]}"
                    : proxyHost;
                return $"https://{apiHost}";
            }
        }
        return enterpriseDomain is { Length: > 0 }
            ? $"https://copilot-api.{enterpriseDomain}"
            : "https://api.individual.githubcopilot.com";
    }

    private async Task<OAuthAccountSlot> ExchangeCopilotTokenAsync(
        HttpClient http,
        string githubAccessToken,
        string? enterpriseDomain,
        string? requestedKey,
        string? requestedLabel,
        CancellationToken cancellationToken)
    {
        var domain = enterpriseDomain ?? "github.com";
        var url = OAuthDeviceFlow.ValidateEndpoint($"https://api.{domain}/copilot_internal/v2/token", ProviderId, allowLoopbackHttp).AbsoluteUri;
        var headers = new Dictionary<string, string>(CopilotHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {githubAccessToken}",
        };
        var result = await PiAiOAuthHttp.GetJsonAsync(http, url, ProviderId, cancellationToken, headers).ConfigureAwait(false);
        var json = PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "Copilot token exchange");
        var copilotToken = PiAiOAuthHttp.RequireString(json, "token", ProviderId);
        var expiresAtUnix = PiAiOAuthHttp.ReadLong(json, "expires_at")
            ?? (_clock.GetUtcNow().AddMinutes(25).ToUnixTimeSeconds());
        var expiresAtMs = (DateTimeOffset.FromUnixTimeSeconds(expiresAtUnix) - ExpiryMargin).ToUnixTimeMilliseconds();
        var baseUrl = ResolveBaseUrlFromToken(copilotToken, enterpriseDomain);
        var accountKey = !string.IsNullOrWhiteSpace(requestedKey) ? requestedKey : $"copilot-{domain}";
        return new OAuthAccountSlot(
            accountKey,
            requestedLabel ?? (enterpriseDomain is null ? "GitHub Copilot" : $"Copilot ({enterpriseDomain})"),
            null,
            copilotToken,
            githubAccessToken,
            expiresAtMs,
            BaseUrl: baseUrl);
    }

    private async Task<IReadOnlyList<string>> DiscoverAndEnableModelsAsync(
        HttpClient http,
        string copilotToken,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(CopilotHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {copilotToken}",
            ["X-GitHub-Api-Version"] = ApiVersion,
        };
        var result = await PiAiOAuthHttp.GetJsonAsync(http, $"{baseUrl.TrimEnd('/')}/models", ProviderId, cancellationToken, headers)
            .ConfigureAwait(false);
        if (result.Json is not { } json || !json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];

        var enabled = new List<string>();
        var toActivate = new List<string>();
        foreach (var entry in data.EnumerateArray())
        {
            var id = PiAiOAuthHttp.ReadString(entry, "id");
            if (string.IsNullOrWhiteSpace(id))
                continue;
            var picker = entry.TryGetProperty("model_picker_enabled", out var p) && p.ValueKind == JsonValueKind.True;
            var policy = entry.TryGetProperty("policy", out var pol) ? PiAiOAuthHttp.ReadString(pol, "state") : null;
            if (string.Equals(policy, "disabled", StringComparison.Ordinal))
                continue;
            if (string.Equals(policy, "unconfigured", StringComparison.Ordinal))
                toActivate.Add(id);
            else if (picker || string.Equals(policy, "enabled", StringComparison.Ordinal))
                enabled.Add(id);
        }

        foreach (var modelId in toActivate)
        {
            var policyHeaders = new Dictionary<string, string>(CopilotHeaders, StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = $"Bearer {copilotToken}",
                ["openai-intent"] = "chat-policy",
                ["x-interaction-type"] = "chat-policy",
            };
            var res = await PiAiOAuthHttp.PostJsonAsync(
                http,
                $"{baseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(modelId)}/policy",
                new JsonObject { ["state"] = "enabled" },
                ProviderId,
                cancellationToken,
                policyHeaders).ConfigureAwait(false);
            if ((int)res.Status >= 200 && (int)res.Status < 300)
                enabled.Add(modelId);
        }
        return [.. enabled.Distinct(StringComparer.Ordinal)];
    }

    private static string? NormalizeDomain(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;
        var trimmed = input.Trim();
        var candidate = trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : $"https://{trimmed}";
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : null;
    }
}

/** Shared RFC 8628 device flow helper for standard OAuth device providers (Kimi Code, xAI). */
internal sealed class StandardDeviceOAuthProvider(
    OAuthProviderDescriptor descriptor,
    string clientId,
    string deviceCodeUrl,
    string tokenUrl,
    string? scope = null,
    string? referrer = null,
    int maxRefreshRetries = 0,
    bool preservePreviousRefreshToken = false,
    TimeSpan? expirySkew = null,
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null,
    bool allowLoopbackHttp = false) : IOAuthFlowProvider
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _skew = expirySkew ?? TimeSpan.Zero;

    public OAuthProviderDescriptor Descriptor => descriptor;

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var providerId = descriptor.ProviderId;
        var validDeviceUrl = OAuthDeviceFlow.ValidateEndpoint(deviceCodeUrl, providerId, allowLoopbackHttp).AbsoluteUri;
        var validTokenUrl = OAuthDeviceFlow.ValidateEndpoint(tokenUrl, providerId, allowLoopbackHttp).AbsoluteUri;

        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var fields = new List<KeyValuePair<string, string>> { new("client_id", clientId) };
        if (scope is { Length: > 0 })
            fields.Add(new("scope", scope));
        if (referrer is { Length: > 0 })
            fields.Add(new("referrer", referrer));

        var startResult = await PiAiOAuthHttp.PostFormAsync(http, validDeviceUrl, fields, providerId, cancellationToken)
            .ConfigureAwait(false);
        var prompt = OAuthDeviceFlow.ParseDevicePrompt(
            PiAiOAuthHttp.RequireSuccessJson(startResult, providerId, "device authorization"),
            providerId);
        OAuthDeviceFlow.ValidateEndpoint(prompt.VerificationUri, providerId, allowLoopbackHttp);

        ui.ShowDeviceCode(
            prompt.UserCode,
            prompt.VerificationUri,
            _clock.GetUtcNow().AddSeconds(prompt.ExpiresInSeconds),
            prompt.VerificationUriComplete);

        var tokenJson = await OAuthDeviceFlow.PollTokenAsync(
            providerId,
            prompt,
            async ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, validTokenUrl)
                {
                    Content = new FormUrlEncodedContent(
                    [
                        new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                        new KeyValuePair<string, string>("client_id", clientId),
                        new KeyValuePair<string, string>("device_code", prompt.DeviceCode),
                    ]),
                };
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                return await http.SendAsync(req, ct).ConfigureAwait(false);
            },
            _clock,
            cancellationToken).ConfigureAwait(false);

        return ToSlot(tokenJson, null, request.AccountKey, request.Label);
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        var providerId = descriptor.ProviderId;
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, providerId, "Missing refresh token.");
        var validTokenUrl = OAuthDeviceFlow.ValidateEndpoint(tokenUrl, providerId, allowLoopbackHttp).AbsoluteUri;
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);

        OAuthException? lastError = null;
        for (var attempt = 0; attempt <= maxRefreshRetries; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(TimeSpan.FromSeconds(1 << (attempt - 1)), _clock, cancellationToken).ConfigureAwait(false);

            var result = await PiAiOAuthHttp.PostFormAsync(
                http,
                validTokenUrl,
                [
                    new("grant_type", "refresh_token"),
                    new("client_id", clientId),
                    new("refresh_token", slot.RefreshToken),
                ],
                providerId,
                cancellationToken).ConfigureAwait(false);

            var status = (int)result.Status;
            if (status >= 200 && status < 300 && result.Json is { } ok)
                return ToSlot(ok, slot.RefreshToken, slot.AccountKey, slot.Label);

            if ((result.Status == HttpStatusCode.TooManyRequests || status >= 500) && attempt < maxRefreshRetries)
            {
                lastError = new OAuthException(OAuthFailure.Network, providerId, $"Retryable refresh failure ({status}).");
                continue;
            }
            PiAiOAuthHttp.RequireSuccessJson(result, providerId, "token refresh");
        }
        throw lastError ?? new OAuthException(OAuthFailure.Network, providerId, "OAuth token refresh failed.");
    }

    private OAuthAccountSlot ToSlot(
        JsonElement json,
        string? previousRefreshToken,
        string? requestedKey,
        string? requestedLabel)
    {
        var providerId = descriptor.ProviderId;
        var accessToken = PiAiOAuthHttp.RequireString(json, "access_token", providerId);
        var refreshToken = PiAiOAuthHttp.ReadString(json, "refresh_token");
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            refreshToken = preservePreviousRefreshToken && !string.IsNullOrWhiteSpace(previousRefreshToken)
                ? previousRefreshToken
                : throw new OAuthException(OAuthFailure.Protocol, providerId, "Token response omitted refresh_token.");
        }
        var expiresIn = PiAiOAuthHttp.ReadLong(json, "expires_in") ?? 3600L;
        var expiresAtMs = (_clock.GetUtcNow().AddSeconds(expiresIn) - _skew).ToUnixTimeMilliseconds();
        var accountKey = !string.IsNullOrWhiteSpace(requestedKey) ? requestedKey : $"{providerId}-{Guid.NewGuid():N}";
        return new OAuthAccountSlot(
            accountKey,
            requestedLabel ?? descriptor.DisplayName,
            null,
            accessToken,
            refreshToken,
            expiresAtMs);
    }
}

/** Meta (Muse subscription) RFC 8628 device flow + 24h API key minting via api.meta.ai/muse-code/key. */
public sealed class MetaOAuthProvider(
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.MetaId;

    private const string ClientId = "1031625952748946";
    private const string DeviceAuthUrl = "https://auth.meta.com/oidc/device/authorization/";
    private const string DeviceTokenUrl = "https://auth.meta.com/oidc/device/token/";
    private const string ApiKeyMintUrl = "https://api.meta.ai/muse-code/key";
    private static readonly TimeSpan ApiKeyLifetime = TimeSpan.FromHours(24);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Meta (Muse Subscription)",
        OAuthFlowKind.DeviceCode,
        SupportsMultiAccount: true,
        BuiltInClientCredentials: true,
        DefaultBaseUrl: "https://api.meta.ai/v1");

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var startResult = await PiAiOAuthHttp.PostFormAsync(
            http,
            DeviceAuthUrl,
            [new("client_id", ClientId)],
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        var prompt = OAuthDeviceFlow.ParseDevicePrompt(
            PiAiOAuthHttp.RequireSuccessJson(startResult, ProviderId, "device authorization"),
            ProviderId);
        OAuthDeviceFlow.ValidateEndpoint(prompt.VerificationUri, ProviderId);

        ui.ShowDeviceCode(
            prompt.UserCode,
            prompt.VerificationUriComplete ?? prompt.VerificationUri,
            _clock.GetUtcNow().AddSeconds(prompt.ExpiresInSeconds),
            prompt.VerificationUriComplete);

        var idJson = await OAuthDeviceFlow.PollTokenAsync(
            ProviderId,
            prompt,
            async ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, DeviceTokenUrl)
                {
                    Content = new FormUrlEncodedContent(
                    [
                        new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                        new KeyValuePair<string, string>("device_code", prompt.DeviceCode),
                        new KeyValuePair<string, string>("client_id", ClientId),
                    ]),
                };
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                return await http.SendAsync(req, ct).ConfigureAwait(false);
            },
            _clock,
            cancellationToken).ConfigureAwait(false);

        var identityToken = PiAiOAuthHttp.RequireString(idJson, "access_token", ProviderId);
        ui.ReportProgress("Enabling Meta Model API access...");
        return await MintApiKeyAsync(http, identityToken, request.AccountKey, request.Label, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing Meta identity token.");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        return await MintApiKeyAsync(http, slot.RefreshToken, slot.AccountKey, slot.Label, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<OAuthAccountSlot> MintApiKeyAsync(
        HttpClient http,
        string identityToken,
        string? requestedKey,
        string? requestedLabel,
        CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {identityToken}",
            ["x-api-version"] = "1.0.0",
        };
        var result = await PiAiOAuthHttp.PostJsonAsync(
            http,
            ApiKeyMintUrl,
            new JsonObject(),
            ProviderId,
            cancellationToken,
            headers).ConfigureAwait(false);
        var json = PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "API key mint");
        var apiKey = PiAiOAuthHttp.RequireString(json, "api_key", ProviderId);
        var accountKey = !string.IsNullOrWhiteSpace(requestedKey) ? requestedKey : $"meta-{Guid.NewGuid():N}";
        return new OAuthAccountSlot(
            accountKey,
            requestedLabel ?? "Meta Muse Subscription",
            null,
            apiKey,
            identityToken,
            (_clock.GetUtcNow() + ApiKeyLifetime).ToUnixTimeMilliseconds());
    }
}
