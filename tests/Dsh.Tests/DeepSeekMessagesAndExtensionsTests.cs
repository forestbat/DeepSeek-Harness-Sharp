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

    private static string RenderPlainText(TranscriptRenderer renderer)
        => string.Join('\n', Enumerable.Range(0, renderer.LineCount).Select(index => new string(renderer.LineSpan(index))));

    private sealed class StubMessagesServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Func<HttpContext, Task<IReadOnlyList<string>>> _handler;

        private StubMessagesServer(Func<HttpContext, Task<IReadOnlyList<string>>> handler)
        {
            _handler = handler;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _app = builder.Build();
            _app.Run(Serve);
        }

        public static async Task<StubMessagesServer> StartAsync(Func<HttpContext, Task<IReadOnlyList<string>>> handler)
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

        private async Task Serve(HttpContext context)
        {
            var lines = await _handler(context);
            context.Response.ContentType = "text/event-stream";
            foreach (var line in lines)
            {
                await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
