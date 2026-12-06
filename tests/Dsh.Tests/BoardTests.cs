using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Runtime;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Board;
using Dsh.Agent;

namespace Dsh.Tests;

public class BoardTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly IDisposable _tools;

        public Fixture()
        {
            Ctx = new Context();
            Sessions = new SessionStore(Ctx);
            Prompts = new SystemPrompt(Ctx, new SystemPromptConfig());
            Tools = new ToolRuntime(Ctx);
            Agents = new AgentRegistry(Ctx);
            Loop = new AgentLoop(Ctx);
            Board = SwarmBoard.Register(Ctx, Clock);
            _tools = BoardTools.Apply(Ctx);
            Tools.Register(new ToolDefinition
            {
                Name = "echo",
                Description = "echo tool",
                Parameters = new JsonObject(),
                Output = new ToolOutputDefinition(new JsonObject(), (_, value) => [new TextBlock(value.ToString())]),
                IsConcurrencySafe = _ => true,
                Execute = (_, _) => Task.FromResult<object?>(new { echo = true }),
            });
        }

        public Context Ctx { get; }
        public SessionStore Sessions { get; }
        public SystemPrompt Prompts { get; }
        public ToolRuntime Tools { get; }
        public AgentRegistry Agents { get; }
        public AgentLoop Loop { get; }
        public SwarmBoard Board { get; }

        public ManualClock Clock { get; } = new();

        public async Task<AgentLoopAgent> CreateMain(string id)
        {
            var handle = await Agents.Create(new CreateAgentOptions(
                SessionId.Create(id), null, new AgentOptions("test-provider", "test-model")));
            return (AgentLoopAgent)handle.Agent;
        }

        public AgentLoopAgent CreateChild(IAgent parent, string id)
        {
            var childId = SessionId.Create(id);
            var session = Sessions.Create(childId, header: new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = childId,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ParentSession = parent.Id,
                IsSeeded = false,
                Origin = "subagent",
                DelegationDepth = 1,
                RootSession = parent.Id,
                SubagentProvider = "spawn",
                SubagentMode = "one-shot",
            });
            return new AgentLoopAgent(Ctx.Root, childId, new AgentOptions("test-provider", "test-model"), session, _ => 0);
        }

        public void Dispose() => _tools.Dispose();
    }

    private static Task<JsonElement> Post(
        Fixture fixture,
        IAgent agent,
        string callId,
        string to,
        string type,
        string body,
        string? replyTo = null,
        string? boardId = null)
    {
        var args = new JsonObject
        {
            ["to"] = to,
            ["type"] = type,
            ["body"] = body,
        };
        if (replyTo is not null)
            args["reply_to"] = replyTo;
        if (boardId is not null)
            args["board_id"] = boardId;
        return Execute(fixture, agent, callId, BoardTools.PostToolName, args);
    }

    private static async Task<JsonElement> Execute(Fixture fixture, IAgent agent, string callId, string tool, JsonObject args)
    {
        var result = await ExecuteRaw(fixture, agent, callId, tool, args);
        var failure = result as ToolExecutionResult.Failure;
        Assert.Null(failure);
        return Assert.IsType<ToolExecutionResult.Success>(result).Value;
    }

    private static async Task<ToolExecutionResult> ExecuteRaw(Fixture fixture, IAgent agent, string callId, string tool, JsonObject args)
        => await fixture.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create(callId),
            Name = tool,
            Arguments = JsonDocument.Parse(args.ToJsonString()).RootElement,
            Agent = agent,
            Signal = default,
        });

    [Fact]
    public async Task PostAndRead_IncrementallyAcrossTree()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-main-1");
        var child = fixture.CreateChild(main, "session-board-child-1");

        var posted = await Post(fixture, child, "call-post-1", "main", "INFO", "found the root cause");
        Assert.Equal(1, posted!.GetProperty("seq").GetInt64());

        var read = await Execute(fixture, main, "call-read-1", BoardTools.ReadToolName, new JsonObject());
        var page = read!;
        Assert.Equal(1, page.GetProperty("cursor").GetInt64());
        Assert.False(page.GetProperty("hasMore").GetBoolean());
        var message = Assert.Single(page.GetProperty("messages").EnumerateArray());
        Assert.Equal(child.Id.Value, message.GetProperty("from").GetString());
        Assert.Equal("main", message.GetProperty("to").GetString());
        Assert.Equal("INFO", message.GetProperty("type").GetString());
        Assert.Equal("found the root cause", message.GetProperty("body").GetString());
        var participants = page.GetProperty("participants").EnumerateArray().Select(row => row.GetString()).ToList();
        Assert.Contains("main", participants);
        Assert.Contains(child.Id.Value, participants);

        var second = await Execute(fixture, main, "call-read-2", BoardTools.ReadToolName,
            new JsonObject { ["since"] = page.GetProperty("cursor").GetInt64() });
        Assert.Empty(second!.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task Post_IsIdempotentByToolCallId()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-main-2");
        var child = fixture.CreateChild(main, "session-board-child-2");

        var first = await Post(fixture, child, "call-post-same", "ALL", "RESULT", "candidate answer");
        var retry = await Post(fixture, child, "call-post-same", "ALL", "RESULT", "candidate answer");
        Assert.Equal(first!.GetProperty("id").GetString(), retry!.GetProperty("id").GetString());

        var read = await Execute(fixture, main, "call-read-3", BoardTools.ReadToolName, new JsonObject());
        Assert.Single(read!.GetProperty("messages").EnumerateArray());

        var conflict = await ExecuteRaw(fixture, child, "call-post-same", BoardTools.PostToolName,
            new JsonObject { ["to"] = "ALL", ["type"] = "INFO", ["body"] = "different body" });
        var failure = Assert.IsType<ToolExecutionResult.Failure>(conflict);
        Assert.Equal(BoardErrorCodes.Conflict, failure.Error.Info?.Code);
    }

    [Fact]
    public async Task Post_EnforcesMessageSizeCap()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-main-3");
        var oversized = new string('x', SwarmBoard.MaxMessageBytes + 1);

        var result = await ExecuteRaw(fixture, main, "call-post-big", BoardTools.PostToolName,
            new JsonObject { ["to"] = "ALL", ["type"] = "INFO", ["body"] = oversized });

        var failure = Assert.IsType<ToolExecutionResult.Failure>(result);
        Assert.Equal(BoardErrorCodes.CapacityExceeded, failure.Error.Info?.Code);
    }

    [Fact]
    public async Task Notifier_PiggybacksOnUnrelatedToolResults()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-main-4");
        var child = fixture.CreateChild(main, "session-board-child-4");
        await Post(fixture, child, "call-post-4", "main", "HOLD", "do not touch the parser yet");

        var noticed = await ExecuteRaw(fixture, main, "call-echo-1", "echo", new JsonObject());
        var success = Assert.IsType<ToolExecutionResult.Success>(noticed);
        Assert.Contains(success.Content.OfType<TextBlock>(), block => block.Text.Contains("shared-board-notice"));

        var quiet = await ExecuteRaw(fixture, main, "call-echo-2", "echo", new JsonObject());
        var quietSuccess = Assert.IsType<ToolExecutionResult.Success>(quiet);
        Assert.DoesNotContain(quietSuccess.Content.OfType<TextBlock>(), block => block.Text.Contains("shared-board-notice"));
    }

    [Fact]
    public async Task Activity_AddressingRespectsRecipient()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-main-5");
        var childA = fixture.CreateChild(main, "session-board-child-5a");
        var childB = fixture.CreateChild(main, "session-board-child-5b");

        await Post(fixture, childA, "call-post-5a", childB.Id.Value, "ASK", "can you take the parser?");
        Assert.Equal(0, fixture.Board.Activity(main, 0));
        Assert.Equal(1, fixture.Board.Activity(childB, 0));
        Assert.Equal(0, fixture.Board.Activity(childA, 0));

        await Post(fixture, childA, "call-post-5b", "ALL", "INFO", "broadcast finding");
        Assert.Equal(2, fixture.Board.Activity(main, 0));
        Assert.Equal(2, fixture.Board.Activity(childB, 0));
        Assert.Equal(0, fixture.Board.Activity(childA, 0));
    }

    [Fact]
    public async Task Claim_ReportsOverlap_And_ReleaseFrees()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-claim-main");
        var child = fixture.CreateChild(main, "session-board-claim-child");

        var first = await Claim(fixture, main, "call-claim-1", "src/a.cs", 10, 20, "edit a");
        Assert.Equal(0, first.GetProperty("conflicts").GetArrayLength());
        var claimId = first.GetProperty("claim_id").GetString();
        Assert.False(string.IsNullOrEmpty(claimId));

        var second = await Claim(fixture, child, "call-claim-2", "src/a.cs", 15, 25, "edit a too");
        Assert.Equal(1, second.GetProperty("conflicts").GetArrayLength());
        Assert.Equal("main", second.GetProperty("conflicts")[0].GetProperty("owner").GetString());

        var read = await Execute(fixture, child, "call-read-claim", BoardTools.ReadToolName, new JsonObject());
        Assert.Equal(2, read.GetProperty("claims").GetArrayLength());

        var released = await Execute(fixture, main, "call-release-1", BoardTools.ReleaseToolName,
            new JsonObject { ["claim_id"] = claimId });
        Assert.Equal(1, released.GetProperty("released").GetInt32());
        var third = await Claim(fixture, child, "call-claim-3", "src/a.cs", 10, 20, "retry");
        Assert.Equal(0, third.GetProperty("conflicts").GetArrayLength());
    }

    [Fact]
    public async Task Claim_ExpiresAfterTtl()
    {
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-board-ttl-main");
        await Execute(fixture, main, "call-claim-ttl", BoardTools.ClaimToolName, new JsonObject
        {
            ["path"] = "src/b.cs",
            ["start_line"] = 1,
            ["end_line"] = 2,
            ["intent"] = "x",
            ["ttl"] = 1,
        });
        var before = await Execute(fixture, main, "call-read-before", BoardTools.ReadToolName, new JsonObject());
        Assert.Equal(1, before.GetProperty("claims").GetArrayLength());

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));

        var after = await Execute(fixture, main, "call-read-after", BoardTools.ReadToolName, new JsonObject());
        Assert.Equal(0, after.GetProperty("claims").GetArrayLength());
    }

    [Fact]
    public async Task ExplicitTeamBoardId_SharesAcrossIndependentRootAgents()
    {
        using var fixture = new Fixture();
        var rootA = await fixture.CreateMain("session-team-root-a");
        var rootB = await fixture.CreateMain("session-team-root-b");

        await Post(fixture, rootA, "call-default-a", "ALL", "INFO", "private to rootA");
        var defaultReadB = await Execute(fixture, rootB, "call-default-read-b", BoardTools.ReadToolName, new JsonObject());
        Assert.Empty(defaultReadB.GetProperty("messages").EnumerateArray());

        var teamPost = await Post(
            fixture, rootA, "call-team-post-1", rootB.Id.Value, "ASK", "can rootB verify parser?", boardId: "team-alpha");
        Assert.Equal(1, teamPost.GetProperty("seq").GetInt64());

        var teamReadB = await Execute(fixture, rootB, "call-team-read-b1", BoardTools.ReadToolName,
            new JsonObject { ["board_id"] = "team-alpha" });
        var msg = Assert.Single(teamReadB.GetProperty("messages").EnumerateArray());
        Assert.Equal(rootA.Id.Value, msg.GetProperty("from").GetString());
        Assert.Equal(rootB.Id.Value, msg.GetProperty("to").GetString());
        Assert.Equal("can rootB verify parser?", msg.GetProperty("body").GetString());
        Assert.Equal(1, teamReadB.GetProperty("cursor").GetInt64());

        var participants = teamReadB.GetProperty("participants").EnumerateArray().Select(row => row.GetString()).ToList();
        Assert.Contains(rootA.Id.Value, participants);
        Assert.Contains(rootB.Id.Value, participants);
        Assert.DoesNotContain("main", participants);

        var teamReadBIncremental = await Execute(fixture, rootB, "call-team-read-b2", BoardTools.ReadToolName,
            new JsonObject { ["board_id"] = "team-alpha", ["since"] = 1 });
        Assert.Empty(teamReadBIncremental.GetProperty("messages").EnumerateArray());

        var otherBoardRead = await Execute(fixture, rootB, "call-other-board-read", BoardTools.ReadToolName,
            new JsonObject { ["board_id"] = "team-beta" });
        Assert.Empty(otherBoardRead.GetProperty("messages").EnumerateArray());
        var betaParticipants = otherBoardRead.GetProperty("participants").EnumerateArray().Select(row => row.GetString()).ToList();
        Assert.Equal([rootB.Id.Value], betaParticipants);

        var claimA = await Claim(fixture, rootA, "call-team-claim-a", "src/shared.cs", 10, 25, "refactor", boardId: "team-alpha");
        var claimB = await Claim(fixture, rootB, "call-team-claim-b", "src/shared.cs", 20, 30, "fix bug", boardId: "team-alpha");
        var conflict = Assert.Single(claimB.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(rootA.Id.Value, conflict.GetProperty("owner").GetString());

        var released = await Execute(fixture, rootA, "call-team-release-a", BoardTools.ReleaseToolName,
            new JsonObject { ["claim_id"] = claimA.GetProperty("claim_id").GetString(), ["board_id"] = "team-alpha" });
        Assert.Equal(1, released.GetProperty("released").GetInt32());

        var claimBAgain = await Claim(fixture, rootB, "call-team-claim-b2", "src/shared.cs", 10, 15, "safe now", boardId: "team-alpha");
        Assert.Empty(claimBAgain.GetProperty("conflicts").EnumerateArray());

        await Post(fixture, rootA, "call-team-post-2", "ALL", "INFO", "done with lines 10-25", boardId: "team-alpha");
        var noticed = Assert.IsType<ToolExecutionResult.Success>(
            await ExecuteRaw(fixture, rootB, "call-team-echo-1", "echo", new JsonObject()));
        Assert.Contains(noticed.Content.OfType<TextBlock>(), block => block.Text.Contains("shared-board-notice"));

        var quiet = Assert.IsType<ToolExecutionResult.Success>(
            await ExecuteRaw(fixture, rootB, "call-team-echo-2", "echo", new JsonObject()));
        Assert.DoesNotContain(quiet.Content.OfType<TextBlock>(), block => block.Text.Contains("shared-board-notice"));
    }

    [Fact]
    public async Task Notifier_ConcurrentPostsAndToolExecutions_UpdateCursorsSafely()
    {
        const int workerCount = 16;
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var main = await fixture.CreateMain("session-concurrent-main");
        var child = fixture.CreateChild(main, "session-concurrent-child");
        var teamPeer = await fixture.CreateMain("session-concurrent-peer");

        // Join explicit board before concurrent tool executions so BoardNotifier tracks both boards.
        await Execute(fixture, main, "call-join-team", BoardTools.ReadToolName,
            new JsonObject { ["board_id"] = "team-concurrent" });
        await Post(fixture, child, "call-init-default", "main", "INFO", "initial default notice");
        await Post(fixture, teamPeer, "call-init-team", "ALL", "INFO", "initial team notice", boardId: "team-concurrent");

        using var barrier = new Barrier(workerCount);
        var tasks = Enumerable.Range(0, workerCount).Select(index => Task.Run(async () =>
        {
            barrier.SignalAndWait(ct);
            if (index % 2 == 0)
                await Post(fixture, child, $"call-conc-default-{index}", "main", "INFO", $"default-{index}");
            if (index % 3 == 0)
                await Post(fixture, teamPeer, $"call-conc-team-{index}", "ALL", "INFO", $"team-{index}", boardId: "team-concurrent");
            return await ExecuteRaw(fixture, main, $"call-conc-echo-{index}", "echo", new JsonObject());
        }, ct)).ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, result => Assert.IsType<ToolExecutionResult.Success>(result));
        var noticeCount = results
            .OfType<ToolExecutionResult.Success>()
            .Count(s => s.Content.Any(b => b is TextBlock tb && tb.Text.Contains("<shared-board-notice>", StringComparison.Ordinal)));
        Assert.True(noticeCount >= 1);

        // Drain any remaining pending notice, then confirm cursor stays caught up without spurious notices.
        _ = Assert.IsType<ToolExecutionResult.Success>(await ExecuteRaw(fixture, main, "call-conc-drain", "echo", new JsonObject()));
        var quiet = Assert.IsType<ToolExecutionResult.Success>(await ExecuteRaw(fixture, main, "call-conc-quiet", "echo", new JsonObject()));
        Assert.DoesNotContain(quiet.Content.OfType<TextBlock>(), block => block.Text.Contains("<shared-board-notice>", StringComparison.Ordinal));

        // Subsequent post must still trigger a notice, proving cursor never overshot.
        await Post(fixture, teamPeer, "call-conc-after", "ALL", "INFO", "follow-up after concurrent batch", boardId: "team-concurrent");
        var followUp = Assert.IsType<ToolExecutionResult.Success>(await ExecuteRaw(fixture, main, "call-conc-followup", "echo", new JsonObject()));
        Assert.Contains(followUp.Content.OfType<TextBlock>(), block => block.Text.Contains("<shared-board-notice>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExplicitBoard_EdgeCases_WhitespaceFallbackTrimAndIdempotency()
    {
        using var fixture = new Fixture();
        var rootA = await fixture.CreateMain("session-edge-a");
        var rootB = await fixture.CreateMain("session-edge-b");

        // Whitespace board_id falls back to the caller's default lineage board.
        var fallbackPost = await Post(fixture, rootA, "call-ws-fallback", "ALL", "INFO", "default via whitespace", boardId: "   ");
        var defaultReadA = await Execute(fixture, rootA, "call-ws-read-a", BoardTools.ReadToolName, new JsonObject());
        Assert.Single(defaultReadA.GetProperty("messages").EnumerateArray());
        var defaultReadB = await Execute(fixture, rootB, "call-ws-read-b", BoardTools.ReadToolName, new JsonObject());
        Assert.Empty(defaultReadB.GetProperty("messages").EnumerateArray());

        // Surrounding whitespace on an explicit board_id is trimmed consistently.
        await Post(fixture, rootA, "call-trim-post", "ALL", "INFO", "trimmed team board", boardId: "  team-trim  ");
        var trimReadB = await Execute(fixture, rootB, "call-trim-read", BoardTools.ReadToolName,
            new JsonObject { ["board_id"] = "team-trim" });
        Assert.Single(trimReadB.GetProperty("messages").EnumerateArray());

        // Idempotency is scoped per board_id.
        var first = await Post(fixture, rootA, "call-idem-shared", "ALL", "RESULT", "alpha", boardId: "team-idem-1");
        var retry = await Post(fixture, rootA, "call-idem-shared", "ALL", "RESULT", "alpha", boardId: "team-idem-1");
        Assert.Equal(first.GetProperty("id").GetString(), retry.GetProperty("id").GetString());

        var sameCallDifferentBoard = await Post(fixture, rootA, "call-idem-shared", "ALL", "RESULT", "alpha", boardId: "team-idem-2");
        Assert.NotEqual(first.GetProperty("id").GetString(), sameCallDifferentBoard.GetProperty("id").GetString());

        var conflict = await ExecuteRaw(fixture, rootA, "call-idem-shared", BoardTools.PostToolName,
            new JsonObject { ["to"] = "ALL", ["type"] = "RESULT", ["body"] = "changed", ["board_id"] = "team-idem-1" });
        Assert.Equal(BoardErrorCodes.Conflict, Assert.IsType<ToolExecutionResult.Failure>(conflict).Error.Info?.Code);

        // Cross-board reply_to and self-addressed posts are rejected.
        var crossReply = await ExecuteRaw(fixture, rootB, "call-cross-reply", BoardTools.PostToolName,
            new JsonObject
            {
                ["to"] = "ALL",
                ["type"] = "INFO",
                ["body"] = "bad reply",
                ["reply_to"] = fallbackPost.GetProperty("id").GetString(),
                ["board_id"] = "team-trim",
            });
        Assert.Equal(BoardErrorCodes.UnknownReference, Assert.IsType<ToolExecutionResult.Failure>(crossReply).Error.Info?.Code);

        var selfPost = await ExecuteRaw(fixture, rootA, "call-self-explicit", BoardTools.PostToolName,
            new JsonObject { ["to"] = rootA.Id.Value, ["type"] = "INFO", ["body"] = "self", ["board_id"] = "team-trim" });
        Assert.Equal(BoardErrorCodes.InvalidMessage, Assert.IsType<ToolExecutionResult.Failure>(selfPost).Error.Info?.Code);
    }

    private static Task<JsonElement> Claim(
        Fixture fixture,
        IAgent agent,
        string callId,
        string path,
        int start,
        int end,
        string intent,
        string? boardId = null)
    {
        var args = new JsonObject
        {
            ["path"] = path,
            ["start_line"] = start,
            ["end_line"] = end,
            ["intent"] = intent,
        };
        if (boardId is not null)
            args["board_id"] = boardId;
        return Execute(fixture, agent, callId, BoardTools.ClaimToolName, args);
    }
}
