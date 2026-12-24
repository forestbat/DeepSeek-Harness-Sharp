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

            // A subsequent remote manual-unread change with unchanged turns must override the cleared pending marker.
            await lease.Client.SessionEditing.SetSessionReadStateAsync(created.Id, acknowledgeThroughTurn: null, manualUnread: true, Ct);
            await GuiTestEnvironment.WaitForAsync(fleet, () => card.HasUnreadCompletion);
            Assert.True(card.HasUnreadCompletion);
        });

    [Fact]
    public async Task Gui_StartupAndOpenChat_DoNotClearUnreadOnPreviousSession_AndAskUserDismissFailureFlushesOnce()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gopenchat", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-open" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
            fleet.Start();
            var client = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var cwd = host.Environment.App.Home.Root;
            var sessionA = await client.Client.CreateSessionAsync(cwd, Ct);
            var sessionB = await client.Client.CreateSessionAsync(cwd, Ct);
            await client.Client.SessionEditing.SetSessionReadStateAsync(sessionA.Id, acknowledgeThroughTurn: null, manualUnread: true, Ct);

            var chat = await HostChatSession.OpenAsync(fleet, cwd, sessionA.Id, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            Assert.Equal(AppPage.Dashboard, viewModel.Page);
            await GuiTestEnvironment.PumpAsync(Task.Delay(100, Ct));
            var nodeA = FindNode(viewModel, sessionA.Id)!;
            Assert.True(nodeA.HasUnreadCompletion);

            // Opening sessionB from Dashboard must not clear sessionA's manual-unread flag before switch completes.
            var nodeB = FindNode(viewModel, sessionB.Id)!;
            viewModel.OpenSessionCommand.Execute(nodeB);
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.CurrentSessionId.Value == sessionB.Id);
            Assert.True(FindNode(viewModel, sessionA.Id)!.HasUnreadCompletion);

            // Dismissing AskUser followed by RPC failure flushes unfinished summary exactly once and never re-opens a blank dialog.
            var shown = 0;
            var shownFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dismissed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.DecisionRequested += decision =>
            {
                shown++;
                decision.Questions[0].CustomText = "dismiss once note";
                shownFirst.TrySetResult();
                return dismissed.Task;
            };
            var agentB = RemoteHostMultiClientTests.Agent(host, sessionB.Id);
            var questions = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            _ = questions.Ask(new AskUserQuestionRequest([new("notes", "Details")], agentB), Ct);
            await GuiTestEnvironment.PumpAsync(shownFirst.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            await fleet.DisposeAsync();
            dismissed.TrySetResult(AskUserQuestionAnswer.Dismissed);
            await GuiTestEnvironment.WaitForAsync(viewModel.Composer, () => viewModel.Composer.Input.Contains("dismiss once note", StringComparison.Ordinal));
            Assert.Equal(1, shown);
            Assert.Equal(1, viewModel.Composer.Input.Split("dismiss once note", StringSplitOptions.None).Length - 1);
        });

    [Fact]
    public async Task Gui_SidebarNode_RenameAndDelete_RoutesToLocalMachineWhileViewingRemoteChat_AndQueuedDraftSurvivesSwitch()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var localHost = await HarnessHostFixture.CreateAsync("gsideloc", Ct);
            await using var remoteHost = await HarnessHostFixture.CreateAsync("gsiderem", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-route" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home),
                options,
                () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(remoteHost.Root, "remote")], options)));
            fleet.Start();
            var localLease = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var remoteLease = await fleet.Find("remote")!.WaitConnectedAsync(Ct);
            var localCwd = localHost.Environment.App.Home.Root;
            var localKeep = await localLease.Client.CreateSessionAsync(localCwd, Ct);
            var localDelete = await localLease.Client.CreateSessionAsync(localCwd, Ct);
            var remoteSession = await remoteLease.Client.CreateSessionAsync(remoteHost.Environment.App.Home.Root, Ct);

            var chat = await HostChatSession.OpenAsync(fleet, localCwd, localKeep.Id, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            viewModel.ShowChatCommand.Execute(null);

            // Prepare a dirty queued edit on localKeep and verify it survives switching to remoteSession and back.
            var keepAgent = (AgentLoopAgent)RemoteHostMultiClientTests.Agent(localHost, localKeep.Id);
            keepAgent.Session.Append(new TurnStartPayload(1));
            var queued = MessageFactory.CreateUserText("queued original");
            keepAgent.Inbox.Append(InboxTargets.NextTurn, queued);
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () => viewModel.Messages.Any(m => m.IsQueued));
            var bubble = Assert.Single(viewModel.Messages, m => m.IsQueued);
            viewModel.BeginQueuedEditCommand.Execute(bubble);
            bubble.QueuedEditDraft = "dirty across switch";

            viewModel.Workspace.Dashboard.OpenCommand.Execute(
                Assert.Single(viewModel.Workspace.Dashboard.AllCards, c => c.Machine == "remote" && c.SessionId == remoteSession.Id));
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.CurrentSessionId.Value == remoteSession.Id);

            // Sidebar node actions operate on the local machine even while viewing a remote session.
            var localNode = FindNode(viewModel, localKeep.Id)!;
            viewModel.BeginRenameCommand.Execute(localNode);
            localNode.RenameDraft = "Local Renamed";
            await GuiTestEnvironment.PumpAsync(viewModel.CommitRenameCommand.ExecuteAsync(localNode));
            Assert.Contains(await localLease.Client.ListHostSessionsAsync(Ct), s => s.SessionId == localKeep.Id && s.Title == "Local Renamed");

            var deleteNode = FindNode(viewModel, localDelete.Id)!;
            await GuiTestEnvironment.PumpAsync(viewModel.DeleteSessionCommand.ExecuteAsync(deleteNode));
            Assert.DoesNotContain(await localLease.Client.ListHostSessionsAsync(Ct), s => s.SessionId == localDelete.Id);

            viewModel.OpenSessionCommand.Execute(localNode);
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.CurrentSessionId.Value == localKeep.Id);
            Assert.Contains("dirty across switch", viewModel.Composer.Input, StringComparison.Ordinal);
        });

    private static SessionNodeViewModel? FindNode(MainViewModel viewModel, string sessionId)
        => viewModel.Workspaces
            .SelectMany(group => group.Sessions)
            .FirstOrDefault(node => node.SessionId.Value == sessionId);

    [Fact]
    public async Task Gui_AskUser_PreservesRetryabilityOnSubmitAndOnlineCancelFailure_AndRetriesDismissCancelOnReconnect()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gaskretry", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var fastReconnect = FleetConnectionTests.TestOptions with
            {
                ClientName = "ux-gui-ask-retry",
                InitialBackoff = TimeSpan.FromMilliseconds(50),
                MaxBackoff = TimeSpan.FromMilliseconds(150),
            };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home),
                fastReconnect,
                () => new FleetClient([MachineSpec.Local(host.Root)], fastReconnect)));
            fleet.Start();
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            viewModel.QueuedMutationTimeout = TimeSpan.FromMilliseconds(300);
            viewModel.ShowChatCommand.Execute(null);
            var questions = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;

            // 1. Submit failure preserves draft and re-opens dialog for a second successful attempt instead of writing null sentinel.
            var submitAttempt = 0;
            var firstSubmitPrompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstSubmit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondRestoredText = "";
            viewModel.DecisionRequested += async decision =>
            {
                var attempt = Interlocked.Increment(ref submitAttempt);
                if (attempt == 1)
                {
                    decision.Questions[0].CustomText = "keep my answer";
                    firstSubmitPrompted.TrySetResult();
                    await releaseFirstSubmit.Task;
                    return new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], "keep my answer")]);
                }
                secondRestoredText = decision.Questions[0].CustomText;
                return new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], secondRestoredText)]);
            };

            var askTask1 = questions.Ask(
                new AskUserQuestionRequest([new("q1", "Question 1")], RemoteHostMultiClientTests.Agent(host, viewModel.CurrentSessionId.Value)),
                Ct);
            await GuiTestEnvironment.PumpAsync(firstSubmitPrompted.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await host.PauseListenerAsync();
            releaseFirstSubmit.TrySetResult();
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.StatusText.StartsWith("决定提交失败", StringComparison.Ordinal));
            Assert.False(askTask1.IsCompleted);
            Assert.Contains("keep my answer", viewModel.Composer.Input, StringComparison.Ordinal);

            host.ResumeListener(Ct);
            var answer1 = await GuiTestEnvironment.PumpAsync(askTask1.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.Equal("keep my answer", secondRestoredText);
            Assert.Equal("keep my answer", Assert.Single(answer1.Answers).Custom);

            // 2. Offline dismiss flushes draft once, suppresses popup while offline, and retries cancel RPC on reconnect.
            await using var dismissFleetHost = await HarnessHostFixture.CreateAsync("gaskoff", Ct);
            await using var dismissGui = await GuiTestEnvironment.CreateIsolatedAsync();
            await using var dismissFleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(dismissGui.App.Home),
                fastReconnect,
                () => new FleetClient([MachineSpec.Local(dismissFleetHost.Root)], fastReconnect)));
            dismissFleet.Start();
            var dismissChat = await HostChatSession.OpenAsync(dismissFleet, dismissFleetHost.Environment.App.Home.Root, null, Ct);
            await using var dismissVm = new MainViewModel(dismissGui.App, dismissChat);
            dismissVm.QueuedMutationTimeout = TimeSpan.FromMilliseconds(300);
            var dismissQuestions = dismissFleetHost.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;

            var dismissShown = 0;
            var dismissOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var triggerDismiss = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dismissVm.DecisionRequested += decision =>
            {
                dismissShown++;
                decision.Questions[0].CustomText = "offline dismiss note";
                dismissOpened.TrySetResult();
                return triggerDismiss.Task;
            };
            var askTask2 = dismissQuestions.Ask(
                new AskUserQuestionRequest([new("q2", "Dismiss online")], RemoteHostMultiClientTests.Agent(dismissFleetHost, dismissVm.CurrentSessionId.Value)),
                Ct);
            await GuiTestEnvironment.PumpAsync(dismissOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await dismissFleetHost.PauseListenerAsync();
            triggerDismiss.TrySetResult(AskUserQuestionAnswer.Dismissed);
            await GuiTestEnvironment.WaitForAsync(
                dismissVm,
                () => dismissVm.Composer.Input.Contains("offline dismiss note", StringComparison.Ordinal)
                    && dismissVm.StatusText.StartsWith("取消请求将在重连后重试", StringComparison.Ordinal));
            Assert.Equal(1, dismissShown);

            dismissFleetHost.ResumeListener(Ct);
            var dismissedAnswer = await GuiTestEnvironment.PumpAsync(askTask2.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.True(dismissedAnswer.IsDismissed);
            Assert.Equal(1, dismissShown);

            // 3. Connected host rejecting cancel (legacy capability missing) clears null sentinel so user can still submit.
            await using var legacyHost = await HarnessHostFixture.CreateAsync("gaskleg", Ct, hiddenCapabilities: [DecisionProtocol.Capability]);
            await using var legacyGui = await GuiTestEnvironment.CreateIsolatedAsync();
            await using var legacyFleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(legacyGui.App.Home),
                fastReconnect,
                () => new FleetClient([MachineSpec.Local(legacyHost.Root)], fastReconnect)));
            legacyFleet.Start();
            var legacyChat = await HostChatSession.OpenAsync(legacyFleet, legacyHost.Environment.App.Home.Root, null, Ct);
            await using var legacyVm = new MainViewModel(legacyGui.App, legacyChat);
            var legacyQuestions = legacyHost.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var legacyAttempt = 0;
            legacyVm.DecisionRequested += decision => Task.FromResult<object?>(
                Interlocked.Increment(ref legacyAttempt) == 1
                    ? AskUserQuestionAnswer.Dismissed
                    : new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], "fallback submit")]));
            var askTask3 = legacyQuestions.Ask(
                new AskUserQuestionRequest([new("q3", "Legacy cancel fallback")], RemoteHostMultiClientTests.Agent(legacyHost, legacyVm.CurrentSessionId.Value)),
                Ct);
            var answer3 = await GuiTestEnvironment.PumpAsync(askTask3.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.Equal("fallback submit", Assert.Single(answer3.Answers).Custom);
            Assert.Equal(2, legacyAttempt);
        });

    [Fact]
    public async Task Gui_QueuedEditAndCancel_TimeoutRestoresDraftAndReleasesSuppressKey()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gqto", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-qto" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            viewModel.QueuedMutationTimeout = TimeSpan.FromMilliseconds(80);
            viewModel.ShowChatCommand.Execute(null);

            var agent = (AgentLoopAgent)RemoteHostMultiClientTests.Agent(host, chat.Id.Value);
            agent.Session.Append(new TurnStartPayload(1));
            var queued = MessageFactory.CreateUserText("offline queued original");
            agent.Inbox.Append(InboxTargets.NextTurn, queued);
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () => viewModel.Messages.Any(m => m.IsQueued));
            var bubble = Assert.Single(viewModel.Messages, m => m.IsQueued);

            viewModel.BeginQueuedEditCommand.Execute(bubble);
            bubble.QueuedEditDraft = "edited while disconnected";
            await host.PauseListenerAsync();
            await GuiTestEnvironment.PumpAsync(viewModel.CommitQueuedEditCommand.ExecuteAsync(bubble));

            Assert.Contains("edited while disconnected", viewModel.Composer.Input, StringComparison.Ordinal);
            Assert.Contains("超时或已取消", viewModel.StatusText, StringComparison.Ordinal);

            // Reconnect and claim: released suppress key must let normal queue disappearance/reclaim finish cleanly.
            host.ResumeListener(Ct);
            _ = agent.Inbox.Claim(InboxTargets.NextTurn, 1);
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () => !viewModel.Messages.Any(m => m.IsQueued));
        });

    [Fact]
    public async Task PendingReadStateTracker_And_DashboardViewModel_PreserveManualUnreadAcrossStaleSnapshots()
        => await HeadlessGui.RunAsync(async () =>
        {
            static RemoteSessionSummary Summary(string id, int completed, int read, bool manualUnread) => new()
            {
                Header = new SessionHeader { Id = SessionId.Create(id), Version = SessionHeader.SessionFormatVersion, CreatedAt = 1_700_000_000_000, Cwd = "/tmp", IsSeeded = false },
                Status = "Idle",
                LastActivityAt = 1_700_000_000_000,
                CompletedTurn = completed,
                ReadTurn = read,
                ManualUnread = manualUnread,
            };

            var tracker = new PendingReadStateTracker<string>(StringComparer.Ordinal);
            var baseline = Summary("s1", 1, 1, manualUnread: false);
            var markUnreadResp = Summary("s1", 1, 1, manualUnread: true);
            var (reqSeq, capturedBaseline) = tracker.BeginRequest("s1", baseline);
            var staleFleetNewTurn = Summary("s1", 2, 1, manualUnread: false);
            Assert.True(tracker.TryComplete("s1", reqSeq, baseline, markUnreadResp, capturedBaseline, staleFleetNewTurn, out var completed));
            Assert.True(completed.ManualUnread);

            // Incoming stale snapshot with advanced turns but ManualUnread=false must keep pending ManualUnread=true.
            var resolvedStale = tracker.Resolve("s1", staleFleetNewTurn);
            Assert.True(resolvedStale.ManualUnread);
            Assert.Equal(2, resolvedStale.CompletedTurn);

            // Once Fleet catches up with ManualUnread=true, Resolve clears pending.
            var caughtUp = tracker.Resolve("s1", Summary("s1", 2, 1, manualUnread: true));
            Assert.True(caughtUp.ManualUnread);
            tracker.Remove("s1");

            // Newer BeginRequest invalidates earlier response; DashboardViewModel.CompleteReadStateUpdate rejects stale response and does not emit SessionReadStateChanged.
            await using var host = await HarnessHostFixture.CreateAsync("gdashstale", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-dash" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
            fleet.Start();
            var lease = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var created = await lease.Client.CreateSessionAsync(host.Environment.App.Home.Root, Ct);
            using var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, created.Id, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            await GuiTestEnvironment.WaitForAsync(viewModel.Workspace.Dashboard, () => viewModel.Workspace.Dashboard.AllCards.Any(c => c.SessionId == created.Id));

            var card = Assert.Single(viewModel.Workspace.Dashboard.AllCards, c => c.SessionId == created.Id);
            var changedEvents = 0;
            viewModel.Workspace.Dashboard.SessionReadStateChanged += _ => changedEvents++;
            var (olderSeq, olderBaseline) = viewModel.Workspace.Dashboard.BeginReadStateUpdate(card.Machine, card.SessionId, card.Session);
            _ = viewModel.Workspace.Dashboard.BeginReadStateUpdate(card.Machine, card.SessionId, card.Session);
            Assert.False(viewModel.Workspace.Dashboard.CompleteReadStateUpdate(
                card.Machine,
                card.SessionId,
                olderSeq,
                olderBaseline,
                card.Session with { ManualUnread = true }));

            var staleMarkReadTask = viewModel.Workspace.Dashboard.MarkReadCommand.ExecuteAsync(card);
            _ = viewModel.Workspace.Dashboard.BeginReadStateUpdate(card.Machine, card.SessionId, card.Session);
            await GuiTestEnvironment.PumpAsync(staleMarkReadTask);
            Assert.Equal(0, changedEvents);
        });
}
