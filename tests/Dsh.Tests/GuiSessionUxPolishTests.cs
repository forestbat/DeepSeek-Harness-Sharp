using Dsh.Agent;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/** Headless GUI integration tests for draft/AskUser/queued-edit preservation and unread session status. */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class GuiSessionUxPolishTests
{
    private static readonly byte[] OnePixelPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Gui_QueuedMessage_InlineEdit_And_ConsumptionReclaim_PreservesComposerDraft()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            var session = environment.Agent.Session;
            session.Append(new TurnStartPayload(1));
            var queuedItem = MessageFactory.CreateUserText("queued original");
            environment.Agent.Inbox.Append(InboxTargets.NextTurn, queuedItem);

            await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            viewModel.Composer.Input = "unrelated composer draft";
            viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Messages,
                () => viewModel.Messages.Any(message => message.IsQueued),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            var queuedBubble = Assert.Single(viewModel.Messages, message => message.IsQueued);
            Assert.True(queuedBubble.CanManageQueued);

            viewModel.BeginQueuedEditCommand.Execute(queuedBubble);
            Assert.True(queuedBubble.IsEditingQueued);
            queuedBubble.QueuedEditDraft = "queued revised";
            await GuiTestEnvironment.PumpAsync(viewModel.CommitQueuedEditCommand.ExecuteAsync(queuedBubble));
            Assert.False(queuedBubble.IsEditingQueued);
            Assert.Equal("queued revised", Assert.IsType<TextBlock>(environment.Agent.Inbox.NextTurn[0].Content[0]).Text);
            Assert.Equal("unrelated composer draft", viewModel.Composer.Input);

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Messages,
                () => viewModel.Messages.Any(message => message.IsQueued && message.Text == "queued revised"),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            var updatedBubble = Assert.Single(viewModel.Messages, message => message.IsQueued);
            viewModel.BeginQueuedEditCommand.Execute(updatedBubble);
            updatedBubble.QueuedEditDraft = "unsaved reclaimed edit";
            var claimed = environment.Agent.Inbox.Claim(InboxTargets.NextTurn, 1);
            Assert.Single(claimed);

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Messages,
                () => !viewModel.Messages.Any(message => message.IsQueued)
                    && viewModel.Composer.Input.Contains("unrelated composer draft", StringComparison.Ordinal)
                    && viewModel.Composer.Input.Contains("unsaved reclaimed edit", StringComparison.Ordinal),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
        });

    [Fact]
    public async Task Gui_AskUser_ExternalResolution_FlushesUnfinishedAnswersWithoutClobberingDraftAndAttachments()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gask", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var observer = await host.ConnectAsync("peer", Ct);
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-ask" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);

            var shown = new TaskCompletionSource<DecisionViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.DecisionRequested += decision =>
            {
                decision.Closed += value => closed.TrySetResult(value.Result);
                shown.TrySetResult(decision);
                return closed.Task;
            };

            viewModel.AttachImage("shot.png", OnePixelPng, 1, 1);
            viewModel.Composer.Input = "existing draft line";
            viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;

            var agent = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(viewModel.CurrentSessionId)!;
            var service = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var waiting = service.Ask(new AskUserQuestionRequest(
            [
                new("choice", "Choose", Options: [new("OptionA"), new("OptionB")]),
                new("notes", "Details"),
            ], agent), Ct);

            var dialog = await GuiTestEnvironment.PumpAsync(shown.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            dialog.Questions[0].Options[1].SelectCommand!.Execute(null);
            dialog.Questions[1].CustomText = "unfinished ask note";

            var pending = Assert.Single((await observer.ListPendingAsync(Ct)).Questions, item => item.SessionId == viewModel.CurrentSessionId.Value);
            Assert.True(await observer.RespondQuestionAsync(pending.RequestId, [], Ct, PendingResolutions.Dismissed, "peer_cancelled"));
            await GuiTestEnvironment.PumpAsync(waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await GuiTestEnvironment.PumpAsync(closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            await GuiTestEnvironment.WaitForAsync(
                viewModel,
                () => viewModel.Composer.Input.Contains("unfinished ask note", StringComparison.Ordinal));
            Assert.Single(viewModel.Attachments);
            Assert.Contains("existing draft line", viewModel.Composer.Input, StringComparison.Ordinal);
            Assert.Contains("OptionB", viewModel.Composer.Input, StringComparison.Ordinal);
            Assert.Contains("unfinished ask note", viewModel.Composer.Input, StringComparison.Ordinal);
        });

    [Fact]
    public async Task Gui_UnreadState_AutoAcknowledgesOnFocus_PreservesManualUnread_AndSupportsCommands()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gunread", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-unread" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));

            fleet.Start();
            var client = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var cwd = host.Environment.App.Home.Root;
            var createdA = await client.Client.CreateSessionAsync(cwd, Ct);
            var createdB = await client.Client.CreateSessionAsync(cwd, Ct);

            var chat = await HostChatSession.OpenAsync(fleet, cwd, createdA.Id, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            viewModel.ShowChatCommand.Execute(null);

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Workspaces,
                () => viewModel.Workspaces.SelectMany(group => group.Sessions).Any(node => node.SessionId.Value == createdB.Id),
                () => $"Wait1 B={createdB.Id}; workspaces={viewModel.Workspaces.Count}; sessions=[{string.Join(',', viewModel.Workspaces.SelectMany(g => g.Sessions).Select(s => s.SessionId.Value))}]; fleet=[{string.Join(',', fleet.Find(MachineSpec.LocalName)?.Sessions.Select(s => s.SessionId) ?? [])}]");

            var agentB = RemoteHostMultiClientTests.Agent(host, createdB.Id);
            agentB.Session.Append(new TurnEndPayload(1, new TurnEndReason.Error(new LlmFailure("boom", "SERVER", 500))));

            var nodeB = FindNode(viewModel, createdB.Id)!;
            await GuiTestEnvironment.WaitForAsync(nodeB, () => nodeB.HasUnreadCompletion);
            Assert.Same(nodeB, FindNode(viewModel, createdB.Id));
            Assert.True(nodeB.IsUnreadFailure);
            Assert.False(nodeB.HasUnreadSuccess);
            Assert.True(nodeB.CanMarkRead);
            var cardB = Assert.Single(viewModel.Workspace.Dashboard.AllCards, card => card.SessionId == createdB.Id);
            Assert.True(cardB.IsUnreadFailure);

            var nodeA = FindNode(viewModel, createdA.Id)!;
            Assert.False(nodeA.HasUnreadCompletion);

            viewModel.OpenSessionCommand.Execute(nodeB);
            await GuiTestEnvironment.WaitForAsync(
                nodeB,
                () => viewModel.CurrentSessionId.Value == createdB.Id && !nodeB.HasUnreadCompletion);

            var focusedNodeB = FindNode(viewModel, createdB.Id)!;
            Assert.Same(nodeB, focusedNodeB);
            Assert.True(focusedNodeB.CanMarkUnread);
            await GuiTestEnvironment.PumpAsync(viewModel.MarkSessionUnreadCommand.ExecuteAsync(focusedNodeB));
            await GuiTestEnvironment.WaitForAsync(nodeB, () => nodeB.HasUnreadCompletion);

            var refreshedAgentB = RemoteHostMultiClientTests.Agent(host, createdB.Id);
            refreshedAgentB.Session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
            await GuiTestEnvironment.PumpAsync(Task.Delay(150, Ct));
            Assert.True(nodeB.HasUnreadCompletion);

            await GuiTestEnvironment.PumpAsync(viewModel.MarkSessionReadCommand.ExecuteAsync(nodeB));
            await GuiTestEnvironment.WaitForAsync(nodeB, () => !nodeB.HasUnreadCompletion);
        });

    [Fact]
    public async Task Gui_AskUser_FailedSubmission_PreservesUnfinishedDraftIntoComposer()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gaskfail", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-ask-fail" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);

            var shown = new TaskCompletionSource<DecisionViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answerGate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prompts = 0;
            viewModel.DecisionRequested += decision =>
            {
                if (prompts++ == 0)
                {
                    shown.TrySetResult(decision);
                    return answerGate.Task;
                }
                return new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
            };

            var agent = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(viewModel.CurrentSessionId)!;
            var service = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            _ = service.Ask(new AskUserQuestionRequest([new("notes", "Details")], agent), Ct);

            var dialog = await GuiTestEnvironment.PumpAsync(shown.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            dialog.Questions[0].CustomText = "keep my answer after rpc failure";
            await fleet.DisposeAsync();
            answerGate.TrySetResult(dialog.BuildAnswer());

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => viewModel.Composer.Input.Contains("keep my answer after rpc failure", StringComparison.Ordinal));
            await GuiTestEnvironment.WaitForAsync(
                viewModel,
                () => viewModel.StatusText.StartsWith("决定提交失败:", StringComparison.Ordinal));
        });

    [Fact]
    public async Task Dashboard_ReadStateUpdate_PreservesPendingStateOverStaleSnapshot_AndUsesCachedSettings()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gdashstale", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-dash-stale" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
            fleet.Start();
            var lease = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var created = await lease.Client.CreateSessionAsync(host.Environment.App.Home.Root, Ct);
            var agent = RemoteHostMultiClientTests.Agent(host, created.Id);
            agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

            var guiSettings = new GuiSettings(gui.App.Home);
            var initialSettings = guiSettings.Load();
            using var dashboard = new DashboardViewModel(fleet, guiSettings, new SessionActions(fleet, gui.App.Home));

            await GuiTestEnvironment.WaitForAsync(
                fleet,
                () => dashboard.Find(MachineSpec.LocalName, created.Id)?.HasUnreadCompletion == true);
            var card = dashboard.Find(MachineSpec.LocalName, created.Id)!;
            Assert.True(card.HasUnreadCompletion);

            // Corrupting disk settings outside GuiSettings must not affect Dashboard.Refresh when snapshot is cached.
            await File.WriteAllTextAsync(gui.App.Home.SettingsFile, "", Ct);
            await GuiTestEnvironment.PumpAsync(dashboard.MarkReadCommand.ExecuteAsync(card));
            Assert.False(card.HasUnreadCompletion);

            dashboard.Refresh();
            Assert.Same(card, dashboard.Find(MachineSpec.LocalName, created.Id));
            Assert.False(card.HasUnreadCompletion);
            Assert.Equal(initialSettings.RecentSessionCount, guiSettings.Load().RecentSessionCount);
        });

    private static SessionNodeViewModel? FindNode(MainViewModel viewModel, string sessionId)
        => viewModel.Workspaces
            .SelectMany(group => group.Sessions)
            .FirstOrDefault(node => node.SessionId.Value == sessionId);
}
