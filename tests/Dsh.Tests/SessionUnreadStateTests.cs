using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Tui;

namespace Dsh.Tests;

/** Covers Host read/unread/failure tracking + persistence and TUI unread indicators and commands. */
[Collection(SerialProcessCollection.Name)]
public sealed class SessionUnreadStateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _homeDir = Path.Combine(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-homes"),
        Guid.NewGuid().ToString("N"));

    [Fact(Timeout = 10000)]
    public async Task Host_ReadState_TracksCompletionFailureAndManualUnread_AndPersistsAcrossRestart()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("hread", token);
        var client = await host.ConnectAsync("reader", token);
        var cwd = host.Environment.App.Home.Root;
        var sessionA = await client.CreateSessionAsync(cwd, token);
        var sessionB = await client.CreateSessionAsync(cwd, token);

        var agentA = RemoteHostMultiClientTests.Agent(host, sessionA.Id);
        var agentB = RemoteHostMultiClientTests.Agent(host, sessionB.Id);
        agentA.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        agentB.Session.Append(new TurnEndPayload(1, new TurnEndReason.Error(new LlmFailure("boom", "SERVER", 500))));

        var updatedB = await WaitForSummaryAsync(host, sessionB.Id, summary => summary.CompletedTurn == 1 && summary.LastCompletionFailed);
        Assert.True(updatedB.IsUnread(isFocusedSession: false));
        Assert.True(updatedB.IsUnreadFailure(isFocusedSession: false));
        Assert.False(updatedB.IsUnread(isFocusedSession: true));

        var ackB = await client.SessionEditing.SetSessionReadStateAsync(sessionB.Id, acknowledgeThroughTurn: 1, manualUnread: null, Ct);
        Assert.Equal(1, ackB.ReadTurn);
        Assert.False(ackB.IsUnread(isFocusedSession: false));

        var manualA = await client.SessionEditing.SetSessionReadStateAsync(sessionA.Id, acknowledgeThroughTurn: null, manualUnread: true, Ct);
        Assert.True(manualA.ManualUnread);
        Assert.True(manualA.IsUnread(isFocusedSession: true));

        await host.RestartHostAsync(Ct);
        var reconnected = await host.ConnectAsync("reader-after-restart", Ct);
        var listed = await reconnected.ListHostSessionsAsync(Ct);
        var restoredA = Assert.Single(listed, item => item.SessionId == sessionA.Id);
        var restoredB = Assert.Single(listed, item => item.SessionId == sessionB.Id);
        Assert.Equal(1, restoredA.CompletedTurn);
        Assert.True(restoredA.ManualUnread);
        Assert.Equal(1, restoredB.CompletedTurn);
        Assert.True(restoredB.LastCompletionFailed);
        Assert.Equal(1, restoredB.ReadTurn);
    }

    [Fact]
    public async Task Tui_UnreadState_TracksBackgroundCompletions_AutoAcknowledgesOnFocus_AndSupportsCommands()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);

        var first = await CreateAgentAsync(agents);
        var second = await CreateAgentAsync(agents);
        using var chat = new ChatWindow(ctx, first, HarnessHome.Resolve(_homeDir));
        chat.AddPane(second, SplitOrientation.Vertical);
        chat.FocusPane(0);
        chat.DrainUi();

        second.Session.Append(new TurnEndPayload(1, new TurnEndReason.Error(new LlmFailure("failed", "SERVER", 500))));
        await WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[!] ",
            () => chat.DrainUi());
        Assert.Equal("", chat.UnreadMarker(first.Id.Value));

        PressCtrl(chat, ConsoleKey.X);
        Press(chat, ConsoleKey.W);
        chat.DrainUi();
        var overviewFrame = DrawFrame(chat);
        Assert.Contains($"[!] {second.Id.Value}", overviewFrame, StringComparison.Ordinal);
        Press(chat, ConsoleKey.Escape);

        chat.FocusPane(1);
        await WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "",
            () => chat.DrainUi());

        chat.RunSlashCommand(chat.InputPane, $"/session unread {second.Id.Value}");
        await WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[!] ",
            () => chat.DrainUi());

        chat.RunSlashCommand(chat.InputPane, $"/session read {second.Id.Value}");
        await WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "",
            () => chat.DrainUi());
    }

    [Fact]
    public async Task LocalTuiSessions_PersistsReadStateAcrossRestart_AndUpdatesLastActivityAt()
    {
        var home = HarnessHome.Resolve(_homeDir);
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var agent = await CreateAgentAsync(agents);
        var createdAt = agent.Session.Header.CreatedAt;

        var local1 = new LocalTuiSessions(null, agents, ctx, home);
        local1.RecordLocalCompletion(agent.Id.Value, failed: true);
        var afterCompletion = Assert.Single(await local1.ListSummariesAsync(Ct), s => s.SessionId == agent.Id.Value);
        Assert.Equal(1, afterCompletion.CompletedTurn);
        Assert.True(afterCompletion.LastCompletionFailed);
        Assert.True(afterCompletion.LastActivityAt >= createdAt);
        await local1.SetSessionReadStateAsync(agent.Id.Value, acknowledgeThroughTurn: null, manualUnread: true, Ct);

        var local2 = new LocalTuiSessions(null, agents, ctx, home);
        var restored = Assert.Single(await local2.ListSummariesAsync(Ct), s => s.SessionId == agent.Id.Value);
        Assert.Equal(1, restored.CompletedTurn);
        Assert.True(restored.LastCompletionFailed);
        Assert.True(restored.ManualUnread);
    }

    [Fact]
    public void TurnEndReason_IsFailureOutcome_MatchesSharedSemantics()
    {
        Assert.False(new TurnEndReason.Completed().IsFailureOutcome());
        Assert.False(new TurnEndReason.MaxTokens().IsFailureOutcome());
        Assert.False(new TurnEndReason.Interrupted().IsFailureOutcome());
        Assert.False(new TurnEndReason.Aborted(new AgentCancelCause.User()).IsFailureOutcome());
        Assert.True(new TurnEndReason.Blocked().IsFailureOutcome());
        Assert.True(new TurnEndReason.Error(new LlmFailure("boom", "SERVER", 500)).IsFailureOutcome());
        Assert.True(new TurnEndReason.Aborted(new AgentCancelCause.Hook("denied")).IsFailureOutcome());
    }

    [Fact(Timeout = 10000)]
    public async Task RemoteTuiSessions_AppliesIncrementalPushAndUpdatesSummaryCache()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("rtuiinc", token);
        var client = await host.ConnectAsync("tui-inc", token);
        var created = await client.CreateSessionAsync(host.Environment.App.Home.Root, token);
        var sessions = new RemoteTuiSessions(client, new Context());
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SummariesChanged += () => changed.TrySetResult();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var updatedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged() => updatedSignal.TrySetResult();
        sessions.SummariesChanged += OnChanged;
        var agent = RemoteHostMultiClientTests.Agent(host, created.Id);
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Blocked()));
        await updatedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var cached = await sessions.ListSummariesAsync(token);
        var summary = Assert.Single(cached, s => s.SessionId == created.Id);
        Assert.Equal(1, summary.CompletedTurn);
        Assert.True(summary.LastCompletionFailed);
    }

    private static async Task<RemoteSessionSummary> WaitForSummaryAsync(
        HarnessHostFixture host,
        string sessionId,
        Func<RemoteSessionSummary, bool> predicate)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var summary = host.Backend.Sessions.Get(sessionId);
            if (summary is not null && predicate(summary))
                return summary;
            await Task.Delay(10, Ct);
        }
        Assert.Fail($"session summary for {sessionId} did not match in time");
        throw new InvalidOperationException();
    }

    private static async Task<AgentLoopAgent> CreateAgentAsync(AgentRegistry agents)
    {
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-v4-flash")),
            Ct);
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        return agent;
    }

    private static void Press(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));

    private static void PressCtrl(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, true));

    private static string DrawFrame(ChatWindow chat)
    {
        var layout = LayoutEngine.Calculate(120, 40);
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        var lines = new List<string>(grid.Height);
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return string.Join('\n', lines);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Action? pump = null)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            pump?.Invoke();
            if (condition())
                return;
            await Task.Delay(10, Ct);
        }
        Assert.Fail("condition was not met in time");
    }

    public void Dispose() => TempTree.Delete(_homeDir);
}
