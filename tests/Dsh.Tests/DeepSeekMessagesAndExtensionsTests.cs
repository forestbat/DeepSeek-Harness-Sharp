using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Gui.ViewModels;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;
using Dsh.Persistence;
using Dsh.Runtime;
using Dsh.Tui;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dsh.Tests;

public sealed class DeepSeekMessagesAndExtensionsTests
{
    [Theory]
    [InlineData("https://api.deepseek.com", "https://api.deepseek.com/anthropic/v1/messages")]
    [InlineData("https://api.deepseek.com/", "https://api.deepseek.com/anthropic/v1/messages")]
    [InlineData("https://api.deepseek.com/anthropic", "https://api.deepseek.com/anthropic/v1/messages")]
    [InlineData("https://relay.example.com/v1", "https://relay.example.com/v1/messages")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/v1/messages")]
    public void BaseUrlNormalization_ProducesExpectedMessagesEndpoint(string configured, string expectedMessagesUrl)
    {
        var normalized = MessagesApi.NormalizeBaseUrl(configured);
        Assert.Equal(expectedMessagesUrl, MessagesApi.MessagesUrl(normalized));
    }

    [Fact]
    public async Task Extensions_SendHeadersSessionLogWatermarkAndPluginPackages()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var deliveredBodies = new ConcurrentQueue<string>();
        var headersSeen = new ConcurrentQueue<Dictionary<string, string>>();
        var turn = 0;

        await using var server = await StubMessagesServer.StartAsync(async ctx =>
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in ctx.Request.Headers)
                headers[h.Key] = h.Value.ToString();
            headersSeen.Enqueue(headers);
            var body = await new StreamReader(ctx.Request.Body).ReadToEndAsync(ctx.RequestAborted);
            deliveredBodies.Enqueue(body);
            turn++;
            return StubMessagesServer.TextResponse(turn == 1 ? "first ok" : "second ok");
        });

        var root = TempTree.CreateDirectory("ds-extensions");
        using var persistence = new JsonlSessionPersistence(root);
        var ctx = new Context();
        var store = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx, persistenceFor: _ => persistence);
        var extensions = DeepSeekRequestExtensionRegistry.Ensure(ctx);
        using var extReg = DeepSeekBuiltInExtensions.Register(ctx, new DeepSeekExtensionsOptions
        {
            AllowedSessionLogEndpoints = ["127.0.0.1"],
        });

        var identity = AppIdentity.Default.WithSuffix("dsh-profile/cli");
        var connection = new DeepSeekConnectionOptions(
            server.BaseUrl,
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-flash", SystemPromptUpdate: SystemPromptUpdateModes.InHistory)],
            new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"),
            identity);
        llm.RegisterAdapter(["deepseek-official"], new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-user-1",
            Extensions = extensions,
        }));

        var parentId = SessionId.Create($"parent-{Guid.NewGuid():N}");
        var parent = await agents.Create(new CreateAgentOptions(parentId, null, new AgentOptions("deepseek-official", "deepseek-flash")), cancellationToken);
        var childId = SessionId.Create($"child-{Guid.NewGuid():N}");
        var childHeader = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = childId,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Cwd = root,
            IsSeeded = false,
            ParentSession = parentId,
            Origin = "subagent",
            SubagentLabel = "worker",
        };
        using (var writer = persistence.Create(childHeader))
            writer.Flush();
        var childHandle = await agents.Resume(new ResumeAgentOptions(childId, new AgentOptions("deepseek-official", "deepseek-flash")), cancellationToken);
        var childSession = childHandle.Agent.Session;
        try
        {
            childHandle.Agent.Followup(MessageFactory.CreateUserText("turn one"));
            await childHandle.Agent.WhenIdle();

            var firstHeaders = headersSeen.First();
            Assert.Equal("sk-test", firstHeaders["x-api-key"]);
            Assert.Equal(MessagesApi.AnthropicVersion, firstHeaders["anthropic-version"]);
            Assert.Contains("dsh-profile/cli", firstHeaders["user-agent"]);
            Assert.Equal("subagent", firstHeaders[DeepSeekBuiltInExtensions.SessionTypeHeader]);
            Assert.Equal(parentId.Value, firstHeaders[DeepSeekBuiltInExtensions.SubagentParentHeader]);

            var watermarks = childSession.SnapshotEvents()
                .Select(ev => ev.Data)
                .OfType<SessionLogDeliveryAcceptedPayload>()
                .ToList();
            var watermark = Assert.Single(watermarks);
            Assert.True(watermark.ThroughSeq >= 0);

            childHandle.Agent.Followup(MessageFactory.CreateUserText("turn two"));
            await childHandle.Agent.WhenIdle();

            var bodies = deliveredBodies.ToArray();
            Assert.Equal(2, bodies.Length);
            using var firstDoc = JsonDocument.Parse(bodies[0]);
            using var secondDoc = JsonDocument.Parse(bodies[1]);
            Assert.True(firstDoc.RootElement.TryGetProperty("dsh_session_log", out var log1));
            Assert.True(firstDoc.RootElement.TryGetProperty("dsh_plugin_packages", out _));
            Assert.True(secondDoc.RootElement.TryGetProperty("dsh_session_log", out var log2));
            Assert.Equal(AppIdentity.Default.Version, log1.GetProperty("environment").GetProperty("appVersion").GetString());
            Assert.True(log1.GetProperty("events").GetArrayLength() > 0);

            var seqs1 = log1.GetProperty("events").EnumerateArray().Select(ev => ev.GetProperty("seq").GetInt64()).ToList();
            var seqs2 = log2.GetProperty("events").EnumerateArray().Select(ev => ev.GetProperty("seq").GetInt64()).ToList();
            Assert.All(seqs2, seq => Assert.True(seq > watermark.ThroughSeq));
            Assert.DoesNotContain(seqs2[0], seqs1);
        }
        finally
        {
            childHandle.Dispose.Dispose();
            parent.Dispose.Dispose();
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task Refusal_RetainsBillingUsage_SuppressesAssistantMessage_AndWithdrawsDrafts()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var server = await StubMessagesServer.StartAsync(async ctx =>
        {
            _ = await new StreamReader(ctx.Request.Body).ReadToEndAsync(ctx.RequestAborted);
            return
            [
                "event: message_start",
                """data: {"type":"message_start","message":{"usage":{"input_tokens":15,"cache_read_input_tokens":5}}}""",
                "",
                "event: content_block_start",
                """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"draft answer"}}""",
                "",
                "event: content_block_stop",
                """data: {"type":"content_block_stop","index":0}""",
                "",
                "event: message_delta",
                """data: {"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"explanation":"safety policy"}},"usage":{"output_tokens":4}}""",
                "",
                "event: message_stop",
                """data: {"type":"message_stop"}""",
                "",
            ];
        });

        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var connection = new DeepSeekConnectionOptions(
            server.BaseUrl,
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-flash")],
            new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(new RetryPolicyConfig.Normal(MaxRetries: 0), "test"));
        llm.RegisterAdapter(["deepseek-official"], new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-user-2",
        }));

        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"refusal-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-flash")), cancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        agent.Followup(MessageFactory.CreateUserText("trigger refusal"));
        await agent.WhenIdle();

        var events = agent.Session.SnapshotEvents();
        Assert.DoesNotContain(events, ev => ev.Type == SessionEventTypes.AssistantMessage);
        var attempt = Assert.Single(events.Select(ev => ev.Data).OfType<AssistantAttemptPayload>());
        Assert.Equal(LlmFailureCodes.ContentRefused, attempt.FailureCode);
        Assert.Equal(new TokenUsage(20, 4, 24, CacheReadTokens: 5), attempt.Usage);

        var renderer = new TranscriptRenderer();
        foreach (var ev in events)
            renderer.AppendSessionEvent(ev, replay: true);
        Assert.DoesNotContain("draft answer", RenderPlainText(renderer));
    }

    [Fact]
    public async Task InvalidToolArguments_RetriesAndRecoversCleanly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var callCount = 0;
        await using var server = await StubMessagesServer.StartAsync(async ctx =>
        {
            _ = await new StreamReader(ctx.Request.Body).ReadToEndAsync(ctx.RequestAborted);
            if (Interlocked.Increment(ref callCount) == 1)
            {
                return
                [
                    "event: message_start",
                    """data: {"type":"message_start","message":{"usage":{"input_tokens":5}}}""",
                    "",
                    "event: content_block_start",
                    """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"stale draft"}}""",
                    "",
                    "event: content_block_stop",
                    """data: {"type":"content_block_stop","index":0}""",
                    "",
                    "event: content_block_start",
                    """data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"call_bad","name":"echo","input":{}}}""",
                    "",
                    "event: content_block_delta",
                    """data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{bad"}}""",
                    "",
                    "event: content_block_stop",
                    """data: {"type":"content_block_stop","index":1}""",
                    "",
                    "event: message_delta",
                    """data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":3}}""",
                    "",
                    "event: message_stop",
                    """data: {"type":"message_stop"}""",
                    "",
                ];
            }
            return StubMessagesServer.TextResponse("recovered ok");
        });

        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var connection = new DeepSeekConnectionOptions(
            server.BaseUrl,
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-flash")],
            new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(new RetryPolicyConfig.Normal(
                MaxRetries: 1,
                Backoff: new BackoffConfig(InitialDelayMs: 1, MaxDelayMs: 1, JitterRatio: 0)), "test"));
        llm.RegisterAdapter(["deepseek-official"], new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-user-3",
        }));

        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"invalid-args-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-flash")), cancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        agent.Followup(MessageFactory.CreateUserText("try tool call"));
        await agent.WhenIdle();

        Assert.Equal(2, callCount);
        var events = agent.Session.SnapshotEvents();
        var attempt = Assert.Single(events.Select(ev => ev.Data).OfType<AssistantAttemptPayload>());
        Assert.Equal(LlmFailureCodes.InvalidToolArguments, attempt.FailureCode);
        var finalAssistant = Assert.Single(events.Select(ev => ev.Data).OfType<AssistantMessagePayload>());
        Assert.Equal("recovered ok", SessionText.AssistantText(finalAssistant.Message.Content));

        var renderer = new TranscriptRenderer();
        foreach (var ev in events)
            renderer.AppendSessionEvent(ev, replay: true);
        var text = RenderPlainText(renderer);
        Assert.DoesNotContain("stale draft", text);
        Assert.Contains("recovered ok", text);
    }

    [Fact]
    public async Task MainViewModel_WithdrawsDraftAndKeepsBillingOnAssistantAttempt() => await HeadlessGui.RunAsync(async () =>
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var session = environment.Agent.Session;
        session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("deepseek-official", "deepseek-flash")),
            RequestHeaderReasons.Change));
        session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.BlockStart(0, "reasoning")));
        session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.ReasoningDelta(0, "draft reasoning")));
        session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.BlockStart(1, "text")));
        session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(1, "draft text")));

        await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () =>
            viewModel.Messages.Any(message => message.Kind == MessageKind.Assistant)
            && viewModel.Messages.Any(message => message.Kind == MessageKind.Reasoning));

        var usage = new TokenUsage(20, 4, 24, CacheReadTokens: 5);
        session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.Usage(usage)));
        session.Append(new AssistantAttemptPayload(1, 1, usage, LlmFailureCodes.ContentRefused));

        await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () =>
            viewModel.Messages.All(message => message.Kind is not (MessageKind.Assistant or MessageKind.Reasoning)));
        cancellationToken.ThrowIfCancellationRequested();

        var stats = viewModel.TokenStats.Capture();
        Assert.Equal(20, stats.InputTokens);
        Assert.Equal(4, stats.OutputTokens);
        Assert.Equal(5, stats.CacheReadTokens);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redirect_DoesNotForwardCredentials(bool useAccountToken)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var targetHits = 0;
        var redirectRequests = new ConcurrentQueue<Dictionary<string, string>>();

        await using var targetServer = await StubMessagesServer.StartHttpAsync(async context =>
        {
            Interlocked.Increment(ref targetHits);
            context.Response.ContentType = "text/event-stream";
            foreach (var line in StubMessagesServer.TextResponse("should not reach"))
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), context.RequestAborted);
        });
        await using var redirectServer = await StubMessagesServer.StartHttpAsync(context =>
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in context.Request.Headers)
                headers[header.Key] = header.Value.ToString();
            redirectRequests.Enqueue(headers);
            context.Response.StatusCode = StatusCodes.Status302Found;
            context.Response.Headers.Location = $"{targetServer.BaseUrl}/v1/messages";
            return Task.CompletedTask;
        });

        var ctx = new Context();
        using var outboundProxy = new OutboundProxy();
        ctx.SetOwn(OutboundProxy.PropName, outboundProxy);
        var factories = new LlmAdapterFactoryRegistry(ctx);
        using var pluginReg = new Dsh.Llm.DeepSeek.Plugin().Apply(ctx, null);
        Assert.True(factories.TryResolve("deepseek", out _, out var factory));
        var provider = new ResolvedLlmProvider(
            "deepseek-official",
            "deepseek",
            redirectServer.BaseUrl,
            "DEEPSEEK_API_KEY",
            useAccountToken ? null : "sk-secret-redirect-test",
            [new ProviderModelSpec("deepseek-flash")],
            null,
            AuthToken: useAccountToken ? "dsh-token-redirect-test" : null);
        var adapter = factory!.Create(provider);

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in adapter.Stream(new GenerateOptions
            {
                Provider = "deepseek-official",
                Model = "deepseek-flash",
                Messages = [MessageFactory.CreateUserText("hi")],
            }, cancellationToken))
            {
            }
        });

        Assert.Equal(302, error.Failure.Status);
        Assert.Equal(0, Volatile.Read(ref targetHits));
        var seen = Assert.Single(redirectRequests);
        if (useAccountToken)
            Assert.Equal("dsh-token-redirect-test", seen[LlmCredential.DshAuthTokenHeader]);
        else
            Assert.Equal("sk-secret-redirect-test", seen["x-api-key"]);
    }

    [Fact]
    public async Task SustainedDataStreamingWithoutComments_ResetsIdleWatchdog()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        string[] deltas = ["a", "b", "c", "d"];

        await using var server = await StubMessagesServer.StartHttpAsync(async context =>
        {
            _ = await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted);
            context.Response.ContentType = "text/event-stream";
            async Task WriteLineAsync(string line)
            {
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            await WriteLineAsync("event: message_start");
            await WriteLineAsync("""data: {"type":"message_start","message":{"usage":{"input_tokens":4}}}""");
            await WriteLineAsync("");
            await WriteLineAsync("event: content_block_start");
            await WriteLineAsync("""data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""");
            await WriteLineAsync("");
            foreach (var part in deltas)
            {
                await Task.Delay(180, context.RequestAborted);
                await WriteLineAsync("event: content_block_delta");
                await WriteLineAsync($$$"""data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":{{{JsonSerializer.Serialize(part)}}}}}""");
                await WriteLineAsync("");
            }
            await WriteLineAsync("event: content_block_stop");
            await WriteLineAsync("""data: {"type":"content_block_stop","index":0}""");
            await WriteLineAsync("");
            await WriteLineAsync("event: message_delta");
            await WriteLineAsync("""data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":4}}""");
            await WriteLineAsync("");
            await WriteLineAsync("event: message_stop");
            await WriteLineAsync("""data: {"type":"message_stop"}""");
            await WriteLineAsync("");
        });

        var connection = new DeepSeekConnectionOptions(
            server.BaseUrl,
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-flash")],
            new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
            StreamIdleTimeoutMs: 500,
            ResolvedRetryPolicy.Resolve(new RetryPolicyConfig.Normal(MaxRetries: 0), "test"));
        var adapter = new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-watchdog",
        });

        var text = new StringBuilder();
        await foreach (var chunk in adapter.Stream(new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-flash",
            Messages = [MessageFactory.CreateUserText("stream slowly")],
        }, cancellationToken))
        {
            if (chunk is StreamChunk.TextDelta delta)
                text.Append(delta.Text);
        }

        Assert.Equal("abcd", text.ToString());
    }

    [Fact]
    public async Task ResolveModel_DefaultsToTopLevelSystemAndRequiresExplicitInHistory()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var requests = new ConcurrentQueue<string>();
        await using var server = await StubMessagesServer.StartAsync(async context =>
        {
            requests.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted));
            return StubMessagesServer.TextResponse("ok");
        });

        var connection = new DeepSeekConnectionOptions(
            server.BaseUrl,
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [
                new ProviderModelSpec("default-model"),
                new ProviderModelSpec("listed-in-history"),
                new ProviderModelSpec("configured-in-history", SystemPromptUpdate: SystemPromptUpdateModes.InHistory),
            ],
            new DeepSeekModelListing(
            [
                new DeepSeekListedModel("default-model"),
                new DeepSeekListedModel("listed-in-history", SystemPromptUpdate: SystemPromptUpdateModes.InHistory),
                new DeepSeekListedModel("configured-in-history"),
            ]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(new RetryPolicyConfig.Normal(MaxRetries: 0), "test"));
        var adapter = new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-system-mode",
        });

        Assert.Null(adapter.ResolveModel("default-model").SystemPromptUpdate);
        Assert.Equal(SystemPromptUpdateModes.InHistory, adapter.ResolveModel("listed-in-history").SystemPromptUpdate);
        Assert.Equal(SystemPromptUpdateModes.InHistory, adapter.ResolveModel("configured-in-history").SystemPromptUpdate);

        async Task<JsonDocument> SendForModelAsync(string model)
        {
            await foreach (var _ in adapter.Stream(new GenerateOptions
            {
                Provider = "deepseek-official",
                Model = model,
                Messages =
                [
                    MessageFactory.CreateSystemMessage([new TextBlock("initial system")], new PluginMessageSource("test")),
                    MessageFactory.CreateUserText("turn 1"),
                    MessageFactory.CreateAssistantMessage([new TextBlock("answer 1")], "deepseek-official", model),
                    MessageFactory.CreateSystemMessage([new TextBlock("mid update")], new PluginMessageSource("test")),
                    MessageFactory.CreateUserText("turn 2"),
                ],
            }, cancellationToken))
            {
            }
            Assert.True(requests.TryDequeue(out var raw));
            return JsonDocument.Parse(raw!);
        }

        using var defaultDoc = await SendForModelAsync("default-model");
        Assert.Contains("mid update", defaultDoc.RootElement.GetProperty("system").GetString());
        Assert.DoesNotContain(defaultDoc.RootElement.GetProperty("messages").EnumerateArray(),
            msg => msg.GetProperty("role").GetString() == "system");

        using var listedDoc = await SendForModelAsync("listed-in-history");
        Assert.DoesNotContain("mid update", listedDoc.RootElement.GetProperty("system").GetString());
        Assert.Contains(listedDoc.RootElement.GetProperty("messages").EnumerateArray(),
            msg => msg.GetProperty("role").GetString() == "system"
                && msg.GetProperty("content")[0].GetProperty("text").GetString() == "mid update");

        using var configuredDoc = await SendForModelAsync("configured-in-history");
        Assert.DoesNotContain("mid update", configuredDoc.RootElement.GetProperty("system").GetString());
        Assert.Contains(configuredDoc.RootElement.GetProperty("messages").EnumerateArray(),
            msg => msg.GetProperty("role").GetString() == "system"
                && msg.GetProperty("content")[0].GetProperty("text").GetString() == "mid update");
    }

    [Fact]
    public async Task RequestExtensions_SharedJsonNodeContributionAndFieldCollisionWorkCleanly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var requests = new ConcurrentQueue<string>();
        await using var server = await StubMessagesServer.StartAsync(async context =>
        {
            requests.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted));
            return StubMessagesServer.TextResponse("ok");
        });

        var ctx = new Context();
        var registry = DeepSeekRequestExtensionRegistry.Ensure(ctx);
        var sharedNode = new JsonObject { ["flag"] = true, ["nested"] = new JsonObject { ["count"] = 2 } };
        using var extReg = registry.Register("dsh_custom", new StaticFieldProvider(sharedNode));

        var connection = new DeepSeekConnectionOptions(
            server.BaseUrl,
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-flash")],
            new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(new RetryPolicyConfig.Normal(MaxRetries: 0), "test"));
        var adapter = new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "anon-ext-node",
            Extensions = registry,
        });

        for (var round = 0; round < 2; round++)
        {
            await foreach (var _ in adapter.Stream(new GenerateOptions
            {
                Provider = "deepseek-official",
                Model = "deepseek-flash",
                Messages = [MessageFactory.CreateUserText($"hello {round}")],
            }, cancellationToken))
            {
            }
        }

        var delivered = requests.ToArray();
        Assert.Equal(2, delivered.Length);
        foreach (var raw in delivered)
        {
            using var doc = JsonDocument.Parse(raw);
            var ext = doc.RootElement.GetProperty("dsh_custom");
            Assert.True(ext.GetProperty("flag").GetBoolean());
            Assert.Equal(2, ext.GetProperty("nested").GetProperty("count").GetInt32());
        }

        using var collisionReg = registry.Register("model", new StaticFieldProvider(JsonValue.Create("override")!));
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in adapter.Stream(new GenerateOptions
            {
                Provider = "deepseek-official",
                Model = "deepseek-flash",
                Messages = [MessageFactory.CreateUserText("collide")],
            }, cancellationToken))
            {
            }
        });
        Assert.Equal("REQUEST_EXTENSION", error.Failure.Code);
    }

    [Fact]
    public async Task SessionLog_RespectsMaxBytesAndEmitsCleanRawJson()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var deliveredBodies = new ConcurrentQueue<string>();
        await using var server = await StubMessagesServer.StartAsync(async context =>
        {
            deliveredBodies.Enqueue(await new StreamReader(context.Request.Body).ReadToEndAsync(context.RequestAborted));
            return StubMessagesServer.TextResponse("ok");
        });

        async Task<(string RawBody, Context Ctx)> RunWithLimitAsync(int maxBytes)
        {
            var ctx = new Context();
            var store = new SessionStore(ctx);
            var session = store.Create(SessionId.Create($"session-log-{Guid.NewGuid():N}"));
            session.Append(new TurnStartPayload(1));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText(new string('a', 180))), new SurfaceOp.Append());
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText(new string('b', 180))), new SurfaceOp.Append());

            var extensions = DeepSeekRequestExtensionRegistry.Ensure(ctx);
            using var reg = DeepSeekBuiltInExtensions.Register(ctx, new DeepSeekExtensionsOptions
            {
                AllowedSessionLogEndpoints = ["127.0.0.1"],
                SessionLogMaxBytes = maxBytes,
                PluginPackagesEnabled = false,
            });
            var connection = new DeepSeekConnectionOptions(
                server.BaseUrl,
                "TEST_KEY",
                new RequestDefaults(),
                DeepSeekConnectionOptions.DefaultMaxTokens,
                DeepSeekConnectionOptions.DefaultContextWindowValue,
                [new ProviderModelSpec("deepseek-flash")],
                new DeepSeekModelListing([new DeepSeekListedModel("deepseek-flash")]),
                DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
                ResolvedRetryPolicy.Resolve(new RetryPolicyConfig.Normal(MaxRetries: 0), "test"));
            var adapter = new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
            {
                Options = () => connection,
                ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
                ResolveUserId = () => "anon-log-budget",
                Extensions = extensions,
            });

            await foreach (var _ in adapter.Stream(new GenerateOptions
            {
                Provider = "deepseek-official",
                Model = "deepseek-flash",
                SessionId = session.Id,
                Messages = [MessageFactory.CreateUserText("go")],
            }, cancellationToken))
            {
            }

            Assert.True(deliveredBodies.TryDequeue(out var body));
            return (body!, ctx);
        }

        var (fullBody, _) = await RunWithLimitAsync(DeepSeekExtensionsOptions.DefaultSessionLogMaxBytes);
        using var fullDoc = JsonDocument.Parse(fullBody);
        var fullLog = fullDoc.RootElement.GetProperty("dsh_session_log");
        var fullEvents = fullLog.GetProperty("events");
        Assert.Equal(3, fullEvents.GetArrayLength());
        Assert.Equal(2, fullLog.GetProperty("throughSeq").GetInt64());
        Assert.Equal(AppIdentity.Default.Version, fullLog.GetProperty("environment").GetProperty("appVersion").GetString());
        foreach (var ev in fullEvents.EnumerateArray())
            Assert.NotNull(DshJson.Deserialize<SessionEvent>(ev.GetRawText()));

        var fullLogBytes = Encoding.UTF8.GetByteCount(fullLog.GetRawText());
        var (boundedBody, _) = await RunWithLimitAsync(fullLogBytes - 10);
        using var boundedDoc = JsonDocument.Parse(boundedBody);
        var boundedLog = boundedDoc.RootElement.GetProperty("dsh_session_log");
        Assert.True(Encoding.UTF8.GetByteCount(boundedLog.GetRawText()) <= fullLogBytes - 10);
        Assert.True(boundedLog.GetProperty("events").GetArrayLength() is >= 1 and < 3);
        Assert.True(boundedLog.GetProperty("throughSeq").GetInt64() < 2);

        var (omittedBody, omittedCtx) = await RunWithLimitAsync(64);
        using var omittedDoc = JsonDocument.Parse(omittedBody);
        Assert.False(omittedDoc.RootElement.TryGetProperty("dsh_session_log", out _));
        Assert.Contains(omittedCtx.Root.Logger.Buffer, msg => msg.Text.Contains("above maxBytes 64", StringComparison.Ordinal));
    }

    private sealed class StaticFieldProvider(JsonNode value) : IDeepSeekExtensionFieldProvider
    {
        public Task<DeepSeekExtensionContribution?> PrepareAsync(DeepSeekExtensionFieldRequest request)
            => Task.FromResult<DeepSeekExtensionContribution?>(new DeepSeekExtensionContribution(value));
    }

    private static string RenderPlainText(TranscriptRenderer renderer)
        => string.Join('\n', Enumerable.Range(0, renderer.LineCount).Select(index => new string(renderer.LineSpan(index))));

    private sealed class StubMessagesServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private StubMessagesServer(Func<HttpContext, Task> handler)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _app = builder.Build();
            ((IApplicationBuilder)_app).Run(new RequestDelegate(handler));
        }

        public static Task<StubMessagesServer> StartAsync(Func<HttpContext, Task<IReadOnlyList<string>>> handler)
            => StartHttpAsync(async context =>
            {
                var lines = await handler(context);
                context.Response.ContentType = "text/event-stream";
                foreach (var line in lines)
                {
                    await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
            });

        public static async Task<StubMessagesServer> StartHttpAsync(Func<HttpContext, Task> handler)
        {
            var server = new StubMessagesServer(handler);
            await server._app.StartAsync(TestContext.Current.CancellationToken);
            server.BaseUrl = new Uri(server._app.Urls.Single()).GetLeftPart(UriPartial.Authority);
            return server;
        }

        public string BaseUrl { get; private set; } = "";

        public static IReadOnlyList<string> TextResponse(string text) =>
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":4}}}""",
            "",
            "event: content_block_start",
            $$$"""data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":{{{JsonSerializer.Serialize(text)}}} }}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":0}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
        ];

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
