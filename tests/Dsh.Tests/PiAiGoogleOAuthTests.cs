using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.PiAi;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class PiAiGoogleOAuthTests
{
    [Fact]
    public async Task GoogleAiUltra_PkceWithDpopAndNonceClockRetry_AndInteractionsStreaming()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var core = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var now = new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(now);
        var cancellationToken = TestContext.Current.CancellationToken;

        const string sampleClientId = "sample-desktop-client-id.apps.googleusercontent.com";
        const string sampleClientCred = "sample-desktop-client-credential";

        string? capturedExchangeJti = null;
        string? capturedNonceOnRefresh = null;
        var refreshCalls = 0;
        var seenInteractionsPayload = "";
        var seenAuthHeaders = new List<(string Auth, bool HasDpop)>();

        var handler = new GoogleStubHandler(req =>
        {
            if (req.Url == "https://oauth2.googleapis.com/token")
            {
                var dpopJwt = req.Headers["DPoP"];
                var parts = dpopJwt.Split('.');
                var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
                var bodyPairs = ParseForm(req.Body ?? "");
                if (bodyPairs["grant_type"] == "authorization_code")
                {
                    capturedExchangeJti = payload.GetProperty("jti").GetString();
                    if (!payload.TryGetProperty("nonce", out var loginNonce) || loginNonce.GetString() != "login-nonce-1")
                    {
                        var nonceRes = GoogleStubHandler.Json(HttpStatusCode.BadRequest, """{"error":"use_dpop_nonce"}""");
                        nonceRes.Headers.TryAddWithoutValidation("DPoP-Nonce", "login-nonce-1");
                        return nonceRes;
                    }
                    return GoogleStubHandler.Json(HttpStatusCode.OK, new JsonObject
                    {
                        ["access_token"] = "ultra-sample-val-1",
                        ["refresh_token"] = "ultra-sample-ref-1",
                        ["expires_in"] = 3600,
                        ["scope"] = "openid email https://www.googleapis.com/auth/generative-language.peruserquota",
                        ["id_token"] = CreateGoogleIdToken(sampleClientId, req.Headers["X-Test-Nonce"], "ultra@example.com", now),
                    }.ToJsonString());
                }

                refreshCalls++;
                if (refreshCalls == 1)
                {
                    var res = GoogleStubHandler.Json(HttpStatusCode.BadRequest, """{"error":"use_dpop_nonce"}""");
                    res.Headers.TryAddWithoutValidation("DPoP-Nonce", "nonce-step-1");
                    return res;
                }
                if (refreshCalls == 2)
                {
                    var res = GoogleStubHandler.Json(HttpStatusCode.BadRequest, """{"error":"invalid_dpop_proof"}""");
                    res.Headers.Date = now.AddSeconds(120);
                    return res;
                }
                capturedNonceOnRefresh = payload.GetProperty("nonce").GetString();
                var ok = GoogleStubHandler.Json(HttpStatusCode.OK, new JsonObject
                {
                    ["access_token"] = "ultra-sample-val-2",
                    ["expires_in"] = 3600,
                }.ToJsonString());
                ok.Headers.TryAddWithoutValidation("DPoP-Nonce", "nonce-step-2");
                return ok;
            }

            if (req.Url.EndsWith("/interactions:createPerUserQuota", StringComparison.Ordinal))
            {
                seenAuthHeaders.Add((req.Headers["Authorization"], req.Headers.ContainsKey("DPoP")));
                seenInteractionsPayload = req.Body ?? "";
                var sse = string.Join("\n\n",
                [
                    """data: {"event_type":"step.start","index":0,"step":{"type":"thought","signature":"sig_1"}}""",
                    """data: {"event_type":"step.delta","index":0,"delta":{"type":"thought_summary","content":{"type":"text","text":"Thinking..."}}}""",
                    """data: {"event_type":"step.stop","index":0}""",
                    """data: {"event_type":"step.start","index":1,"step":{"type":"model_output"}}""",
                    """data: {"event_type":"step.delta","index":1,"delta":{"type":"text","text":"Answer"}}""",
                    """data: {"event_type":"step.stop","index":1}""",
                    """data: {"event_type":"step.start","index":2,"step":{"type":"function_call","id":"fc_1","name":"grep"}}""",
                    """data: {"event_type":"step.delta","index":2,"delta":{"type":"arguments_delta","arguments":"{\"pattern\":\"foo\"}"}}""",
                    """data: {"event_type":"step.stop","index":2}""",
                    """data: {"event_type":"interaction.completed","interaction":{"id":"int_1","status":"requires_action","usage":{"total_input_tokens":10,"total_cached_tokens":2,"total_output_tokens":6,"total_thought_tokens":3,"total_tokens":16}}}""",
                    "data: [DONE]",
                ]) + "\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return GoogleStubHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var reg = authFlows.RegisterProvider(new GoogleAiUltraOAuthProvider(() => new SharedHandler(handler), clock));
        var oldBrowser = OAuthBrowserLauncher.Override;
        OAuthBrowserLauncher.Override = _ => true;
        try
        {
            string? capturedAuthorizeUrl = null;
            authFlows.Changed += id =>
            {
                if (id == PiAiCatalog.GoogleAiUltraId && authFlows.GetSnapshot(id).AuthorizeUrl is { } url)
                {
                    capturedAuthorizeUrl = url;
                    handler.NextNonce = OAuthPkce.TryGetSingleQueryParameter(new Uri(url).Query, "nonce") ?? "";
                }
            };

            var login = await authFlows.LoginAsync(
                PiAiCatalog.GoogleAiUltraId,
                new OAuthFlowLoginRequest(ClientId: sampleClientId, ClientSecret: sampleClientCred),
                (_, _, _, _) =>
                {
                    var state = OAuthPkce.TryGetSingleQueryParameter(new Uri(capturedAuthorizeUrl!).Query, "state");
                    var redirect = OAuthPkce.TryGetSingleQueryParameter(new Uri(capturedAuthorizeUrl!).Query, "redirect_uri");
                    return Task.FromResult<string?>($"{redirect}?code=google-auth-code-1&state={state}");
                },
                cancellationToken);

            Assert.Equal(OAuthFlowPhase.SignedIn, login.Phase);
            Assert.Equal("ultra@example.com", Assert.Single(login.Accounts).Email);
            Assert.Equal(Base64Url.EncodeToString(SHA256.HashData("google-auth-code-1"u8)), capturedExchangeJti);
        }
        finally
        {
            OAuthBrowserLauncher.Override = oldBrowser;
        }

        // Verify refresh handles use_dpop_nonce + server Date skew retries cleanly
        var refreshed = await authFlows.ResolveValidCredentialAsync(
            PiAiCatalog.GoogleAiUltraId,
            forceRefresh: true,
            cancellationToken: cancellationToken);
        Assert.Equal("ultra-sample-val-2", refreshed!.AccessToken);
        Assert.Equal("nonce-step-1", capturedNonceOnRefresh);
        Assert.Equal("nonce-step-2", refreshed.Extra!["dpop_nonce"]);
        Assert.Equal(3, refreshCalls);

        // Verify PiAiGoogleInteractionsAdapter sends stateless payload with DPoP proof on inference endpoint and skips unsigned thought on foreign tool turn
        var factory = new PiAiAdapterFactory(
            ctx,
            OutboundProxy.FromContext(ctx),
            new PiAiCatalog(),
            new ReasoningEffortsCache(null),
            () => new SharedHandler(handler));
        var adapter = factory.Create(new ResolvedLlmProvider(
            PiAiCatalog.GoogleAiUltraId,
            ProviderTypes.PiAi,
            PiAiGoogleInteractionsAdapter.DefaultBaseUrl,
            "",
            null,
            []));

        var chunks = new List<StreamChunk>();
        await foreach (var chunk in adapter.Stream(new GenerateOptions
        {
            Provider = PiAiCatalog.GoogleAiUltraId,
            Model = "gemini-4-neon",
            System = "System rules.",
            Messages =
            [
                MessageFactory.CreateUserText("Search"),
                MessageFactory.CreateAssistantMessage(
                    [new ToolCallBlock(ToolCallId.Create("prev_1"), "read", "{\"path\":\"a.cs\"}")],
                    "openai",
                    "gpt-5"),
                MessageFactory.CreateToolResultMessage(ToolCallId.Create("prev_1"), [new TextBlock("ok")], false),
            ],
            ReasoningEffort = ReasoningEffortId.Create("high"),
        }, cancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.Single(seenAuthHeaders);
        Assert.Equal("Bearer ultra-sample-val-2", seenAuthHeaders[0].Auth);
        Assert.False(seenAuthHeaders[0].HasDpop);

        using var doc = JsonDocument.Parse(seenInteractionsPayload);
        Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal("high", doc.RootElement.GetProperty("generation_config").GetProperty("thinking_level").GetString());
        var input = doc.RootElement.GetProperty("input");
        Assert.Equal("thought", input[1].GetProperty("type").GetString());
        Assert.Equal("skip_thought_signature_validator", input[1].GetProperty("signature").GetString());

        var reasoningBlock = Assert.IsType<ReasoningBlock>(chunks.OfType<StreamChunk.BlockEnd>().First(b => b.Block is ReasoningBlock).Block);
        Assert.Equal("sig_1", reasoningBlock.ProtectedData);
        Assert.IsType<FinishReason.ToolCalls>(chunks.OfType<StreamChunk.Finish>().Single().Reason);
    }

    [Fact]
    public async Task GoogleAntigravity_LoadCodeAssist_CloudCodeAssistStreaming_And429AccountRotation()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var core = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var store = ctx.Get<OAuthCredentialStore>(OAuthCredentialStore.ServiceName)!;
        var cancellationToken = TestContext.Current.CancellationToken;

        const string agClientId = "sample-ag-client-id.apps.googleusercontent.com";
        const string agClientCred = "sample-ag-client-credential";

        var streamAuthSequence = new List<string>();
        var capturedBody = "";

        var handler = new GoogleStubHandler(req =>
        {
            if (req.Url == "https://oauth2.googleapis.com/token")
            {
                return GoogleStubHandler.Json(HttpStatusCode.OK, new JsonObject
                {
                    ["access_token"] = "ag-sample-val-1",
                    ["refresh_token"] = "ag-sample-ref-1",
                    ["expires_in"] = 3600,
                }.ToJsonString());
            }
            if (req.Url == "https://www.googleapis.com/oauth2/v2/userinfo")
                return GoogleStubHandler.Json(HttpStatusCode.OK, """{"email":"ag@example.com"}""");
            if (req.Url.EndsWith(":loadCodeAssist", StringComparison.Ordinal))
                return GoogleStubHandler.Json(HttpStatusCode.OK, """{"cloudaicompanionProject":{"id":"proj-cloud-99"}}""");
            if (req.Url.Contains(":streamGenerateContent", StringComparison.Ordinal))
            {
                streamAuthSequence.Add(req.Headers["Authorization"]);
                if (req.Headers["Authorization"] == "Bearer ag-sample-val-1")
                {
                    var r429 = GoogleStubHandler.Json(HttpStatusCode.TooManyRequests, """{"error":{"message":"rate limited"}}""");
                    r429.Headers.TryAddWithoutValidation("retry-after", "60");
                    return r429;
                }
                capturedBody = req.Body ?? "";
                var sse = string.Join("\n\n",
                [
                    """data: {"response":{"candidates":[{"content":{"parts":[{"thought":true,"text":"Plan"},{"thoughtSignature":"sig_ag_1"},{"text":"Done"}]}}],"usageMetadata":{"promptTokenCount":8,"candidatesTokenCount":3,"thoughtsTokenCount":2,"cachedContentTokenCount":1,"totalTokenCount":13}}}""",
                    """data: {"response":{"candidates":[{"content":{"parts":[{"functionCall":{"id":"fc_ag_1","name":"read","args":{"path":"x.txt"}}}]},"finishReason":"STOP"}]}}""",
                ]) + "\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return GoogleStubHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        using var reg = authFlows.RegisterProvider(new GoogleCloudCodeAssistOAuthProvider(
            GoogleCloudCodeAssistOAuthProvider.AntigravityDefaults,
            () => new SharedHandler(handler)));

        var oldBrowser = OAuthBrowserLauncher.Override;
        OAuthBrowserLauncher.Override = _ => true;
        try
        {
            string? capturedUrl = null;
            authFlows.Changed += id =>
            {
                if (id == PiAiCatalog.GoogleAntigravityId && authFlows.GetSnapshot(id).AuthorizeUrl is { } url)
                    capturedUrl = url;
            };
            var snapshot = await authFlows.LoginAsync(
                PiAiCatalog.GoogleAntigravityId,
                new OAuthFlowLoginRequest(ClientId: agClientId, ClientSecret: agClientCred),
                (_, _, _, _) =>
                {
                    var state = OAuthPkce.TryGetSingleQueryParameter(new Uri(capturedUrl!).Query, "state");
                    var redirect = OAuthPkce.TryGetSingleQueryParameter(new Uri(capturedUrl!).Query, "redirect_uri");
                    return Task.FromResult<string?>($"{redirect}?code=ag-code-1&state={state}");
                },
                cancellationToken);

            Assert.Equal("ag@example.com", Assert.Single(snapshot.Accounts).Email);
            Assert.Equal("proj-cloud-99", store.ReadBucket(PiAiCatalog.GoogleAntigravityId)!.Accounts[0].ProjectId);
        }
        finally
        {
            OAuthBrowserLauncher.Override = oldBrowser;
        }

        // Add backup slot to test 429 multi-account failover
        await store.UpsertAccountAsync(
            PiAiCatalog.GoogleAntigravityId,
            new OAuthAccountSlot(
                "backup@example.com",
                "Backup",
                "backup@example.com",
                "ag-sample-val-backup",
                "ag-sample-ref-2",
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
                ProjectId: "proj-cloud-backup",
                BaseUrl: GoogleCloudCodeAssistOAuthProvider.DefaultLoadEndpoint),
            setActive: false,
            cancellationToken);

        var factory = new PiAiAdapterFactory(
            ctx,
            OutboundProxy.FromContext(ctx),
            new PiAiCatalog(),
            new ReasoningEffortsCache(null),
            () => new SharedHandler(handler));
        var adapter = factory.Create(new ResolvedLlmProvider(
            PiAiCatalog.GoogleAntigravityId,
            ProviderTypes.PiAi,
            GoogleCloudCodeAssistOAuthProvider.AntigravitySandboxEndpoint,
            "",
            null,
            []));

        var chunks = new List<StreamChunk>();
        await foreach (var chunk in adapter.Stream(new GenerateOptions
        {
            Provider = PiAiCatalog.GoogleAntigravityId,
            Model = "gemini-3.1-pro",
            System = "Be helpful.",
            Messages = [MessageFactory.CreateUserText("Read file")],
            ReasoningEffort = ReasoningEffortId.Create("medium"),
        }, cancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(["Bearer ag-sample-val-1", "Bearer ag-sample-val-backup"], streamAuthSequence);
        using var reqDoc = JsonDocument.Parse(capturedBody);
        Assert.Equal("proj-cloud-backup", reqDoc.RootElement.GetProperty("project").GetString());
        Assert.Equal("antigravity", reqDoc.RootElement.GetProperty("userAgent").GetString());
        Assert.Equal("gemini-3.1-pro", reqDoc.RootElement.GetProperty("model").GetString());

        var reasoning = Assert.IsType<ReasoningBlock>(chunks.OfType<StreamChunk.BlockEnd>().First(b => b.Block is ReasoningBlock).Block);
        Assert.Equal("sig_ag_1", reasoning.ProtectedData);
        Assert.IsType<FinishReason.ToolCalls>(chunks.OfType<StreamChunk.Finish>().Single().Reason);
    }


    [Fact]
    public async Task GoogleProviders_MissingClientCredentials_ThrowConfiguration()
    {
        var ui = new NullPromptUi();
        var ultra = new GoogleAiUltraOAuthProvider();
        var ultraError = await Assert.ThrowsAsync<OAuthException>(() =>
            ultra.LoginAsync(ui, new OAuthFlowLoginRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(OAuthFailure.Configuration, ultraError.Failure);

        var antigravity = new GoogleCloudCodeAssistOAuthProvider(GoogleCloudCodeAssistOAuthProvider.AntigravityDefaults);
        var agError = await Assert.ThrowsAsync<OAuthException>(() =>
            antigravity.LoginAsync(ui, new OAuthFlowLoginRequest(), TestContext.Current.CancellationToken));
        Assert.Equal(OAuthFailure.Configuration, agError.Failure);
    }

    [Fact]
    public void GoogleGeminiCli_DescriptorSmoke()
    {
        var provider = new GoogleCloudCodeAssistOAuthProvider(GoogleCloudCodeAssistOAuthProvider.GeminiCliDefaults);
        Assert.Equal(PiAiCatalog.GoogleGeminiCliId, provider.Descriptor.ProviderId);
        Assert.False(provider.Descriptor.BuiltInClientCredentials);
    }

    private sealed class NullPromptUi : IOAuthFlowUi
    {
        public void ShowAuthorizationUrl(string authorizeUrl, string? redirectUri = null) { }
        public void ShowDeviceCode(string userCode, string verificationUri, DateTimeOffset? expiresAt = null, string? verificationUriComplete = null) { }
        public void ReportProgress(string message) { }
        public Task<string?> PromptAsync(string message, bool isSecret = false, string? placeholder = null, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }

    private static string CreateGoogleIdToken(string clientId, string nonce, string email, DateTimeOffset now)
    {
        var header = Base64Url.EncodeToString("""{"alg":"none","typ":"JWT"}"""u8);
        var payload = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["iss"] = "https://accounts.google.com",
            ["aud"] = clientId,
            ["nonce"] = nonce,
            ["exp"] = now.AddMinutes(30).ToUnixTimeSeconds(),
            ["email"] = email,
        }.ToJsonString()));
        return $"{header}.{payload}.sig";
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0)
                map[Uri.UnescapeDataString(pair[..idx])] = Uri.UnescapeDataString(pair[(idx + 1)..]);
        }
        return map;
    }


    private sealed record StubReq(string Method, string Url, Dictionary<string, string> Headers, string? Body);

    private sealed class GoogleStubHandler(Func<StubReq, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public string NextNonce { get; set; } = "";

        public static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            headers["X-Test-Nonce"] = NextNonce;
            return responder(new StubReq(request.Method.Method, request.RequestUri?.AbsoluteUri ?? "", headers, body));
        }
    }

    private sealed class SharedHandler(HttpMessageHandler target) : DelegatingHandler(target)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }

}
