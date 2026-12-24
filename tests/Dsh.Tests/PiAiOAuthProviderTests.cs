using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.PiAi;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class PiAiOAuthProviderTests
{
    [Fact]
    public async Task OpenAiCodex_BrowserPkceAndDeviceFlow_ExtractsAccountIdAndStreamsCodexResponses()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var core = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var cancellationToken = TestContext.Current.CancellationToken;

        var jwt = CreateSampleJwt(new JsonObject
        {
            [OAuthJwt.OpenAiAuthClaim] = new JsonObject { [OAuthJwt.ChatGptAccountIdClaim] = "acct_codex_1" },
            ["email"] = "codex@example.com",
        });

        var capturedRequests = new ConcurrentQueue<(string Url, string Body, Dictionary<string, string> Headers)>();
        var handler = new StubHttpHandler(request =>
        {
            capturedRequests.Enqueue((request.Url, request.Body ?? "", request.Headers));
            if (request.Url.EndsWith("/oauth/token", StringComparison.Ordinal))
            {
                return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject
                {
                    ["access_token"] = jwt,
                    ["refresh_token"] = "rt_codex_1",
                    ["expires_in"] = 3600,
                }.ToJsonString());
            }
            if (request.Url.EndsWith("/codex/responses", StringComparison.Ordinal))
            {
                var sse = string.Join("\n\n",
                [
                    """data: {"type":"response.output_item.added","item":{"type":"reasoning","id":"rs_1"}}""",
                    """data: {"type":"response.reasoning_summary_text.delta","delta":"thinking..."}""",
                    """data: {"type":"response.output_item.done","item":{"type":"reasoning","id":"rs_1","encrypted_content":"enc_blob"}}""",
                    """data: {"type":"response.output_text.delta","delta":"Done"}""",
                    """data: {"type":"response.output_item.done","item":{"type":"message","id":"msg_1"}}""",
                    """data: {"type":"response.output_item.added","item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"bash"}}""",
                    """data: {"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"{\"cmd\":\"pwd\"}"}""",
                    """data: {"type":"response.output_item.done","item":{"type":"function_call","id":"fc_1","call_id":"call_1"}}""",
                    """data: {"type":"response.completed","response":{"status":"completed","usage":{"input_tokens":12,"output_tokens":5,"total_tokens":17,"input_tokens_details":{"cached_tokens":4},"output_tokens_details":{"reasoning_tokens":2}}}}""",
                ]) + "\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return StubHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        var provider = new OpenAiCodexOAuthProvider(() => new PassThroughHandler(handler));
        using var reg = authFlows.RegisterProvider(provider);

        var oldBrowser = OAuthBrowserLauncher.Override;
        OAuthBrowserLauncher.Override = _ => true;
        try
        {
            var loginTask = authFlows.LoginAsync(
                PiAiCatalog.OpenAiCodexId,
                promptHandler: (_, _, _, _) => Task.FromResult<string?>("http://localhost:1455/auth/callback?code=codex-code-1"),
                cancellationToken: cancellationToken);
            var snapshot = await loginTask;

            Assert.Equal(OAuthFlowPhase.SignedIn, snapshot.Phase);
            Assert.Equal("acct_codex_1", snapshot.ActiveAccountKey);
            Assert.Equal("codex@example.com", Assert.Single(snapshot.Accounts).Email);
        }
        finally
        {
            OAuthBrowserLauncher.Override = oldBrowser;
        }

        var factory = new PiAiAdapterFactory(
            ctx,
            OutboundProxy.FromContext(ctx),
            new PiAiCatalog(),
            new ReasoningEffortsCache(null),
            () => new PassThroughHandler(handler));
        var adapter = factory.Create(new ResolvedLlmProvider(
            PiAiCatalog.OpenAiCodexId,
            ProviderTypes.PiAi,
            PiAiCodexResponsesAdapter.DefaultBaseUrl,
            "",
            null,
            []));

        var options = new GenerateOptions
        {
            Provider = PiAiCatalog.OpenAiCodexId,
            Model = "gpt-6.2-sol",
            System = "Follow instructions.",
            Messages =
            [
                MessageFactory.CreateUserText("Check cwd"),
            ],
            ReasoningEffort = ReasoningEffortId.Create("high"),
            SessionId = SessionId.Create("sess-codex-1"),
        };

        var chunks = new List<StreamChunk>();
        await foreach (var chunk in adapter.Stream(options, cancellationToken))
            chunks.Add(chunk);

        var responsesCall = Assert.Single(capturedRequests, r => r.Url.EndsWith("/codex/responses", StringComparison.Ordinal));
        Assert.Equal($"Bearer {jwt}", responsesCall.Headers["Authorization"]);
        Assert.Equal("acct_codex_1", responsesCall.Headers["chatgpt-account-id"]);
        Assert.Equal("responses=experimental", responsesCall.Headers["OpenAI-Beta"]);
        Assert.Equal("pi", responsesCall.Headers["originator"]);

        using var payloadDoc = JsonDocument.Parse(responsesCall.Body);
        Assert.False(payloadDoc.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal("developer", payloadDoc.RootElement.GetProperty("input")[0].GetProperty("role").GetString());

        var reasoningEnd = chunks.OfType<StreamChunk.BlockEnd>().First(b => b.Block is ReasoningBlock).Block as ReasoningBlock;
        Assert.Equal("enc_blob", reasoningEnd!.ProtectedData);
        Assert.Equal("rs_1", reasoningEnd.ItemId);

        var toolEnd = chunks.OfType<StreamChunk.BlockEnd>().First(b => b.Block is ToolCallBlock).Block as ToolCallBlock;
        Assert.Equal("call_1|fc_1", toolEnd!.Id.Value);
        Assert.Equal("bash", toolEnd.Name);
        Assert.IsType<FinishReason.ToolCalls>(chunks.OfType<StreamChunk.Finish>().Single().Reason);
    }

    [Fact]
    public async Task AnthropicOAuth_StealthModeUsesBearerHeadersIdentityAndToolCasingRoundTrip()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var core = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var cancellationToken = TestContext.Current.CancellationToken;

        var requests = new ConcurrentQueue<(string Url, string Body, Dictionary<string, string> Headers)>();
        var handler = new StubHttpHandler(request =>
        {
            requests.Enqueue((request.Url, request.Body ?? "", request.Headers));
            if (request.Url.Contains("/v1/oauth/token", StringComparison.Ordinal))
            {
                return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject
                {
                    ["access_token"] = "oauth-sample-tok",
                    ["refresh_token"] = "oauth-sample-ref",
                    ["expires_in"] = 7200,
                }.ToJsonString());
            }
            if (request.Url.Contains("/v1/messages", StringComparison.Ordinal))
            {
                var sse = string.Join("\n\n",
                [
                    """data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tu_1","name":"Bash"}}""",
                    """data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"command\":\"ls\"}"}}""",
                    """data: {"type":"content_block_stop","index":0}""",
                    """data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"input_tokens":5,"output_tokens":3}}""",
                    """data: {"type":"message_stop"}""",
                ]) + "\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return StubHttpHandler.Json(HttpStatusCode.OK, """{"data":[]}""");
        });

        using var reg = authFlows.RegisterProvider(new AnthropicOAuthProvider(() => new PassThroughHandler(handler)));
        var oldBrowser = OAuthBrowserLauncher.Override;
        OAuthBrowserLauncher.Override = _ => true;
        try
        {
            string? capturedAuthorizeUrl = null;
            void OnChanged(string id)
            {
                if (id == PiAiCatalog.AnthropicId && authFlows.GetSnapshot(id).AuthorizeUrl is { } url)
                    capturedAuthorizeUrl = url;
            }
            authFlows.Changed += OnChanged;
            try
            {
                await authFlows.LoginAsync(
                    PiAiCatalog.AnthropicId,
                    promptHandler: (_, _, _, _) =>
                    {
                        var state = PiAiOAuthHttp.ExtractSingleQuery(new Uri(capturedAuthorizeUrl!).Query, "state");
                        return Task.FromResult<string?>($"auth-code-ant#{state}");
                    },
                    cancellationToken: cancellationToken);
            }
            finally
            {
                authFlows.Changed -= OnChanged;
            }
        }
        finally
        {
            OAuthBrowserLauncher.Override = oldBrowser;
        }

        var factory = new PiAiAdapterFactory(
            ctx,
            OutboundProxy.FromContext(ctx),
            new PiAiCatalog(),
            new ReasoningEffortsCache(null),
            () => new PassThroughHandler(handler));
        var adapter = factory.Create(new ResolvedLlmProvider(
            PiAiCatalog.AnthropicId,
            ProviderTypes.PiAi,
            "https://api.anthropic.com",
            "",
            null,
            []));

        var options = new GenerateOptions
        {
            Provider = PiAiCatalog.AnthropicId,
            Model = "claude-sonnet-4-6",
            System = "Be concise.",
            Messages = [MessageFactory.CreateUserText("List files")],
            Tools = [new ToolSchema("bash", "Run command", JsonNode.Parse("""{"type":"object"}""")!.AsObject())],
        };

        var chunks = new List<StreamChunk>();
        await foreach (var chunk in adapter.Stream(options, cancellationToken))
            chunks.Add(chunk);

        var call = Assert.Single(requests, r => r.Url.EndsWith("/v1/messages", StringComparison.Ordinal));
        Assert.Equal("Bearer oauth-sample-tok", call.Headers["Authorization"]);
        Assert.False(call.Headers.ContainsKey("x-api-key"));
        Assert.Contains("oauth-2025-04-20", call.Headers["anthropic-beta"]);
        Assert.Equal("cli", call.Headers["x-app"]);
        Assert.StartsWith("claude-cli/", call.Headers["user-agent"], StringComparison.Ordinal);

        using var reqDoc = JsonDocument.Parse(call.Body);
        Assert.Equal(
            "You are Claude Code, Anthropic's official CLI for Claude.",
            reqDoc.RootElement.GetProperty("system")[0].GetProperty("text").GetString());
        Assert.Equal("Bash", reqDoc.RootElement.GetProperty("tools")[0].GetProperty("name").GetString());

        var toolCall = chunks.OfType<StreamChunk.BlockEnd>().Single().Block as ToolCallBlock;
        Assert.Equal("bash", toolCall!.Name);
    }

    [Fact]
    public async Task OpenRouterMetaKimiXai_LoginAndRefreshWorkAsSpecified()
    {
        using var home = new AccountTempHome();
        var dir = Path.Combine(home.Root, "credentials", "oauth");
        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(1760000000));
        using var store = new OAuthCredentialStore(dir, timeProvider: clock);
        var ct = TestContext.Current.CancellationToken;

        // 1. OpenRouter PKCE ephemeral loopback (no state)
        var openRouter = new OpenRouterOAuthProvider(() => new PassThroughHandler(new StubHttpHandler(req =>
            StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject { ["key"] = "or-sample-key" }.ToJsonString()))));
        var orSlot = await openRouter.LoginAsync(
            new FakeUi(onUrl: url =>
            {
                var callback = PiAiOAuthHttp.ExtractSingleQuery(new Uri(url).Query, "callback_url")!;
                _ = new HttpClient().GetAsync($"{callback}?code=or-code-1", ct);
            }),
            new OAuthFlowLoginRequest(AllowManualFallback: false),
            ct);
        Assert.Equal("or-sample-key", orSlot.AccessToken);
        Assert.Null(orSlot.RefreshToken);

        // 2. Meta device auth -> key mint + refresh
        var metaAttempt = 0;
        var metaHandler = new StubHttpHandler(req =>
        {
            if (req.Url.Contains("/oidc/device/authorization", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, """{"device_code":"mdev","user_code":"META-1","verification_uri":"https://meta.test/device","expires_in":300,"interval":5}""");
            if (req.Url.Contains("/oidc/device/token", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "meta-id-token" }.ToJsonString());
            metaAttempt++;
            return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject { ["api_key"] = $"meta-key-{metaAttempt}" }.ToJsonString());
        });
        var meta = new MetaOAuthProvider(() => new PassThroughHandler(metaHandler), clock);
        var metaLoginTask = meta.LoginAsync(new FakeUi(), new OAuthFlowLoginRequest(), ct);
        await clock.AdvanceNextAsync(TimeSpan.FromSeconds(5), ct);
        var metaSlot = await metaLoginTask;
        Assert.Equal("meta-key-1", metaSlot.AccessToken);
        Assert.Equal("meta-id-token", metaSlot.RefreshToken);
        var metaRefreshed = await meta.RefreshAsync(metaSlot, ct);
        Assert.Equal("meta-key-2", metaRefreshed.AccessToken);

        // 3. Kimi Code device flow & refresh
        var kimiHandler = new StubHttpHandler(req =>
        {
            if (req.Url.Contains("device_authorization", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, """{"device_code":"kdev","user_code":"KIMI-1","verification_uri":"https://auth.kimi.com/activate","verification_uri_complete":"https://auth.kimi.com/activate?c=1","expires_in":300,"interval":5}""");
            return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject
            {
                ["access_token"] = "kimi-access",
                ["refresh_token"] = "kimi-refresh",
                ["expires_in"] = 1800,
            }.ToJsonString());
        });
        var kimi = Dsh.Llm.PiAi.Plugin.CreateKimiCodingProvider(() => new PassThroughHandler(kimiHandler), clock);
        var kimiLoginTask = kimi.LoginAsync(new FakeUi(), new OAuthFlowLoginRequest(), ct);
        await clock.AdvanceNextAsync(TimeSpan.FromSeconds(5), ct);
        var kimiSlot = await kimiLoginTask;
        Assert.Equal("kimi-access", kimiSlot.AccessToken);
        Assert.Equal("kimi-refresh", kimiSlot.RefreshToken);

        // 4. xAI device flow preserving previous refresh token when omitted
        var xaiRefreshCount = 0;
        var xaiHandler = new StubHttpHandler(req =>
        {
            if (req.Url.Contains("/device/code", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, """{"device_code":"xdev","user_code":"XAI-1","verification_uri":"https://auth.x.ai/activate","expires_in":300,"interval":5}""");
            xaiRefreshCount++;
            return xaiRefreshCount == 1
                ? StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "xai-at-1", ["refresh_token"] = "xai-rt-keep", ["expires_in"] = 3600 }.ToJsonString())
                : StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "xai-at-2", ["expires_in"] = 3600 }.ToJsonString());
        });
        var xai = Dsh.Llm.PiAi.Plugin.CreateXaiProvider(() => new PassThroughHandler(xaiHandler), clock);
        var xaiTask = xai.LoginAsync(new FakeUi(), new OAuthFlowLoginRequest(), ct);
        await clock.AdvanceNextAsync(TimeSpan.FromSeconds(5), ct);
        var xaiSlot = await xaiTask;
        var xaiRefreshed = await xai.RefreshAsync(xaiSlot, ct);
        Assert.Equal("xai-at-2", xaiRefreshed.AccessToken);
        Assert.Equal("xai-rt-keep", xaiRefreshed.RefreshToken);
    }

    [Fact]
    public async Task GitHubCopilot_ResolvesProxyEndpointFromTokenAndEnablesPolicyModels()
    {
        var baseUrl = GitHubCopilotOAuthProvider.ResolveBaseUrlFromToken("tid=1;proxy-ep=proxy.business.githubcopilot.com;exp=999");
        Assert.Equal("https://api.business.githubcopilot.com", baseUrl);

        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(1760000000));
        var policyPosted = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            if (req.Url.EndsWith("/login/device/code", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, """{"device_code":"cdev","user_code":"COP-1","verification_uri":"https://github.com/login/device","expires_in":300,"interval":5}""");
            if (req.Url.EndsWith("/login/oauth/access_token", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject { ["access_token"] = "gh-user-tok" }.ToJsonString());
            if (req.Url.Contains("/copilot_internal/v2/token", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject
                {
                    ["token"] = "tid=1;proxy-ep=proxy.individual.githubcopilot.com;exp=1760003600",
                    ["expires_at"] = 1760003600,
                }.ToJsonString());
            if (req.Url.EndsWith("/models", StringComparison.Ordinal))
                return StubHttpHandler.Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-5.3-codex","model_picker_enabled":true},{"id":"claude-opus-4.8","policy":{"state":"unconfigured"}}]}""");
            if (req.Url.EndsWith("/policy", StringComparison.Ordinal))
            {
                policyPosted.Add(req.Url);
                return StubHttpHandler.Json(HttpStatusCode.OK, "{}");
            }
            return StubHttpHandler.Json(HttpStatusCode.NotFound, "{}");
        });

        var copilot = new GitHubCopilotOAuthProvider(() => new PassThroughHandler(handler), clock);
        var ct = TestContext.Current.CancellationToken;
        var task = copilot.LoginAsync(new FakeUi(), new OAuthFlowLoginRequest(), ct);
        await clock.AdvanceNextAsync(TimeSpan.FromSeconds(5), ct);
        var slot = await task;

        Assert.Equal("https://api.individual.githubcopilot.com", slot.BaseUrl);
        Assert.Equal("gh-user-tok", slot.RefreshToken);
        Assert.Single(policyPosted);
        Assert.Contains("claude-opus-4.8", slot.Extra!["models"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAuthHttpDelegatingHandler_Handles401ForcedRefreshAnd429MultiAccountRotation()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var core = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var store = ctx.Get<OAuthCredentialStore>(OAuthCredentialStore.ServiceName)!;
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var ct = TestContext.Current.CancellationToken;

        const string staleVal = "val-slot1-stale";
        const string freshVal = "val-slot1-fresh";
        const string backupVal = "val-slot2-backup";
        var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        await store.UpsertAccountAsync(
            PiAiCatalog.KimiCodingId,
            new OAuthAccountSlot("slot-1", "One", null, staleVal, "ref-1", future, BaseUrl: "https://api.slot1.example"),
            setActive: true,
            ct);
        await store.UpsertAccountAsync(
            PiAiCatalog.KimiCodingId,
            new OAuthAccountSlot("slot-2", "Two", null, backupVal, "ref-2", future, BaseUrl: "https://api.slot2.example"),
            setActive: false,
            ct);

        var fakeProvider = new CallbackRefreshProvider(
            PiAiCatalog.KimiCodingId,
            slot => Task.FromResult(slot with { AccessToken = freshVal }));
        using var reg = authFlows.RegisterProvider(fakeProvider);

        var seenHeaders = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            var auth = req.Headers["Authorization"];
            seenHeaders.Add(auth);
            if (auth == $"Bearer {staleVal}")
                return StubHttpHandler.Json(HttpStatusCode.Unauthorized, """{"error":"expired"}""");
            if (auth == $"Bearer {freshVal}")
            {
                var r429 = StubHttpHandler.Json(HttpStatusCode.TooManyRequests, """{"error":"rate_limit"}""");
                r429.Headers.TryAddWithoutValidation("retry-after", "60");
                return r429;
            }
            return StubHttpHandler.Json(HttpStatusCode.OK, """{"ok":true}""");
        });

        using var client = new HttpClient(new OAuthHttpDelegatingHandler(
            PiAiCatalog.KimiCodingId,
            authFlows,
            handler,
            "https://api.kimi.com/coding/v1"));

        using var res = await client.PostAsync(
            "https://api.kimi.com/coding/v1/chat/completions",
            new StringContent("""{"test":1}""", Encoding.UTF8, "application/json"),
            ct);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal([$"Bearer {staleVal}", $"Bearer {freshVal}", $"Bearer {backupVal}"], seenHeaders);
        Assert.Equal("slot-2", store.SelectUsableAccount(PiAiCatalog.KimiCodingId)!.AccountKey);
    }

    [Fact]
    public async Task Compose_ResolvesCodingPlanPresetsAndAutoSyncsSignedInOAuthProvider()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dsh-piai-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var envKey = $"DSH_TEST_ZAI_{Guid.NewGuid():N}";
            Environment.SetEnvironmentVariable(envKey, "test-key-val");
            try
            {
                await File.WriteAllTextAsync(Path.Combine(tempRoot, "settings.yaml"), $"""
                    global_default_model: zai-coding-cn/glm-5.4
                    providers:
                      zai-coding-cn:
                        options:
                          apiKeyEnv: {envKey}
                    """, TestContext.Current.CancellationToken);

                using var app = await HarnessComposer.Compose(
                    new HarnessOptions(new HarnessHome(tempRoot), tempRoot),
                    global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);

                var llm = app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
                var presets = app.Ctx.Get<ILlmProviderPresetCatalog>(ILlmProviderPresetCatalog.ServiceName)!;
                Assert.NotNull(presets.Find(PiAiCatalog.XiaomiTokenPlanCnId));
                Assert.NotNull(presets.Find(PiAiCatalog.QwenTokenPlanCnId));
                Assert.Contains(llm.ListProviders(), p => p.Id == PiAiCatalog.ZaiCodingCnId);
                Assert.Contains(llm.ListModels(PiAiCatalog.ZaiCodingCnId), m => m.Id == "glm-5.4");

                // Signing in to an unconfigured OAuth provider dynamically registers its adapter in LlmRuntime.
                var store = app.Ctx.Get<OAuthCredentialStore>(OAuthCredentialStore.ServiceName)!;
                await store.UpsertAccountAsync(
                    PiAiCatalog.KimiCodingId,
                    new OAuthAccountSlot("acct-1", "Kimi", null, "kimi-tok", "kimi-rt", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds()),
                    cancellationToken: TestContext.Current.CancellationToken);

                Assert.True(llm.HasAdapter(PiAiCatalog.KimiCodingId));

                var authFlows = app.Ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
                await authFlows.LogoutAsync(PiAiCatalog.KimiCodingId, cancellationToken: TestContext.Current.CancellationToken);
                Assert.False(llm.HasAdapter(PiAiCatalog.KimiCodingId));
            }
            finally
            {
                Environment.SetEnvironmentVariable(envKey, null);
            }
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task OpenAiDirect_And_Radius_And_CopilotMultiProtocol_WorkEndToEnd()
    {
        using var home = new AccountTempHome();
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", home.Root);
        using var core = new Dsh.Core.Plugin(Dsh.Core.Plugin.Core).Apply(ctx, null);
        var store = ctx.Get<OAuthCredentialStore>(OAuthCredentialStore.ServiceName)!;
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)!;
        var ct = TestContext.Current.CancellationToken;

        // 1. OpenAI direct Sign-in with ChatGPT dynamic client registration flow
        var openAiHandler = new StubHttpHandler(req => StubHttpHandler.Json(HttpStatusCode.OK, new JsonObject
        {
            ["access_token"] = CreateSampleJwt(new JsonObject { ["email"] = "direct@example.com" }),
            ["refresh_token"] = "oa-direct-rt",
            ["id_token"] = "id-sample-jwt",
            ["scope"] = "openid chatgpt.tokens.use.direct",
            ["expires_in"] = 3600,
        }.ToJsonString()));
        var openAiDirect = new OpenAiChatGptOAuthProvider(store, () => new PassThroughHandler(openAiHandler));
        var oldBrowser = OAuthBrowserLauncher.Override;
        OAuthBrowserLauncher.Override = _ => true;
        try
        {
            var slot = await openAiDirect.LoginAsync(
                new FakeUi(url =>
                {
                    var state = PiAiOAuthHttp.ExtractSingleQuery(new Uri(url).Query, "state")!;
                    var redirect = PiAiOAuthHttp.ExtractSingleQuery(new Uri(url).Query, "redirect_uri")!;
                    _ = new HttpClient().GetAsync($"{redirect}?code=oa-code&state={state}&client_id=issued_client_42", ct);
                }),
                new OAuthFlowLoginRequest(AllowManualFallback: false),
                ct);
            Assert.Equal("issued_client_42", slot.AccountId);
            Assert.Equal("direct@example.com", slot.Email);
            var refreshed = await openAiDirect.RefreshAsync(slot, ct);
            Assert.Equal("issued_client_42", refreshed.AccountId);
        }
        finally
        {
            OAuthBrowserLauncher.Override = oldBrowser;
        }

        // 2. Copilot multi-protocol adapter routing Claude vs GPT-5 vs Gemini + X-Initiator/Vision headers
        var routedCalls = new ConcurrentQueue<(string Url, string XInitiator, bool HasVision)>();
        var copilotHandler = new StubHttpHandler(req =>
        {
            routedCalls.Enqueue((
                req.Url,
                req.Headers.GetValueOrDefault("X-Initiator", ""),
                req.Headers.ContainsKey("Copilot-Vision-Request")));
            if (req.Url.Contains("/v1/messages", StringComparison.Ordinal))
            {
                var sse = "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\"}}\n\n"
                    + "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}\n\n"
                    + "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n"
                    + "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"}}\n\n"
                    + "data: {\"type\":\"message_stop\"}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            if (req.Url.EndsWith("/responses", StringComparison.Ordinal))
            {
                var sse = "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"r1\",\"status\":\"completed\",\"output\":[]}}\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return StubHttpHandler.Json(HttpStatusCode.OK, """{"data":[]}""");
        });

        await store.UpsertAccountAsync(
            PiAiCatalog.GitHubCopilotId,
            new OAuthAccountSlot(
                "cop-1",
                "Copilot",
                null,
                "cop-sample-tok",
                "gh-sample-tok",
                DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
                BaseUrl: "https://api.enterprise.example"),
            cancellationToken: ct);

        var factory = new PiAiAdapterFactory(
            ctx,
            OutboundProxy.FromContext(ctx),
            new PiAiCatalog(),
            new ReasoningEffortsCache(null),
            () => new PassThroughHandler(copilotHandler));
        var adapter = factory.Create(new ResolvedLlmProvider(
            PiAiCatalog.GitHubCopilotId,
            ProviderTypes.PiAi,
            "https://api.individual.githubcopilot.com",
            "",
            null,
            [new("claude-opus-4.8"), new("gpt-5.3-codex")]));

        await foreach (var _ in adapter.Stream(new GenerateOptions
        {
            Provider = PiAiCatalog.GitHubCopilotId,
            Model = "claude-opus-4.8",
            Messages =
            [
                MessageFactory.CreateAssistantMessage([new TextBlock("prev")], PiAiCatalog.GitHubCopilotId, "claude-opus-4.8"),
            ],
        }, ct)) { }

        await foreach (var _ in adapter.Stream(new GenerateOptions
        {
            Provider = PiAiCatalog.GitHubCopilotId,
            Model = "gpt-5.3-codex",
            Messages = [MessageFactory.CreateUserText("hi")],
        }, ct)) { }

        Assert.Contains(routedCalls, c => c.Url == "https://api.enterprise.example/v1/messages" && c.XInitiator == "agent");
        Assert.Contains(routedCalls, c => c.Url == "https://api.enterprise.example/responses" && c.XInitiator == "user");
    }

    private static string CreateSampleJwt(JsonObject payload)
    {
        var header = Base64Url.EncodeToString("""{"alg":"none","typ":"JWT"}"""u8);
        var body = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        return $"{header}.{body}.sig";
    }

    private sealed record StubHttpRecord(string Method, string Url, Dictionary<string, string> Headers, string? Body);

    private sealed class StubHttpHandler(Func<StubHttpRecord, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public static HttpResponseMessage Json(HttpStatusCode status, string body)
            => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
                headers[h.Key] = string.Join(",", h.Value);
            return responder(new StubHttpRecord(request.Method.Method, request.RequestUri?.AbsoluteUri ?? "", headers, body));
        }
    }

    private sealed class PassThroughHandler(HttpMessageHandler target) : DelegatingHandler(target)
    {
        protected override void Dispose(bool disposing)
        {
            // Keep shared test stub handler alive across multiple provider HttpClient instances.
        }
    }

    private sealed class FakeUi(Action<string>? onUrl = null) : IOAuthFlowUi
    {
        public void ShowAuthorizationUrl(string authorizeUrl, string? redirectUri = null) => onUrl?.Invoke(authorizeUrl);

        public void ShowDeviceCode(string userCode, string verificationUri, DateTimeOffset? expiresAt = null, string? verificationUriComplete = null) { }

        public void ReportProgress(string message) { }

        public Task<string?> PromptAsync(string message, bool isSecret = false, string? placeholder = null, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class CallbackRefreshProvider(
        string providerId,
        Func<OAuthAccountSlot, Task<OAuthAccountSlot>> refresher) : IOAuthFlowProvider
    {
        public OAuthProviderDescriptor Descriptor { get; } = new(providerId, providerId, OAuthFlowKind.DeviceCode);

        public Task<OAuthAccountSlot> LoginAsync(IOAuthFlowUi ui, OAuthFlowLoginRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<OAuthAccountSlot> RefreshAsync(OAuthAccountSlot slot, CancellationToken cancellationToken)
            => refresher(slot);
    }

    private sealed class TestClock(DateTimeOffset initial) : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<(DateTimeOffset Target, TaskCompletionSource Tcs)> _waiters = [];
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.Task.ContinueWith(_ => callback(state), TaskScheduler.Default);
            lock (_gate)
                _waiters.Add((_now + dueTime, tcs));
            return new NoopTimer();
        }

        public async Task AdvanceNextAsync(TimeSpan delta, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (_waiters.Count > 0)
                        break;
                }
                await Task.Yield();
            }
            List<TaskCompletionSource> ready = [];
            lock (_gate)
            {
                _now += delta;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Target <= _now)
                    {
                        ready.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }
            foreach (var tcs in ready)
                tcs.TrySetResult();
        }

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
