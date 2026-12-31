using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Web;

namespace Dsh.Tests;

/** web_search 跟随会话选定的模型 provider: 默认搜索用那个 provider 自己的端点与凭据, 不跨 provider 计费。 */
public sealed class ProviderSearchTests
{
    private const string OpenRouterProvider = "openrouter-stepfun";
    private const string OpenRouterModel = "deepseek/deepseek-v4.1-flash-1214";
    private const string DeepSeekProvider = "deepseek-official";
    private const string DeepSeekModel = "deepseek-flash";

    private sealed record SentRequest(Uri Uri, string Body, IReadOnlyDictionary<string, string> Headers);

    /** Replays one canned response body and records what the search request carried. */
    private sealed class RecordingHandler(string responseBody) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SentRequest(
                request.RequestUri!,
                body,
                request.Headers.ToDictionary(header => header.Key.ToLowerInvariant(), header => string.Join(",", header.Value))));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }

    /** Adapter stub: only the provider connection matters, chat streaming is not exercised here. */
    private sealed class ConnectionAdapter(string provider, LlmProviderConnection connection) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new(provider, provider);

        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override LlmProviderConnection? Connection => connection;

        public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private static LlmProviderConnection Connection(
        string wire, string baseUrl, string key, LlmCredentialScheme scheme = LlmCredentialScheme.Bearer, string? requestBody = null)
        => new(
            wire,
            baseUrl,
            _ => Task.FromResult(new LlmCredential(key, scheme)),
            RequestBody: requestBody is null ? null : JsonNode.Parse(requestBody) as JsonObject);

    private static WebRuntime WebWith(Context ctx, RecordingHandler handler) => new(ctx, null, new HttpClient(handler));

    [Fact]
    public async Task OpenRouterRoute_SearchGoesToOpenRouterWithProviderKeyAndModel()
    {
        var ctx = new Context();
        var handler = new RecordingHandler("""
            {"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"summary text","annotations":[
              {"type":"url_citation","url":"https://a.test/x","title":"A","content":"about a"},
              {"type":"url_citation","url":"https://b.test/y","title":"B"}
            ]}]}]}
            """);
        var llm = new LlmRuntime(ctx);
        llm.RegisterAdapter([OpenRouterProvider], new ConnectionAdapter(
            OpenRouterProvider,
            Connection(ProviderTypes.OpenAiCompatible, "https://openrouter.ai/api/v1", "sk-or-test",
                requestBody: """{"provider":{"only":["stepfun"],"allow_fallbacks":false}}""")));
        var web = WebWith(ctx, handler);
        var deepseekHandler = new RecordingHandler("{}");
        web.RegisterSearchProvider(new DeepSeekSearchProvider(
            () => new DeepSeekSearchProviderOptions { ApiKey = "sk-ds-account", BaseUrl = "https://api.deepseek.com/anthropic/v1" },
            new HttpClient(deepseekHandler)));

        var result = await web.Search(
            new WebSearchRequest("roslyn", Route: new WebSearchRoute(OpenRouterProvider, OpenRouterModel)),
            TestContext.Current.CancellationToken);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://openrouter.ai/api/v1/responses", sent.Uri.AbsoluteUri);
        Assert.Equal("Bearer sk-or-test", sent.Headers["authorization"]);
        var body = JsonDocument.Parse(sent.Body).RootElement;
        Assert.Equal(OpenRouterModel, body.GetProperty("model").GetString());
        Assert.Contains("roslyn", body.GetProperty("input").GetString());
        Assert.Equal("openrouter:web_search", body.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Equal(WebSearchTool.DefaultMaxResults, body.GetProperty("tools")[0].GetProperty("parameters").GetProperty("max_results").GetInt32());
        Assert.Equal("stepfun", body.GetProperty("provider").GetProperty("only")[0].GetString());
        Assert.Empty(deepseekHandler.Requests);
        Assert.Equal(OpenRouterProvider, result.Engine);
        Assert.Equal("summary text", result.Content);
        Assert.Equal(["https://a.test/x", "https://b.test/y"], result.Sources.Select(source => source.Url));
        Assert.Equal("about a", result.Sources[0].Snippet);
        Assert.Contains("billed to that OpenRouter key", result.Limitations);
    }

    [Fact]
    public async Task DeepSeekRoute_SearchUsesProviderApiKeyAndEndpoint()
    {
        var ctx = new Context();
        var handler = new RecordingHandler("""
            {"content":[
              {"type":"text","text":"found","citations":[{"url":"https://a.test/x","cited_text":"excerpt for A"}]},
              {"type":"web_search_tool_result","content":[
                {"type":"web_search_result","url":"https://a.test/x","title":"A"},
                {"type":"web_search_result","url":"https://b.test/y","title":"B"}
              ]}
            ]}
            """);
        var llm = new LlmRuntime(ctx);
        llm.RegisterAdapter([DeepSeekProvider], new ConnectionAdapter(
            DeepSeekProvider,
            Connection(ProviderTypes.DeepSeek, "https://api.deepseek.com/anthropic", "sk-ds-key", LlmCredentialScheme.ApiKey)));
        var web = WebWith(ctx, handler);
        var accountHandler = new RecordingHandler("{}");
        web.RegisterSearchProvider(new DeepSeekSearchProvider(
            () => new DeepSeekSearchProviderOptions { ApiKey = "sk-ds-account", BaseUrl = "https://api.deepseek.com/anthropic/v1" },
            new HttpClient(accountHandler)));

        var route = new WebSearchRoute(DeepSeekProvider, DeepSeekModel);
        var result = await web.Search(new WebSearchRequest("q", Route: route), TestContext.Current.CancellationToken);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://api.deepseek.com/anthropic/v1/messages", sent.Uri.AbsoluteUri);
        Assert.Equal("sk-ds-key", sent.Headers["x-api-key"]);
        Assert.False(sent.Headers.ContainsKey("x-dsh-auth-token"));
        var body = JsonDocument.Parse(sent.Body).RootElement;
        Assert.Equal(DeepSeekModel, body.GetProperty("model").GetString());
        Assert.Equal("web_search_20250305", body.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.Empty(accountHandler.Requests);
        Assert.Equal(DeepSeekProvider, result.Engine);
        Assert.Equal(["https://a.test/x", "https://b.test/y"], result.Sources.Select(source => source.Url));
        Assert.Contains("billed to that provider", result.Limitations);
    }

    [Fact]
    public async Task DeepSeekSearchEngine_IsNamedOnlyAndNeverTheDefault()
    {
        var ctx = new Context();
        var web = new WebRuntime(ctx);
        var handler = new RecordingHandler("{}");
        web.RegisterSearchProvider(new DeepSeekSearchProvider(
            () => new DeepSeekSearchProviderOptions { ApiKey = "sk-ds-account", BaseUrl = "https://api.deepseek.com/anthropic/v1" },
            new HttpClient(handler)));

        var error = await Assert.ThrowsAsync<WebError>(() => web.Search(
            new WebSearchRequest("q"), TestContext.Current.CancellationToken));

        Assert.Equal(WebErrorCodes.ProviderUnavailable, error.Code);
        Assert.Empty(handler.Requests);
        Assert.DoesNotContain(DeepSeekSearchProvider.ProviderId, error.Message);
    }

    [Fact]
    public async Task DeepSeekSearchEngine_StillRunsWhenNamedExplicitly()
    {
        var ctx = new Context();
        var handler = new RecordingHandler("""
            {"content":[
              {"type":"text","text":"found"},
              {"type":"web_search_tool_result","content":[
                {"type":"web_search_result","url":"https://a.test/x","title":"A"}
              ]}
            ]}
            """);
        var web = new WebRuntime(ctx);
        web.RegisterSearchProvider(new DeepSeekSearchProvider(
            () => new DeepSeekSearchProviderOptions { ApiKey = "sk-ds-account", BaseUrl = "https://api.deepseek.com/anthropic/v1" },
            new HttpClient(handler)));

        var result = await web.Search(
            new WebSearchRequest("q", Engine: DeepSeekSearchProvider.ProviderId),
            TestContext.Current.CancellationToken);

        Assert.Equal("https://api.deepseek.com/anthropic/v1/messages", Assert.Single(handler.Requests).Uri.AbsoluteUri);
        Assert.Equal(DeepSeekSearchProvider.ProviderId, result.Engine);
        Assert.Equal("https://a.test/x", Assert.Single(result.Sources).Url);
    }

    [Fact]
    public async Task RouteProviderWithoutServerSearch_DoesNotFallBackToDeepSeekAccount()
    {
        var ctx = new Context();
        var llm = new LlmRuntime(ctx);
        llm.RegisterAdapter(["deepseek-ly"], new ConnectionAdapter(
            "deepseek-ly",
            Connection(ProviderTypes.OpenAiCompatible, "https://newapi.example.test/v1", "sk-ly-key")));
        var web = new WebRuntime(ctx);
        var deepseekHandler = new RecordingHandler("{}");
        web.RegisterSearchProvider(new DeepSeekSearchProvider(
            () => new DeepSeekSearchProviderOptions { ApiKey = "sk-ds-account", BaseUrl = "https://api.deepseek.com/anthropic/v1" },
            new HttpClient(deepseekHandler)));

        var error = await Assert.ThrowsAsync<WebError>(() => web.Search(
            new WebSearchRequest("q", Route: new WebSearchRoute("deepseek-ly", "deepseek-v4.1-flash-1017")),
            TestContext.Current.CancellationToken));

        Assert.Equal(WebErrorCodes.ProviderUnavailable, error.Code);
        Assert.Empty(deepseekHandler.Requests);
    }

    [Fact]
    public async Task ToolCall_FollowsSessionHeaderProviderAndListsItInPrompt()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var prompt = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        llm.RegisterAdapter([OpenRouterProvider], new ConnectionAdapter(
            OpenRouterProvider,
            Connection(ProviderTypes.OpenAiCompatible, "https://openrouter.ai/api/v1", "sk-or-test")));
        var handler = new RecordingHandler("""
            {"output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer","annotations":[
              {"type":"url_citation","url":"https://a.test/x","title":"A","content":"about a"}
            ]}]}]}
            """);
        _ = WebWith(ctx, handler);
        using var toolWeb = ToolWeb.Apply(ctx, new ToolWebConfig());
        var handle = await agents.Create(
            new CreateAgentOptions(SessionId.Create("web-search-route"), null, new AgentOptions(OpenRouterProvider, OpenRouterModel)),
            TestContext.Current.CancellationToken);
        using var release = handle.Dispose;
        var agent = handle.Agent;
        agent.Session.Append(new RequestHeaderPayload(
            RequestHeader.Canonicalize(new EpochHeader(new LlmCallConfig(OpenRouterProvider, OpenRouterModel))),
            RequestHeaderReasons.Change,
            true));

        var execution = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = WebSearchTool.ToolName,
            Arguments = JsonDocument.Parse("""{"queries":["roslyn"]}""").RootElement,
            Agent = agent,
            Signal = TestContext.Current.CancellationToken,
        });

        var success = Assert.IsType<ToolExecutionResult.Success>(execution);
        Assert.Equal(OpenRouterProvider, success.Value.GetProperty("engine").GetString());
        Assert.Equal("https://openrouter.ai/api/v1/responses", Assert.Single(handler.Requests).Uri.AbsoluteUri);
        var section = Assert.Single((await prompt.Assemble(new AssembleContext { Agent = agent })).Sections,
            candidate => candidate.Name == "tool:web_search").Text;
        Assert.Contains($"- {OpenRouterProvider}: the current model provider's own web search", section);
    }
}
