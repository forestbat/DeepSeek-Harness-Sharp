using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core;

namespace Dsh.Llm.PiAi;

/** Configuration differentiating Google Antigravity and Gemini CLI Cloud Code Assist OAuth providers. */
public sealed record GoogleCloudCodeAssistOptions(
    string ProviderId,
    string DisplayName,
    int PreferredPort,
    string CallbackPath,
    string Scopes,
    string DefaultBaseUrl,
    string UserAgent,
    string? RiskNotice);

/**
 * OAuth provider for Google Cloud Code Assist backends (Antigravity and Gemini CLI).
 * Resolves user-supplied OAuth client credentials (zero hardcoded secrets), performs PKCE loopback login,
 * and discovers the active Cloud AI Companion project via loadCodeAssist.
 */
public sealed class GoogleCloudCodeAssistOAuthProvider(
    GoogleCloudCodeAssistOptions options,
    Func<HttpMessageHandler>? handlerFactory = null,
    TimeProvider? timeProvider = null,
    bool allowLoopbackHttp = false) : IOAuthFlowProvider
{
    public const string DefaultLoadEndpoint = "https://cloudcode-pa.googleapis.com";
    public const string AntigravitySandboxEndpoint = "https://daily-cloudcode-pa.sandbox.googleapis.com";

    private const string AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string UserInfoUrl = "https://www.googleapis.com/oauth2/v2/userinfo";
    private const string ExtraClientIdKey = "oauth_client_id";
    private const string ExtraClientCredentialKey = "oauth_client_credential";
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public static GoogleCloudCodeAssistOptions AntigravityDefaults { get; } = new(
        PiAiCatalog.GoogleAntigravityId,
        "Google Antigravity",
        51121,
        "/oauth-callback",
        "https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/userinfo.profile https://www.googleapis.com/auth/cclog https://www.googleapis.com/auth/experimentsandconfigs",
        AntigravitySandboxEndpoint,
        "antigravity",
        "Uses Google Cloud Code Assist subscription sessions (third-party access may be restricted by Google ToS). Supply your own Google OAuth Desktop client ID/credential.");

    public static GoogleCloudCodeAssistOptions GeminiCliDefaults { get; } = new(
        PiAiCatalog.GoogleGeminiCliId,
        "Google Gemini CLI",
        8085,
        "/oauth2callback",
        "https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email https://www.googleapis.com/auth/userinfo.profile",
        DefaultLoadEndpoint,
        "gemini-cli",
        "Uses Google Cloud Code Assist quota; supply your own Google OAuth Desktop client ID/credential.");

    public OAuthProviderDescriptor Descriptor { get; } = new(
        options.ProviderId,
        options.DisplayName,
        OAuthFlowKind.BrowserPkce,
        SupportsMultiAccount: true,
        RiskNotice: options.RiskNotice,
        BuiltInClientCredentials: false,
        DefaultBaseUrl: options.DefaultBaseUrl);

    public async Task<OAuthAccountSlot> LoginAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var providerId = options.ProviderId;
        var (clientId, clientCredential) = await ResolveClientCredentialsAsync(ui, request, cancellationToken)
            .ConfigureAwait(false);
        var verifier = OAuthPkce.NewVerifier();
        var challenge = OAuthPkce.Challenge(verifier);
        var state = OAuthPkce.NewState();

        await using var callbackServer = new LoopbackOAuthServer(
            preferredPort: options.PreferredPort,
            callbackPath: options.CallbackPath,
            requireState: true,
            redirectHost: "localhost",
            fallbackToEphemeral: true);
        callbackServer.Start();

        var authorizeUrl = PiAiOAuthHttp.BuildQueryUrl(AuthorizeUrl,
        [
            new("client_id", clientId),
            new("redirect_uri", callbackServer.RedirectUri),
            new("response_type", "code"),
            new("scope", options.Scopes),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
            new("access_type", "offline"),
            new("prompt", "consent"),
            new("state", state),
        ]);

        var capture = await PiAiOAuthHttp.WaitForPkceAuthorizationAsync(
            providerId,
            callbackServer,
            authorizeUrl,
            state,
            ui,
            request.AllowManualFallback,
            "Complete Google sign-in in your browser, or paste the final callback URL here:",
            callbackServer.RedirectUri,
            cancellationToken).ConfigureAwait(false);

        ui.ReportProgress("Exchanging authorization code and discovering Cloud Code Assist project...");
        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var tokenResult = await PiAiOAuthHttp.PostFormAsync(
            http,
            OAuthDeviceFlow.ValidateEndpoint(TokenUrl, providerId, allowLoopbackHttp).AbsoluteUri,
            [
                new("grant_type", "authorization_code"),
                new("client_id", clientId),
                new("client_secret", clientCredential),
                new("code", capture.Code),
                new("code_verifier", verifier),
                new("redirect_uri", callbackServer.RedirectUri),
            ],
            providerId,
            cancellationToken).ConfigureAwait(false);
        var tokenJson = PiAiOAuthHttp.RequireSuccessJson(tokenResult, providerId, "token exchange");
        var accessToken = OAuthDeviceFlow.RequireString(tokenJson, "access_token", providerId);
        var refreshToken = OAuthDeviceFlow.RequireString(tokenJson, "refresh_token", providerId);
        var expiresIn = OAuthDeviceFlow.ReadLong(tokenJson, "expires_in") ?? 3600L;

        var email = await TryFetchUserEmailAsync(http, accessToken, cancellationToken).ConfigureAwait(false);
        var (projectId, baseUrl) = await DiscoverProjectAsync(
            http,
            accessToken,
            request.ProjectId,
            ui,
            cancellationToken).ConfigureAwait(false);

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExtraClientIdKey] = clientId,
            [ExtraClientCredentialKey] = clientCredential,
        };
        var accountKey = !string.IsNullOrWhiteSpace(request.AccountKey)
            ? request.AccountKey
            : !string.IsNullOrWhiteSpace(email) ? email : $"{providerId}-{projectId}";
        return new OAuthAccountSlot(
            accountKey,
            request.Label ?? email ?? projectId,
            email,
            accessToken,
            refreshToken,
            (_clock.GetUtcNow().AddSeconds(expiresIn) - ExpiryMargin).ToUnixTimeMilliseconds(),
            ProjectId: projectId,
            BaseUrl: baseUrl,
            Extra: extra);
    }

    public async Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
    {
        var providerId = options.ProviderId;
        if (string.IsNullOrWhiteSpace(slot.RefreshToken))
            throw new OAuthException(OAuthFailure.Expired, providerId, "Missing refresh token.");
        if (slot.Extra is null
            || !slot.Extra.TryGetValue(ExtraClientIdKey, out var clientId)
            || !slot.Extra.TryGetValue(ExtraClientCredentialKey, out var clientCredential)
            || string.IsNullOrWhiteSpace(clientId)
            || string.IsNullOrWhiteSpace(clientCredential))
        {
            throw new OAuthException(OAuthFailure.Configuration, providerId, "Missing stored Google OAuth client credentials.");
        }

        using var http = PiAiOAuthHttp.CreateClient(handlerFactory);
        var result = await PiAiOAuthHttp.PostFormAsync(
            http,
            OAuthDeviceFlow.ValidateEndpoint(TokenUrl, providerId, allowLoopbackHttp).AbsoluteUri,
            [
                new("grant_type", "refresh_token"),
                new("client_id", clientId),
                new("client_secret", clientCredential),
                new("refresh_token", slot.RefreshToken),
            ],
            providerId,
            cancellationToken).ConfigureAwait(false);
        var json = PiAiOAuthHttp.RequireSuccessJson(result, providerId, "token refresh");
        var accessToken = OAuthDeviceFlow.RequireString(json, "access_token", providerId);
        var nextRefresh = OAuthDeviceFlow.ReadString(json, "refresh_token") ?? slot.RefreshToken;
        var expiresIn = OAuthDeviceFlow.ReadLong(json, "expires_in") ?? 3600L;
        return slot with
        {
            AccessToken = accessToken,
            RefreshToken = nextRefresh,
            ExpiresAtUnixMs = (_clock.GetUtcNow().AddSeconds(expiresIn) - ExpiryMargin).ToUnixTimeMilliseconds(),
        };
    }

    private async Task<(string ClientId, string ClientCredential)> ResolveClientCredentialsAsync(
        IOAuthFlowUi ui,
        OAuthFlowLoginRequest request,
        CancellationToken cancellationToken)
    {
        var clientId = request.ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
            clientId = await ui.PromptAsync($"Enter {options.DisplayName} Google OAuth Client ID:", cancellationToken: cancellationToken).ConfigureAwait(false);
        var clientCredential = request.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientCredential))
            clientCredential = await ui.PromptAsync($"Enter {options.DisplayName} Google OAuth Client Secret:", isSecret: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientCredential))
            throw new OAuthException(OAuthFailure.Configuration, options.ProviderId, "Google OAuth client ID and secret are required.");
        return (clientId.Trim(), clientCredential.Trim());
    }

    private async Task<string?> TryFetchUserEmailAsync(HttpClient http, string accessToken, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {accessToken}" };
        var result = await PiAiOAuthHttp.GetJsonAsync(
            http,
            OAuthDeviceFlow.ValidateEndpoint(UserInfoUrl, options.ProviderId, allowLoopbackHttp).AbsoluteUri,
            options.ProviderId,
            cancellationToken,
            headers).ConfigureAwait(false);
        return (int)result.Status >= 200 && (int)result.Status < 300
            ? OAuthDeviceFlow.ReadString(result.Json, "email")
            : null;
    }

    private async Task<(string ProjectId, string BaseUrl)> DiscoverProjectAsync(
        HttpClient http,
        string accessToken,
        string? explicitProjectId,
        IOAuthFlowUi ui,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitProjectId))
            return (explicitProjectId.Trim(), options.DefaultBaseUrl);

        var endpoints = string.Equals(options.DefaultBaseUrl, DefaultLoadEndpoint, StringComparison.OrdinalIgnoreCase)
            ? new[] { DefaultLoadEndpoint }
            : new[] { DefaultLoadEndpoint, options.DefaultBaseUrl };

        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {accessToken}",
            ["User-Agent"] = options.UserAgent,
        };
        var body = new JsonObject
        {
            ["metadata"] = new JsonObject
            {
                ["ideType"] = "IDE_UNSPECIFIED",
                ["platform"] = "PLATFORM_UNSPECIFIED",
                ["pluginType"] = "GEMINI",
            },
        };

        foreach (var endpoint in endpoints)
        {
            var result = await PiAiOAuthHttp.PostJsonAsync(
                http,
                $"{endpoint.TrimEnd('/')}/v1internal:loadCodeAssist",
                body,
                options.ProviderId,
                cancellationToken,
                headers).ConfigureAwait(false);
            if ((int)result.Status >= 200 && (int)result.Status < 300 && result.Json is { } json)
            {
                var project = ReadProjectField(json);
                if (!string.IsNullOrWhiteSpace(project))
                    return (project, endpoint.TrimEnd('/'));
            }
        }

        var prompted = await ui.PromptAsync(
            $"Enter Google Cloud Project ID for {options.DisplayName}:",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(prompted))
            throw new OAuthException(OAuthFailure.Configuration, options.ProviderId, "Unable to discover Google Cloud Project ID; provide one explicitly.");
        return (prompted.Trim(), options.DefaultBaseUrl);
    }

    private static string? ReadProjectField(JsonElement json)
    {
        if (!json.TryGetProperty("cloudaicompanionProject", out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        if (prop.ValueKind == JsonValueKind.Object && prop.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString();
        return null;
    }
}
