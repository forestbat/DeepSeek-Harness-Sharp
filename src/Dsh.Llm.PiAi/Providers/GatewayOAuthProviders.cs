using System.Text.Json.Nodes;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/** OpenRouter PKCE OAuth provider exchanging an ephemeral callback code for a non-expiring API key. */
public sealed class OpenRouterOAuthProvider(Func<HttpMessageHandler>? handlerFactory = null) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.OpenRouterId;

    private const string AuthorizeUrl = "https://openrouter.ai/auth";
    private const string TokenUrl = "https://openrouter.ai/api/v1/auth/keys";

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "OpenRouter",
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        BuiltInClientCredentials: true,
        DefaultBaseUrl: "https://openrouter.ai/api/v1");

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        var randomPath = $"/oauth/callback/{Guid.NewGuid():D}";

        await using var callbackServer = new LoopbackOAuthServer(
            preferredPort: 0,
            callbackPath: randomPath,
            requireState: false);
        callbackServer.Start();

        var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(AuthorizeUrl,
        [
            new("callback_url", callbackServer.RedirectUri),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
        ]);

        var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
            ProviderId,
            callbackServer,
            authorizeUrl,
            expectedState: null,
            ui,
            request.AllowManualFallback,
            "Complete sign-in in your browser, or paste the authorization code / redirect URL here:",
            callbackServer.RedirectUri,
            cancellationToken).ConfigureAwait(false);

        ui.ReportProgress("Exchanging authorization code for an OpenRouter API key...");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var payload = new JsonObject
        {
            ["code"] = capture.Code,
            ["code_verifier"] = verifier,
            ["code_challenge_method"] = "S256",
        };
        var result = await PiAiOAuthHttp.PostJsonAsync(http, TokenUrl, payload, ProviderId, cancellationToken)
            .ConfigureAwait(false);
        var json = PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "key exchange");
        var key = PiAiOAuthHttp.RequireString(json, "key", ProviderId);
        var accountKey = !string.IsNullOrWhiteSpace(request.AccountKey)
            ? request.AccountKey
            : $"openrouter-{Guid.NewGuid():N}";
        return new OAuthAccountSlot(
            accountKey,
            request.Label ?? "OpenRouter Key",
            null,
            key,
            null,
            0L);
    }

    public Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
        => Task.FromResult(slot);
}

/** Radius gateway OAuth provider with configurable gateway discovery (/v1/oauth) and PKCE / device login. */
public sealed class RadiusOAuthProvider(
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null,
    bool allowLoopbackHttp = false) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.RadiusId;

    private const string ClientId = "pi-gateway";
    private const string Scope = "gateway offline_access";
    private const int PreferredPort = 1456;
    private const string CallbackPath = "/oauth/callback";
    private static readonly TimeSpan ExpirySkew = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Radius Gateway",
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        BuiltInClientCredentials: true);

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var gateway = request.ProjectId;
        if (string.IsNullOrWhiteSpace(gateway))
            gateway = await ui.PromptAsync("Enter Radius gateway base URL:", placeholder: "https://gateway.example", cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(gateway))
            throw new OAuthException(OAuthFailure.Configuration, ProviderId, "Radius gateway URL is required.");

        var gatewayUri = OAuthDeviceFlow.ValidateEndpoint(gateway.Trim().TrimEnd('/'), ProviderId, allowLoopbackHttp);
        var gatewayOrigin = gatewayUri.AbsoluteUri.TrimEnd('/');
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);

        var discoveryResult = await PiAiOAuthHttp.GetJsonAsync(http, $"{gatewayOrigin}/v1/oauth", ProviderId, cancellationToken)
            .ConfigureAwait(false);
        var discovery = PiAiOAuthHttp.RequireSuccessJson(discoveryResult, ProviderId, "OAuth discovery");
        var authorizeEndpoint = OAuthDeviceFlow.ValidateEndpoint(
            PiAiOAuthHttp.RequireString(discovery, "authorizationEndpoint", ProviderId),
            ProviderId,
            allowLoopbackHttp).AbsoluteUri;

        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        var state = OAuthPkce.NewState();

        await using var callbackServer = new LoopbackOAuthServer(
            preferredPort: PreferredPort,
            callbackPath: CallbackPath,
            requireState: true,
            redirectHost: "127.0.0.1",
            fallbackToEphemeral: false);
        callbackServer.Start();

        var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(authorizeEndpoint,
        [
            new("response_type", "code"),
            new("client_id", ClientId),
            new("redirect_uri", callbackServer.RedirectUri),
            new("scope", Scope),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
            new("handoff", "url"),
            new("state", state),
        ]);

        var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
            ProviderId,
            callbackServer,
            authorizeUrl,
            state,
            ui,
            request.AllowManualFallback,
            "Complete login in your browser, or paste the authorization code / redirect URL here:",
            callbackServer.RedirectUri,
            cancellationToken).ConfigureAwait(false);

        var tokenResult = await PiAiOAuthHttp.PostFormAsync(
            http,
            $"{gatewayOrigin}/v1/oauth/token",
            [
                new("grant_type", "authorization_code"),
                new("client_id", ClientId),
                new("redirect_uri", callbackServer.RedirectUri),
                new("code", capture.Code),
                new("code_verifier", verifier),
            ],
            ProviderId,
            cancellationToken).ConfigureAwait(false);

        var slot = ToSlot(
            PiAiOAuthHttp.RequireSuccessJson(tokenResult, ProviderId, "token exchange"),
            gatewayOrigin,
            request.AccountKey,
            request.Label);
        return slot;
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing refresh token.");
        if (string.IsNullOrWhiteSpace(slot.BaseUrl))
            throw new OAuthException(OAuthFailure.Configuration, ProviderId, "Missing Radius gateway base URL.");
        var gatewayOrigin = slot.BaseUrl.TrimEnd('/');
        if (gatewayOrigin.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            gatewayOrigin = gatewayOrigin[..^3];
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var result = await PiAiOAuthHttp.PostFormAsync(
            http,
            $"{gatewayOrigin}/v1/oauth/token",
            [
                new("grant_type", "refresh_token"),
                new("client_id", ClientId),
                new("refresh_token", slot.RefreshToken),
            ],
            ProviderId,
            cancellationToken).ConfigureAwait(false);
        return ToSlot(PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token refresh"), gatewayOrigin, slot.AccountKey, slot.Label);
    }

    private OAuthAccountSlot ToSlot(
        System.Text.Json.JsonElement json,
        string gatewayOrigin,
        string? requestedKey,
        string? requestedLabel)
    {
        var accessToken = PiAiOAuthHttp.RequireString(json, "access_token", ProviderId);
        var refreshToken = PiAiOAuthHttp.RequireString(json, "refresh_token", ProviderId);
        var expiresIn = PiAiOAuthHttp.ReadLong(json, "expires_in") ?? 3600L;
        var expiresAtMs = (_clock.GetUtcNow().AddSeconds(expiresIn) - ExpirySkew).ToUnixTimeMilliseconds();
        var accountKey = !string.IsNullOrWhiteSpace(requestedKey) ? requestedKey : $"radius-{Guid.NewGuid():N}";
        return new OAuthAccountSlot(
            accountKey,
            requestedLabel ?? gatewayOrigin,
            null,
            accessToken,
            refreshToken,
            expiresAtMs,
            BaseUrl: $"{gatewayOrigin}/v1");
    }
}
