using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/**
 * Google AI Ultra plan OAuth provider implementing PKCE + RFC 9449 ES256 DPoP token binding.
 * Google Desktop OAuth client credentials are supplied by the user/request (no embedded client secret).
 */
public sealed class GoogleAiUltraOAuthProvider(
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null,
    bool allowLoopbackHttp = false) : IOAuthFlowProvider
{
    public const string ProviderId = PiAiCatalog.GoogleAiUltraId;

    private const string AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string QuotaScope = "https://www.googleapis.com/auth/generative-language.peruserquota";
    private const string Scopes = $"openid email profile {QuotaScope}";
    private const string CallbackPath = "/oauth2callback";
    private const string ExtraClientIdKey = "oauth_client_id";
    private const string ExtraClientSecretKey = "oauth_client_credential";
    private const string ExtraDpopNonceKey = "dpop_nonce";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public OAuthProviderDescriptor Descriptor { get; } = new(
        ProviderId,
        "Google AI Ultra",
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        RiskNotice: "Requires your own Google OAuth Desktop client ID/credential; prompts/responses on the Unpaid quota tier may be logged by Google.",
        BuiltInClientCredentials: false,
        DefaultBaseUrl: PiAiGoogleInteractionsAdapter.DefaultBaseUrl);

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var (clientId, clientCredential) = await ResolveClientCredentialsAsync(ui, request, cancellationToken)
            .ConfigureAwait(false);
        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        var state = OAuthPkce.NewState();
        var nonce = OAuthPkce.NewState();
        var dpopKey = OAuthDpop.CreateKey();

        await using var callbackServer = new LoopbackOAuthServer(
            preferredPort: 0,
            callbackPath: CallbackPath,
            requireState: true,
            redirectHost: "127.0.0.1");
        callbackServer.Start();

        var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(AuthorizeUrl,
        [
            new("client_id", clientId),
            new("redirect_uri", callbackServer.RedirectUri),
            new("response_type", "code"),
            new("scope", Scopes),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
            new("state", state),
            new("nonce", nonce),
        ]);

        var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
            ProviderId,
            callbackServer,
            authorizeUrl,
            state,
            ui,
            request.AllowManualFallback,
            "Continue with Google in your browser, or paste the final callback URL here:",
            callbackServer.RedirectUri,
            cancellationToken).ConfigureAwait(false);

        ui.ReportProgress("Exchanging authorization code with DPoP proof...");
        var jti = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(capture.Code)));
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var (response, loginNonce) = await PostDpopTokenWithRetryAsync(
            http,
            clientId,
            clientCredential,
            [
                new("grant_type", "authorization_code"),
                new("code", capture.Code),
                new("code_verifier", verifier),
                new("redirect_uri", callbackServer.RedirectUri),
            ],
            dpopKey,
            initialNonce: null,
            jti: jti,
            cancellationToken).ConfigureAwait(false);

        if ((int)response.Status < 200 || (int)response.Status >= 300 || response.Json is not { } json)
            throw DescribeTokenFailure(response.Status, response.Json, "Google sign-in failed");

        var accessToken = OAuthDeviceFlow.RequireString(json, "access_token", ProviderId);
        var refreshToken = OAuthDeviceFlow.RequireString(json, "refresh_token", ProviderId);
        var grantedScope = OAuthDeviceFlow.ReadString(json, "scope") ?? "";
        if (!grantedScope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(QuotaScope, StringComparer.Ordinal))
            throw new OAuthException(OAuthFailure.AccessDenied, ProviderId, "Google grant omitted required AI Ultra quota scope.");

        var idToken = OAuthDeviceFlow.RequireString(json, "id_token", ProviderId);
        var email = ValidateIdTokenAndExtractEmail(idToken, clientId, nonce);
        var expiresIn = OAuthDeviceFlow.ReadLong(json, "expires_in") ?? 3599L;
        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExtraClientIdKey] = clientId,
            [ExtraClientSecretKey] = clientCredential,
        };
        if (loginNonce is { Length: > 0 })
            extra[ExtraDpopNonceKey] = loginNonce;
        var accountKey = !string.IsNullOrWhiteSpace(request.AccountKey)
            ? request.AccountKey
            : !string.IsNullOrWhiteSpace(email) ? email : $"google-ultra-{Guid.NewGuid():N}";

        return new OAuthAccountSlot(
            accountKey,
            request.Label ?? email ?? "Google AI Ultra",
            email,
            accessToken,
            refreshToken,
            _clock.GetUtcNow().AddSeconds(expiresIn).ToUnixTimeMilliseconds(),
            DpopKey: dpopKey,
            Extra: extra);
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing refresh token.");
        if (slot.DpopKey is null)
            throw new OAuthException(OAuthFailure.Expired, ProviderId, "Missing bound DPoP signing key; sign in again.");
        if (slot.Extra is null
            || !slot.Extra.TryGetValue(ExtraClientIdKey, out var clientId)
            || !slot.Extra.TryGetValue(ExtraClientSecretKey, out var clientCredential)
            || string.IsNullOrWhiteSpace(clientId)
            || string.IsNullOrWhiteSpace(clientCredential))
        {
            throw new OAuthException(OAuthFailure.Configuration, ProviderId, "Missing stored Google OAuth client credentials.");
        }

        slot.Extra.TryGetValue(ExtraDpopNonceKey, out var dpopNonce);
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var (result, latestNonce) = await PostDpopTokenWithRetryAsync(
            http,
            clientId,
            clientCredential,
            [
                new("grant_type", "refresh_token"),
                new("refresh_token", slot.RefreshToken),
            ],
            slot.DpopKey,
            dpopNonce,
            jti: null,
            cancellationToken).ConfigureAwait(false);

        if (result is null || (int)result.Status < 200 || (int)result.Status >= 300 || result.Json is not { } json)
        {
            var errCode = OAuthDeviceFlow.ReadString(result?.Json, "error");
            if (errCode is "invalid_grant" or "unauthorized_client" || result?.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new OAuthException(OAuthFailure.Expired, ProviderId, "Google AI Ultra session expired; sign in again.");
            throw DescribeTokenFailure(result?.Status ?? HttpStatusCode.InternalServerError, result?.Json, "Google token refresh failed");
        }

        var accessToken = OAuthDeviceFlow.RequireString(json, "access_token", ProviderId);
        var expiresIn = OAuthDeviceFlow.ReadLong(json, "expires_in") ?? 3599L;
        var updatedExtra = new Dictionary<string, string>(slot.Extra, StringComparer.Ordinal);
        if (latestNonce is { Length: > 0 })
            updatedExtra[ExtraDpopNonceKey] = latestNonce;

        return slot with
        {
            AccessToken = accessToken,
            ExpiresAtUnixMs = _clock.GetUtcNow().AddSeconds(expiresIn).ToUnixTimeMilliseconds(),
            Extra = updatedExtra,
        };
    }

    private async Task<(string ClientId, string ClientCredential)> ResolveClientCredentialsAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var clientId = request.ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
            clientId = await ui.PromptAsync("Enter Google OAuth Desktop Client ID:", cancellationToken: cancellationToken).ConfigureAwait(false);
        var clientCredential = request.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientCredential))
            clientCredential = await ui.PromptAsync("Enter Google OAuth Client Secret:", isSecret: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientCredential))
            throw new OAuthException(OAuthFailure.Configuration, ProviderId, "Google OAuth client ID and secret are required.");
        return (clientId.Trim(), clientCredential.Trim());
    }

    // id_token 只取自 TLS 的 token 响应, 这里不验签; iss/aud/nonce/exp 校验是纵深防御, 不是安全边界。
    private string? ValidateIdTokenAndExtractEmail(string idToken, string expectedClientId, string expectedNonce)
    {
        var iss = OAuthJwt.TryGetStringClaim(idToken, "iss");
        var aud = OAuthJwt.TryGetStringClaim(idToken, "aud");
        var nonce = OAuthJwt.TryGetStringClaim(idToken, "nonce");
        var exp = OAuthJwt.TryGetLongClaim(idToken, "exp") ?? 0L;
        var issuerOk = iss is "https://accounts.google.com" or "accounts.google.com";
        var notExpired = exp is > 0 and < 253402300800L
            && DateTimeOffset.FromUnixTimeSeconds(exp) > _clock.GetUtcNow().AddSeconds(-60);
        if (!issuerOk
            || !string.Equals(aud, expectedClientId, StringComparison.Ordinal)
            || !string.Equals(nonce, expectedNonce, StringComparison.Ordinal)
            || !notExpired)
        {
            throw new OAuthException(OAuthFailure.Protocol, ProviderId, "Google ID token failed validation.");
        }
        return OAuthJwt.TryGetStringClaim(idToken, "email");
    }


    /// <summary>
    /// 登录与刷新共用的 DPoP token POST: RFC 9449 允许服务器以 400 use_dpop_nonce + DPoP-Nonce
    /// 要求带 nonce 重试, 也可因时钟偏差返回 invalid_dpop_proof + Date 校正后重试。
    /// </summary>
    private async Task<(TokenPostResult Result, string? Nonce)> PostDpopTokenWithRetryAsync(
        HttpClient http,
        string clientId,
        string clientCredential,
        IReadOnlyList<KeyValuePair<string, string>> parameters,
        OAuthDpopKey key,
        string? initialNonce,
        string? jti,
        CancellationToken cancellationToken)
    {
        var dpopNonce = initialNonce;
        DateTimeOffset? serverTime = null;
        TokenPostResult? result = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var proof = OAuthDpop.CreateProof(
                key,
                "POST",
                TokenUrl,
                nonce: dpopNonce,
                issuedAt: serverTime ?? _clock.GetUtcNow(),
                jti: jti);
            result = await PostDpopTokenAsync(http, clientId, clientCredential, parameters, proof, cancellationToken)
                .ConfigureAwait(false);
            var error = OAuthDeviceFlow.ReadString(result.Json, "error");
            if (string.Equals(error, "use_dpop_nonce", StringComparison.Ordinal)
                && result.DpopNonce is { Length: > 0 } nextNonce
                && !string.Equals(dpopNonce, nextNonce, StringComparison.Ordinal))
            {
                dpopNonce = nextNonce;
                continue;
            }
            if (string.Equals(error, "invalid_dpop_proof", StringComparison.Ordinal)
                && serverTime is null
                && result.ServerDate is { } headerDate)
            {
                serverTime = headerDate;
                continue;
            }
            break;
        }
        return (result!, result!.DpopNonce ?? dpopNonce);
    }

    private async Task<TokenPostResult> PostDpopTokenAsync(
        HttpClient http,
        string clientId,
        string clientCredential,
        IEnumerable<KeyValuePair<string, string>> parameters,
        string dpopProof,
        CancellationToken cancellationToken)
    {
        var tokenUri = OAuthDeviceFlow.ValidateEndpoint(TokenUrl, ProviderId, allowLoopbackHttp).AbsoluteUri;
        var allFields = parameters.Concat(
        [
            new("client_id", clientId),
            new("client_secret", clientCredential),
        ]);
        using var req = new HttpRequestMessage(HttpMethod.Post, tokenUri)
        {
            Content = new FormUrlEncodedContent(allFields),
        };
        req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("DPoP", dpopProof);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            throw new OAuthException(OAuthFailure.Network, ProviderId, error.Message);
        }

        using (response)
        {
            var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonElement? json = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        json = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                }
            }
            var dpopNonce = response.Headers.TryGetValues("DPoP-Nonce", out var nonces) ? nonces.FirstOrDefault() : null;
            DateTimeOffset? date = response.Headers.Date;
            return new TokenPostResult(response.StatusCode, json, dpopNonce, date);
        }
    }

    private OAuthException DescribeTokenFailure(HttpStatusCode status, JsonElement? json, string prefix)
    {
        var err = OAuthDeviceFlow.ReadString(json, "error");
        return new OAuthException(OAuthFailure.Protocol, ProviderId, err is { Length: > 0 } ? $"{prefix}: {err}" : $"{prefix} (HTTP {(int)status}).");
    }

    private sealed record TokenPostResult(HttpStatusCode Status, JsonElement? Json, string? DpopNonce, DateTimeOffset? ServerDate);
}
