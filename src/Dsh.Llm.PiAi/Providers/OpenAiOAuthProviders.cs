using System.Net;
using System.Text.Json.Nodes;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/** OpenAI ChatGPT Plus/Pro (Codex) OAuth provider supporting browser PKCE and headless device auth. */
public sealed class OpenAiCodexOAuthProvider(
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null,
    bool forceDeviceCode = false) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.OpenAiCodexId;

    private const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    private const string AuthBaseUrl = "https://auth.openai.com";
    private const string AuthorizeUrl = $"{AuthBaseUrl}/oauth/authorize";
    private const string TokenUrl = $"{AuthBaseUrl}/oauth/token";
    private const string RedirectUri = "http://localhost:1455/auth/callback";
    private const int PreferredPort = 1455;
    private const string CallbackPath = "/auth/callback";
    private const string Scope = "openid profile email offline_access";
    private const string DeviceUserCodeUrl = $"{AuthBaseUrl}/api/accounts/deviceauth/usercode";
    private const string DeviceTokenUrl = $"{AuthBaseUrl}/api/accounts/deviceauth/token";
    private const string DeviceVerificationUri = $"{AuthBaseUrl}/codex/device";
    private const string DeviceRedirectUri = $"{AuthBaseUrl}/deviceauth/callback";
    private const int DeviceCodeTimeoutSeconds = 15 * 60;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "OpenAI (ChatGPT Plus/Pro)",
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        RiskNotice: "Uses your ChatGPT Plus/Pro subscription session with the Codex backend.",
        BuiltInClientCredentials: true,
        DefaultBaseUrl: "https://chatgpt.com/backend-api");

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        if (forceDeviceCode)
            return await LoginWithDeviceCodeAsync(ui, request, cancellationToken).ConfigureAwait(false);
        return await LoginWithBrowserAsync(ui, request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OAuthAccountSlot> LoginWithDeviceCodeAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var startResult = await PiAiOAuthHttp.PostJsonAsync(
            http,
            DeviceUserCodeUrl,
            new JsonObject { ["client_id"] = ClientId },
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        if (startResult.Status == HttpStatusCode.NotFound)
            throw new OAuthException(OAuthFailure.Configuration, ProviderId, "OpenAI Codex device auth is not enabled.");
        var startJson = PiAiOAuthHttp.RequireSuccessJson(startResult, ProviderId, "device authorization");
        var deviceAuthId = OAuthDeviceFlow.RequireString(startJson, "device_auth_id", ProviderId);
        var userCode = OAuthDeviceFlow.RequireString(startJson, "user_code", ProviderId);
        var interval = Math.Max(1L, OAuthDeviceFlow.ReadLong(startJson, "interval") ?? 5L);

        var expiresAt = _clock.GetUtcNow().AddSeconds(DeviceCodeTimeoutSeconds);
        ui.ShowDeviceCode(userCode, DeviceVerificationUri, expiresAt);

        // Codex 设备流与 RFC 8628 的差异只有两点: 成功返回 authorization_code + code_verifier
        // (不是 access_token), 待授权用 403/404 或 deviceauth_authorization_pending 表示。
        // 轮询节奏/slow_down/过期判定全部走共享 OAuthDeviceFlow.PollTokenAsync。
        var prompt = new OAuthDeviceCodePrompt(
            deviceAuthId,
            userCode,
            DeviceVerificationUri,
            null,
            DeviceCodeTimeoutSeconds,
            (int)Math.Min(interval, int.MaxValue));
        var pollJson = await OAuthDeviceFlow.PollTokenAsync(
            ProviderId,
            prompt,
            async ct =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, DeviceTokenUrl)
                {
                    Content = new StringContent(
                        new JsonObject { ["device_auth_id"] = deviceAuthId, ["user_code"] = userCode }.ToJsonString(),
                        System.Text.Encoding.UTF8,
                        "application/json"),
                };
                req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                return await http.SendAsync(req, ct).ConfigureAwait(false);
            },
            _clock,
            cancellationToken,
            isSuccess: json => OAuthDeviceFlow.ReadString(json, "authorization_code") is { Length: > 0 },
            isPending: (response, json) => response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                || string.Equals(OAuthDeviceFlow.ReadString(json, "error"), "deviceauth_authorization_pending", StringComparison.Ordinal))
            .ConfigureAwait(false);

        var authCode = OAuthDeviceFlow.RequireString(pollJson, "authorization_code", ProviderId);
        var verifier = OAuthDeviceFlow.RequireString(pollJson, "code_verifier", ProviderId);
        ui.ReportProgress("Exchanging Codex device code for tokens...");
        return await ExchangeCodeAsync(http, authCode, verifier, DeviceRedirectUri, request, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing refresh token.");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var result = await PiAiOAuthHttp.PostFormAsync(
            http,
            TokenUrl,
            [
                new("grant_type", "refresh_token"),
                new("refresh_token", slot.RefreshToken),
                new("client_id", ClientId),
            ],
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        return ToSlot(PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token refresh"), slot.AccountKey, slot.Label, slot.RefreshToken);
    }

    private async Task<OAuthAccountSlot> LoginWithBrowserAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        var state = OAuthPkce.NewState();

        LoopbackOAuthServer? callbackServer = null;
        try
        {
            var server = new LoopbackOAuthServer(
                preferredPort: PreferredPort,
                callbackPath: CallbackPath,
                requireState: true,
                redirectHost: "localhost",
                fallbackToEphemeral: false);
            server.Start();
            callbackServer = server;
        }
        catch (System.Net.Sockets.SocketException)
        {
            // Port 1455 may be occupied by Codex CLI; manual redirect URL paste remains available.
        }

        await using (callbackServer)
        {
            var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(AuthorizeUrl,
            [
                new("response_type", "code"),
                new("client_id", ClientId),
                new("redirect_uri", RedirectUri),
                new("scope", Scope),
                new("code_challenge", challenge),
                new("code_challenge_method", "S256"),
                new("state", state),
                new("id_token_add_organizations", "true"),
                new("codex_cli_simplified_flow", "true"),
                new("originator", "pi"),
            ]);

            var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
                ProviderId,
                callbackServer,
                authorizeUrl,
                state,
                ui,
                request.AllowManualFallback,
                "Complete login in your browser, or paste the authorization code / redirect URL here:",
                RedirectUri,
                cancellationToken).ConfigureAwait(false);

            ui.ReportProgress("Exchanging authorization code for tokens...");
            using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
            return await ExchangeCodeAsync(http, capture.Code, verifier, RedirectUri, request, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<OAuthAccountSlot> ExchangeCodeAsync(
        HttpClient http,
        string code,
        string verifier,
        string redirectUri,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var result = await PiAiOAuthHttp.PostFormAsync(
            http,
            TokenUrl,
            [
                new("grant_type", "authorization_code"),
                new("client_id", ClientId),
                new("code", code),
                new("code_verifier", verifier),
                new("redirect_uri", redirectUri),
            ],
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        return ToSlot(PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token exchange"), request.AccountKey, request.Label);
    }

    private OAuthAccountSlot ToSlot(
        System.Text.Json.JsonElement json,
        string? requestedKey,
        string? requestedLabel,
        string? previousRefreshToken = null)
    {
        var payload = OAuthTokenPayload.Parse(json, ProviderId, _clock, previousRefreshToken: previousRefreshToken);
        var accountId = OAuthJwt.TryGetChatGptAccountId(payload.AccessToken);
        if (string.IsNullOrWhiteSpace(accountId))
            throw new OAuthException(OAuthFailure.Protocol, ProviderId, "Failed to extract ChatGPT account ID from token.");
        var email = OAuthJwt.TryGetStringClaim(payload.AccessToken, "https://api.openai.com/profile", "email")
            ?? OAuthJwt.TryGetStringClaim(payload.AccessToken, "email");
        return new OAuthAccountSlot(
            OAuthTokenPayload.ResolveAccountKey(requestedKey, () => accountId),
            requestedLabel ?? email ?? accountId,
            email,
            payload.AccessToken,
            payload.RefreshToken,
            payload.ExpiresAtUnixMs,
            AccountId: accountId);
    }
}

/** OpenAI Sign-in with ChatGPT dynamic client flow targeting https://api.openai.com/v1 Responses. */
public sealed class OpenAiChatGptOAuthProvider(
    OAuthCredentialStore store,
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.OpenAiId;

    private const string DynamicClientId = "dynamic_agent_client";
    private const string AuthorizeUrl = "https://auth.openai.com/api/accounts/authorize";
    private const string TokenUrl = "https://auth.openai.com/api/accounts/oauth/token";
    private const string Resource = "https://api.openai.com/v1";
    private const string DirectTokenScope = "chatgpt.tokens.use.direct";
    private const string Scope = $"openid profile email offline_access resource.invoke {DirectTokenScope}";
    // 与 Codex 浏览器流共用 1455 端口但 host 不同(Codex 是 localhost): 两条登录不能同时进行,
    // 端口被占时这里直接报 Configuration, Codex 那边则退回手工粘贴 —— 约束差异是有意的,
    // 因为本流程的 issued client_id 只出现在回环回调的 query 里, 手工粘贴同样能带回,
    // 但动态 client 的回调校验更严, 先保持"端口被占就明确报错"。
    private const string RedirectUri = "http://127.0.0.1:1455/auth/callback";
    private const int PreferredPort = 1455;
    private const string CallbackPath = "/auth/callback";
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(3);

    private readonly OAuthCredentialStore _store = store;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "OpenAI (ChatGPT Direct)",
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        BuiltInClientCredentials: true,
        DefaultBaseUrl: Resource);

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var deviceId = await _store.GetOrCreateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        var hostId = $"urn:uuid:{deviceId.ToLowerInvariant()}";
        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        var state = OAuthPkce.NewState();
        var nonce = OAuthPkce.NewState();

        var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(AuthorizeUrl,
        [
            new("client_id", DynamicClientId),
            new("agent_name_hint", "Dsh"),
            new("ext_agent_host_id", hostId),
            new("response_type", "code"),
            new("redirect_uri", RedirectUri),
            new("resource", Resource),
            new("scope", Scope),
            new("state", state),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
            new("nonce", nonce),
        ]);

        await using var callbackServer = new LoopbackOAuthServer(
            preferredPort: PreferredPort,
            callbackPath: CallbackPath,
            requireState: true,
            redirectHost: "127.0.0.1",
            fallbackToEphemeral: false);
        try
        {
            callbackServer.Start();
        }
        catch (System.Net.Sockets.SocketException error)
        {
            throw new OAuthException(
                OAuthFailure.Configuration,
                ProviderId,
                $"Port {PreferredPort} is busy; close conflicting login sessions and retry. ({error.SocketErrorCode})");
        }

        var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
            ProviderId,
            callbackServer,
            authorizeUrl,
            state,
            ui,
            request.AllowManualFallback,
            "Complete login in your browser, or paste the final redirect URL here:",
            RedirectUri,
            cancellationToken).ConfigureAwait(false);

        var code = capture.Code;
        var issuedClientId = capture.ClientId;
        if (string.IsNullOrWhiteSpace(issuedClientId))
            throw new OAuthException(OAuthFailure.Protocol, ProviderId, "Callback did not contain an issued client_id.");

        ui.ReportProgress("Exchanging authorization code for tokens...");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var result = await PiAiOAuthHttp.PostFormAsync(
            http,
            TokenUrl,
            [
                new("grant_type", "authorization_code"),
                new("client_id", issuedClientId),
                new("code", code),
                new("code_verifier", verifier),
                new("redirect_uri", RedirectUri),
                new("resource", Resource),
            ],
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        var json = PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token exchange");
        OAuthDeviceFlow.RequireString(json, "id_token", ProviderId);
        return ToSlot(json, issuedClientId, request.AccountKey, request.Label);
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing refresh token.");
        // 动态下发的 client_id 存独立 ClientId 字段; 旧版本存档把它放在 AccountId 里, 读时兜底。
        var issuedClientId = slot.ClientId ?? slot.AccountId;
        if (string.IsNullOrWhiteSpace(issuedClientId))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing issued OAuth client_id; sign in again.");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var result = await PiAiOAuthHttp.PostFormAsync(
            http,
            TokenUrl,
            [
                new("grant_type", "refresh_token"),
                new("client_id", issuedClientId),
                new("refresh_token", slot.RefreshToken),
                new("resource", Resource),
            ],
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        return ToSlot(PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token refresh"), issuedClientId, slot.AccountKey, slot.Label, slot.RefreshToken);
    }

    private OAuthAccountSlot ToSlot(
        System.Text.Json.JsonElement json,
        string issuedClientId,
        string? requestedKey,
        string? requestedLabel,
        string? previousRefreshToken = null)
    {
        var payload = OAuthTokenPayload.Parse(json, ProviderId, _clock, ExpiryMargin, previousRefreshToken);
        var scope = OAuthDeviceFlow.RequireString(json, "scope", ProviderId);
        var scopes = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains(DirectTokenScope, StringComparer.Ordinal))
            throw new OAuthException(OAuthFailure.Protocol, ProviderId, $"OAuth grant did not include {DirectTokenScope}.");
        var email = OAuthJwt.TryGetStringClaim(payload.AccessToken, "email");
        return new OAuthAccountSlot(
            OAuthTokenPayload.ResolveAccountKey(requestedKey, () => issuedClientId),
            requestedLabel ?? email ?? issuedClientId,
            email,
            payload.AccessToken,
            payload.RefreshToken,
            payload.ExpiresAtUnixMs,
            ClientId: issuedClientId);
    }
}
