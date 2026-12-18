using System.Text.Json.Nodes;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/** Anthropic Claude Pro / Max OAuth provider (PKCE browser loopback with copy-code fallback). */
public sealed class AnthropicOAuthProvider(
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.AnthropicId;

    private const string ClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";
    private const string AuthorizeUrl = "https://claude.ai/oauth/authorize";
    private const string TokenUrl = "https://platform.claude.com/v1/oauth/token";
    private const string CopyCodeRedirectUri = "https://platform.claude.com/oauth/code/callback";
    private const int PreferredPort = 53692;
    private const string CallbackPath = "/callback";
    private const string Scopes = "org:create_api_key user:profile user:inference user:sessions:claude_code user:mcp_servers user:file_upload";
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Anthropic (Claude Pro/Max)",
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        RiskNotice: "Claude Pro/Max OAuth uses subscription session tokens; official API key auth remains available if restricted by provider policy.",
        BuiltInClientCredentials: true,
        DefaultBaseUrl: "https://api.anthropic.com");

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        LoopbackOAuthServer? callbackServer = null;
        var redirectUri = CopyCodeRedirectUri;

        try
        {
            var server = new LoopbackOAuthServer(
                preferredPort: PreferredPort,
                callbackPath: CallbackPath,
                requireState: true,
                redirectHost: "localhost",
                fallbackToEphemeral: true);
            server.Start();
            callbackServer = server;
            redirectUri = server.RedirectUri;
        }
        catch (System.Net.Sockets.SocketException)
        {
            // Headless or restricted port binding: fall back to Anthropic's copy-code redirect page.
        }

        await using (callbackServer)
        {
            var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(AuthorizeUrl,
            [
                new("code", "true"),
                new("client_id", ClientId),
                new("response_type", "code"),
                new("redirect_uri", redirectUri),
                new("scope", Scopes),
                new("code_challenge", challenge),
                new("code_challenge_method", "S256"),
                new("state", verifier),
            ]);

            var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
                ProviderId,
                callbackServer,
                authorizeUrl,
                expectedState: verifier,
                ui,
                request.AllowManualFallback,
                "Complete login in your browser, or paste the authorization code (code#state) / redirect URL here:",
                callbackServer is null ? "code#state" : redirectUri,
                cancellationToken).ConfigureAwait(false);

            ui.ReportProgress("Exchanging authorization code for tokens...");
            using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
            var payload = new JsonObject
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = ClientId,
                ["code"] = capture.Code,
                ["state"] = capture.State ?? verifier,
                ["redirect_uri"] = redirectUri,
                ["code_verifier"] = verifier,
            };
            var result = await PiAiOAuthHttp.PostJsonAsync(http, TokenUrl, payload, ProviderId, cancellationToken)
                .ConfigureAwait(false);
            return ToSlot(PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token exchange"), request.AccountKey, request.Label);
        }
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing refresh token.");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var payload = new JsonObject
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = ClientId,
            ["refresh_token"] = slot.RefreshToken,
        };
        var result = await PiAiOAuthHttp.PostJsonAsync(http, TokenUrl, payload, ProviderId, cancellationToken)
            .ConfigureAwait(false);
        return ToSlot(PiAiOAuthHttp.RequireSuccessJson(result, ProviderId, "token refresh"), slot.AccountKey, slot.Label);
    }

    private OAuthAccountSlot ToSlot(System.Text.Json.JsonElement json, string? requestedKey, string? requestedLabel)
    {
        var accessToken = PiAiOAuthHttp.RequireString(json, "access_token", ProviderId);
        var refreshToken = PiAiOAuthHttp.RequireString(json, "refresh_token", ProviderId);
        var expiresIn = PiAiOAuthHttp.ReadLong(json, "expires_in") ?? 3600L;
        var expiresAtMs = (_clock.GetUtcNow().AddSeconds(expiresIn) - ExpiryMargin).ToUnixTimeMilliseconds();
        var accountKey = !string.IsNullOrWhiteSpace(requestedKey) ? requestedKey : $"anthropic-{Guid.NewGuid():N}";
        return new OAuthAccountSlot(
            accountKey,
            requestedLabel ?? "Claude Subscription",
            null,
            accessToken,
            refreshToken,
            expiresAtMs);
    }
}
