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

        // Passing manualUnread: null with acknowledgeThroughTurn preserves explicit ManualUnread.
        agentA.Session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
        _ = await WaitForSummaryAsync(host, sessionA.Id, summary => summary.CompletedTurn == 2);
        var autoAckA = await client.SessionEditing.SetSessionReadStateAsync(sessionA.Id, acknowledgeThroughTurn: 2, manualUnread: null, Ct);
        Assert.Equal(2, autoAckA.ReadTurn);
        Assert.True(autoAckA.ManualUnread);

        // MergeReadState on ListSessionsAsync, CreateSessionAsync, and ResumeSessionAsync must propagate ReadStateVersion and ReadStateEpoch.
        var initialListed = await client.ListSessionsAsync(Ct);
        var listedA = Assert.Single(initialListed, item => item.SessionId == sessionA.Id);
        var resumedA = await client.ResumeSessionAsync(sessionA.Id, Ct);
        Assert.Equal(autoAckA.ReadStateVersion, listedA.ReadStateVersion);
        Assert.Equal(autoAckA.ReadStateEpoch, listedA.ReadStateEpoch);
        Assert.False(string.IsNullOrEmpty(autoAckA.ReadStateEpoch));
        Assert.Equal(autoAckA.ReadStateVersion, resumedA.ReadStateVersion);
        Assert.Equal(autoAckA.ReadStateEpoch, resumedA.ReadStateEpoch);

        await host.RestartHostAsync(Ct);
        var reconnected = await host.ConnectAsync("reader-after-restart", Ct);
        var listed = await reconnected.ListHostSessionsAsync(Ct);
        var restoredA = Assert.Single(listed, item => item.SessionId == sessionA.Id);
        var restoredB = Assert.Single(listed, item => item.SessionId == sessionB.Id);
        Assert.Equal(2, restoredA.CompletedTurn);
        Assert.Equal(2, restoredA.ReadTurn);
        Assert.True(restoredA.ManualUnread);
        Assert.Equal(1, restoredB.CompletedTurn);
        Assert.True(restoredB.LastCompletionFailed);
        Assert.Equal(1, restoredB.ReadTurn);
        Assert.False(string.IsNullOrEmpty(restoredA.ReadStateEpoch));
        Assert.NotEqual(autoAckA.ReadStateEpoch, restoredA.ReadStateEpoch);
    }

    [Fact]
    public async Task HostSessionRegistry_UnflushedVersionRollbackOnRestart_ReleasesTrackerPendingViaEpoch()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_homeDir);
        var regPath = Path.Combine(_homeDir, "registry.json");
        var pending1 = new HostPendingDecisions();
        await using var reg1 = await HostSessionRegistry.OpenAsync(regPath, pending1, token);
        var sessionSummary = new RemoteSessionSummary
        {
            Header = new SessionHeader { Id = SessionId.Create("unflushed-1"), Version = SessionHeader.SessionFormatVersion, CreatedAt = 1_700_000_000_000, Cwd = _homeDir, IsSeeded = false },
            Kind = HostSessionKinds.Harness,
            AgentKind = HostAgentKinds.Dsharp,
            Status = HostSessionStatuses.Idle,
            UpdatedAt = 1_700_000_000_000,
            LastActivityAt = 1_700_000_000_000,
        };
        reg1.Register(sessionSummary);
        var baseline = reg1.SetReadState("unflushed-1", acknowledgeThroughTurn: null, manualUnread: false);
        reg1.RecordTurnCompleted("unflushed-1", failed: false);
        baseline = reg1.SetReadState("unflushed-1", acknowledgeThroughTurn: 1, manualUnread: false);
        await reg1.FlushAsync();

        // Preserve pre-crash disk state at version 1 while client applies version 2 in memory without flushing before crash.
        var crashSnapshot = Path.Combine(_homeDir, "crash-registry.json");
        File.Copy(regPath, crashSnapshot, overwrite: true);
        var tracker = new Dsh.Gui.Services.PendingReadStateTracker<string>(StringComparer.Ordinal);
        var (reqSeq, capturedBase) = tracker.BeginRequest("unflushed-1", baseline);
        var unflushedResponse = reg1.SetReadState("unflushed-1", acknowledgeThroughTurn: null, manualUnread: true);
        Assert.True(unflushedResponse.ReadStateVersion > baseline.ReadStateVersion);
        Assert.True(tracker.TryComplete("unflushed-1", reqSeq, baseline, unflushedResponse, capturedBase, baseline, out _));
        Assert.True(tracker.Resolve("unflushed-1", baseline).ManualUnread);

        // Simulated restart reads the earlier disk snapshot (lower version, new ReadStateEpoch).
        var pending2 = new HostPendingDecisions();
        await using var reg2 = await HostSessionRegistry.OpenAsync(crashSnapshot, pending2, token);
        var restarted = Assert.Single(reg2.List(), item => item.SessionId == "unflushed-1");
        Assert.True(restarted.ReadStateVersion < unflushedResponse.ReadStateVersion);
        Assert.NotEqual(unflushedResponse.ReadStateEpoch, restarted.ReadStateEpoch);
        var resolved = tracker.Resolve("unflushed-1", restarted);
        Assert.False(resolved.ManualUnread);
        Assert.Equal(restarted.ReadStateVersion, resolved.ReadStateVersion);
    }

    [Fact]
    public async Task Tui_UnreadState_TracksBackgroundCompletions_AutoAcknowledgesOnFocus_AndSupportsCommands()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);

        var first = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        var second = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        using var chat = new ChatWindow(ctx, first, HarnessHome.Resolve(_homeDir));
        chat.AddPane(second, SplitOrientation.Vertical);
        chat.FocusPane(0);
        chat.DrainUi();

        second.Session.Append(new TurnEndPayload(1, new TurnEndReason.Error(new LlmFailure("failed", "SERVER", 500))));
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[!] ",
            Ct,
            () => chat.DrainUi());
        Assert.Equal("", chat.UnreadMarker(first.Id.Value));

        TuiTestHarness.PressCtrl(chat, ConsoleKey.X);
        TuiTestHarness.Press(chat, ConsoleKey.W);
        chat.DrainUi();
        var overviewFrame = TuiTestHarness.DrawFrame(chat);
        Assert.Contains($"[!] {second.Id.Value}", overviewFrame, StringComparison.Ordinal);
        TuiTestHarness.Press(chat, ConsoleKey.Escape);

        chat.FocusPane(1);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "",
            Ct,
            () => chat.DrainUi());

        chat.RunSlashCommand(chat.InputPane, $"/session unread {second.Id.Value}");
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[!] "
                && chat.InputPane.SnapshotLines().Any(line => line.Contains($"marked unread: {second.Id.Value}", StringComparison.Ordinal)),
            Ct,
            () => chat.DrainUi());

        chat.RunSlashCommand(chat.InputPane, $"/session read {second.Id.Value}");
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "",
            Ct,
            () => chat.DrainUi());
    }

    [Fact]
    public async Task Tui_UnreadState_UpdatesWhenBackgroundPanePausedInHistory_AndPreservesManualUnreadAcrossAutoAck()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);

        var first = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        var second = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        for (var i = 0; i < 3; i++)
        {
            second.Session.Append(new TurnStartPayload(i + 1));
            second.Session.Append(new TurnEndPayload(i + 1, new TurnEndReason.Completed()));
        }
        using var chat = new ChatWindow(ctx, first, HarnessHome.Resolve(_homeDir));
        chat.AddPane(second, SplitOrientation.Vertical);
        chat.PaneById(1).ShowHistoryWindow(0, 2);
        chat.FocusPane(0);
        chat.DrainUi();

        second.Session.Append(new TurnEndPayload(4, new TurnEndReason.Error(new LlmFailure("paused fail", "SERVER", 500))));
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[!] ",
            Ct,
            () => chat.DrainUi());

        chat.RunSlashCommand(chat.InputPane, $"/session unread {second.Id.Value}");
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[!] "
                && chat.InputPane.SnapshotLines().Any(line => line.Contains($"marked unread: {second.Id.Value}", StringComparison.Ordinal)),
            Ct,
            () => chat.DrainUi());

        second.Session.Append(new TurnEndPayload(5, new TurnEndReason.Completed()));
        await TuiTestHarness.WaitUntilAsync(
            () => chat.UnreadMarker(second.Id.Value) == "[•] ",
            Ct,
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
        var agent = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        var createdAt = agent.Session.Header.CreatedAt;

        var sessionChanges = 0;
        await using var local1 = new LocalTuiSessions(null, agents, ctx, home);
        local1.SessionChanged += _ => Interlocked.Increment(ref sessionChanges);
        local1.RecordLocalCompletion(agent.Id.Value, failed: true);
        var afterCompletion = Assert.Single(await local1.ListSummariesAsync(Ct), s => s.SessionId == agent.Id.Value);
        Assert.Equal(1, afterCompletion.CompletedTurn);
        Assert.True(afterCompletion.LastCompletionFailed);
        Assert.True(afterCompletion.LastActivityAt >= createdAt);
        Assert.Equal(1, sessionChanges);

        var ackNull = await local1.SetSessionReadStateAsync(agent.Id.Value, acknowledgeThroughTurn: null, manualUnread: true, Ct);
        Assert.NotNull(ackNull);
        Assert.True(ackNull.ManualUnread);

        // Passing manualUnread: null with acknowledgeThroughTurn preserves manual unread.
        var autoAck = await local1.SetSessionReadStateAsync(agent.Id.Value, acknowledgeThroughTurn: 1, manualUnread: null, Ct);
        Assert.NotNull(autoAck);
        Assert.True(autoAck.ManualUnread);

        await using var local2 = new LocalTuiSessions(null, agents, ctx, home);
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
        using var sessions = new RemoteTuiSessions(client, new Context());
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SessionChanged += change =>
        {
            if (change.Snapshot is not null)
                changed.TrySetResult();
        };
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var updatedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SessionChanged += change =>
        {
            if (change.Session is { SessionId: var id } && id == created.Id && change.Session.CompletedTurn >= 1)
                updatedSignal.TrySetResult();
        };
        var agent = RemoteHostMultiClientTests.Agent(host, created.Id);
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Blocked()));
        await updatedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

        var cached = await sessions.ListSummariesAsync(token);
        var summary = Assert.Single(cached, s => s.SessionId == created.Id);
        Assert.Equal(1, summary.CompletedTurn);
        Assert.True(summary.LastCompletionFailed);
        var vBeforeReadState = summary.ReadStateVersion;

        var markedUnread = await sessions.SetSessionReadStateAsync(created.Id, acknowledgeThroughTurn: null, manualUnread: true, token);
        Assert.NotNull(markedUnread);
        Assert.True(markedUnread.ReadStateVersion > vBeforeReadState);

        // Rename and Delete update the cached summary list and emit SessionChanged immediately.
        await sessions.RenameAsync(created.Id, "renamed remote session", token);
        var renamed = Assert.Single(await sessions.ListSummariesAsync(token), s => s.SessionId == created.Id);
        Assert.Equal("renamed remote session", renamed.Title);

        await sessions.DeleteAsync(created.Id, token);
        Assert.DoesNotContain(await sessions.ListSummariesAsync(token), s => s.SessionId == created.Id);
    }

    [Fact(Timeout = 10000)]
    public async Task LocalTuiSessions_SurvivesUnwritableDirectory_AndFlushesCompletionStateOnDispose()
    {
        var token = TestContext.Current.CancellationToken;
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);

        var home = HarnessHome.Resolve(_homeDir);
        Directory.CreateDirectory(home.Root);
        var blockerFile = home.HostPath;
        await File.WriteAllTextAsync(blockerFile, "not-a-directory", token);

        var agent = await TuiTestHarness.CreateAgentAsync(agents, token);
        var externalSessions = new LocalTuiSessions(null, agents, ctx, home);

        // ChatWindow with injected externalSessions must not dispose it on window exit; TuiRunner/owner disposes later.
        using (var chat = new ChatWindow(ctx, agent, home, sessions: externalSessions))
        {
            agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            chat.DrainUi();
        }

        // Recording state while HostPath is blocked must not fault _saver or break subsequent recovery/final flush.
        externalSessions.RecordLocalCompletion(agent.Id.Value, failed: true, acknowledgeIfNotManualUnread: false);
        await Task.Delay(50, token);
        File.Delete(blockerFile);
        externalSessions.RecordLocalCompletion(agent.Id.Value, failed: false, acknowledgeIfNotManualUnread: false);
        await externalSessions.DisposeAsync();

        await using var reloaded = new LocalTuiSessions(null, agents, ctx, home);
        var listed = await reloaded.ListSummariesAsync(token);
        var restored = Assert.Single(listed, item => item.SessionId == agent.Id.Value);
        Assert.Equal(3, restored.CompletedTurn);
        Assert.False(restored.LastCompletionFailed);
    }

    [Fact(Timeout = 10000)]
    public async Task RemoteTuiSessions_DisposeStopsPushLoopsCleanly_AndTuiRunnerEarlyReturnDisposesSessions()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("rtuidisp", token);
        var client = await host.ConnectAsync("tui-dispose", token);
        var created = await client.CreateSessionAsync(host.Environment.App.Home.Root, token);

        var ctx = new Context();
        var remoteSessions = new RemoteTuiSessions(client, ctx);
        var firstChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remoteSessions.SessionChanged += _ => firstChanged.TrySetResult();
        await firstChanged.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        await remoteSessions.DeleteAsync(created.Id, token);

        // Dispose while push stream is active must stop background loops before disposing _lifetime CTS.
        remoteSessions.Dispose();

        // TuiRunner resume failure early return cleanly disposes its created RemoteTuiSessions without hanging or faulting.
        var exitCode = await TuiRunner.Run(host.Environment.App, host.Environment.App.Home.Root, resumeSessionId: "missing-session-id", localHost: client);
        Assert.Equal(1, exitCode);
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

    public void Dispose() => TempTree.Delete(_homeDir);
}
