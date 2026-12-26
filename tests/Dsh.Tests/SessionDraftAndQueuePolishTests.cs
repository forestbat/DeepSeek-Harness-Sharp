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
        inbox.Append(InboxTargets.NextTurn, queued);

        Assert.True(inbox.ReplaceText(queued.Id, "edited"));
        var updated = Assert.Single(inbox.NextTurn);
        Assert.Equal(queued.Id, updated.Id);
        Assert.Contains(updated.Content, block => block is TextBlock { Text: "edited" });
        Assert.Contains(updated.Content, block => block is ImageBlock);

        var claimed = inbox.Claim(InboxTargets.NextTurn, 1);
        Assert.Single(claimed);
        Assert.False(inbox.ReplaceText(queued.Id, "too late"));
        Assert.False(inbox.Remove(queued.Id));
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
        var agentB = await CreateAgentAsync(agents);
        var imagePath = Path.Combine(_homeDir, "shot.png");
        Directory.CreateDirectory(_homeDir);
        await File.WriteAllBytesAsync(imagePath, OnePixelPng, Ct);

        using var chat = new ChatWindow(ctx, agentA, home);
        chat.DrainUi();

        Type(chat, $"/attach {imagePath}");
        Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        Type(chat, "draft alpha");
        Assert.Single(chat.InputPane.PendingAttachments);

        agentA.Session.Append(new TurnStartPayload(1));
        var approvalTask = approval.Request(
            new ApprovalRequest(agentA, "bash", ToolCallId.Create("call-1"), null, """{"command":"echo hi"}"""),
            Ct);
        chat.DrainUi();
        Assert.Equal("", chat.InputPane.Input);
        Assert.Empty(chat.InputPane.PendingAttachments);

        Press(chat, ConsoleKey.Y);
        Assert.Equal(ApprovalOutcome.AllowedOnce, await approvalTask);
        Assert.Equal("draft alpha", chat.InputPane.Input);
        Assert.Equal("draft alpha".Length, chat.InputPane.Cursor);
        Assert.Single(chat.InputPane.PendingAttachments);

        chat.InputPane.SwitchAgent(agentB);
        chat.DrainUi();
        Assert.Equal("", chat.InputPane.Input);
        Assert.Empty(chat.InputPane.PendingAttachments);
        Type(chat, "draft beta");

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

        Type(chat, $"/attach {imagePath}");
        Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        Type(chat, "keep existing text");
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

        Type(chat, "2");
        Press(chat, ConsoleKey.Enter);
        Type(chat, "unfinished custom note");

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

        Type(chat, $"/attach {imagePath}");
        Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        chat.InputPane.Input = "keep existing text";
        chat.InputPane.Cursor = 4;

        var singleTask = questions.Ask(
            new AskUserQuestionRequest([new AskUserQuestionItem("q1", "Notes")], agent),
            Ct);
        chat.DrainUi();
        chat.HandlePaste("discarded custom");
        Press(chat, ConsoleKey.Escape);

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
        Type(chat, "2");
        Press(chat, ConsoleKey.Enter);
        Type(chat, "discarded second");
        Press(chat, ConsoleKey.Escape);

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
        var agentB = await CreateAgentAsync(agents);
        var questions = UserQuestionService.Register(ctx);
        var imagePath = Path.Combine(_homeDir, "shot.png");
        Directory.CreateDirectory(_homeDir);
        await File.WriteAllBytesAsync(imagePath, OnePixelPng, Ct);

        using var chat = new ChatWindow(ctx, agentA, home);
        chat.DrainUi();

        Type(chat, $"/attach {imagePath}");
        Press(chat, ConsoleKey.Enter);
        chat.DrainUi();
        Type(chat, "draft alpha");

        var askTask = questions.Ask(
            new AskUserQuestionRequest(
            [
                new AskUserQuestionItem("q1", "Choose mode", Options: [new AskUserQuestionOption("Fast"), new AskUserQuestionOption("Safe")]),
                new AskUserQuestionItem("q2", "Additional notes"),
            ], agentA),
            Ct);
        chat.DrainUi();

        Type(chat, "2");
        Press(chat, ConsoleKey.Enter);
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

        Type(chat, "composer draft");
        chat.RunSlashCommand(chat.InputPane, "/queue edit");
        Assert.Equal("queued original", chat.InputPane.Input);

        chat.InputPane.Input = "queued revised";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;
        Press(chat, ConsoleKey.Enter);
        await WaitUntilAsync(
            () => agent.Inbox.NextTurn is [var first]
                && first.Content.OfType<TextBlock>().Any(block => block.Text == "queued revised"),
            () => chat.DrainUi());
        Assert.Equal("composer draft", chat.InputPane.Input);

        Assert.True(chat.InputPane.BeginEditQueuedMessage(queued.Id.Value));
        chat.InputPane.Input = "reclaimed unsaved edit";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;

        var claimed = agent.Inbox.Claim(InboxTargets.NextTurn, 1);
        Assert.Single(claimed);
        await WaitUntilAsync(
            () => chat.InputPane.Input.Contains("composer draft", StringComparison.Ordinal)
                && chat.InputPane.Input.Contains("reclaimed unsaved edit", StringComparison.Ordinal),
            () => chat.DrainUi());
    }

    [Fact]
    public async Task Tui_QueuedMessage_StaysVisibleAcrossAgentSwitch_AndAfterEdit()
    {
        var (ctx, agents, agentA, home) = await CreateTuiEnvironmentAsync();
        var agentB = await CreateAgentAsync(agents);
        using var chat = new ChatWindow(ctx, agentA, home);
        agentA.Session.Append(new TurnStartPayload(1));
        var queued = MessageFactory.CreateUserText("queued original");
        agentA.Inbox.Append(InboxTargets.NextTurn, queued);
        chat.DrainUi();

        Assert.Contains("⏸ 已排队: queued original", DrawFrame(chat), StringComparison.Ordinal);

        chat.InputPane.SwitchAgent(agentB);
        chat.DrainUi();
        Assert.DoesNotContain("queued original", DrawFrame(chat), StringComparison.Ordinal);

        chat.InputPane.SwitchAgent(agentA);
        chat.DrainUi();
        Assert.Contains("⏸ 已排队: queued original", DrawFrame(chat), StringComparison.Ordinal);

        chat.RunSlashCommand(chat.InputPane, "/queue edit");
        chat.InputPane.Input = "queued revised";
        chat.InputPane.Cursor = chat.InputPane.Input.Length;
        Press(chat, ConsoleKey.Enter);
        await WaitUntilAsync(
            () => DrawFrame(chat).Contains("⏸ 已排队: queued revised", StringComparison.Ordinal),
            () => chat.DrainUi());
    }

    private async Task<(Context Ctx, AgentRegistry Agents, AgentLoopAgent Agent, HarnessHome Home)> CreateTuiEnvironmentAsync()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new FileAttachmentStore(ctx, Path.Combine(_homeDir, "attachments"));
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var agent = await CreateAgentAsync(agents);
        return (ctx, agents, agent, HarnessHome.Resolve(_homeDir));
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

    private static void Type(ChatWindow chat, string text)
    {
        foreach (var character in text)
            chat.HandleKey(new ConsoleKeyInfo(character, ConsoleKey.NoName, false, false, false));
    }

    private static void Press(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));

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
