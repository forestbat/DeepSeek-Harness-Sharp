using System.Text.Json;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Dsh.SessionQuery;
using Microsoft.Data.Sqlite;
using Dsh.Agent;

namespace Dsh.Tests;

public sealed class SessionQueryTests
{
    private const int DefaultLimit = 20;

    [Fact]
    public void IndexesAndSearchesSessionEvents()
    {
        var session = CreateSession("s1", "hello world", "the quick brown fox");

        using var index = new SessionQueryIndex();
        index.IndexSession(session);

        var hits = index.Search("quick", DefaultLimit);
        Assert.Single(hits);
        Assert.Equal("s1", hits[0].SessionId);
        Assert.Contains("quick", hits[0].Snippet);
    }

    [Fact]
    public void Search_QuotesFtsSyntaxCharacters()
    {
        var session = CreateSession("s2", "hello world", "the quick -brown \"fox\" OR wolf");
        using var index = new SessionQueryIndex();
        index.IndexSession(session);

        var hits = index.Search("-brown \"fox\"", DefaultLimit);

        Assert.NotEmpty(hits);
    }

    [Fact]
    public void FullText_WhenSystemFts5IsAvailable_UsesTokenization()
    {
        using var index = new SessionQueryIndex();
        if (!index.UsesFullText)
            Assert.Skip("The optional system SQLite FTS5 backend is unavailable.");

        // unicode61 removes Latin diacritics; the local substring backend does not.
        index.IndexSession(CreateSession("fts", "a café nearby", "answer"));
        Assert.Equal("fts", Assert.Single(index.Search("cafe", DefaultLimit)).SessionId);
        Assert.Empty(index.Search("caf", DefaultLimit));
    }

    [Fact]
    public void MemorySearch_MatchesAllTermsAndReplacesSessionEvents()
    {
        using var search = new InMemorySessionTextSearch();
        var memory = CreateSession("memory", "a café nearby", "the quick -brown fox");
        search.IndexEvents("memory", SessionEventText.EntriesOf(memory.SnapshotEvents()), new SessionIndexState(memory.Seq));
        Assert.Equal("memory", Assert.Single(search.Search("QUICK \"fox\"", 20)).SessionId);
        Assert.Empty(search.Search("quick missing", 20));
        Assert.Empty(search.Search("cafe", 20));

        var replacement = CreateSession("memory", "replacement keyword", "new answer");
        search.IndexEvents("memory", SessionEventText.EntriesOf(replacement.SnapshotEvents()), new SessionIndexState(replacement.Seq));
        Assert.Empty(search.Search("quick", 20));
        Assert.Equal("memory", Assert.Single(search.Search("replacement", 20)).SessionId);

        var grown = CreateSession("memory-grow", "alpha keyword", "answer");
        search.IndexEvents("memory-grow", SessionEventText.EntriesOf(grown.SnapshotEvents()), new SessionIndexState(grown.Seq));
        grown.Append(new UserMessagePayload(MessageFactory.CreateUserText("beta keyword")), new SurfaceOp.Append());
        Assert.True(search.AppendEvents("memory-grow", 4, SessionEventText.EntriesOf(grown.SnapshotEvents(4)), new SessionIndexState(grown.Seq)));
        Assert.Single(search.Search("alpha", 20), hit => hit.SessionId == "memory-grow");
        Assert.Single(search.Search("beta", 20), hit => hit.SessionId == "memory-grow");
    }

    [Fact]
    public void AppendEvents_AddsNewEntriesWithoutDroppingTheIndexedOnes()
    {
        var session = CreateSession("appended", "alpha keyword", "answer");
        using var index = new SessionQueryIndex();
        index.IndexSession(session);
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("beta keyword")), new SurfaceOp.Append());
        var tail = SessionEventText.EntriesOf(session.SnapshotEvents(4));

        Assert.True(index.AppendEvents("appended", 4, tail, new SessionIndexState(session.Seq)));
        // 起点对不上(别的进程已经越过这里)就不写, 免得同一段进两次索引。
        Assert.False(index.AppendEvents("appended", 4, tail, new SessionIndexState(session.Seq)));

        Assert.Single(index.Search("alpha", DefaultLimit));
        Assert.Single(index.Search("beta", DefaultLimit));
    }

    [Fact]
    public void Index_DoesNotHideDatabaseOpenErrorsAsMissingFts()
    {
        using var available = new SessionQueryIndex();
        if (!available.UsesFullText)
            Assert.Skip("The optional system SQLite FTS5 backend is unavailable.");

        var path = Path.Combine(Path.GetTempPath(), $"dsh-query-missing-{Guid.NewGuid():N}", "search.db");
        Assert.Throws<SqliteException>(() => new SessionQueryIndex(path));
    }

    [Fact]
    public void Service_IndexesLiveAndPersistedSessions()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-session-query-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var stored = CreateSession("stored-1", "persisted keyword zebra", "answer");
            using var persistence = new JsonlSessionPersistence(root, compression: JsonlCompression.None);
            using (var handle = persistence.Create(stored.Header))
            {
                handle.Append(stored.SnapshotEvents());
                handle.Flush();
            }

            var ctx = new Context();
            ctx.Provide("sessionPersistence", persistence);
            var store = new SessionStore(ctx);
            var live = store.Create(SessionId.Create("live-1"));
            live.Append(new UserMessagePayload(MessageFactory.CreateUserText("live keyword zebra")), new SurfaceOp.Append());

            using var service = new SessionQueryService(ctx);
            var hits = service.Search("zebra");

            Assert.Contains(hits, hit => hit.SessionId == "stored-1");
            Assert.Contains(hits, hit => hit.SessionId == "live-1");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Service_IndexesOnlyWhatALiveSessionAppended()
    {
        var ctx = new Context();
        var store = new SessionStore(ctx);
        var live = store.Create(SessionId.Create("live-grow"));
        live.Append(new UserMessagePayload(MessageFactory.CreateUserText("live keyword zebra")), new SurfaceOp.Append());
        using var service = new SessionQueryService(ctx);
        Assert.Contains(service.Search("zebra"), hit => hit.SessionId == "live-grow");

        live.Append(new UserMessagePayload(MessageFactory.CreateUserText("live keyword yak")), new SurfaceOp.Append());

        Assert.Contains(service.Search("yak"), hit => hit.SessionId == "live-grow");
        Assert.Contains(service.Search("zebra"), hit => hit.SessionId == "live-grow");
    }

    [Fact]
    public void Service_IndexesOnlyTheNewTailOfStoredSessions()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-session-query-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var stored = CreateSession("stored-grow", "stored keyword zebra", "answer");
            using var persistence = new JsonlSessionPersistence(root, compression: JsonlCompression.None);
            using (var handle = persistence.Create(stored.Header))
            {
                handle.Append(stored.SnapshotEvents());
                handle.Flush();
            }

            var ctx = new Context();
            ctx.Provide("sessionPersistence", persistence);
            _ = new SessionStore(ctx);
            using var service = new SessionQueryService(ctx);
            Assert.Contains(service.Search("zebra"), hit => hit.SessionId == "stored-grow");

            stored.Append(new UserMessagePayload(MessageFactory.CreateUserText("stored keyword yak")), new SurfaceOp.Append());
            using (var handle = persistence.Open(stored.Header.Id, SessionAccess.Write))
            {
                handle.Append(stored.SnapshotEvents(4));
                handle.Flush();
            }

            Assert.Contains(service.Search("yak"), hit => hit.SessionId == "stored-grow");
            Assert.Contains(service.Search("zebra"), hit => hit.SessionId == "stored-grow");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /** 索引与进度落在缓存文件上: 换一个服务实例(等价于进程重启)不必从零重扫, 只补上次之后的尾巴。 */
    [Fact]
    public void Service_ReusesThePersistedIndexAcrossRestarts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-session-query-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var paths = DshPaths.Default(Path.Combine(root, "home"));
            Directory.CreateDirectory(paths.Root);
            var stored = CreateSession("stored-restart", "persisted keyword zebra", "answer");
            using var persistence = new JsonlSessionPersistence(paths.SessionsPath, compression: JsonlCompression.None);
            using (var handle = persistence.Create(stored.Header))
            {
                handle.Append(stored.SnapshotEvents());
                handle.Flush();
            }
            Context NewContext()
            {
                var context = new Context();
                context.SetOwn(DshPaths.PropName, paths);
                context.Provide("sessionPersistence", persistence);
                _ = new SessionStore(context);
                return context;
            }
            using (var first = new SessionQueryService(NewContext()))
                Assert.Contains(first.Search("zebra"), hit => hit.SessionId == "stored-restart");
            using (var cache = new SessionQueryIndex(Path.Combine(paths.CachePath, "session-query.db")))
                Assert.Contains("stored-restart", cache.LoadStates().Keys);

            stored.Append(new UserMessagePayload(MessageFactory.CreateUserText("persisted keyword yak")), new SurfaceOp.Append());
            using (var handle = persistence.Open(stored.Header.Id, SessionAccess.Write))
            {
                handle.Append(stored.SnapshotEvents(4));
                handle.Flush();
            }

            using var second = new SessionQueryService(NewContext());
            Assert.Contains(second.Search("yak"), hit => hit.SessionId == "stored-restart");
            Assert.Contains(second.Search("zebra"), hit => hit.SessionId == "stored-restart");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /** 正文扫描: 只交消息与工具结果, 流式 chunk 不展开; 结果与整份读到再筛逐条一致(含序号区间)。 */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScanTextEvents_SkipsChunksAndMatchesAFullRead(bool useDatabase)
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-session-scan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var database = useDatabase ? new DatabaseSessionPersistence(Path.Combine(root, "sessions.db")) : null;
            using var jsonl = useDatabase ? null : new JsonlSessionPersistence(root, compression: JsonlCompression.Zstd);
            ISessionPersistence persistence = (ISessionPersistence?)database ?? jsonl!;
            var session = Session.Create(SessionId.Create("scan-1"));
            session.Append(new TurnStartPayload(1));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText("needle user text")), new SurfaceOp.Append());
            for (var index = 0; index < 5; index++)
                session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, $"chunk {index} needle")));
            session.Append(new AssistantMessagePayload(
                1, 1, MessageFactory.CreateAssistantMessage([new TextBlock("needle assistant text")], "mock", "mock")), new SurfaceOp.Append());
            session.Append(new ToolResultPayload(
                1, 1, MessageFactory.CreateToolResultMessage(ToolCallId.Create("call-1"), [new TextBlock("needle tool result")], false)), new SurfaceOp.Append());
            session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            using (var handle = persistence.Create(session.Header))
            {
                handle.Append(session.SnapshotEvents());
                handle.Flush();
            }

            using var reader = persistence.Open(session.Id, SessionAccess.Read);
            var expected = SessionEventText.EntriesOf(reader.Read())
                .Select(entry => (entry.Seq, entry.Type, entry.Text))
                .ToList();
            Assert.NotEmpty(expected);
            Assert.Contains(session.SnapshotEvents(), sessionEvent => sessionEvent.Type == SessionEventTypes.AssistantChunk);

            var scan = persistence.ScanTextEvents(session.Id, 0);
            Assert.NotNull(scan);
            Assert.Equal(session.Seq, scan.TotalEvents);
            Assert.Equal(expected, scan.Entries.Select(entry => (entry.Seq, entry.Type, entry.Text)));

            var slice = persistence.ScanTextEvents(session.Id, 3, 6);
            Assert.NotNull(slice);
            Assert.Equal(
                expected.Where(item => item.Seq >= 3 && item.Seq < 6),
                slice.Entries.Select(entry => (entry.Seq, entry.Type, entry.Text)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /** 时间线扫描: 只交用户消息与回退, 流式 chunk 与助手消息不展开; 结果与整份读到再筛逐条一致, 并认序号上界。 */
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScanTimelineEvents_SkipsEverythingElse_AndMatchesAFullRead(bool useDatabase)
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-session-timeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var database = useDatabase ? new DatabaseSessionPersistence(Path.Combine(root, "sessions.db")) : null;
            using var jsonl = useDatabase ? null : new JsonlSessionPersistence(root, compression: JsonlCompression.Zstd);
            ISessionPersistence persistence = (ISessionPersistence?)database ?? jsonl!;
            var session = Session.Create(SessionId.Create("timeline-1"));
            session.Append(new TurnStartPayload(1));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText("first question")), new SurfaceOp.Append());
            for (var index = 0; index < 5; index++)
                session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, $"chunk {index}")));
            session.Append(new AssistantMessagePayload(
                1, 1, MessageFactory.CreateAssistantMessage([new TextBlock("answer")], "mock", "mock")), new SurfaceOp.Append());
            session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            session.Append(new TurnStartPayload(2));
            var second = session.Append(new UserMessagePayload(MessageFactory.CreateUserText("second question")), new SurfaceOp.Append());
            session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
            session.Append(new SessionRevertPayload(second.Seq, "改主意了"), new SurfaceOp.Replace(second.Seq, second.Seq));
            using (var handle = persistence.Create(session.Header))
            {
                handle.Append(session.SnapshotEvents());
                handle.Flush();
            }

            using var reader = persistence.Open(session.Id, SessionAccess.Read);
            var expected = reader.Read()
                .Where(sessionEvent => sessionEvent.Type is SessionEventTypes.UserMessage or SessionEventTypes.SessionRevert)
                .Select(sessionEvent => (sessionEvent.Seq, sessionEvent.Type))
                .ToList();
            Assert.Contains(expected, item => item.Type == SessionEventTypes.SessionRevert);
            Assert.Equal(2, expected.Count(item => item.Type == SessionEventTypes.UserMessage));

            var scan = persistence.ScanTimelineEvents(session.Id, long.MaxValue);
            Assert.NotNull(scan);
            Assert.Equal(session.Seq, scan.TotalEvents);
            Assert.Equal(expected, scan.Events.Select(sessionEvent => (sessionEvent.Seq, sessionEvent.Type)));

            // 上界之后的事件一条都不进来(活会话只扫常驻窗口之前的那半份)。
            var bounded = persistence.ScanTimelineEvents(session.Id, second.Seq);
            Assert.NotNull(bounded);
            Assert.Equal(expected.Where(item => item.Seq < second.Seq), bounded.Events.Select(item => (item.Seq, item.Type)));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Tool_ExecutesSearch()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var store = new SessionStore(ctx);
        var session = store.Create(SessionId.Create("tool-1"));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("tool keyword giraffe")), new SurfaceOp.Append());
        using var service = new SessionQueryService(ctx);
        using var tool = ToolSessionQueryTool.Register(ctx);

        var result = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("call-1"),
            Name = "session_search",
            Arguments = JsonDocument.Parse("""{"query":"giraffe"}""").RootElement,
            Signal = default,
        });

        Assert.IsType<ToolExecutionResult.Success>(result);
        Assert.Contains("tool-1", string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text)));
    }

    /** 命中上限来自插件配置: 请求超上限时夹到 maxLimit, 不请求时用 defaultLimit。 */
    [Fact]
    public async Task Tool_UsesConfiguredLimits()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var store = new SessionStore(ctx);
        var session = store.Create(SessionId.Create("tool-limits"));
        for (var index = 0; index < 3; index++)
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"limit keyword hit {index}")), new SurfaceOp.Append());
        using var service = new SessionQueryService(ctx, new SessionQueryConfig { DefaultLimit = 2, MaxLimit = 3 });
        using var tool = ToolSessionQueryTool.Register(ctx);
        var definition = tools.Get("session_search")!;

        Assert.Equal(2, await CountHitsAsync(definition, """{"query":"keyword"}"""));
        Assert.Equal(3, await CountHitsAsync(definition, """{"query":"keyword","limit":50}"""));
    }

    /** settings.yaml 的插件参数解析成配置; defaultLimit 超过 maxLimit 直接拒绝。 */
    [Fact]
    public void Config_ResolvesLimitsFromSettingsMapping()
    {
        var config = SessionQueryConfig.Resolve(new Dictionary<string, object?> { ["defaultLimit"] = 5L, ["maxLimit"] = 7L });

        Assert.Equal(5, config.DefaultLimit);
        Assert.Equal(7, config.MaxLimit);
        Assert.Equal(config.DefaultLimit, config.ResolveLimit(null));
        Assert.Equal(3, config.ResolveLimit(3));
        Assert.Equal(config.MaxLimit, config.ResolveLimit(50));
        Assert.Throws<ArgumentException>(() =>
            SessionQueryConfig.Resolve(new Dictionary<string, object?> { ["defaultLimit"] = 9L, ["maxLimit"] = 7L }));
    }

    private static async Task<int> CountHitsAsync(ToolDefinition definition, string arguments)
    {
        var parsed = JsonDocument.Parse(arguments).RootElement;
        var run = new ToolRunContext
        {
            CallId = ToolCallId.Create("call-limits"),
            RootCallIdValue = ToolCallId.Create("call-limits"),
            Name = "session_search",
            Arguments = parsed,
            Signal = default,
        };
        var result = Assert.IsType<SessionSearchResult>(await definition.Execute(parsed, run));
        return result.Hits.Count;
    }

    /** 检索是同步的重活(读历史建索引), 调用方取消时它必须停下来, 不能跑完才「已经取消」。 */
    [Fact]
    public async Task Tool_StopsWhenTheCallIsCancelled()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var store = new SessionStore(ctx);
        var session = store.Create(SessionId.Create("tool-cancel"));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("cancel keyword okapi")), new SurfaceOp.Append());
        using var service = new SessionQueryService(ctx);
        using var tool = ToolSessionQueryTool.Register(ctx);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var arguments = JsonDocument.Parse("""{"query":"okapi"}""").RootElement;
        var definition = tools.Get("session_search")!;
        var run = new ToolRunContext
        {
            CallId = ToolCallId.Create("call-cancel"),
            RootCallIdValue = ToolCallId.Create("call-cancel"),
            Name = "session_search",
            Arguments = arguments,
            Signal = cancellation.Token,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await definition.Execute(arguments, run));
    }

    [Fact]
    public async Task Command_SearchesHistory()
    {
        var ctx = new Context();
        _ = new AgentRegistry(ctx);
        var commands = CommandsService.Register(ctx);
        var store = new SessionStore(ctx);
        var session = store.Create(SessionId.Create("cmd-1"));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("command keyword otter")), new SurfaceOp.Append());
        using var service = new SessionQueryService(ctx);
        using var command = SessionsCommand.Register(ctx, service);
        var agent = new FakeAgent(ctx, session);

        var hit = await commands.Execute(agent, "/session-query otter", TestContext.Current.CancellationToken);
        var usage = await commands.Execute(agent, "/session-query", TestContext.Current.CancellationToken);

        var success = Assert.IsType<CommandResult.Success>(hit?.Result);
        Assert.Contains("cmd-1", success.Text ?? "");
        Assert.IsType<CommandResult.Error>(usage?.Result);
    }

    private sealed class FakeAgent : IAgent
    {
        public FakeAgent(Context ctx, Session session)
        {
            Ctx = ctx;
            Session = session;
        }

        public SessionId Id => Session.Id;

        public AgentId AgentId => Session.Header.AgentId ?? AgentId.FromSession(Id);

        public Session Session { get; }

        public ScopeKey ScopeKey { get; } = new();

        public Context Ctx { get; }

        public AgentStatus Status => AgentStatus.Idle;

        public AgentOptions Options { get; } = new();

        public void Cancel(AgentCancelCause cause, bool keepInbox = false)
        {
        }

        public Task WhenIdle() => Task.CompletedTask;

        public void Send(UserMessage message, string target, bool wakeup)
        {
        }

        public void Followup(UserMessage message)
        {
        }

        public void Steer(UserMessage message)
        {
        }

        public void Inject(UserMessage message)
        {
        }
    }

    private static Session CreateSession(string id, string userText, string assistantText)
    {
        var session = Session.Create(SessionId.Create(id));
        session.Append(new TurnStartPayload(1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText(userText)), new SurfaceOp.Append());
        session.Append(new AssistantMessagePayload(
            1,
            1,
            MessageFactory.CreateAssistantMessage([new TextBlock(assistantText)], "mock", "mock")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        return session;
    }
}
