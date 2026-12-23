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
            Assert.Equal(0, restored.BlockReads);
            Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
            var update = Assert.Single(history.Updates);
            Assert.Equal(devAdd.Id, update.MessageId);
            Assert.Equal("beta", Assert.Single(update.Additions).Name);

            // Incremental appends after windowed restore continue from adopted ToolHistory without prefix scans.
            var toolC = Schema("gamma");
            var h3 = restored.Append(new RequestHeaderPayload(
                new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB, toolC]),
                RequestHeaderReasons.Change));
            var devAddC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
            restored.Append(new DeveloperMessagePayload(2, 1, devAddC, HeaderSeq: h3.Seq), new SurfaceOp.Append());
            var updatedHistory = restored.ToolHistory();
            Assert.Equal(["alpha"], [.. updatedHistory.Tools.Select(t => t.Name)]);
            Assert.Equal(2, updatedHistory.Updates.Count);
            Assert.Equal("gamma", Assert.Single(updatedHistory.Updates[1].Additions).Name);
            Assert.Equal(0, restored.BlockReads);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void Session_WindowedLegacyCheckpoint_BatchReadsPrefixWithoutThrowingOnMissingPages()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var id = SessionId.Create("tool-history-legacy-window");
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 1,
            IsSeeded = false,
        };
        var e0 = new SessionEvent
        {
            Seq = 0,
            Time = 1,
            Type = SessionEventTypes.RequestHeader,
            Data = new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial),
        };
        var e1 = new SessionEvent
        {
            Seq = 1,
            Time = 2,
            Type = SessionEventTypes.UserMessage,
            Data = new UserMessagePayload(MessageFactory.CreateUserText("u1")),
        };
        var e2 = new SessionEvent
        {
            Seq = 2,
            Time = 3,
            Type = SessionEventTypes.RequestHeader,
            Data = new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]), RequestHeaderReasons.Change),
        };
        var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var e3 = new SessionEvent
        {
            Seq = 3,
            Time = 4,
            Type = SessionEventTypes.DeveloperMessage,
            Data = new DeveloperMessagePayload(1, 1, devAdd, HeaderSeq: 2),
        };
        var e4 = new SessionEvent
        {
            Seq = 4,
            Time = 5,
            Type = SessionEventTypes.TurnEnd,
            Data = new TurnEndPayload(1, new TurnEndReason.Completed()),
        };

        var pageReads = 0;
        var legacyAdopted = new SurfaceFoldSnapshot([1L, 3L], 5, 5, 0, e2.Data is RequestHeaderPayload hp ? hp.Header : null);
        var window = new SessionWindow(4, 5, [e4], fromSeq =>
        {
            pageReads += 1;
            return fromSeq switch
            {
                0 => [e0, e1],
                2 => [e2, e3],
                _ => [],
            };
        });
        var restored = Session.FromWindow(id, window, header, 0, legacyAdopted, sealSeed: false);

        var history = restored.ToolHistory();
        Assert.Equal(2, pageReads);
        Assert.Equal(2, restored.BlockReads);
        Assert.Equal(2, restored.BlockDistinct);
        Assert.True(history.IsComplete);
        Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
        Assert.Equal("beta", Assert.Single(Assert.Single(history.Updates).Additions).Name);

        // Unreadable prefix pages must return IsComplete = false without poisoning _toolHistorySynced, allowing retry once readable.
        var failPrefix = true;
        var brokenWindow = new SessionWindow(
            4,
            5,
            [e4],
            fromSeq =>
            {
                if (failPrefix)
                    throw new IOException("corrupt prefix page");
                return fromSeq switch
                {
                    0 => [e0, e1],
                    2 => [e2, e3],
                    _ => [],
                };
            });
        var brokenRestored = Session.FromWindow(
            id,
            brokenWindow,
            header,
            0,
            new SurfaceFoldSnapshot([1L, 3L], 5, 5, 0),
            sealSeed: false);
        var incomplete = brokenRestored.ToolHistory();
        Assert.False(incomplete.IsComplete);
        Assert.Empty(incomplete.Updates);
        Assert.Null(brokenRestored.FoldSnapshot()?.ToolHistory);

        failPrefix = false;
        var recovered = brokenRestored.ToolHistory();
        Assert.True(recovered.IsComplete);
        Assert.Equal(["alpha"], [.. recovered.Tools.Select(t => t.Name)]);
        Assert.Equal("beta", Assert.Single(Assert.Single(recovered.Updates).Additions).Name);
    }

    [Fact]
    public void ToolUpdates_Project_HandlesNoOpFastPath_AndCompactionEvictionSafely()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var toolC = Schema("gamma");
        IReadOnlyList<ToolSchema> allImmediate = [toolA, toolB, toolC];
        IReadOnlyList<Message> plainMessages = [MessageFactory.CreateUserText("hello")];
        var emptyHistory = new ToolHistory([toolA, toolB, toolC], []);

        var fast = ToolUpdates.Project(plainMessages, allImmediate, ToolUpdateModes.InHistory, emptyHistory);
        Assert.Same(plainMessages, fast.Messages);
        Assert.Same(allImmediate, fast.Tools);

        // Evicted addition developer message must promote beta to immediate baseline instead of leaving orphan defer_loading.
        var devB = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var devC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        IReadOnlyList<Message> compactedMessages =
        [
            MessageFactory.CreateUserText("compacted summary"),
            MessageFactory.CreateUserText("turn 2"),
            devC,
        ];
        var history = new ToolHistory(
            [toolA],
            [
                new ToolHistoryUpdate(devB.Id, [toolB], []),
                new ToolHistoryUpdate(devC.Id, [toolC], []),
            ]);

        var projected = ToolUpdates.Project(compactedMessages, allImmediate, ToolUpdateModes.InHistory, history);
        Assert.DoesNotContain(projected.Messages, m => m.Id == devB.Id);
        Assert.Contains(projected.Messages, m => m.Id == devC.Id);
        Assert.Null(projected.Tools!.Single(t => t.Name == "alpha").DeferLoading);
        Assert.Null(projected.Tools!.Single(t => t.Name == "beta").DeferLoading);
        Assert.True(projected.Tools!.Single(t => t.Name == "gamma").DeferLoading);
    }

    [Fact]
    public void ToolHistory_CachesSnapshots_CompactsAdditionOnlyView_AndResetsOnNewSeries()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var toolC = Schema("gamma");
        var session = Session.Create(SessionId.Create("tool-history-cache"));

        session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]),
            RequestHeaderReasons.Initial));
        Assert.Same(session.ToolHistory(), session.ToolHistory());
        Assert.Same(session.ToolHistory(additionOnly: true), session.ToolHistory(additionOnly: true));

        var h2 = session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]),
            RequestHeaderReasons.Change));
        session.Append(new DeveloperMessagePayload(1, 1, MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]), HeaderSeq: h2.Seq), new SurfaceOp.Append());

        session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]),
            RequestHeaderReasons.Change));
        session.Append(new DeveloperMessagePayload(1, 2, MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("beta")])), new SurfaceOp.Append());

        var h4 = session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolC]),
            RequestHeaderReasons.Change));
        var devAddC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        session.Append(new DeveloperMessagePayload(1, 3, devAddC, HeaderSeq: h4.Seq), new SurfaceOp.Append());

        var full = session.ToolHistory();
        Assert.Equal(3, full.Updates.Count);
        var additionOnly = session.ToolHistory(additionOnly: true);
        Assert.Same(additionOnly, session.ToolHistory(additionOnly: true));
        Assert.Equal(["alpha"], [.. additionOnly.Tools.Select(t => t.Name)]);
        Assert.Equal(devAddC.Id, Assert.Single(additionOnly.Updates).MessageId);

        // Series boundary resets accumulated series updates cleanly.
        session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m2"), Tools: [toolC]),
            RequestHeaderReasons.Change,
            StartsSeries: true));
        var reset = session.ToolHistory();
        Assert.Equal(["gamma"], [.. reset.Tools.Select(t => t.Name)]);
        Assert.Empty(reset.Updates);
    }

    [Fact]
    public async Task AgentLoop_SkipsToolHistoryOnUnsupportedRoute_AndRejectsNonDeveloperToolChangesOnWire()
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
        using var reg = llm.RegisterAdapter(["plain"], new RecordingUnsupportedAdapter(requests));
        using var regTool = tools.Register(new ToolDefinition
        {
            Name = "alpha",
            Description = "Tool alpha",
            Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            Output = new ToolOutputDefinition(new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, (_, _) => [new TextBlock("ok")]),
            Execute = (_, _) => Task.FromResult<object?>(new { ok = true }),
        });

        var handle = await agents.Create(
            new CreateAgentOptions(SessionId.Create("agent-no-tool-update"), null, new AgentOptions("plain", "plain-model")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        agent.Followup(MessageFactory.CreateUserText("turn 1"));
        await agent.WhenIdle();
        var currentHeader = agent.Session.RequestHeader()!;
        agent.Session.Append(new RequestHeaderPayload(
            currentHeader with { Config = currentHeader.Config with { Model = "plain-model-2" } },
            RequestHeaderReasons.Change));
        agent.Followup(MessageFactory.CreateUserText("turn 2"));
        await agent.WhenIdle();

        Assert.Equal(2, requests.Count);
        Assert.All(requests, req => Assert.Null(req.ToolHistory));
        Assert.DoesNotContain(agent.Session.ResidentEvents(), ev => ev.Type == SessionEventTypes.DeveloperMessage);

        var invalidUser = MessageFactory.CreateUserMessage([new ToolAdditionBlock("alpha")]);
        Assert.Throws<LlmException>(() => WireSerialize.SerializeRequest(
            new GenerateOptions { Provider = "deepseek", Model = "m", Messages = [invalidUser] },
            new RequestDefaults()));
    }

    [Fact]
    public void Session_LaggingCheckpointBehindResidentWindow_BackfillsOnlyGapEvents()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var toolC = Schema("gamma");
        var id = SessionId.Create("tool-history-gap-backfill");
        var source = Session.Create(id);
        var h1 = source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial));
        source.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 1")), new SurfaceOp.Append());
        var h2 = source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]), RequestHeaderReasons.Change));
        var devB = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        source.Append(new DeveloperMessagePayload(1, 1, devB, HeaderSeq: h2.Seq), new SurfaceOp.Append());
        source.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        Assert.True(source.FoldToEnd());
        var laggingCheckpoint = source.FoldSnapshot()!;
        Assert.NotNull(laggingCheckpoint.ToolHistory);

        // Append more tool updates after the checkpoint so a gap opens before the next resident window frame.
        var h3 = source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB, toolC]), RequestHeaderReasons.Change));
        var devC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        source.Append(new DeveloperMessagePayload(2, 1, devC, HeaderSeq: h3.Seq), new SurfaceOp.Append());
        source.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 2")), new SurfaceOp.Append());
        source.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));

        var events = source.SnapshotEvents().ToList();
        var residentFrom = h3.Seq + 3;
        Assert.True(laggingCheckpoint.TotalEvents < residentFrom);
        var readSeqs = new List<long>();
        var window = new SessionWindow(
            residentFrom,
            events.Count,
            events.Skip((int)residentFrom).ToList(),
            seq =>
            {
                readSeqs.Add(seq);
                return seq < laggingCheckpoint.TotalEvents
                    ? events.Take((int)laggingCheckpoint.TotalEvents).ToList()
                    : events.Skip((int)laggingCheckpoint.TotalEvents).Take((int)(residentFrom - laggingCheckpoint.TotalEvents)).ToList();
            });

        var restored = Session.FromWindow(id, window, source.Header, 0, laggingCheckpoint, sealSeed: false);
        var history = restored.ToolHistory();
        Assert.True(history.IsComplete);
        Assert.All(readSeqs, seq => Assert.True(seq >= laggingCheckpoint.TotalEvents));
        Assert.Equal(1, restored.BlockReads);
        Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
        Assert.Equal(2, history.Updates.Count);
        Assert.Equal(devB.Id, history.Updates[0].MessageId);
        Assert.Equal(devC.Id, history.Updates[1].MessageId);
    }

    [Fact]
    public async Task Session_ConcurrentAppendAndFoldSnapshot_StayConsistent()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var session = Session.Create(SessionId.Create("tool-history-concurrency"));
        session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial));
        Assert.True(session.FoldToEnd());

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var writer = Task.Run(() =>
        {
            for (var i = 1; i <= 40; i++)
            {
                var h = session.Append(new RequestHeaderPayload(
                    new EpochHeader(new LlmCallConfig("p", "m"), Tools: i % 2 == 0 ? [toolA] : [toolA, toolB]),
                    RequestHeaderReasons.Change));
                var dev = MessageFactory.CreateDeveloperMessage(
                    [i % 2 == 0 ? new ToolRemovalBlock("beta") : new ToolAdditionBlock("beta")]);
                session.Append(new DeveloperMessagePayload(i, 1, dev, HeaderSeq: h.Seq), new SurfaceOp.Append());
                session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn-{i}")), new SurfaceOp.Append());
            }
        }, cts.Token);

        var reader = Task.Run(() =>
        {
            while (!writer.IsCompleted)
            {
                if (session.FoldSnapshot() is { } snapshot && snapshot.ToolHistory is not null)
                    Assert.True(snapshot.ToolHistoryLastSeq < snapshot.TotalEvents);
            }
        }, cts.Token);

        await Task.WhenAll(writer, reader);
        var finalSnapshot = session.FoldSnapshot();
        Assert.NotNull(finalSnapshot?.ToolHistory);
        Assert.True(finalSnapshot!.ToolHistoryLastSeq < finalSnapshot.TotalEvents);
    }

    [Fact]
    public void ToolUpdates_Project_MatchesDeserializedSchemasInFastPath_AndHandlesEvictedRemovals()
    {
        var liveA = Schema("alpha");
        var liveB = Schema("beta");
        var restoredHistory = DshJson.Deserialize<ToolHistory>(DshJson.Serialize(new ToolHistory([liveA, liveB], [])))!;
        Assert.NotSame(liveA.Parameters, restoredHistory.Tools[0].Parameters);

        IReadOnlyList<Message> plainMessages = [MessageFactory.CreateUserText("hi")];
        IReadOnlyList<ToolSchema> liveTools = [liveA, liveB];
        var fast = ToolUpdates.Project(plainMessages, liveTools, ToolUpdateModes.InHistory, restoredHistory);
        Assert.Same(plainMessages, fast.Messages);
        Assert.Same(liveTools, fast.Tools);

        var evictedDev = MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("beta")]);
        var liveDev = MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("gamma")]);
        var historyWithRemovals = new ToolHistory(
            [Schema("alpha"), Schema("beta"), Schema("gamma")],
            [
                new ToolHistoryUpdate(evictedDev.Id, [], ["beta"]),
                new ToolHistoryUpdate(liveDev.Id, [], ["gamma"]),
            ]);
        var projected = ToolUpdates.Project(
            [MessageFactory.CreateUserText("summary"), liveDev],
            [Schema("alpha")],
            ToolUpdateModes.InHistory,
            historyWithRemovals);
        Assert.Equal(["alpha", "gamma"], [.. projected.Tools!.Select(t => t.Name)]);
        Assert.Contains(projected.Messages, m => m.Id == liveDev.Id);
    }

    [Fact]
    public void SessionRestore_WindowedJsonlOpen_PreservesToolHistoryInCheckpoint()
    {
        var root = TempTree.CreateDirectory("tool-history-jsonl");
        try
        {
            var toolA = Schema("alpha");
            var toolB = Schema("beta");
            var id = SessionId.Create("tool-history-jsonl");
            var source = Session.Create(id);
            source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial));
            source.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 1")), new SurfaceOp.Append());
            var h2 = source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]), RequestHeaderReasons.Change));
            var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
            source.Append(new DeveloperMessagePayload(1, 1, devAdd, HeaderSeq: h2.Seq), new SurfaceOp.Append());
            source.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            Assert.True(source.FoldToEnd());

            var batch = new JsonlWriteBatch(MaxEvents: 2, Interval: TimeSpan.FromMilliseconds(1)) { MaxPlaintextBytes = 1024 };
            using (var writer = new JsonlSessionPersistence(root, writeBatch: batch, warn: _ => { }))
            {
                using (var handle = writer.Create(source.Header))
                {
                    handle.Append(source.SnapshotEvents());
                    handle.Flush();
                }
                writer.SaveSurfaceFold(id, source.FoldSnapshot()!);
            }

            using var reader = new JsonlSessionPersistence(root, warn: _ => { });
            using var readHandle = reader.Open(id, SessionAccess.Read);
            var window = reader.TryOpenWindow(id);
            Assert.NotNull(window);
            Assert.True(window.Value.ResidentFrom > h2.Seq);

            var restored = SessionRestore.Restore(id, reader, readHandle);
            var history = restored.ToolHistory();
            Assert.Equal(0, restored.BlockReads);
            Assert.True(history.IsComplete);
            Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
            Assert.Equal(devAdd.Id, Assert.Single(history.Updates).MessageId);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task AgentLoop_StartsSeriesWithToolChange_ResetsSeriesWithoutDuplicateDelta()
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
            new CreateAgentOptions(SessionId.Create("agent-series-reset"), null, new AgentOptions("deepseek", "m-in-history")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        agent.Followup(MessageFactory.CreateUserText("turn 1"));
        await agent.WhenIdle();

        // Replace the non-system turn nodes (simulating compaction) while also adding a new tool before turn 2.
        var nodes = agent.Session.TakeSurfaceSnapshot().Nodes;
        Assert.True(nodes.Count >= 2);
        agent.Session.Append(
            new UserMessagePayload(MessageFactory.CreateUserText("compacted summary")),
            new SurfaceOp.Replace(nodes[1], nodes[^1]),
            [.. nodes.Skip(1)]);
        using var secondTool = RegisterSimpleTool("second_tool");
        agent.Followup(MessageFactory.CreateUserText("turn 2"));
        await agent.WhenIdle();

        Assert.Equal(2, requests.Count);
        Assert.DoesNotContain(agent.Session.ResidentEvents(), ev => ev.Type == SessionEventTypes.DeveloperMessage);
        Assert.Equal(["first_tool", "second_tool"], [.. requests[1].ToolHistory!.Tools.Select(t => t.Name)]);
        Assert.Empty(requests[1].ToolHistory!.Updates);
    }

    [Fact]
    public void SessionRestore_WindowedCheckpoint_CombinesWithResumedAndSeriesHeaders()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var toolC = Schema("gamma");
        var id = SessionId.Create("tool-history-resumed-series");
        var devB = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var checkpoint = new SurfaceFoldSnapshot(
            [1L, 3L],
            10,
            4,
            0,
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]),
            null,
            new ToolHistory([toolA], [new ToolHistoryUpdate(devB.Id, [toolB])]),
            3);
        var window = new SessionWindow(4, 4, [], _ => []);
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 1,
            IsSeeded = false,
        };
        var restored = Session.FromWindow(id, window, header, 0, checkpoint, sealSeed: false);

        var resumeHeader = restored.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB, toolC]),
            RequestHeaderReasons.Resume,
            StartsSeries: false));
        var devC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        restored.Append(new DeveloperMessagePayload(2, 1, devC, HeaderSeq: resumeHeader.Seq), new SurfaceOp.Append());

        var afterResume = restored.ToolHistory();
        Assert.Equal(["alpha"], [.. afterResume.Tools.Select(t => t.Name)]);
        Assert.Equal([devB.Id, devC.Id], [.. afterResume.Updates.Select(u => u.MessageId)]);

        restored.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolC]),
            RequestHeaderReasons.Series));
        var afterSeries = restored.ToolHistory();
        Assert.Equal(["gamma"], [.. afterSeries.Tools.Select(t => t.Name)]);
        Assert.Empty(afterSeries.Updates);
    }

    [Fact]
    public async Task DeepSeekAdapter_OnlyAttachesToolChangesBetaForNonChatEnabledModels()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta", deferLoading: true);
        var dev = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var history = new ToolHistory([toolA], [new ToolHistoryUpdate(dev.Id, [Schema("beta")])]);
        var sentBetas = new List<string?>();
        var inspectHandler = new CaptureHandler((request, ct) =>
        {
            sentBetas.Add(request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(',', values) : null);
            return Task.FromResult(OkSseResponse());
        });

        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid/anthropic",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("deepseek-chat", ToolUpdate: ToolUpdateModes.InHistory)],
            new DeepSeekModelListing(
            [
                new DeepSeekListedModel("deepseek-chat", ToolUpdate: ToolUpdateModes.InHistory),
                new DeepSeekListedModel("deepseek-flash"),
            ]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"));
        var adapter = new DeepSeekAdapter("deepseek", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("test-key", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "test-user",
            HttpClient = new HttpClient(inspectHandler),
        });

        foreach (var model in new[] { "deepseek-chat", "unconfigured-model", "deepseek-flash" })
        {
            var options = new GenerateOptions
            {
                Provider = "deepseek",
                Model = model,
                Messages = [MessageFactory.CreateUserText("hi"), dev],
                Tools = [toolB],
                ToolHistory = history,
            };
            await foreach (var _ in adapter.Stream(options, TestContext.Current.CancellationToken))
            {
            }
        }

        Assert.Equal(3, sentBetas.Count);
        Assert.Null(sentBetas[0]);
        Assert.Null(sentBetas[1]);
        Assert.Contains(MessagesApi.ToolChangesBeta, sentBetas[2]!, StringComparison.Ordinal);
    }

    private sealed class RecordingUnsupportedAdapter(List<GenerateOptions> requests) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo => new("plain", "Plain");
        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");
        public override LlmResolvedModelInfo ResolveModel(string model)
            => new("plain", model, model, InputModalities: ["text"]);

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
            string.Join('\n',
            [
                "event: message_start",
                """data: {"type":"message_start","message":{"usage":{"input_tokens":1,"output_tokens":0}}}""",
                "",
                "event: content_block_start",
                """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"ok"}}""",
                "",
                "event: content_block_stop",
                """data: {"type":"content_block_stop","index":0}""",
                "",
                "event: message_delta",
                """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
                "",
                "event: message_stop",
                """data: {"type":"message_stop"}""",
                "",
                "",
            ]),
            Encoding.UTF8,
            "text/event-stream"),
    };
}
