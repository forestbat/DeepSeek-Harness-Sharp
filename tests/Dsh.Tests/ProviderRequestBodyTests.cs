using System.Net;
using System.Text;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Llm;
using Dsh.Llm.Anthropic;
using Dsh.Llm.DeepSeek;
using Dsh.Llm.OpenAi;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tests;

/** provider options.requestBody: settings 读写、JSON 深合并, 以及三种适配器把它写进请求体。 */
public sealed class ProviderRequestBodyTests
{
    private const string Settings = """
        providers:
          openrouter:
            type: openai-compatible
            options:
              baseUrl: https://openrouter.ai/api/v1
              apiKey: sk-test
              requestBody:
                provider:
                  only: [deepseek]
                  allow_fallbacks: false
                  max_price:
                    prompt: 0.5
                    completion: 1.5
        """;

    [Fact]
    public void Settings_RoundTrip_RequestBody()
    {
        var home = Path.Combine(Path.GetTempPath(), "dsh-request-body", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.yaml"), Settings);
            var harnessHome = new HarnessHome(home);
            var loaded = HarnessSettings.Load(harnessHome);

            var overrides = RequestBodyOverrides.ToJsonObject(
                loaded.Providers["openrouter"].Options!.RequestBody);
            Assert.Equal("""{"provider":{"only":["deepseek"],"allow_fallbacks":false,"max_price":{"prompt":0.5,"completion":1.5}}}""",
                overrides!.ToJsonString());

            loaded.Save(harnessHome);
            var saved = File.ReadAllText(harnessHome.SettingsFile);
            Assert.Contains("requestBody:", saved);
            Assert.Equal(overrides.ToJsonString(),
                RequestBodyOverrides.ToJsonObject(HarnessSettings.Load(harnessHome).Providers["openrouter"].Options!.RequestBody)!.ToJsonString());
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    [Fact]
    public async Task OpenAiCompatibleAdapter_Merges_RequestBody_Into_Chat_Request()
    {
        var overrides = RequestBodyOverrides.ToJsonObject(LoadOverrides());
        var handler = new CapturingHandler();
        var adapter = new OpenAiCompatibleAdapter(
            "openrouter",
            "https://openrouter.ai/api/v1",
            "sk-test",
            metadataSource: new NoReasoningSource(),
            requestBody: overrides,
            httpMessageHandler: handler);

        await CaptureAsync(adapter, handler);

        using var document = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("openrouter-model", document.RootElement.GetProperty("model").GetString());
        var provider = document.RootElement.GetProperty("provider");
        Assert.Equal("deepseek", provider.GetProperty("only")[0].GetString());
        Assert.False(provider.GetProperty("allow_fallbacks").GetBoolean());
        Assert.Equal(0.5, provider.GetProperty("max_price").GetProperty("prompt").GetDouble());
    }

    [Fact]
    public async Task AnthropicAdapter_Merges_RequestBody_Into_Request()
    {
        var handler = new CapturingHandler();
        var adapter = new AnthropicAdapter(
            "relay",
            "https://example.invalid",
            "sk-test",
            ["claude-opus-5"],
            new HttpClient(handler),
            requestBody: RequestBodyOverrides.ToJsonObject(LoadOverrides()));

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in adapter.Stream(
                new GenerateOptions
                {
                    Provider = "relay",
                    Model = "claude-opus-5",
                    Messages = [MessageFactory.CreateUserText("hi")],
                },
                CancellationToken.None))
            {
            }
        });

        using var document = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("claude-opus-5", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("deepseek", document.RootElement.GetProperty("provider").GetProperty("only")[0].GetString());
    }

    [Fact]
    public async Task DeepSeekAdapter_Merges_RequestBody_Into_Request()
    {
        var handler = new CapturingHandler();
        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-flash")],
            new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"),
            RequestBody: RequestBodyOverrides.ToJsonObject(LoadOverrides()));
        var adapter = new DeepSeekAdapter("relay", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-user",
            HttpClient = new HttpClient(handler),
        });

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in adapter.Stream(
                new GenerateOptions
                {
                    Provider = "relay",
                    Model = "deepseek-flash",
                    Messages = [MessageFactory.CreateUserText("hi")],
                },
                CancellationToken.None))
            {
            }
        });

        using var document = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("deepseek-flash", document.RootElement.GetProperty("model").GetString());
        Assert.Equal("deepseek", document.RootElement.GetProperty("provider").GetProperty("only")[0].GetString());
    }

    /** 客户端发给远端的 provider 规格必须带上 requestBody 与模型限制, 否则宿主会话适配器会丢掉它们。 */
    [Fact]
    public void LocalModelProfile_Spec_CarriesRequestBodyAndModelRestrictions()
    {
        var home = Path.Combine(Path.GetTempPath(), "dsh-request-body-profile", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.yaml"), """
                providers:
                  openrouter:
                    type: openai-compatible
                    options:
                      baseUrl: https://openrouter.ai/api/v1
                      apiKey: sk-test
                      requestBody:
                        provider:
                          only: [stepfun]
                          allow_fallbacks: false
                    models:
                      openrouter-model:
                        name: OpenRouter Model
                        context_window: 12345
                    models_only: true
                """);

            var profile = LocalModelProfile.For(new HarnessHome(home), "openrouter/openrouter-model", null);

            Assert.NotNull(profile.Provider);
            var requestBody = profile.Provider.RequestBody;
            Assert.NotNull(requestBody);
            Assert.Equal("stepfun", requestBody.Value.GetProperty("provider").GetProperty("only")[0].GetString());
            Assert.False(requestBody.Value.GetProperty("provider").GetProperty("allow_fallbacks").GetBoolean());
            Assert.True(profile.Provider.ModelsOnly);
            var model = Assert.Single(profile.Provider.Models!);
            Assert.Equal("openrouter-model", model.Id);
            Assert.Equal(12345, model.ContextWindow);
        }
        finally
        {
            Directory.Delete(home, true);
        }
    }

    /** 新字段走真实的主机协议 JSON 源生成上下文, 确保客户端→宿主线缆上不丢。 */
    [Fact]
    public void HostProtocol_RoundTrips_ProviderSpecRequestBodyAndModels()
    {
        var spec = new RemoteProviderSpec(
            "openrouter-stepfun",
            "openai-compatible",
            "https://openrouter.ai/api/v1",
            "sk-test",
            RequestBody: JsonSerializer.SerializeToElement(new
            {
                provider = new { only = new[] { "stepfun" }, allow_fallbacks = false },
            }),
            ModelsOnly: true,
            Models: [new RemoteProviderModel("deepseek/deepseek-v4.1-flash-1214", ContextWindow: 256000)]);
        var request = new RemoteSessionCreateRequest("/tmp", new RemoteModelRoute("openrouter-stepfun", "deepseek/deepseek-v4.1-flash-1214"), spec);

        var json = JsonSerializer.Serialize(request, HostProtocolJsonContext.Default.RemoteSessionCreateRequest);
        var roundTrip = JsonSerializer.Deserialize(json, HostProtocolJsonContext.Default.RemoteSessionCreateRequest)!;

        Assert.Equal("stepfun", roundTrip.Provider!.RequestBody!.Value.GetProperty("provider").GetProperty("only")[0].GetString());
        Assert.True(roundTrip.Provider.ModelsOnly);
        Assert.Equal(256000, Assert.Single(roundTrip.Provider.Models!).ContextWindow);
    }

    private static Dictionary<string, object?> LoadOverrides()
        => new()
        {
            ["provider"] = new Dictionary<string, object?>
            {
                ["only"] = new List<object?> { "deepseek" },
                ["allow_fallbacks"] = false,
                ["max_price"] = new Dictionary<string, object?>
                {
                    ["prompt"] = 0.5,
                    ["completion"] = 1.5,
                },
            },
        };

    private static async Task CaptureAsync(OpenAiCompatibleAdapter adapter, CapturingHandler handler)
    {
        try
        {
            await foreach (var _ in adapter.Stream(
                new GenerateOptions
                {
                    Provider = "openrouter",
                    Model = "openrouter-model",
                    Messages = [MessageFactory.CreateUserText("ping")],
                },
                CancellationToken.None))
            {
            }
        }
        catch (LlmException)
        {
            if (handler.LastBody is null)
                throw;
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private const string ChatSse = """
            data: {"id":"c1","object":"chat.completion.chunk","created":0,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"}}]}

            data: {"id":"c1","object":"chat.completion.chunk","created":0,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

            data: [DONE]

            """;

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Method == HttpMethod.Post && LastBody is not null)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{ChatSse}\n", Encoding.UTF8, "text/event-stream"),
                };
            }
            throw new HttpRequestException("captured");
        }
    }

    private sealed class NoReasoningSource : IModelReasoningSource
    {
        public LlmModelReasoningInfo? ReasoningFor(string model) => null;
    }
}
