using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Tui;

namespace Dsh.Tests;

/** Covers Core Inbox text edits, Host queued edit/cancel RPCs, and TUI draft/attachment/AskUser/queue polish. */
[Collection(SerialProcessCollection.Name)]
public sealed class SessionDraftAndQueuePolishTests : IDisposable
{
    private static readonly byte[] OnePixelPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _homeDir = Path.Combine(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-homes"),
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void Core_Inbox_ReplaceText_PreservesNonTextContentAndReturnsFalseOnceClaimed()
    {
        var id = SessionId.Create(Guid.NewGuid().ToString("N"));
        var session = Session.Create(id, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 1700000000000,
            IsSeeded = false,
        });
        var inbox = new Inbox(session, new InboxNotifications());
        var image = new ImageBlock(new ImageAttachmentRef("att-1", "image/png", 10, 2, 2, "shot.png"));
        var queued = MessageFactory.CreateUserMessage([new TextBlock("initial"), image]);
        var discardedCount = 0;
        var discardInbox = new Inbox(session, new InboxNotifications
        {
            Discarded = _ => discardedCount++,
        });
        discardInbox.Append(InboxTargets.NextTurn, queued);

        Assert.True(discardInbox.ReplaceText(queued.Id, "edited"));
        Assert.Equal(0, discardedCount);
        var splice = Assert.IsType<InboxSplicePayload>(session.SnapshotEvents().Last(ev => ev.Type == SessionEventTypes.AgentInboxSpliced).Data);
        Assert.Equal("edited", splice.Outcome);
        var updated = Assert.Single(discardInbox.NextTurn);
        Assert.Equal(queued.Id, updated.Id);
        Assert.Contains(updated.Content, block => block is TextBlock { Text: "edited" });
        Assert.Contains(updated.Content, block => block is ImageBlock);

        var claimed = discardInbox.Claim(InboxTargets.NextTurn, 1);
        Assert.Single(claimed);
        Assert.False(discardInbox.ReplaceText(queued.Id, "too late"));
        Assert.False(discardInbox.Remove(queued.Id));

        var canceled = MessageFactory.CreateUserText("to cancel");
        discardInbox.Append(InboxTargets.NextTurn, canceled);
        Assert.True(discardInbox.Remove(canceled.Id));
        Assert.Equal(1, discardedCount);
        var cancelSplice = Assert.IsType<InboxSplicePayload>(session.SnapshotEvents().Last(ev => ev.Type == SessionEventTypes.AgentInboxSpliced).Data);
        Assert.Equal("canceled", cancelSplice.Outcome);
    }

    [Fact(Timeout = 10000)]
    public async Task Host_SessionEditing_QueuedMessageEditAndCancel_TracksConsumption()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("hqueue", token);
        var client = await host.ConnectAsync("editor", token);
        var created = await client.CreateSessionAsync(host.Environment.App.Home.Root, token);
        var agent = (AgentLoopAgent)RemoteHostMultiClientTests.Agent(host, created.Id);
        agent.Session.Append(new TurnStartPayload(1));
        var first = MessageFactory.CreateUserText("queued alpha");
        var second = MessageFactory.CreateUserText("queued beta");
        agent.Inbox.Append(InboxTargets.NextTurn, first);
        agent.Inbox.Append(InboxTargets.NextTurn, second);

        var editResult = await client.SessionEditing.EditQueuedMessageAsync(created.Id, first.Id.Value, "alpha edited", Ct);
        Assert.True(editResult.Changed);
        Assert.Equal("edited", editResult.Status);
        Assert.Equal("alpha edited", Assert.IsType<TextBlock>(agent.Inbox.NextTurn[0].Content[0]).Text);

        var cancelResult = await client.SessionEditing.CancelQueuedMessageAsync(created.Id, second.Id.Value, Ct);
        Assert.True(cancelResult.Changed);
        Assert.Equal("canceled", cancelResult.Status);
        Assert.Single(agent.Inbox.NextTurn);

        var claimed = agent.Inbox.Claim(InboxTargets.NextTurn, 1);
        Assert.Single(claimed);

        var missedEdit = await client.SessionEditing.EditQueuedMessageAsync(created.Id, first.Id.Value, "after claim", Ct);
        Assert.False(missedEdit.Changed);
        Assert.Equal("consumed", missedEdit.Status);

        var missedCancel = await client.SessionEditing.CancelQueuedMessageAsync(created.Id, first.Id.Value, Ct);
        Assert.False(missedCancel.Changed);
        Assert.Equal("consumed", missedCancel.Status);
    }

    [Fact]
    public async Task Tui_ChatPane_ChoicePromptAndSwitchAgent_PreserveInputCursorAndAttachments()
    {
        var (ctx, agents, agentA, home) = await CreateTuiEnvironmentAsync();
        var approval = ApprovalService.Register(ctx);
        var agentB = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        var imagePath = Path.Combine(_homeDir, "shot.png");
        Directory.CreateDirectory(_homeDir);
        await File.WriteAllBytesAsync(imagePath, OnePixelPng, Ct);

        using var chat = new ChatWindow(ctx, agentA, home);
        chat.DrainUi();

        TuiTestHarness.Type(chat, $"/attach {imagePath}");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        TuiTestHarness.Type(chat, "draft alpha");
        Assert.Single(chat.InputPane.PendingAttachments);

        agentA.Session.Append(new TurnStartPayload(1));
        var approvalTask = approval.Request(
            new ApprovalRequest(agentA, "bash", ToolCallId.Create("call-1"), null, """{"command":"echo hi"}"""),
            Ct);
        chat.DrainUi();
        Assert.Equal("", chat.InputPane.Input);
        Assert.Empty(chat.InputPane.PendingAttachments);

        TuiTestHarness.Press(chat, ConsoleKey.Y);
        Assert.Equal(ApprovalOutcome.AllowedOnce, await approvalTask);
        Assert.Equal("draft alpha", chat.InputPane.Input);
        Assert.Equal("draft alpha".Length, chat.InputPane.Cursor);
        Assert.Single(chat.InputPane.PendingAttachments);

        chat.InputPane.SwitchAgent(agentB);
        chat.DrainUi();
        Assert.Equal("", chat.InputPane.Input);
        Assert.Empty(chat.InputPane.PendingAttachments);
        TuiTestHarness.Type(chat, "draft beta");

        chat.InputPane.SwitchAgent(agentA);
        chat.DrainUi();
        Assert.Equal("draft alpha", chat.InputPane.Input);
        Assert.Equal("draft alpha".Length, chat.InputPane.Cursor);
        Assert.Single(chat.InputPane.PendingAttachments);

        chat.InputPane.SwitchAgent(agentB);
        chat.DrainUi();
        Assert.Equal("draft beta", chat.InputPane.Input);
        Assert.Empty(chat.InputPane.PendingAttachments);
    }

    [Fact]
    public async Task Tui_AskUser_ExternalCancel_FlushesUnfinishedAnswersWithoutClobberingDraftAndAttachments()
    {
        var (ctx, _, agent, home) = await CreateTuiEnvironmentAsync();
        var questions = UserQuestionService.Register(ctx);
        var imagePath = Path.Combine(_homeDir, "shot.png");
        Directory.CreateDirectory(_homeDir);
        await File.WriteAllBytesAsync(imagePath, OnePixelPng, Ct);

        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        TuiTestHarness.Type(chat, $"/attach {imagePath}");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        TuiTestHarness.Type(chat, "keep existing text");
        Assert.Single(chat.InputPane.PendingAttachments);

        using var cancelSource = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var askTask = questions.Ask(
            new AskUserQuestionRequest(
            [
                new AskUserQuestionItem("q1", "Choose mode", Options: [new AskUserQuestionOption("Fast"), new AskUserQuestionOption("Safe")]),
                new AskUserQuestionItem("q2", "Additional notes"),
            ], agent),
            cancelSource.Token);
        chat.DrainUi();

        TuiTestHarness.Type(chat, "2");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        TuiTestHarness.Type(chat, "unfinished custom note");

        await cancelSource.CancelAsync();
        var questionError = await Assert.ThrowsAsync<UserQuestionException>(() => askTask);
        Assert.Equal(UserQuestionException.AskAborted, questionError.Code);
        chat.DrainUi();

        Assert.Single(chat.InputPane.PendingAttachments);
        Assert.Contains("keep existing text", chat.InputPane.Input, StringComparison.Ordinal);
        Assert.Contains("Safe", chat.InputPane.Input, StringComparison.Ordinal);
        Assert.Contains("unfinished custom note", chat.InputPane.Input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tui_AskUser_Escape_DiscardsSingleAndMultiQuestionEdits_AndRestoresDraftCursorAndAttachments()
    {
        var (ctx, _, agent, home) = await CreateTuiEnvironmentAsync();
        var questions = UserQuestionService.Register(ctx);
        var imagePath = Path.Combine(_homeDir, "shot.png");
        Directory.CreateDirectory(_homeDir);
        await File.WriteAllBytesAsync(imagePath, OnePixelPng, Ct);

        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        TuiTestHarness.Type(chat, $"/attach {imagePath}");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        chat.InputPane.Input = "keep existing text";
        chat.InputPane.Cursor = 4;

        var singleTask = questions.Ask(
            new AskUserQuestionRequest([new AskUserQuestionItem("q1", "Notes")], agent),
            Ct);
        chat.DrainUi();
        chat.HandlePaste("discarded custom");
        TuiTestHarness.Press(chat, ConsoleKey.Escape);

        var singleAnswer = await singleTask;
        Assert.True(singleAnswer.IsDismissed);
        Assert.Empty(singleAnswer.Answers);
        Assert.Equal("keep existing text", chat.InputPane.Input);
        Assert.Equal(4, chat.InputPane.Cursor);
        Assert.Single(chat.InputPane.PendingAttachments);

        var multiTask = questions.Ask(
            new AskUserQuestionRequest(
            [
                new AskUserQuestionItem("q1", "Choose mode", Options: [new AskUserQuestionOption("Fast"), new AskUserQuestionOption("Safe")]),
                new AskUserQuestionItem("q2", "Additional notes"),
            ], agent),
            Ct);
        chat.DrainUi();
        TuiTestHarness.Type(chat, "2");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        TuiTestHarness.Type(chat, "discarded second");
        TuiTestHarness.Press(chat, ConsoleKey.Escape);

        var multiAnswer = await multiTask;
        Assert.True(multiAnswer.IsDismissed);
        Assert.Empty(multiAnswer.Answers);
        Assert.Equal("keep existing text", chat.InputPane.Input);
        Assert.Equal(4, chat.InputPane.Cursor);
        Assert.Single(chat.InputPane.PendingAttachments);
    }

    [Fact]
    public async Task Tui_AskUser_SwitchAgent_FlushesUnfinishedAnswersIntoOutgoingSessionDraft()
    {
        var (ctx, agents, agentA, home) = await CreateTuiEnvironmentAsync();
        var agentB = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        var questions = UserQuestionService.Register(ctx);
        var imagePath = Path.Combine(_homeDir, "shot.png");
        Directory.CreateDirectory(_homeDir);
        await File.WriteAllBytesAsync(imagePath, OnePixelPng, Ct);

        using var chat = new ChatWindow(ctx, agentA, home);
        chat.DrainUi();

        TuiTestHarness.Type(chat, $"/attach {imagePath}");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        TuiTestHarness.Type(chat, "draft alpha");

        var askTask = questions.Ask(
            new AskUserQuestionRequest(
            [
                new AskUserQuestionItem("q1", "Choose mode", Options: [new AskUserQuestionOption("Fast"), new AskUserQuestionOption("Safe")]),
                new AskUserQuestionItem("q2", "Additional notes"),
            ], agentA),
            Ct);
        chat.DrainUi();

        TuiTestHarness.Type(chat, "2");
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        chat.HandlePaste("pasted unfinished note");

        chat.InputPane.SwitchAgent(agentB);
        var answer = await askTask;
        Assert.True(answer.IsDismissed);
        Assert.Equal("", chat.InputPane.Input);
        Assert.Empty(chat.InputPane.PendingAttachments);

        chat.InputPane.SwitchAgent(agentA);
        Assert.Single(chat.InputPane.PendingAttachments);
        Assert.Contains("draft alpha", chat.InputPane.Input, StringComparison.Ordinal);
        Assert.Contains("Safe", chat.InputPane.Input, StringComparison.Ordinal);
        Assert.Contains("pasted unfinished note", chat.InputPane.Input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tui_QueuedMessage_InlineEdit_And_ConsumptionReclaim_PreservesDraft()
    {
        var (ctx, _, agent, home) = await CreateTuiEnvironmentAsync();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        var queued = MessageFactory.CreateUserText("queued original");
        agent.Inbox.Append(InboxTargets.NextTurn, queued);
        chat.DrainUi();

        TuiTestHarness.Type(chat, "composer draft");
        chat.RunSlashCommand(chat.InputPane, "/queue edit");
        Assert.Equal("queued original", chat.InputPane.Input);

        chat.InputPane.Input = "queued revised";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        await TuiTestHarness.WaitUntilAsync(
            () => agent.Inbox.NextTurn is [var first]
                && first.Content.OfType<TextBlock>().Any(block => block.Text == "queued revised"),
            Ct,
            () => chat.DrainUi());
        Assert.Equal("composer draft", chat.InputPane.Input);

        Assert.Equal(ChatPane.QueuedActionResult.Succeeded, chat.InputPane.BeginEditQueuedMessage(queued.Id.Value));
        chat.InputPane.Input = "reclaimed unsaved edit";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;

        var claimed = agent.Inbox.Claim(InboxTargets.NextTurn, 1);
        Assert.Single(claimed);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.Input.Contains("composer draft", StringComparison.Ordinal)
                && chat.InputPane.Input.Contains("reclaimed unsaved edit", StringComparison.Ordinal),
            Ct,
            () => chat.DrainUi());
    }

    [Fact]
    public async Task Tui_QueuedMessage_InlineEdit_IsNotHijackedByOverlays_AndExpandsMentions_AndPreservesQuestionDrafts()
    {
        var (ctx, agents, agentA, home) = await CreateTuiEnvironmentAsync();
        var agentB = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        agentB.Session.Rename("TargetSession");
        var questions = UserQuestionService.Register(ctx);
        using var chat = new ChatWindow(ctx, agentA, home);
        agentA.Session.Append(new TurnStartPayload(1));
        var slashQueued = MessageFactory.CreateUserText("/status");
        var mentionQueued = MessageFactory.CreateUserText("check later");
        agentA.Inbox.Append(InboxTargets.NextTurn, slashQueued);
        agentA.Inbox.Append(InboxTargets.NextTurn, mentionQueued);
        chat.DrainUi();

        // Refresh loaded session summaries so @mention expansion has TargetSession without blocking.
        await chat.RefreshSessionSummariesAsync();
        chat.DrainUi();

        // Editing a slash-prefixed queued message must not open CommandMenu or hijack Tab/Enter.
        Assert.Equal(ChatPane.QueuedActionResult.Succeeded, chat.InputPane.BeginEditQueuedMessage(slashQueued.Id.Value));
        chat.InputPane.Input = "";
        chat.InputPane.Cursor = 0;
        TuiTestHarness.Type(chat, "/model foo");
        Assert.False(chat.InputPane.HasOverlay);
        TuiTestHarness.Press(chat, ConsoleKey.Tab);
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        await TuiTestHarness.WaitUntilAsync(
            () => agentA.Inbox.NextTurn is [var updatedSlash, _]
                && updatedSlash.Content.OfType<TextBlock>().Any(block => block.Text == "/model foo"),
            Ct,
            () => chat.DrainUi());

        // Committing a queued edit expands @session mentions along the same path as regular send.
        Assert.Equal(ChatPane.QueuedActionResult.Succeeded, chat.InputPane.BeginEditQueuedMessage(mentionQueued.Id.Value));
        chat.InputPane.Input = "see @TargetSession";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;
        TuiTestHarness.Press(chat, ConsoleKey.Enter);
        await TuiTestHarness.WaitUntilAsync(
            () => agentA.Inbox.NextTurn.Any(msg => msg.Id == mentionQueued.Id
                && msg.Content.OfType<TextBlock>().Any(block => block.Text.Contains(agentB.Id.Value, StringComparison.Ordinal))),
            Ct,
            () => chat.DrainUi());

        // Switching sessions while BOTH AskUser and a dirty queued edit are active keeps both drafts intact.
        Assert.Equal(ChatPane.QueuedActionResult.Succeeded, chat.InputPane.BeginEditQueuedMessage(slashQueued.Id.Value));
        chat.InputPane.Input = "unsaved queued edit";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;
        var askTask = questions.Ask(
            new AskUserQuestionRequest([new AskUserQuestionItem("notes", "Question note")], agentA),
            Ct);
        chat.DrainUi();
        chat.HandlePaste("unfinished ask text");

        chat.InputPane.SwitchAgent(agentB);
        var answer = await askTask;
        Assert.True(answer.IsDismissed);

        chat.InputPane.SwitchAgent(agentA);
        Assert.Contains("unsaved queued edit", chat.InputPane.Input, StringComparison.Ordinal);
        Assert.Contains("unfinished ask text", chat.InputPane.Input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tui_ChatPane_PausedInHistory_TracksLiveInboxUpdatesAndClearsAfterClaimOnReload()
    {
        var (ctx, _, agent, home) = await CreateTuiEnvironmentAsync();
        using var chat = new ChatWindow(ctx, agent, home);
        for (var i = 0; i < 4; i++)
        {
            agent.Session.Append(new TurnStartPayload(i + 1));
            agent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"msg-{i}")), new SurfaceOp.Append());
            agent.Session.Append(new TurnEndPayload(i + 1, new TurnEndReason.Completed()));
        }
        chat.DrainUi();

        // Pause viewport in earlier history window (_blockTo < Session.Seq).
        chat.InputPane.ShowHistoryWindow(0, 3);
        Assert.True(chat.InputPane.HasNewerHistory);

        // Enqueue a pending message while idle & paused: live inbox splice updates queued tail immediately.
        var queued = MessageFactory.CreateUserText("idle paused queued");
        agent.Inbox.Append(InboxTargets.NextTurn, queued);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.SnapshotLines().Any(line => line.Contains("⏸ 已排队: idle paused queued", StringComparison.Ordinal)),
            Ct,
            () => chat.DrainUi());

        // Claim the message and reload the newer history window: stale queued message must not persist.
        agent.Inbox.Claim(InboxTargets.NextTurn, 1);
        chat.DrainUi();
        Assert.Empty(chat.InputPane.QueuedMessages);
        Assert.DoesNotContain(chat.InputPane.SnapshotLines(), line => line.Contains("⏸ 已排队:", StringComparison.Ordinal));
        Assert.True(chat.InputPane.LoadNewerHistoryTo(agent.Session.Seq));
        Assert.Empty(chat.InputPane.QueuedMessages);
    }

    [Fact]
    public async Task Tui_ChatPane_StreamingChunksAndSubagentResult_KeepQueuedTailWithoutTranscriptChurn()
    {
        var (ctx, _, agent, home) = await CreateTuiEnvironmentAsync();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        var queued = MessageFactory.CreateUserText("queued during stream");
        agent.Inbox.Append(InboxTargets.NextTurn, queued);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.SnapshotLines().Any(line => line.Contains("⏸ 已排队: queued during stream", StringComparison.Ordinal)),
            Ct,
            () => chat.DrainUi());

        var queuedVersion = chat.InputPane.Renderer.QueuedVersion;
        for (var i = 0; i < 10; i++)
            agent.Session.Append(new AssistantChunkPayload(1, 0, new StreamChunk.TextDelta(0, $"chunk-{i} ")));
        var callId = ToolCallId.Create("call-subagent-1");
        agent.Session.Append(new ToolCallPayload(1, 0, callId, "agent", """{"description":"subagent-task"}"""));
        agent.Session.Append(new ToolResultPayload(
            1,
            0,
            MessageFactory.CreateToolResultMessage(callId, [new TextBlock("done")], isError: false),
            null), new SurfaceOp.Append());
        chat.DrainUi();

        Assert.Equal(queuedVersion, chat.InputPane.Renderer.QueuedVersion);
        Assert.Contains(chat.InputPane.SnapshotLines(), line => line.Contains("⏸ 已排队: queued during stream", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tui_RemotePausedHistory_AppliesLiveAndTrailingInboxSplice()
    {
        await using var host = await HarnessHostFixture.CreateAsync("tuirempause", Ct);
        var client = await host.ConnectAsync("tui-remote-paused", Ct);
        var created = await client.CreateSessionAsync(host.Environment.App.Home.Root, Ct);
        var hostAgent = (AgentLoopAgent)RemoteHostMultiClientTests.Agent(host, created.Id);
        for (var i = 0; i < 4; i++)
        {
            hostAgent.Session.Append(new TurnStartPayload(i + 1));
            hostAgent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"remote-msg-{i}")), new SurfaceOp.Append());
            hostAgent.Session.Append(new TurnEndPayload(i + 1, new TurnEndReason.Completed()));
        }

        var clientCtx = new Context();
        _ = new SessionStore(clientCtx);
        CommandsService.Register(clientCtx);
        using var remoteAgent = await RemoteAgent.OpenAsync(clientCtx, client, created.Id, new AgentOptions("test-provider", "test-model"), Ct);
        using var tuiAgents = new RemoteTuiAgents(client, clientCtx);
        using var tuiSessions = new RemoteTuiSessions(client, clientCtx);
        using var chat = new ChatWindow(clientCtx, remoteAgent, HarnessHome.Resolve(_homeDir), agents: tuiAgents, sessions: tuiSessions);
        chat.DrainUi();

        // Pause viewport before the session tail (_blockTo < Session.Seq) and queue via host Inbox.
        chat.InputPane.ShowHistoryWindow(0, 3);
        Assert.True(chat.InputPane.HasNewerHistory);

        hostAgent.Inbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText("remote paused queued"));
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.SnapshotLines().Any(line => line.Contains("⏸ 已排队: remote paused queued", StringComparison.Ordinal)),
            Ct,
            () => chat.DrainUi());

        // Claim on host clears queued tail cleanly without waiting for newer history page load.
        _ = hostAgent.Inbox.Claim(InboxTargets.NextTurn, 5);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.QueuedMessages.Count == 0
                && !chat.InputPane.SnapshotLines().Any(line => line.Contains("⏸ 已排队: remote paused queued", StringComparison.Ordinal)),
            Ct,
            () => chat.DrainUi());
    }

    [Fact]
    public async Task Tui_CancelQueuedMessage_FailureUpdatesStatusTextAndTranscript()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("tuicancelfail", token, decorateBackend: inner => new FailingCancelBackend(inner));
        var client = await host.ConnectAsync("tui-cancel-fail", token);
        var created = await client.CreateSessionAsync(host.Environment.App.Home.Root, token);
        var hostAgent = (AgentLoopAgent)RemoteHostMultiClientTests.Agent(host, created.Id);
        var queued = MessageFactory.CreateUserText("keep queued on failure");
        hostAgent.Inbox.Append(InboxTargets.NextTurn, queued);

        var clientCtx = new Context();
        _ = new SessionStore(clientCtx);
        CommandsService.Register(clientCtx);
        using var remoteAgent = await RemoteAgent.OpenAsync(clientCtx, client, created.Id, new AgentOptions("test-provider", "test-model"), token);
        using var tuiAgents = new RemoteTuiAgents(client, clientCtx);
        using var tuiSessions = new RemoteTuiSessions(client, clientCtx);
        using var chat = new ChatWindow(clientCtx, remoteAgent, HarnessHome.Resolve(_homeDir), agents: tuiAgents, sessions: tuiSessions);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.QueuedMessages.Count == 1,
            token,
            () => chat.DrainUi());

        var result = await chat.InputPane.CancelQueuedMessageAsync(queued.Id.Value, token);
        Assert.Equal(ChatPane.QueuedActionResult.Failed, result);
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.StatusText.Contains("取消排队消息失败:", StringComparison.Ordinal),
            token,
            () => chat.DrainUi());

        // `/queue cancel` writes the same failure StatusText into transcript when RPC throws.
        chat.RunSlashCommand(chat.InputPane, $"/queue cancel {queued.Id.Value}");
        await TuiTestHarness.WaitUntilAsync(
            () => chat.InputPane.SnapshotLines().Any(line => line.Contains("取消排队消息失败:", StringComparison.Ordinal)),
            token,
            () => chat.DrainUi());
        Assert.Single(hostAgent.Inbox.NextTurn);
    }

    private sealed class FailingCancelBackend(IRemoteHostBackend inner) : IRemoteHostBackend
    {
        private readonly IRemoteSessionEditingBackend _editing = new FailingCancelSessionEditingBackend(inner.SessionEditing!);
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public IRemoteSessionBackend Session => inner.Session;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => inner.InfoAsync(cancellationToken);
        public IRemoteAgentBackend? Agent => inner.Agent;
        public IRemotePtyBackend? Pty => inner.Pty;
        public HostFileSystem? Files => inner.Files;
        public HostGitService? Git => inner.Git;
        public HostNotificationCenter? Notifications => inner.Notifications;
        public IRemoteSessionEditingBackend? SessionEditing => _editing;
        public IRemotePluginsBackend? Plugins => inner.Plugins;
        public IRemoteNetworkBackend? Network => inner.Network;
    }

    private sealed class FailingCancelSessionEditingBackend(IRemoteSessionEditingBackend inner)
        : IRemoteSessionEditingBackend, IRemoteSessionInboxBackend
    {
        private IRemoteSessionInboxBackend InnerInbox => (IRemoteSessionInboxBackend)inner;
        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken) => inner.ExecuteSessionCommandAsync(sessionId, line, cancellationToken);
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken) => inner.ListSessionCommandsAsync(sessionId, cancellationToken);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken) => inner.RenameSessionAsync(sessionId, title, cancellationToken);
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken) => inner.DeleteSessionAsync(sessionId, cancellationToken);
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken) => inner.SetSessionApprovalPolicyAsync(sessionId, policy, cancellationToken);
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken) => inner.ListSubagentsAsync(rootSessionId, cancellationToken);
        public Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken cancellationToken) => inner.ListSessionTimelineAsync(sessionId, cancellationToken);
        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken) => inner.SearchSessionsAsync(query, limit, cancellationToken);
        public Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken) => InnerInbox.EditQueuedMessageAsync(sessionId, messageId, text, cancellationToken);
        public Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken) => throw new InvalidOperationException("cancel failed upstream");
    }

    private async Task<(Context Ctx, AgentRegistry Agents, AgentLoopAgent Agent, HarnessHome Home)> CreateTuiEnvironmentAsync()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new FileAttachmentStore(ctx, Path.Combine(_homeDir, "attachments"));
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var agent = await TuiTestHarness.CreateAgentAsync(agents, Ct);
        return (ctx, agents, agent, HarnessHome.Resolve(_homeDir));
    }

    public void Dispose() => TempTree.Delete(_homeDir);
}
