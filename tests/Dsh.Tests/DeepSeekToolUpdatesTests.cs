using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Message = Dsh.Llm.Message;

namespace Dsh.Tests;

public sealed class DeepSeekToolUpdatesTests
{
    private static ToolSchema Schema(string name, string description = "tool desc", bool? deferLoading = null)
        => new(name, description, new JsonObject { ["type"] = "object" }, deferLoading);

    [Fact]
    public void ToolUpdates_Project_StripsDeveloperMessagesAndDeferLoadingOnUnsupportedRoute()
    {
        var toolA = Schema("alpha", deferLoading: true);
        var dev = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("alpha")]);
        IReadOnlyList<Message> messages = [MessageFactory.CreateUserText("hi"), dev];
        var history = new ToolHistory([], [new ToolHistoryUpdate(dev.Id, [toolA])]);

        var projected = ToolUpdates.Project(messages, [toolA], toolUpdate: null, history);

        Assert.Single(projected.Messages);
        Assert.Equal(MessageRole.User, projected.Messages[0].Role);
        Assert.NotNull(projected.Tools);
        Assert.Null(Assert.Single(projected.Tools!).DeferLoading);
    }

    [Fact]
    public void ToolUpdates_Project_SupportsAdditionOnlyAndInHistoryModes()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var addB = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var removeB = MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("beta")]);
        var reAddB = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);

        IReadOnlyList<Message> messages =
        [
            MessageFactory.CreateUserText("u1"),
            addB,
            MessageFactory.CreateUserText("u2"),
            removeB,
            MessageFactory.CreateUserText("u3"),
            reAddB,
        ];
        var history = new ToolHistory(
            [toolA],
            [
                new ToolHistoryUpdate(addB.Id, [toolB]),
                new ToolHistoryUpdate(removeB.Id, []),
                new ToolHistoryUpdate(reAddB.Id, [toolB]),
            ]);

        var inHistory = ToolUpdates.Project(messages, [toolA, toolB], ToolUpdateModes.InHistory, history);
        Assert.Equal(6, inHistory.Messages.Count);
        Assert.Equal(2, inHistory.Tools!.Count);
        Assert.Null(inHistory.Tools[0].DeferLoading);
        Assert.True(inHistory.Tools[1].DeferLoading);

        // In addition-only mode, removal forces a rebase so only surviving tools remain active and prior updates vanish.
        var additionOnly = ToolUpdates.Project(messages, [toolA, toolB], ToolUpdateModes.AdditionOnly, history);
        Assert.Equal(4, additionOnly.Messages.Count);
        Assert.Contains(additionOnly.Messages, message => message.Id == reAddB.Id);
        Assert.DoesNotContain(additionOnly.Messages, message => message.Id == addB.Id);
        Assert.DoesNotContain(additionOnly.Messages, message => message.Id == removeB.Id);
        Assert.True(additionOnly.Tools!.Single(tool => tool.Name == "beta").DeferLoading);
    }

    [Fact]
    public void Session_ValidatesDeveloperMessagesAndFoldsToolHistory()
    {
        var session = Session.Create(SessionId.Create("tool-history-fold"));
        var toolA = Schema("alpha");
        var toolB = Schema("beta");

        var h1 = session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]),
            RequestHeaderReasons.Initial));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("step 1")), new SurfaceOp.Append());

        // Reject tool-addition in user/message and developer role mismatch
        Assert.Throws<InvalidOperationException>(() => session.Append(
            new UserMessagePayload(MessageFactory.CreateUserMessage([new ToolAdditionBlock("beta")])),
            new SurfaceOp.Append()));
        Assert.Throws<InvalidOperationException>(() => session.Append(
            new DeveloperMessagePayload(1, 1, MessageFactory.CreateUserText("wrong role")),
            new SurfaceOp.Append()));
        Assert.Throws<InvalidOperationException>(() => session.Append(
            new DeveloperMessagePayload(1, 1, MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]), HeaderSeq: h1.Seq),
            new SurfaceOp.Append()));

        var h2 = session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]),
            RequestHeaderReasons.Change));
        var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        session.Append(new DeveloperMessagePayload(1, 2, devAdd, HeaderSeq: h2.Seq), new SurfaceOp.Append());

        var snapshot = session.ToolHistory();
        Assert.Equal(["alpha"], [.. snapshot.Tools.Select(tool => tool.Name)]);
        var update = Assert.Single(snapshot.Updates);
        Assert.Equal(devAdd.Id, update.MessageId);
        Assert.Equal("beta", Assert.Single(update.Additions).Name);
    }

    [Fact]
    public async Task DeepSeek_WireAndAdapter_EmitToolChangeBlocksAndBetaHeader()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta", deferLoading: true);
        var dev = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta"), new ToolRemovalBlock("alpha")]);
        var history = new ToolHistory(
            [toolA],
            [new ToolHistoryUpdate(dev.Id, [Schema("beta")])]);

        var sentBodies = new List<string>();
        var sentBetas = new List<string?>();
        var handler = new CaptureHandler(async (request, ct) =>
        {
            sentBetas.Add(request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(',', values) : null);
            sentBodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return OkSseResponse();
        });

        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid/anthropic",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("custom-in-history", ToolUpdate: ToolUpdateModes.InHistory)],
            new DeepSeekModelListing(
            [
                new DeepSeekListedModel("deepseek-flash"),
                new DeepSeekListedModel("custom-in-history", ToolUpdate: ToolUpdateModes.InHistory),
            ]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"));
        var adapter = new DeepSeekAdapter("deepseek", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("test-key", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "test-user",
            HttpClient = new HttpClient(handler),
        });

        Assert.Equal(ToolUpdateModes.AdditionOnly, adapter.ResolveModel("deepseek-flash").ToolUpdate);
        Assert.Equal(ToolUpdateModes.InHistory, adapter.ResolveModel("custom-in-history").ToolUpdate);

        var ctx = new Context();
        var llm = new LlmRuntime(ctx);
        using var reg = llm.RegisterAdapter(["deepseek"], adapter);

        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "custom-in-history",
            Messages = [MessageFactory.CreateUserText("hi"), dev],
            Tools = [toolB],
            ToolHistory = history,
        };
        await foreach (var _ in llm.Stream(options).WithCancellation(TestContext.Current.CancellationToken))
        {
        }

        var beta = Assert.Single(sentBetas);
        Assert.Contains(MessagesApi.ToolChangesBeta, beta, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(Assert.Single(sentBodies));
        var wireTools = doc.RootElement.GetProperty("tools");
        Assert.Equal(2, wireTools.GetArrayLength());
        Assert.True(wireTools[1].GetProperty("defer_loading").GetBoolean());

        var wireMessages = doc.RootElement.GetProperty("messages");
        Assert.Equal(2, wireMessages.GetArrayLength());
        Assert.Equal("system", wireMessages[1].GetProperty("role").GetString());
        var sysContent = wireMessages[1].GetProperty("content");
        Assert.Equal("tool_addition", sysContent[0].GetProperty("type").GetString());
        Assert.Equal("beta", sysContent[0].GetProperty("tool").GetProperty("name").GetString());
        Assert.Equal("tool_removal", sysContent[1].GetProperty("type").GetString());
        Assert.Equal("alpha", sysContent[1].GetProperty("tool").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AgentLoop_LogsDeveloperToolDeltaEventsWhenToolsChangeMidConversation()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SessionProjectionRegistry(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var llm = new LlmRuntime(ctx);

        var requests = new List<GenerateOptions>();
        using var reg = llm.RegisterAdapter(["deepseek"], new RecordingInHistoryAdapter(requests));

        IDisposable RegisterSimpleTool(string name) => tools.Register(new ToolDefinition
        {
            Name = name,
            Description = $"Tool {name}",
            Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Output = new ToolOutputDefinition(new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, (_, _) => [new TextBlock("ok")]),
            Execute = (_, _) => Task.FromResult<object?>(new { ok = true }),
        });

        using var firstTool = RegisterSimpleTool("first_tool");
        var handle = await agents.Create(
            new CreateAgentOptions(SessionId.Create("agent-tool-delta"), null, new AgentOptions("deepseek", "m-in-history")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("turn 1"));
        await agent.WhenIdle();

        using var secondTool = RegisterSimpleTool("second_tool");
        agent.Followup(MessageFactory.CreateUserText("turn 2"));
        await agent.WhenIdle();

        Assert.Equal(2, requests.Count);
        Assert.Contains(agent.Session.ResidentEvents(), ev =>
            ev.Type == SessionEventTypes.DeveloperMessage
            && ev.Data is DeveloperMessagePayload { HeaderSeq: not null } dev
            && dev.Message.Content.OfType<ToolAdditionBlock>().Any(b => b.ToolName == "second_tool"));

        // Second request receives projected deferred second_tool and developer addition message
        Assert.Contains(requests[1].Messages, msg =>
            msg.Role == MessageRole.Developer
            && msg.Content.OfType<ToolAdditionBlock>().Any(b => b.ToolName == "second_tool"));
        var secondSchema = Assert.Single(requests[1].Tools!, schema => schema.Name == "second_tool");
        Assert.True(secondSchema.DeferLoading);
    }

    [Fact]
    public void SessionRestore_WindowedDatabaseOpen_PreservesHeaderAndToolHistoryAcrossFrameBoundary()
    {
        var root = TempTree.CreateDirectory("tool-history-window");
        try
        {
            var toolA = Schema("alpha");
            var toolB = Schema("beta");
            var id = SessionId.Create("tool-history-windowed");
            var source = Session.Create(id);
            source.Append(new RequestHeaderPayload(
                new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]),
                RequestHeaderReasons.Initial));
            source.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 1")), new SurfaceOp.Append());
            var h2 = source.Append(new RequestHeaderPayload(
                new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]),
                RequestHeaderReasons.Change));
            var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
            source.Append(new DeveloperMessagePayload(1, 2, devAdd, HeaderSeq: h2.Seq), new SurfaceOp.Append());
            source.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            Assert.True(source.FoldToEnd());

            var batch = new DatabaseWriteBatch(MaxEvents: 2, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1));
            using (var writer = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"), writeBatch: batch, warn: _ => { }))
            {
                using (var handle = writer.Create(source.Header))
                {
                    handle.Append(source.SnapshotEvents());
                    handle.Flush();
                }
                writer.SaveSurfaceFold(id, source.FoldSnapshot()!);
            }

            using var reader = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"), warn: _ => { });
            using var readHandle = reader.Open(id, SessionAccess.Read);
            var window = reader.TryOpenWindow(id);
            Assert.NotNull(window);
            Assert.True(window.Value.ResidentFrom > h2.Seq);

            var restored = SessionRestore.Restore(id, reader, readHandle);
            var history = restored.ToolHistory();
            Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
            var update = Assert.Single(history.Updates);
            Assert.Equal(devAdd.Id, update.MessageId);
            Assert.Equal("beta", Assert.Single(update.Additions).Name);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private sealed class RecordingInHistoryAdapter(List<GenerateOptions> requests) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo => new("deepseek", "DeepSeek");
        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");
        public override LlmResolvedModelInfo ResolveModel(string model)
            => new("deepseek", model, model, InputModalities: ["text"], ToolUpdate: ToolUpdateModes.InHistory, SystemPromptUpdate: SystemPromptUpdateModes.InHistory);

        public override async IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            requests.Add(options);
            await Task.Yield();
            yield return new StreamChunk.BlockStart(0, "text");
            yield return new StreamChunk.TextDelta(0, "ok");
            yield return new StreamChunk.BlockEnd(0, new TextBlock("ok"));
            yield return new StreamChunk.Finish(new FinishReason.Stop());
        }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }

    private static HttpResponseMessage OkSseResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":1,"output_tokens":0}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"ok"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}

            event: message_stop
            data: {"type":"message_stop"}

            """,
            Encoding.UTF8,
            "text/event-stream"),
    };
}
