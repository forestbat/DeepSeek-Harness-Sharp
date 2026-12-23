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

    private static SessionHeader TestSessionHeader(SessionId id) => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = id,
        CreatedAt = 1,
        IsSeeded = false,
    };

    private static SessionEvent HeaderEvent(long seq, IReadOnlyList<ToolSchema> tools, string reason = RequestHeaderReasons.Change)
        => new()
        {
            Seq = seq,
            Time = seq + 1,
            Type = SessionEventTypes.RequestHeader,
            Data = new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: tools), reason),
        };

    private static SessionEvent DevEvent(long seq, Message devMessage, long headerSeq)
        => new()
        {
            Seq = seq,
            Time = seq + 1,
            Type = SessionEventTypes.DeveloperMessage,
            Data = new DeveloperMessagePayload(1, 1, devMessage, HeaderSeq: headerSeq),
        };

    private static (Session Source, long ChangeHeaderSeq, Message DevAdd) CreateTwoToolSession(SessionId id)
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var source = Session.Create(id);
        source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial));
        source.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 1")), new SurfaceOp.Append());
        var h2 = source.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]), RequestHeaderReasons.Change));
        var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        source.Append(new DeveloperMessagePayload(1, 2, devAdd, HeaderSeq: h2.Seq), new SurfaceOp.Append());
        source.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        Assert.True(source.FoldToEnd());
        return (source, h2.Seq, devAdd);
    }

    private static (ToolRuntime Tools, AgentRegistry Agents) CreateAgentHarness(LlmAdapter adapter)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SessionProjectionRegistry(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = new LlmRuntime(ctx).RegisterAdapter([adapter.ProviderInfo.Id], adapter);
        return (tools, agents);
    }

    private static IDisposable RegisterSimpleTool(ToolRuntime tools, string name) => tools.Register(new ToolDefinition
    {
        Name = name,
        Description = $"Tool {name}",
        Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        Output = new ToolOutputDefinition(new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }, (_, _) => [new TextBlock("ok")]),
        Execute = (_, _) => Task.FromResult<object?>(new { ok = true }),
    });

    private static DeepSeekAdapter CreateDeepSeekAdapter(List<string?> sentBetas, List<string>? sentBodies = null)
    {
        var handler = new CaptureHandler(async (request, ct) =>
        {
            sentBetas.Add(request.Headers.TryGetValues("anthropic-beta", out var values) ? string.Join(',', values) : null);
            if (sentBodies is not null)
                sentBodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return OkSseResponse();
        });
        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid/anthropic",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [
                new ProviderModelSpec("custom-in-history", ToolUpdate: ToolUpdateModes.InHistory),
                new ProviderModelSpec("deepseek-chat", ToolUpdate: ToolUpdateModes.InHistory),
            ],
            new DeepSeekModelListing(
            [
                new DeepSeekListedModel("deepseek-chat", ToolUpdate: ToolUpdateModes.InHistory),
                new DeepSeekListedModel("deepseek-flash"),
                new DeepSeekListedModel("custom-in-history", ToolUpdate: ToolUpdateModes.InHistory),
            ]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"));
        return new DeepSeekAdapter("deepseek", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("test-key", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "test-user",
            HttpClient = new HttpClient(handler),
        });
    }

    [Fact]
    public void ToolUpdates_Project_StripsDeveloperMessagesAndDeferLoadingOnUnsupportedOrIncompleteHistory()
    {
        var toolA = Schema("alpha", deferLoading: true);
        var dev = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("alpha")]);
        IReadOnlyList<Message> messages = [MessageFactory.CreateUserText("hi"), dev];
        var complete = new ToolHistory([], [new ToolHistoryUpdate(dev.Id, [toolA])]);

        foreach (var (toolUpdate, history) in new[]
        {
            ((string?)null, (ToolHistory?)complete),
            (ToolUpdateModes.InHistory, complete with { IsComplete = false }),
        })
        {
            var projected = ToolUpdates.Project(messages, [toolA], toolUpdate, history);
            Assert.Single(projected.Messages);
            Assert.Equal(MessageRole.User, projected.Messages[0].Role);
            Assert.Null(Assert.Single(projected.Tools!).DeferLoading);
        }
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
                new ToolHistoryUpdate(addB.Id, [toolB], []),
                new ToolHistoryUpdate(removeB.Id, [], ["beta"]),
                new ToolHistoryUpdate(reAddB.Id, [toolB], []),
            ]);

        var inHistory = ToolUpdates.Project(messages, [toolA, toolB], ToolUpdateModes.InHistory, history);
        Assert.Equal(6, inHistory.Messages.Count);
        Assert.Equal(2, inHistory.Tools!.Count);
        Assert.Null(inHistory.Tools[0].DeferLoading);
        Assert.True(inHistory.Tools[1].DeferLoading);

        // In addition-only mode, removal forces a rebase so prior additions and removals vanish.
        var additionOnly = ToolUpdates.Project(messages, [toolA, toolB], ToolUpdateModes.AdditionOnly, history);
        Assert.Equal(4, additionOnly.Messages.Count);
        Assert.Contains(additionOnly.Messages, m => m.Id == reAddB.Id);
        Assert.DoesNotContain(additionOnly.Messages, m => m.Id == addB.Id || m.Id == removeB.Id);
        Assert.True(additionOnly.Tools!.Single(t => t.Name == "beta").DeferLoading);
    }

    [Fact]
    public void Session_ValidatesDeveloperMessagesAndFoldsToolHistory()
    {
        var session = Session.Create(SessionId.Create("tool-history-fold"));
        var toolA = Schema("alpha");
        var toolB = Schema("beta");

        var h1 = session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("step 1")), new SurfaceOp.Append());

        Assert.Throws<InvalidOperationException>(() => session.Append(
            new UserMessagePayload(MessageFactory.CreateUserMessage([new ToolAdditionBlock("beta")])),
            new SurfaceOp.Append()));
        Assert.Throws<InvalidOperationException>(() => session.Append(
            new DeveloperMessagePayload(1, 1, MessageFactory.CreateUserText("wrong role")),
            new SurfaceOp.Append()));
        Assert.Throws<InvalidOperationException>(() => session.Append(
            new DeveloperMessagePayload(1, 1, MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]), HeaderSeq: h1.Seq),
            new SurfaceOp.Append()));

        var h2 = session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]), RequestHeaderReasons.Change));
        var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        session.Append(new DeveloperMessagePayload(1, 2, devAdd, HeaderSeq: h2.Seq), new SurfaceOp.Append());

        var snapshot = session.ToolHistory();
        Assert.Equal(["alpha"], [.. snapshot.Tools.Select(t => t.Name)]);
        var update = Assert.Single(snapshot.Updates);
        Assert.Equal(devAdd.Id, update.MessageId);
        Assert.Equal("beta", Assert.Single(update.Additions).Name);
    }

    [Fact]
    public async Task DeepSeek_WireAndAdapter_EmitToolChangeBlocksAndBetaHeader()
    {
        var sentBetas = new List<string?>();
        var sentBodies = new List<string>();
        var adapter = CreateDeepSeekAdapter(sentBetas, sentBodies);

        Assert.Equal(ToolUpdateModes.AdditionOnly, adapter.ResolveModel("deepseek-flash").ToolUpdate);
        Assert.Equal(ToolUpdateModes.InHistory, adapter.ResolveModel("custom-in-history").ToolUpdate);

        var ctx = new Context();
        var llm = new LlmRuntime(ctx);
        using var reg = llm.RegisterAdapter(["deepseek"], adapter);

        var dev = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta"), new ToolRemovalBlock("alpha")]);
        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "custom-in-history",
            Messages = [MessageFactory.CreateUserText("hi"), dev],
            Tools = [Schema("beta", deferLoading: true)],
            ToolHistory = new ToolHistory([Schema("alpha")], [new ToolHistoryUpdate(dev.Id, [Schema("beta")], ["alpha"])]),
        };
        await foreach (var _ in llm.Stream(options).WithCancellation(TestContext.Current.CancellationToken))
        {
        }

        Assert.Contains(MessagesApi.ToolChangesBeta, Assert.Single(sentBetas)!, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(Assert.Single(sentBodies));
        var wireTools = doc.RootElement.GetProperty("tools");
        Assert.Equal(2, wireTools.GetArrayLength());
        Assert.True(wireTools[1].GetProperty("defer_loading").GetBoolean());

        var wireMessages = doc.RootElement.GetProperty("messages");
        Assert.Equal(2, wireMessages.GetArrayLength());
        var sysContent = wireMessages[1].GetProperty("content");
        Assert.Equal("tool_addition", sysContent[0].GetProperty("type").GetString());
        Assert.Equal("beta", sysContent[0].GetProperty("tool").GetProperty("name").GetString());
        Assert.Equal("tool_removal", sysContent[1].GetProperty("type").GetString());
        Assert.Equal("alpha", sysContent[1].GetProperty("tool").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AgentLoop_LogsDeveloperToolDeltaEventsWhenToolsChangeMidConversation()
    {
        var requests = new List<GenerateOptions>();
        var (tools, agents) = CreateAgentHarness(new RecordingAdapter("deepseek", ToolUpdateModes.InHistory, requests));

        using var firstTool = RegisterSimpleTool(tools, "first_tool");
        var handle = await agents.Create(
            new CreateAgentOptions(SessionId.Create("agent-tool-delta"), null, new AgentOptions("deepseek", "m-in-history")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("turn 1"));
        await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);

        using var secondTool = RegisterSimpleTool(tools, "second_tool");
        agent.Followup(MessageFactory.CreateUserText("turn 2"));
        await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Contains(agent.Session.ResidentEvents(), ev =>
            ev.Type == SessionEventTypes.DeveloperMessage
            && ev.Data is DeveloperMessagePayload { HeaderSeq: not null } dev
            && dev.Message.Content.OfType<ToolAdditionBlock>().Any(b => b.ToolName == "second_tool"));
        Assert.Contains(requests[1].Messages, msg =>
            msg.Role == MessageRole.Developer
            && msg.Content.OfType<ToolAdditionBlock>().Any(b => b.ToolName == "second_tool"));
        Assert.True(Assert.Single(requests[1].Tools!, s => s.Name == "second_tool").DeferLoading);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SessionRestore_WindowedOpen_PreservesHeaderAndToolHistoryAcrossFrameBoundary(bool useDatabase)
    {
        var root = TempTree.CreateDirectory(useDatabase ? "tool-history-db" : "tool-history-jsonl");
        try
        {
            var id = SessionId.Create(useDatabase ? "tool-history-windowed" : "tool-history-jsonl");
            var (source, changeSeq, devAdd) = CreateTwoToolSession(id);

            (ISessionPersistence Store, IDisposable Owned) CreateStore(bool write)
            {
                if (useDatabase)
                {
                    var batch = write ? new DatabaseWriteBatch(MaxEvents: 2, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1)) : null;
                    var db = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"), writeBatch: batch, warn: _ => { });
                    return (db, db);
                }
                JsonlWriteBatch? jBatch = write ? new JsonlWriteBatch(MaxEvents: 2, Interval: TimeSpan.FromMilliseconds(1)) { MaxPlaintextBytes = 1024 } : null;
                var jsonl = new JsonlSessionPersistence(root, writeBatch: jBatch, warn: _ => { });
                return (jsonl, jsonl);
            }

            using (var w = CreateStore(write: true).Owned)
            {
                var writer = (ISessionPersistence)w;
                using (var handle = writer.Create(source.Header))
                {
                    handle.Append(source.SnapshotEvents());
                    handle.Flush();
                }
                writer.SaveSurfaceFold(id, source.FoldSnapshot()!);
            }

            var (reader, rOwned) = CreateStore(write: false);
            using var _ = rOwned;
            using var readHandle = reader.Open(id, SessionAccess.Read);
            var window = reader.TryOpenWindow(id);
            Assert.NotNull(window);
            Assert.True(window.Value.ResidentFrom > changeSeq);

            var restored = SessionRestore.Restore(id, reader, readHandle);
            var history = restored.ToolHistory();
            Assert.Equal(0, restored.BlockReads);
            Assert.True(history.IsComplete);
            Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
            var update = Assert.Single(history.Updates);
            Assert.Equal(devAdd.Id, update.MessageId);
            Assert.Equal("beta", Assert.Single(update.Additions).Name);

            var toolC = Schema("gamma");
            var h3 = restored.Append(new RequestHeaderPayload(
                new EpochHeader(new LlmCallConfig("p", "m"), Tools: [Schema("alpha"), Schema("beta"), toolC]),
                RequestHeaderReasons.Change));
            restored.Append(new DeveloperMessagePayload(2, 1, MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]), HeaderSeq: h3.Seq), new SurfaceOp.Append());
            var updated = restored.ToolHistory();
            Assert.Equal(2, updated.Updates.Count);
            Assert.Equal("gamma", Assert.Single(updated.Updates[1].Additions).Name);
            Assert.Equal(0, restored.BlockReads);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void Session_WindowedLegacyCheckpoint_BatchReadsPrefixAndHandlesUnreadablePagesSafely()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var id = SessionId.Create("tool-history-legacy-window");
        var header = TestSessionHeader(id);
        var e0 = HeaderEvent(0, [toolA], RequestHeaderReasons.Initial);
        var e1 = new SessionEvent { Seq = 1, Time = 2, Type = SessionEventTypes.UserMessage, Data = new UserMessagePayload(MessageFactory.CreateUserText("u1")) };
        var e2 = HeaderEvent(2, [toolA, toolB]);
        var devAdd = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var e3 = DevEvent(3, devAdd, 2);
        var e4 = new SessionEvent { Seq = 4, Time = 5, Type = SessionEventTypes.TurnEnd, Data = new TurnEndPayload(1, new TurnEndReason.Completed()) };

        IReadOnlyList<SessionEvent> ValidReader(long seq) => seq switch { 0 => [e0, e1], 1 => [e1], 2 => [e2, e3], 3 => [e3], _ => [] };

        var pageReads = 0;
        var legacyAdopted = new SurfaceFoldSnapshot([1L, 3L], 5, 5, 0, ((RequestHeaderPayload)e2.Data!).Header);
        var restored = Session.FromWindow(id, new SessionWindow(4, 5, [e4], seq => { pageReads++; return ValidReader(seq); }), header, 0, legacyAdopted, sealSeed: false);
        var history = restored.ToolHistory();
        Assert.Equal(2, pageReads);
        Assert.Equal(2, restored.BlockReads);
        Assert.Equal(2, restored.BlockDistinct);
        Assert.True(history.IsComplete);
        Assert.Equal(["alpha"], [.. history.Tools.Select(t => t.Name)]);
        Assert.Equal("beta", Assert.Single(Assert.Single(history.Updates).Additions).Name);

        // ReadPage == null with an un-adopted gap must report IsComplete = false.
        var nullReaderSession = Session.FromWindow(id, new SessionWindow(4, 5, [e4], null), header, 0, new SurfaceFoldSnapshot([1L, 3L], 5, 5, 0), sealSeed: false);
        Assert.False(nullReaderSession.ToolHistory().IsComplete);

        // Transient IO error, empty page, and non-advancing page must keep IsComplete = false without poisoning retry.
        foreach (var mode in new[] { "throw", "empty", "non_advancing" })
        {
            var broken = true;
            var session = Session.FromWindow(
                id,
                new SessionWindow(4, 5, [e4], seq =>
                {
                    if (!broken)
                        return ValidReader(seq);
                    return mode switch
                    {
                        "throw" => throw new IOException("corrupt prefix page"),
                        "empty" => [],
                        _ => [e0],
                    };
                }),
                header,
                0,
                new SurfaceFoldSnapshot([1L, 3L], 5, 5, 0),
                sealSeed: false);
            var incomplete = session.ToolHistory();
            Assert.False(incomplete.IsComplete);
            Assert.Null(session.FoldSnapshot()?.ToolHistory);

            broken = false;
            var recovered = session.ToolHistory();
            Assert.True(recovered.IsComplete);
            Assert.Equal(["alpha"], [.. recovered.Tools.Select(t => t.Name)]);
            Assert.Equal("beta", Assert.Single(Assert.Single(recovered.Updates).Additions).Name);
        }
    }

    [Fact]
    public void ToolUpdates_Project_HandlesFastPathEvictionAndDeserializedSchemas()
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

        var restoredHistory = DshJson.Deserialize<ToolHistory>(DshJson.Serialize(emptyHistory))!;
        Assert.NotSame(toolA.Parameters, restoredHistory.Tools[0].Parameters);
        var deserializedFast = ToolUpdates.Project(plainMessages, allImmediate, ToolUpdateModes.InHistory, restoredHistory);
        Assert.Same(plainMessages, deserializedFast.Messages);
        Assert.Same(allImmediate, deserializedFast.Tools);

        // Evicted addition promotes beta to immediate baseline instead of leaving orphan defer_loading.
        var devB = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var devC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        var addHistory = new ToolHistory([toolA], [new ToolHistoryUpdate(devB.Id, [toolB], []), new ToolHistoryUpdate(devC.Id, [toolC], [])]);
        var projectedAdd = ToolUpdates.Project([MessageFactory.CreateUserText("summary"), devC], allImmediate, ToolUpdateModes.InHistory, addHistory);
        Assert.DoesNotContain(projectedAdd.Messages, m => m.Id == devB.Id);
        Assert.Contains(projectedAdd.Messages, m => m.Id == devC.Id);
        Assert.Null(projectedAdd.Tools!.Single(t => t.Name == "beta").DeferLoading);
        Assert.True(projectedAdd.Tools!.Single(t => t.Name == "gamma").DeferLoading);

        // Evicted removal keeps surviving removal active.
        var evictedRem = MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("beta")]);
        var liveRem = MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("gamma")]);
        var remHistory = new ToolHistory([toolA, toolB, toolC], [new ToolHistoryUpdate(evictedRem.Id, [], ["beta"]), new ToolHistoryUpdate(liveRem.Id, [], ["gamma"])]);
        var projectedRem = ToolUpdates.Project([MessageFactory.CreateUserText("summary"), liveRem], [toolA], ToolUpdateModes.InHistory, remHistory);
        Assert.Equal(["alpha", "gamma"], [.. projectedRem.Tools!.Select(t => t.Name)]);
        Assert.Contains(projectedRem.Messages, m => m.Id == liveRem.Id);
    }

    [Fact]
    public void ToolHistory_CachesSnapshots_CompactsAdditionOnlyView_AndResetsOnNewSeries()
    {
        var toolA = Schema("alpha");
        var toolB = Schema("beta");
        var toolC = Schema("gamma");
        var session = Session.Create(SessionId.Create("tool-history-cache"));

        session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Initial));
        Assert.Same(session.ToolHistory(), session.ToolHistory());
        Assert.Same(session.ToolHistory(additionOnly: true), session.ToolHistory(additionOnly: true));

        var h2 = session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB]), RequestHeaderReasons.Change));
        session.Append(new DeveloperMessagePayload(1, 1, MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]), HeaderSeq: h2.Seq), new SurfaceOp.Append());
        session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA]), RequestHeaderReasons.Change));
        session.Append(new DeveloperMessagePayload(1, 2, MessageFactory.CreateDeveloperMessage([new ToolRemovalBlock("beta")])), new SurfaceOp.Append());

        var h4 = session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolC]), RequestHeaderReasons.Change));
        var devAddC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        session.Append(new DeveloperMessagePayload(1, 3, devAddC, HeaderSeq: h4.Seq), new SurfaceOp.Append());

        Assert.Equal(3, session.ToolHistory().Updates.Count);
        var additionOnly = session.ToolHistory(additionOnly: true);
        Assert.Same(additionOnly, session.ToolHistory(additionOnly: true));
        Assert.Equal(["alpha"], [.. additionOnly.Tools.Select(t => t.Name)]);
        Assert.Equal(devAddC.Id, Assert.Single(additionOnly.Updates).MessageId);

        session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m2"), Tools: [toolC]), RequestHeaderReasons.Change, StartsSeries: true));
        var reset = session.ToolHistory();
        Assert.Equal(["gamma"], [.. reset.Tools.Select(t => t.Name)]);
        Assert.Empty(reset.Updates);
    }

    [Fact]
    public async Task AgentLoop_SkipsToolHistoryOnUnsupportedRoute_AndRejectsNonDeveloperToolChangesOnWire()
    {
        var requests = new List<GenerateOptions>();
        var (tools, agents) = CreateAgentHarness(new RecordingAdapter("plain", null, requests));
        using var regTool = RegisterSimpleTool(tools, "alpha");

        var handle = await agents.Create(
            new CreateAgentOptions(SessionId.Create("agent-no-tool-update"), null, new AgentOptions("plain", "plain-model")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        agent.Followup(MessageFactory.CreateUserText("turn 1"));
        await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
        var currentHeader = agent.Session.RequestHeader()!;
        agent.Session.Append(new RequestHeaderPayload(currentHeader with { Config = currentHeader.Config with { Model = "plain-model-2" } }, RequestHeaderReasons.Change));
        agent.Followup(MessageFactory.CreateUserText("turn 2"));
        await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);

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
        var id = SessionId.Create("tool-history-gap-backfill");
        var (source, changeSeq, devB) = CreateTwoToolSession(id);
        var laggingCheckpoint = source.FoldSnapshot()!;
        Assert.NotNull(laggingCheckpoint.ToolHistory);

        var h3 = source.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [Schema("alpha"), Schema("beta"), Schema("gamma")]),
            RequestHeaderReasons.Change));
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
        Assert.Equal([devB.Id, devC.Id], [.. history.Updates.Select(u => u.MessageId)]);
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
                var dev = MessageFactory.CreateDeveloperMessage([i % 2 == 0 ? new ToolRemovalBlock("beta") : new ToolAdditionBlock("beta")]);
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
    public async Task AgentLoop_StartsSeriesWithToolChange_ResetsSeriesWithoutDuplicateDelta()
    {
        var requests = new List<GenerateOptions>();
        var (tools, agents) = CreateAgentHarness(new RecordingAdapter("deepseek", ToolUpdateModes.InHistory, requests));

        using var firstTool = RegisterSimpleTool(tools, "first_tool");
        var handle = await agents.Create(
            new CreateAgentOptions(SessionId.Create("agent-series-reset"), null, new AgentOptions("deepseek", "m-in-history")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        agent.Followup(MessageFactory.CreateUserText("turn 1"));
        await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);

        var nodes = agent.Session.TakeSurfaceSnapshot().Nodes;
        Assert.True(nodes.Count >= 2);
        agent.Session.Append(
            new UserMessagePayload(MessageFactory.CreateUserText("compacted summary")),
            new SurfaceOp.Replace(nodes[1], nodes[^1]),
            [.. nodes.Skip(1)]);
        using var secondTool = RegisterSimpleTool(tools, "second_tool");
        agent.Followup(MessageFactory.CreateUserText("turn 2"));
        await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);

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
            new ToolHistory([toolA], [new ToolHistoryUpdate(devB.Id, [toolB], [])]),
            3);
        var restored = Session.FromWindow(id, new SessionWindow(4, 4, [], _ => []), TestSessionHeader(id), 0, checkpoint, sealSeed: false);

        var resumeHeader = restored.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolA, toolB, toolC]),
            RequestHeaderReasons.Resume,
            StartsSeries: false));
        var devC = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("gamma")]);
        restored.Append(new DeveloperMessagePayload(2, 1, devC, HeaderSeq: resumeHeader.Seq), new SurfaceOp.Append());

        var afterResume = restored.ToolHistory();
        Assert.Equal(["alpha"], [.. afterResume.Tools.Select(t => t.Name)]);
        Assert.Equal([devB.Id, devC.Id], [.. afterResume.Updates.Select(u => u.MessageId)]);

        restored.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("p", "m"), Tools: [toolC]), RequestHeaderReasons.Series));
        var afterSeries = restored.ToolHistory();
        Assert.Equal(["gamma"], [.. afterSeries.Tools.Select(t => t.Name)]);
        Assert.Empty(afterSeries.Updates);
    }

    [Theory]
    [InlineData("deepseek-chat", false)]
    [InlineData("unconfigured-model", false)]
    [InlineData("deepseek-flash", true)]
    public async Task DeepSeekAdapter_RespectsModelCapabilityForBetaHeaderAndWireToolChanges(string model, bool expectToolChanges)
    {
        var sentBetas = new List<string?>();
        var sentBodies = new List<string>();
        var adapter = CreateDeepSeekAdapter(sentBetas, sentBodies);

        if (!expectToolChanges)
            Assert.Null(adapter.ResolveModel(model).ToolUpdate);
        else
            Assert.Equal(ToolUpdateModes.AdditionOnly, adapter.ResolveModel(model).ToolUpdate);

        var dev = MessageFactory.CreateDeveloperMessage([new ToolAdditionBlock("beta")]);
        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = model,
            Messages = [MessageFactory.CreateUserText("hi"), dev],
            Tools = [Schema("beta", deferLoading: true)],
            ToolHistory = new ToolHistory([Schema("alpha")], [new ToolHistoryUpdate(dev.Id, [Schema("beta")], [])]),
        };
        await foreach (var _ in adapter.Stream(options, TestContext.Current.CancellationToken))
        {
        }

        var beta = Assert.Single(sentBetas);
        using var doc = JsonDocument.Parse(Assert.Single(sentBodies));
        if (expectToolChanges)
        {
            Assert.Contains(MessagesApi.ToolChangesBeta, beta!, StringComparison.Ordinal);
            Assert.True(doc.RootElement.GetProperty("tools")[0].GetProperty("defer_loading").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("messages").GetArrayLength());
        }
        else
        {
            Assert.Null(beta);
            Assert.False(doc.RootElement.GetProperty("tools")[0].TryGetProperty("defer_loading", out _));
            Assert.Single(doc.RootElement.GetProperty("messages").EnumerateArray());
        }
    }

    private sealed class RecordingAdapter(string providerId, string? toolUpdate, List<GenerateOptions> requests) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo => new(providerId, providerId);
        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");
        public override LlmResolvedModelInfo ResolveModel(string model)
            => new(providerId, model, model, InputModalities: ["text"], ToolUpdate: toolUpdate,
                SystemPromptUpdate: toolUpdate is null ? null : SystemPromptUpdateModes.InHistory);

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
