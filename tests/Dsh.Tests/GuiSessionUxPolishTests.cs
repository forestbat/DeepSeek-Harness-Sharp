using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Workspace;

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
            var firstSubmitFailed = true;
            await using var fleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(gui.App.Home),
                    fastReconnect,
                    () => new FleetClient([MachineSpec.Local(host.Root)], fastReconnect)),
                async (_, _, invokeInner) =>
                {
                    if (firstSubmitFailed)
                    {
                        firstSubmitFailed = false;
                        await host.PauseListenerAsync();
                    }
                    return await invokeInner();
                }));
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
            releaseFirstSubmit.TrySetResult();
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.StatusText.StartsWith("决定提交失败", StringComparison.Ordinal));
            Assert.False(askTask1.IsCompleted);
            Assert.Contains("keep my answer", viewModel.Composer.Input, StringComparison.Ordinal);

            host.ResumeListener(Ct);
            var answer1 = await GuiTestEnvironment.PumpAsync(askTask1.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.Equal("keep my answer", secondRestoredText);
            Assert.Equal("keep my answer", Assert.Single(answer1.Answers).Custom);
            await GuiTestEnvironment.WaitForAsync(viewModel.Composer, () => !viewModel.Composer.Input.Contains("keep my answer", StringComparison.Ordinal));

            // 2. Offline dismiss survives switching to another session and retries cancel RPC on reconnect without reopening.
            await using var dismissFleetHost = await HarnessHostFixture.CreateAsync("gaskoff", Ct);
            await using var dismissGui = await GuiTestEnvironment.CreateIsolatedAsync();
            var firstDismissOffline = true;
            await using var dismissFleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(dismissGui.App.Home),
                    fastReconnect,
                    () => new FleetClient([MachineSpec.Local(dismissFleetHost.Root)], fastReconnect)),
                async (_, _, invokeInner) =>
                {
                    if (firstDismissOffline)
                    {
                        firstDismissOffline = false;
                        await dismissFleetHost.PauseListenerAsync();
                    }
                    return await invokeInner();
                }));
            dismissFleet.Start();
            var dismissLease = await dismissFleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var dismissOtherSession = await dismissLease.Client.CreateSessionAsync(dismissFleetHost.Environment.App.Home.Root, Ct);
            var dismissChat = await HostChatSession.OpenAsync(dismissFleet, dismissFleetHost.Environment.App.Home.Root, null, Ct);
            await using var dismissVm = new MainViewModel(dismissGui.App, dismissChat);
            dismissVm.QueuedMutationTimeout = TimeSpan.FromMilliseconds(300);
            dismissVm.DismissRetryBackoff = _ => TimeSpan.FromMilliseconds(50);
            var dismissOriginSessionId = dismissVm.CurrentSessionId.Value;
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
                new AskUserQuestionRequest([new("q2", "Dismiss online")], RemoteHostMultiClientTests.Agent(dismissFleetHost, dismissOriginSessionId)),
                Ct);
            await GuiTestEnvironment.PumpAsync(dismissOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            triggerDismiss.TrySetResult(AskUserQuestionAnswer.Dismissed);
            await GuiTestEnvironment.WaitForAsync(
                dismissVm,
                () => dismissVm.Composer.Input.Contains("offline dismiss note", StringComparison.Ordinal)
                    && dismissVm.StatusText.StartsWith("取消请求将在重连后重试", StringComparison.Ordinal));
            Assert.Equal(1, dismissShown);

            // Switch to session B while offline, then reconnect and switch back to session A.
            await GuiTestEnvironment.WaitForAsync(dismissVm.Workspaces, () => FindNode(dismissVm, dismissOtherSession.Id) is not null);
            dismissVm.OpenSessionCommand.Execute(FindNode(dismissVm, dismissOtherSession.Id)!);
            await GuiTestEnvironment.WaitForAsync(dismissVm, () => dismissVm.CurrentSessionId.Value == dismissOtherSession.Id);

            dismissFleetHost.ResumeListener(Ct);
            var dismissedAnswer = await GuiTestEnvironment.PumpAsync(askTask2.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.True(dismissedAnswer.IsDismissed);
            dismissVm.OpenSessionCommand.Execute(FindNode(dismissVm, dismissOriginSessionId)!);
            await GuiTestEnvironment.WaitForAsync(dismissVm, () => dismissVm.CurrentSessionId.Value == dismissOriginSessionId);
            await GuiTestEnvironment.PumpAsync(Task.Delay(100, Ct));
            Assert.Equal(1, dismissShown);

            // 3. Connected host lacking cancellation capability disables CancelCommand on UI DecisionViewModel and recovers fallback dismiss.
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
            bool? firstCanCancel = null;
            legacyVm.DecisionRequested += decision =>
            {
                if (Interlocked.Increment(ref legacyAttempt) == 1)
                {
                    firstCanCancel = decision.CancelCommand.CanExecute(null);
                    decision.CancelCommand.Execute(null);
                    Assert.False(decision.IsClosed);
                    return Task.FromResult<object?>(AskUserQuestionAnswer.Dismissed);
                }
                return Task.FromResult<object?>(new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], "fallback submit")]));
            };
            var askTask3 = legacyQuestions.Ask(
                new AskUserQuestionRequest([new("q3", "Legacy cancel fallback")], RemoteHostMultiClientTests.Agent(legacyHost, legacyVm.CurrentSessionId.Value)),
                Ct);
            var answer3 = await GuiTestEnvironment.PumpAsync(askTask3.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.False(firstCanCancel);
            Assert.Equal("fallback submit", Assert.Single(answer3.Answers).Custom);
            Assert.Equal(2, legacyAttempt);

            // 4. Online timeout while State remains Connected re-opens submit dialogs and auto-retries pending dismiss without Fleet.Changed.
            var delayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeoutCalls = 0;
            await using var slowHost = await HarnessHostFixture.CreateAsync("gaskslow", Ct);
            await using var slowGui = await GuiTestEnvironment.CreateIsolatedAsync();
            await using var slowFleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(slowGui.App.Home),
                    fastReconnect,
                    () => new FleetClient([MachineSpec.Local(slowHost.Root)], fastReconnect)),
                async ct =>
                {
                    if (Interlocked.Increment(ref timeoutCalls) is 1 or 3)
                        await delayGate.Task.WaitAsync(ct);
                }));
            slowFleet.Start();
            var slowChat = await HostChatSession.OpenAsync(slowFleet, slowHost.Environment.App.Home.Root, null, Ct);
            await using var slowVm = new MainViewModel(slowGui.App, slowChat);
            slowVm.QueuedMutationTimeout = TimeSpan.FromMilliseconds(120);
            slowVm.DismissRetryBackoff = _ => TimeSpan.FromMilliseconds(80);
            var slowQuestions = slowHost.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;

            var slowSubmitAttempt = 0;
            var slowSubmitRestored = "";
            slowVm.DecisionRequested += decision =>
            {
                var attempt = Interlocked.Increment(ref slowSubmitAttempt);
                if (attempt == 1)
                {
                    decision.Questions[0].CustomText = "online timeout draft";
                    return Task.FromResult<object?>(new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], "online timeout draft")]));
                }
                if (attempt == 2)
                {
                    slowSubmitRestored = decision.Questions[0].CustomText;
                    return Task.FromResult<object?>(new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], slowSubmitRestored)]));
                }
                return Task.FromResult<object?>(AskUserQuestionAnswer.Dismissed);
            };

            var onlineSubmitTask = slowQuestions.Ask(
                new AskUserQuestionRequest([new("qs", "Online submit timeout")], RemoteHostMultiClientTests.Agent(slowHost, slowVm.CurrentSessionId.Value)),
                Ct);
            var onlineSubmitAnswer = await GuiTestEnvironment.PumpAsync(onlineSubmitTask.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.Equal("online timeout draft", slowSubmitRestored);
            Assert.Equal("online timeout draft", Assert.Single(onlineSubmitAnswer.Answers).Custom);
            Assert.Equal(2, slowSubmitAttempt);
            Assert.DoesNotContain("online timeout draft", slowVm.Composer.Input, StringComparison.Ordinal);

            // Call #3 times out while Connected on dismiss, then call #4 succeeds via scheduled retry without Fleet.Changed.
            var onlineDismissTask = slowQuestions.Ask(
                new AskUserQuestionRequest([new("qd", "Online dismiss timeout")], RemoteHostMultiClientTests.Agent(slowHost, slowVm.CurrentSessionId.Value)),
                Ct);
            var onlineDismissAnswer = await GuiTestEnvironment.PumpAsync(onlineDismissTask.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.True(onlineDismissAnswer.IsDismissed);
            Assert.Equal(3, slowSubmitAttempt);
            Assert.True(timeoutCalls >= 4);
            delayGate.TrySetResult();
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

            // Same-epoch lower ReadStateVersion holds optimistic state, whereas a new ReadStateEpoch (host restart before flush) or Reset releases pending immediately.
            static RemoteSessionSummary VersionedSummary(string id, int completed, int read, bool manualUnread, long readStateVersion, string? readStateEpoch = "epoch-1") => new()
            {
                Header = new SessionHeader { Id = SessionId.Create(id), Version = SessionHeader.SessionFormatVersion, CreatedAt = 1_700_000_000_000, Cwd = "/tmp", IsSeeded = false },
                Status = "Idle",
                LastActivityAt = 1_700_000_000_000,
                CompletedTurn = completed,
                ReadTurn = read,
                ManualUnread = manualUnread,
                ReadStateVersion = readStateVersion,
                ReadStateEpoch = readStateEpoch,
            };
            var vBaseline = VersionedSummary("s2", 1, 1, manualUnread: false, readStateVersion: 5);
            var vMarkUnreadResp = VersionedSummary("s2", 1, 1, manualUnread: true, readStateVersion: 6);
            var (vReqSeq, vCapturedBaseline) = tracker.BeginRequest("s2", vBaseline);
            Assert.True(tracker.TryComplete("s2", vReqSeq, vBaseline, vMarkUnreadResp, vCapturedBaseline, vBaseline, out _));
            Assert.True(tracker.Resolve("s2", vBaseline).ManualUnread);
            var externalRevertToBaseline = VersionedSummary("s2", 1, 1, manualUnread: false, readStateVersion: 7);
            var resolvedAfterExternal = tracker.Resolve("s2", externalRevertToBaseline);
            Assert.False(resolvedAfterExternal.ManualUnread);
            Assert.False(tracker.Resolve("s2", externalRevertToBaseline).ManualUnread);

            // Simulated crash before FlushAsync: restarted host has a fresh ReadStateEpoch and older persisted version 5 -> pending releases instead of deadlocking optimistic unread.
            var (crashSeq, crashBase) = tracker.BeginRequest("s3", vBaseline);
            Assert.True(tracker.TryComplete("s3", crashSeq, vBaseline, vMarkUnreadResp, crashBase, vBaseline, out _));
            Assert.True(tracker.Resolve("s3", vBaseline).ManualUnread);
            var rolledBackRestart = VersionedSummary("s3", 1, 1, manualUnread: false, readStateVersion: 5, readStateEpoch: "epoch-2");
            var resolvedAfterRestart = tracker.Resolve("s3", rolledBackRestart);
            Assert.False(resolvedAfterRestart.ManualUnread);
            Assert.Equal(5, resolvedAfterRestart.ReadStateVersion);

            // Legacy ReadStateVersion == 0 does not drop optimistic state via arbitrary timer, and clears cleanly on machine reconnect reset.
            var legacyTracker = new PendingReadStateTracker<string>(StringComparer.Ordinal);
            var (legSeq, legBase) = legacyTracker.BeginRequest("s4", baseline);
            Assert.True(legacyTracker.TryComplete("s4", legSeq, baseline, markUnreadResp, legBase, baseline, out _));
            Assert.True(legacyTracker.Resolve("s4", baseline).ManualUnread);
            legacyTracker.Clear();
            Assert.False(legacyTracker.Resolve("s4", baseline).ManualUnread);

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

    [Fact]
    public async Task PendingReadStateTracker_CrossEpochTryComplete_ResetsPseudoVersionAndPreservesNewEpochUpdates()
        => await HeadlessGui.RunAsync(async () =>
        {
            static RemoteSessionSummary EpochSummary(
                string id,
                int completed,
                int read,
                bool manualUnread,
                bool lastFailed,
                long readStateVersion,
                string readStateEpoch) => new()
            {
                Header = new SessionHeader
                {
                    Id = SessionId.Create(id),
                    Version = SessionHeader.SessionFormatVersion,
                    CreatedAt = 1_700_000_000_000,
                    Cwd = "/tmp",
                    IsSeeded = false,
                },
                Status = HostSessionStatuses.Idle,
                LastActivityAt = 1_700_000_000_000,
                CompletedTurn = completed,
                ReadTurn = read,
                LastCompletionFailed = lastFailed,
                ManualUnread = manualUnread,
                ReadStateVersion = readStateVersion,
                ReadStateEpoch = readStateEpoch,
            };

            var tracker = new PendingReadStateTracker<string>(StringComparer.Ordinal);
            var oldEpochCurrent = EpochSummary("s1", completed: 5, read: 5, manualUnread: true, lastFailed: true, readStateVersion: 10, readStateEpoch: "epoch-1");
            var newEpochResponse = EpochSummary("s1", completed: 3, read: 2, manualUnread: false, lastFailed: false, readStateVersion: 5, readStateEpoch: "epoch-2");

            // 1. Direct MergeReadState resets version, turns, failure flag, and epoch instead of taking Math.Max across epochs.
            var directMerged = PendingReadStateTracker<string>.MergeReadState(oldEpochCurrent, newEpochResponse);
            Assert.Equal("epoch-2", directMerged.ReadStateEpoch);
            Assert.Equal(5, directMerged.ReadStateVersion);
            Assert.Equal(3, directMerged.CompletedTurn);
            Assert.Equal(2, directMerged.ReadTurn);
            Assert.False(directMerged.LastCompletionFailed);
            Assert.False(directMerged.ManualUnread);

            // 2. TryComplete with old-epoch current (v=10) + new-epoch response (v=5) and stale new-epoch fleet (v=4) stores true v=5 and lets v=6 resolve.
            var (seq1, baseline1) = tracker.BeginRequest("s1", oldEpochCurrent);
            var staleNewEpochFleet = EpochSummary("s1", completed: 3, read: 1, manualUnread: true, lastFailed: false, readStateVersion: 4, readStateEpoch: "epoch-2");
            Assert.True(tracker.TryComplete("s1", seq1, oldEpochCurrent, newEpochResponse, baseline1, staleNewEpochFleet, out var completed1));
            Assert.Equal(5, completed1.ReadStateVersion);
            Assert.Equal("epoch-2", completed1.ReadStateEpoch);
            Assert.Equal(3, completed1.CompletedTurn);
            Assert.Equal(2, completed1.ReadTurn);
            Assert.False(completed1.LastCompletionFailed);

            var heldAtV4 = tracker.Resolve("s1", staleNewEpochFleet);
            Assert.False(heldAtV4.ManualUnread);
            Assert.Equal(5, heldAtV4.ReadStateVersion);

            var externalNewEpochUpdate = EpochSummary("s1", completed: 3, read: 2, manualUnread: true, lastFailed: false, readStateVersion: 6, readStateEpoch: "epoch-2");
            var resolvedExternal = tracker.Resolve("s1", externalNewEpochUpdate);
            Assert.True(resolvedExternal.ManualUnread);
            Assert.Equal(6, resolvedExternal.ReadStateVersion);

            // 3. TryComplete when latestFleet still holds pre-restart E1 snapshot must neither forge v=10 nor drop E2 pending.
            var (seq2, baseline2) = tracker.BeginRequest("s2", oldEpochCurrent with { Header = new SessionHeader { Id = SessionId.Create("s2"), Version = SessionHeader.SessionFormatVersion, CreatedAt = 1_700_000_000_000, Cwd = "/tmp", IsSeeded = false } });
            var e2Response = newEpochResponse with { Header = new SessionHeader { Id = SessionId.Create("s2"), Version = SessionHeader.SessionFormatVersion, CreatedAt = 1_700_000_000_000, Cwd = "/tmp", IsSeeded = false } };
            var stalePreRestartFleet = oldEpochCurrent with { Header = new SessionHeader { Id = SessionId.Create("s2"), Version = SessionHeader.SessionFormatVersion, CreatedAt = 1_700_000_000_000, Cwd = "/tmp", IsSeeded = false } };
            Assert.True(tracker.TryComplete("s2", seq2, stalePreRestartFleet, e2Response, baseline2, stalePreRestartFleet, out var completed2));
            Assert.Equal(5, completed2.ReadStateVersion);
            Assert.Equal("epoch-2", completed2.ReadStateEpoch);

            var e2StaleV4 = staleNewEpochFleet with { Header = e2Response.Header };
            Assert.False(tracker.Resolve("s2", e2StaleV4).ManualUnread);
            Assert.Equal(5, tracker.Resolve("s2", e2StaleV4).ReadStateVersion);
            var e2ExternalV6 = externalNewEpochUpdate with { Header = e2Response.Header };
            Assert.True(tracker.Resolve("s2", e2ExternalV6).ManualUnread);
            Assert.Equal(6, tracker.Resolve("s2", e2ExternalV6).ReadStateVersion);
            await Task.CompletedTask;
        });

    [Fact]
    public async Task Gui_AskUser_OfflineFlushThenReconnectDismiss_KeepsSingleSummaryInComposer()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gaskoffdis", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var fastReconnect = FleetConnectionTests.TestOptions with
            {
                ClientName = "ux-gui-offdis",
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
            viewModel.ShowChatCommand.Execute(null);
            viewModel.Composer.Input = "prefix line\n";
            var questions = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var agent = RemoteHostMultiClientTests.Agent(host, viewModel.CurrentSessionId.Value);

            // 1. Offline flush followed by reconnect + dismiss without edits keeps the summary exactly once.
            var attempt1 = 0;
            var opened1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release1 = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restoredOnReconnect1 = "";
            Task<object?> Round1Handler(DecisionViewModel decision)
            {
                if (Interlocked.Increment(ref attempt1) == 1)
                {
                    decision.Questions[0].CustomText = "offline then reconnect dismiss";
                    opened1.TrySetResult();
                    return release1.Task;
                }
                restoredOnReconnect1 = decision.Questions[0].CustomText;
                return Task.FromResult<object?>(AskUserQuestionAnswer.Dismissed);
            }
            viewModel.DecisionRequested += Round1Handler;
            var ask1 = questions.Ask(new AskUserQuestionRequest([new("q1", "Reconnect dismiss")], agent), Ct);
            await GuiTestEnvironment.PumpAsync(opened1.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            await host.PauseListenerAsync();
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => viewModel.Composer.Input.Contains("offline then reconnect dismiss", StringComparison.Ordinal));
            Assert.Equal(1, CountOccurrences(viewModel.Composer.Input, "offline then reconnect dismiss"));

            host.ResumeListener(Ct);
            var ans1 = await GuiTestEnvironment.PumpAsync(ask1.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            release1.TrySetResult(null);
            await GuiTestEnvironment.PumpAsync(Task.Delay(100, Ct));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            viewModel.DecisionRequested -= Round1Handler;
            Assert.True(ans1.IsDismissed);
            Assert.Equal("offline then reconnect dismiss", restoredOnReconnect1);
            Assert.Equal(2, attempt1);
            Assert.StartsWith("prefix line\n", viewModel.Composer.Input, StringComparison.Ordinal);
            Assert.Equal(1, CountOccurrences(viewModel.Composer.Input, "offline then reconnect dismiss"));

            // 2. Offline flush followed by reconnect, draft edit, and dismiss replaces the prior summary once.
            viewModel.Composer.Input = "prefix two\n";
            var attempt2 = 0;
            var release2 = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var questions2 = new AskUserQuestionRequest([new("q2", "Reconnect edit dismiss")], agent);
            var openedSecondRound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<object?> Round2Handler(DecisionViewModel decision)
            {
                if (Interlocked.Increment(ref attempt2) == 1)
                {
                    decision.Questions[0].CustomText = "draft before disconnect";
                    openedSecondRound.TrySetResult();
                    return release2.Task;
                }
                Assert.Equal("draft before disconnect", decision.Questions[0].CustomText);
                decision.Questions[0].CustomText = "draft edited before dismiss";
                return Task.FromResult<object?>(AskUserQuestionAnswer.Dismissed);
            }
            viewModel.DecisionRequested += Round2Handler;
            var ask2 = questions.Ask(questions2, Ct);
            await GuiTestEnvironment.PumpAsync(openedSecondRound.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            await host.PauseListenerAsync();
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => viewModel.Composer.Input.Contains("draft before disconnect", StringComparison.Ordinal));

            host.ResumeListener(Ct);
            var ans2 = await GuiTestEnvironment.PumpAsync(ask2.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            release2.TrySetResult(null);
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => viewModel.Composer.Input.Contains("draft edited before dismiss", StringComparison.Ordinal));
            viewModel.DecisionRequested -= Round2Handler;
            Assert.True(ans2.IsDismissed);
            Assert.StartsWith("prefix two\n", viewModel.Composer.Input, StringComparison.Ordinal);
            Assert.Equal(0, CountOccurrences(viewModel.Composer.Input, "draft before disconnect"));
            Assert.Equal(1, CountOccurrences(viewModel.Composer.Input, "draft edited before dismiss"));
        });

    [Fact]
    public async Task Gui_AskUser_OnlineNonTimeoutDismissRejection_PreservesDraftAndReopensForSubmit()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gaskonrej", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var fastReconnect = FleetConnectionTests.TestOptions with
            {
                ClientName = "ux-gui-onrej",
                InitialBackoff = TimeSpan.FromMilliseconds(50),
                MaxBackoff = TimeSpan.FromMilliseconds(150),
            };
            var rpcCall = 0;
            await using var fleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(gui.App.Home),
                    fastReconnect,
                    () => new FleetClient([MachineSpec.Local(host.Root)], fastReconnect)),
                async (_, _, invokeInner) =>
                {
                    var call = Interlocked.Increment(ref rpcCall);
                    if (call is 1 or 3)
                        throw new InvalidOperationException("host rejected dismiss");
                    return await invokeInner();
                }));
            fleet.Start();
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            viewModel.ShowChatCommand.Execute(null);
            var questions = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var agent = RemoteHostMultiClientTests.Agent(host, viewModel.CurrentSessionId.Value);

            // 1. Online non-timeout dismiss rejection preserves draft without polluting Composer and reopens for submit.
            var attempt = 0;
            var reopenedAfterReject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondSeenDraft = "";
            var releaseSecond = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<object?> Round1Handler(DecisionViewModel decision)
            {
                var current = Interlocked.Increment(ref attempt);
                if (current == 1)
                {
                    decision.Questions[0].CustomText = "survives online dismiss rejection";
                    return Task.FromResult<object?>(AskUserQuestionAnswer.Dismissed);
                }
                secondSeenDraft = decision.Questions[0].CustomText;
                reopenedAfterReject.TrySetResult();
                return releaseSecond.Task;
            }
            viewModel.DecisionRequested += Round1Handler;
            var ask1 = questions.Ask(new AskUserQuestionRequest([new("q1", "Online dismiss reject")], agent), Ct);
            await GuiTestEnvironment.PumpAsync(reopenedAfterReject.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal("survives online dismiss rejection", secondSeenDraft);
            Assert.DoesNotContain("survives online dismiss rejection", viewModel.Composer.Input, StringComparison.Ordinal);

            releaseSecond.TrySetResult(new AskUserQuestionAnswer([new AskUserQuestionAnswerItem("q1", [], secondSeenDraft)]));
            var ans1 = await GuiTestEnvironment.PumpAsync(ask1.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            viewModel.DecisionRequested -= Round1Handler;
            Assert.Equal("survives online dismiss rejection", Assert.Single(ans1.Answers).Custom);
            Assert.Equal("", viewModel.Composer.Input);

            // 2. Prior offline flush + reconnect + online dismiss rejection + reopen + submit cleans up earlier flushed summary.
            viewModel.Composer.Input = "keep prior\n";
            var attempt2 = 0;
            var openedOffline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOffline = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reopened2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFinalSubmit = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restoredDraft2 = "";
            Task<object?> Round2Handler(DecisionViewModel decision)
            {
                var current = Interlocked.Increment(ref attempt2);
                if (current == 1)
                {
                    decision.Questions[0].CustomText = "flushed before online rejection";
                    openedOffline.TrySetResult();
                    return releaseOffline.Task;
                }
                if (current == 2)
                {
                    Assert.Equal("flushed before online rejection", decision.Questions[0].CustomText);
                    return Task.FromResult<object?>(AskUserQuestionAnswer.Dismissed);
                }
                restoredDraft2 = decision.Questions[0].CustomText;
                reopened2.TrySetResult();
                return releaseFinalSubmit.Task;
            }
            viewModel.DecisionRequested += Round2Handler;
            var ask2 = questions.Ask(new AskUserQuestionRequest([new("q2", "Offline then online reject")], agent), Ct);
            await GuiTestEnvironment.PumpAsync(openedOffline.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await host.PauseListenerAsync();
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => viewModel.Composer.Input.Contains("flushed before online rejection", StringComparison.Ordinal));

            host.ResumeListener(Ct);
            await GuiTestEnvironment.PumpAsync(reopened2.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            releaseOffline.TrySetResult(null);
            Assert.Equal("flushed before online rejection", restoredDraft2);

            releaseFinalSubmit.TrySetResult(new AskUserQuestionAnswer([new AskUserQuestionAnswerItem("q2", [], restoredDraft2)]));
            var ans2 = await GuiTestEnvironment.PumpAsync(ask2.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            viewModel.DecisionRequested -= Round2Handler;
            Assert.Equal("flushed before online rejection", Assert.Single(ans2.Answers).Custom);
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => !viewModel.Composer.Input.Contains("flushed before online rejection", StringComparison.Ordinal));
            Assert.Equal("keep prior\n", viewModel.Composer.Input);
        });

    [Fact]
    public async Task Gui_AskUser_OfflineFlushThenExternalResolution_CleansSummaryOnReconnect()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gaskextcln", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var fastReconnect = FleetConnectionTests.TestOptions with
            {
                ClientName = "ux-gui-extcln",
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
            viewModel.ShowChatCommand.Execute(null);
            viewModel.Composer.Input = "keep existing draft\n";

            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var holdDialog = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.DecisionRequested += decision =>
            {
                decision.Questions[0].CustomText = "offline peer resolved draft";
                opened.TrySetResult();
                return holdDialog.Task;
            };

            var questions = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var agent = RemoteHostMultiClientTests.Agent(host, viewModel.CurrentSessionId.Value);
            var askTask = questions.Ask(new AskUserQuestionRequest([new("qext", "Peer resolves offline")], agent), Ct);
            await GuiTestEnvironment.PumpAsync(opened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            await host.PauseListenerAsync();
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => viewModel.Composer.Input.Contains("offline peer resolved draft", StringComparison.Ordinal));

            var pendingItem = Assert.Single(host.Backend.Pending.List().Questions, item => item.SessionId == viewModel.CurrentSessionId.Value);
            Assert.True(host.Backend.Pending.RespondQuestion(
                new RemoteQuestionResponse(pendingItem.RequestId, [new RemoteQuestionAnswerItem("qext", [], "peer answer")]),
                new PendingResolver("peer", "peer-conn")));

            host.ResumeListener(Ct);
            var answer = await GuiTestEnvironment.PumpAsync(askTask.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            holdDialog.TrySetResult(null);
            Assert.Equal("peer answer", Assert.Single(answer.Answers).Custom);
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Composer,
                () => !viewModel.Composer.Input.Contains("offline peer resolved draft", StringComparison.Ordinal));
            Assert.Equal("keep existing draft\n", viewModel.Composer.Input);
        });

    [Fact]
    public async Task Gui_UnreadState_HostRestartEpochRollback_InvalidatesAutoAckCacheAndAcknowledgesFocus()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var host = await HarnessHostFixture.CreateAsync("gunreadepoch", Ct);
            await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
            var fastReconnect = FleetConnectionTests.TestOptions with
            {
                ClientName = "ux-gui-epochack",
                InitialBackoff = TimeSpan.FromMilliseconds(50),
                MaxBackoff = TimeSpan.FromMilliseconds(150),
            };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(gui.App.Home),
                fastReconnect,
                () => new FleetClient([MachineSpec.Local(host.Root)], fastReconnect)));
            fleet.Start();
            var lease = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var cwd = host.Environment.App.Home.Root;
            var session1 = await lease.Client.CreateSessionAsync(cwd, Ct);
            var session2 = await lease.Client.CreateSessionAsync(cwd, Ct);

            var agent1 = RemoteHostMultiClientTests.Agent(host, session1.Id);
            agent1.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("seed")), new SurfaceOp.Append());
            await host.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(agent1.Session);

            var chat = await HostChatSession.OpenAsync(fleet, cwd, session2.Id, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            viewModel.ShowChatCommand.Execute(null);
            await GuiTestEnvironment.WaitForAsync(viewModel.Workspaces, () => FindNode(viewModel, session1.Id) is not null);

            agent1.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            agent1.Session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
            _ = await lease.Client.SessionEditing.SetSessionReadStateAsync(session1.Id, acknowledgeThroughTurn: 1, manualUnread: null, Ct);
            await GuiTestEnvironment.PumpAsync(host.Backend.Sessions.FlushAsync());
            var registryPath = Path.Combine(host.Environment.App.Home.HostPath, "sessions.json");
            var crashSnapshot = Path.Combine(host.Environment.App.Home.Root, "crash-sessions.json");
            File.Copy(registryPath, crashSnapshot, overwrite: true);

            // Switch focus to session1 and acknowledge turns 2 and 3 so _lastAutoAckedTurn reaches 3 in epoch-1.
            viewModel.OpenSessionCommand.Execute(FindNode(viewModel, session1.Id)!);
            await GuiTestEnvironment.WaitForAsync(
                fleet,
                () => viewModel.CurrentSessionId.Value == session1.Id
                    && host.Backend.Sessions.Get(session1.Id) is { CompletedTurn: 2, ReadTurn: 2 });
            agent1.Session.Append(new TurnEndPayload(3, new TurnEndReason.Completed()));
            await GuiTestEnvironment.WaitForAsync(
                fleet,
                () => host.Backend.Sessions.Get(session1.Id) is { CompletedTurn: 3, ReadTurn: 3 });
            var epoch1 = host.Backend.Sessions.Get(session1.Id)!.ReadStateEpoch;

            // Simulate crash rollback: restarted host loads crashSnapshot (CompletedTurn=2, ReadTurn=1, new ReadStateEpoch).
            await host.StopHostAsync();
            File.Copy(crashSnapshot, registryPath, overwrite: true);
            await host.StartHostAsync(Ct);

            await GuiTestEnvironment.WaitForAsync(
                fleet,
                () => host.Backend.Sessions.Get(session1.Id) is { CompletedTurn: 2, ReadTurn: 2 } summary
                    && !string.Equals(summary.ReadStateEpoch, epoch1, StringComparison.Ordinal));
            var restoredNode = FindNode(viewModel, session1.Id);
            Assert.NotNull(restoredNode);
            Assert.False(restoredNode.HasUnreadCompletion);
        });

    private static int CountOccurrences(string text, string value)
        => string.IsNullOrEmpty(text) ? 0 : text.Split(value, StringSplitOptions.None).Length - 1;

    [Fact]
    public async Task Gui_AskUser_CrossMachineDismissRetryRoutesToOwningMachine_AndBoundedFalseRetryAndSwitchDraftCleanup()
        => await HeadlessGui.RunAsync(async () =>
        {
            var fastReconnect = FleetConnectionTests.TestOptions with
            {
                ClientName = "ux-gui-xmachine",
                InitialBackoff = TimeSpan.FromMilliseconds(50),
                MaxBackoff = TimeSpan.FromMilliseconds(150),
            };

            // 1. Offline dismiss on machine-1 while chat is switched to machine-2 must still send retry to machine-1, and retry false responses with backoff.
            await using var host1 = await HarnessHostFixture.CreateAsync("gxmk1", Ct);
            await using var host2 = await HarnessHostFixture.CreateAsync("gxmk2", Ct);
            await using var gui1 = await GuiTestEnvironment.CreateIsolatedAsync();
            var m1Calls = 0;
            var m2Calls = 0;
            var returnFalseOnce = true;
            await using var xFleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(gui1.App.Home),
                    fastReconnect,
                    () => new FleetClient([MachineSpec.Local(host1.Root), MachineSpec.Local(host2.Root, "m2")], fastReconnect)),
                async (machineName, _, invokeInner) =>
                {
                    if (machineName == "m2")
                    {
                        Interlocked.Increment(ref m2Calls);
                        return await invokeInner();
                    }
                    var call = Interlocked.Increment(ref m1Calls);
                    if (call == 1)
                    {
                        await host1.PauseListenerAsync();
                        return await invokeInner();
                    }
                    if (call == 2 && returnFalseOnce)
                    {
                        returnFalseOnce = false;
                        return false;
                    }
                    return await invokeInner();
                }));
            xFleet.Start();
            var m1Lease = await xFleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var m2Lease = await xFleet.Find("m2")!.WaitConnectedAsync(Ct);
            var s1 = await m1Lease.Client.CreateSessionAsync(host1.Environment.App.Home.Root, Ct);
            var s2 = await m2Lease.Client.CreateSessionAsync(host2.Environment.App.Home.Root, Ct);
            var xChat = await HostChatSession.OpenAsync(xFleet, host1.Environment.App.Home.Root, s1.Id, Ct);
            await using var xVm = new MainViewModel(gui1.App, xChat);
            xVm.QueuedMutationTimeout = TimeSpan.FromMilliseconds(300);
            xVm.DismissRetryBackoff = _ => TimeSpan.FromMilliseconds(40);
            var q1Svc = host1.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;

            var opened1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var dismiss1 = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            xVm.DecisionRequested += decision =>
            {
                opened1.TrySetResult();
                return dismiss1.Task;
            };
            var ask1 = q1Svc.Ask(new AskUserQuestionRequest([new("qx", "Cross machine")], RemoteHostMultiClientTests.Agent(host1, s1.Id)), Ct);
            await GuiTestEnvironment.PumpAsync(opened1.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            dismiss1.TrySetResult(AskUserQuestionAnswer.Dismissed);
            await GuiTestEnvironment.WaitForAsync(xVm, () => xVm.StatusText.StartsWith("取消请求将在重连后重试", StringComparison.Ordinal));

            await GuiTestEnvironment.PumpAsync(xChat.SwitchToAsync("m2", s2.Id, HostSessionKinds.Harness, Ct));
            Assert.Equal("m2", xChat.Machine);

            host1.ResumeListener(Ct);
            var ans1 = await GuiTestEnvironment.PumpAsync(ask1.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.True(ans1.IsDismissed);
            Assert.Equal(0, m2Calls);
            Assert.True(m1Calls >= 3);

            // 2. Bounded MaxOnlineDismissRetries stops endless retries when host never confirms dismiss.
            await using var hostBound = await HarnessHostFixture.CreateAsync("gxmkb", Ct);
            await using var guiBound = await GuiTestEnvironment.CreateIsolatedAsync();
            var boundCalls = 0;
            var boundTriggerOfflineFirst = true;
            await using var boundFleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(guiBound.App.Home),
                    fastReconnect,
                    () => new FleetClient([MachineSpec.Local(hostBound.Root)], fastReconnect)),
                async (_, _, invokeInner) =>
                {
                    if (boundTriggerOfflineFirst)
                    {
                        boundTriggerOfflineFirst = false;
                        await hostBound.PauseListenerAsync();
                        return await invokeInner();
                    }
                    Interlocked.Increment(ref boundCalls);
                    return false;
                }));
            boundFleet.Start();
            var boundChat = await HostChatSession.OpenAsync(boundFleet, hostBound.Environment.App.Home.Root, null, Ct);
            await using var boundVm = new MainViewModel(guiBound.App, boundChat);
            boundVm.MaxOnlineDismissRetries = 1;
            boundVm.DismissRetryBackoff = _ => TimeSpan.FromMilliseconds(30);
            var boundQ = hostBound.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var boundDialogs = 0;
            var boundOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var boundDismiss = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var boundNextDialog = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            boundVm.DecisionRequested += _ =>
            {
                boundOpened.TrySetResult();
                return Interlocked.Increment(ref boundDialogs) == 1 ? boundDismiss.Task : boundNextDialog.Task;
            };
            using var boundCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var boundAsk = boundQ.Ask(new AskUserQuestionRequest([new("qb", "Bounded fail")], RemoteHostMultiClientTests.Agent(hostBound, boundVm.CurrentSessionId.Value)), boundCts.Token);
            await GuiTestEnvironment.PumpAsync(boundOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            boundDismiss.TrySetResult(AskUserQuestionAnswer.Dismissed);
            await GuiTestEnvironment.WaitForAsync(boundVm, () => boundVm.StatusText.StartsWith("取消请求将在重连后重试", StringComparison.Ordinal));
            hostBound.ResumeListener(Ct);
            await GuiTestEnvironment.WaitForAsync(boundVm, () => boundVm.StatusText.Contains("Retry", StringComparison.OrdinalIgnoreCase) || boundVm.StatusText.Contains("重试上限", StringComparison.Ordinal));
            Assert.Equal(2, boundCalls);
            boundNextDialog.TrySetResult(null);
            boundCts.Cancel();
            try { await boundAsk; } catch (Exception) when (boundCts.IsCancellationRequested) { }

            // 3. Connected session switch keeps dialog draft intact without premature Composer flush; post-offline flush cleans exact offset without trimming whitespace on post-accept timeout.
            await using var hostSw = await HarnessHostFixture.CreateAsync("gxmsw", Ct);
            await using var guiSw = await GuiTestEnvironment.CreateIsolatedAsync();
            var acceptThenTimeout = false;
            var acceptGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var swOptions = fastReconnect with
            {
                HeartbeatInterval = TimeSpan.FromMilliseconds(80),
                HeartbeatTimeout = TimeSpan.FromMilliseconds(150),
            };
            await using var swFleet = new FleetWorkspace(new DelayQuestionWorkspaceServices(
                new FleetWorkspaceServices(
                    new MachineStore(guiSw.App.Home),
                    swOptions,
                    () => new FleetClient([MachineSpec.Local(hostSw.Root)], swOptions)),
                async (_, ct, invokeInner) =>
                {
                    if (!acceptThenTimeout)
                        return await invokeInner();
                    var accepted = await invokeInner();
                    await acceptGate.Task.WaitAsync(ct);
                    return accepted;
                }));
            swFleet.Start();
            var swLease = await swFleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            var sessionA = await swLease.Client.CreateSessionAsync(hostSw.Environment.App.Home.Root, Ct);
            var sessionB = await swLease.Client.CreateSessionAsync(hostSw.Environment.App.Home.Root, Ct);
            Assert.NotEqual(sessionA.Id, sessionB.Id);
            var swChat = await HostChatSession.OpenAsync(swFleet, hostSw.Environment.App.Home.Root, sessionA.Id, Ct);
            await using var swVm = new MainViewModel(guiSw.App, swChat);
            swVm.QueuedMutationTimeout = TimeSpan.FromMilliseconds(120);
            swVm.DismissRetryBackoff = _ => TimeSpan.FromMilliseconds(40);
            var sessionAId = swVm.CurrentSessionId.Value;
            swVm.Composer.Input = "keep spaces  \n";
            var swQuestions = hostSw.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;

            var swAttempt = 0;
            var swOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var swSecondGate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var swThirdGate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reopenedDraft = "";
            swVm.DecisionRequested += decision =>
            {
                var attempt = Interlocked.Increment(ref swAttempt);
                if (attempt == 1)
                {
                    decision.Questions[0].CustomText = "keep dialog draft";
                    swOpened.TrySetResult();
                    return swSecondGate.Task;
                }
                if (attempt == 2)
                {
                    reopenedDraft = decision.Questions[0].CustomText;
                    swOpened.TrySetResult();
                    return swThirdGate.Task;
                }
                reopenedDraft = decision.Questions[0].CustomText;
                return Task.FromResult<object?>(new AskUserQuestionAnswer([new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, [], reopenedDraft)]));
            };
            var swAsk = swQuestions.Ask(new AskUserQuestionRequest([new("qs1", "Switch preserve")], RemoteHostMultiClientTests.Agent(hostSw, sessionAId)), Ct);
            await GuiTestEnvironment.PumpAsync(swOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));

            // Switch to session B and back to session A while connected: must preserve draft and keep Composer untouched.
            await GuiTestEnvironment.WaitForAsync(swVm.Workspaces, () => FindNode(swVm, sessionB.Id) is not null);
            swVm.OpenSessionCommand.Execute(FindNode(swVm, sessionB.Id)!);
            await GuiTestEnvironment.WaitForAsync(swVm, () => swVm.CurrentSessionId.Value == sessionB.Id);
            swOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            swVm.OpenSessionCommand.Execute(FindNode(swVm, sessionAId)!);
            await GuiTestEnvironment.WaitForAsync(swVm, () => swVm.CurrentSessionId.Value == sessionAId);
            await GuiTestEnvironment.PumpAsync(swOpened.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.Equal("keep dialog draft", reopenedDraft);
            Assert.Equal("keep spaces  \n", swVm.Composer.Input);

            // Disconnect while dialog is open -> flushes unfinished draft; reconnect + online submit timeout after host accepted cleans summary losslessly.
            await hostSw.PauseListenerAsync();
            await GuiTestEnvironment.WaitForAsync(swVm.Composer, () => swVm.Composer.Input.Contains("keep dialog draft", StringComparison.Ordinal));
            Assert.StartsWith("keep spaces  \n", swVm.Composer.Input, StringComparison.Ordinal);

            acceptThenTimeout = true;
            hostSw.ResumeListener(Ct);
            var swAns = await GuiTestEnvironment.PumpAsync(swAsk.WaitAsync(TimeSpan.FromSeconds(15), Ct));
            Assert.Equal("keep dialog draft", Assert.Single(swAns.Answers).Custom);
            await GuiTestEnvironment.WaitForAsync(swVm.Composer, () => !swVm.Composer.Input.Contains("keep dialog draft", StringComparison.Ordinal));
            Assert.Equal("keep spaces  \n", swVm.Composer.Input);
            swSecondGate.TrySetResult(null);
            swThirdGate.TrySetResult(null);
            acceptGate.TrySetResult();
        });

    private sealed class DelayQuestionWorkspaceServices(
        IWorkspaceServices inner,
        Func<string, CancellationToken, Func<Task<bool>>, Task<bool>> onQuestionRespond) : IWorkspaceServices
    {
        public DelayQuestionWorkspaceServices(IWorkspaceServices inner, Func<CancellationToken, Task> onQuestionRespond)
            : this(inner, async (_, ct, invokeInner) =>
            {
                await onQuestionRespond(ct).ConfigureAwait(false);
                return await invokeInner().ConfigureAwait(false);
            })
        {
        }

        public HarnessHome? LocalHome => inner.LocalHome;
        public IMachineCatalog Store => inner.Store;
        public IMachineAdministration Administration => inner.Administration;
        public IWorkspaceClient CreateClient() => new DelayQuestionWorkspaceClient(inner.CreateClient(), onQuestionRespond);
        public IWorkspaceProxyProbe CreateProxyProbe() => inner.CreateProxyProbe();
        public Task SelectBorrowedOutboundAsync(string? machine, CancellationToken cancellationToken) => inner.SelectBorrowedOutboundAsync(machine, cancellationToken);
        public Task<ProxyProbeResult> ProbeBorrowedOutboundAsync(string machine, Guid operationId, CancellationToken cancellationToken) => inner.ProbeBorrowedOutboundAsync(machine, operationId, cancellationToken);
    }

    private sealed class DelayQuestionWorkspaceClient : IWorkspaceClient
    {
        private readonly IWorkspaceClient _inner;
        private readonly IReadOnlyList<DelayQuestionWorkspaceMachine> _machines;
        private readonly Action _onChanged;

        public DelayQuestionWorkspaceClient(IWorkspaceClient inner, Func<string, CancellationToken, Func<Task<bool>>, Task<bool>> onQuestionRespond)
        {
            _inner = inner;
            _machines = [.. inner.Machines.Select(machine => new DelayQuestionWorkspaceMachine(machine, onQuestionRespond))];
            _onChanged = () => Changed?.Invoke();
            _inner.Changed += _onChanged;
        }

        public Task WhenDisposed => _inner.WhenDisposed;
        public event Action? Changed;
        public IReadOnlyList<IWorkspaceMachine> Machines => _machines;
        public IWorkspaceMachine? Find(string name) => _machines.FirstOrDefault(machine => string.Equals(machine.Machine.Name, name, StringComparison.Ordinal));
        public void Start() => _inner.Start();
        public Task WaitSettledAsync(CancellationToken cancellationToken) => _inner.WaitSettledAsync(cancellationToken);
        public IReadOnlyList<FleetMachineStatus> Statuses() => _inner.Statuses();
        public IReadOnlyList<FleetSession> Sessions() => _inner.Sessions();
        public IReadOnlyList<FleetMachineGroup> Groups() => _inner.Groups();
        public IReadOnlyList<FleetPendingItem> Pending() => _inner.Pending();

        public async ValueTask DisposeAsync()
        {
            _inner.Changed -= _onChanged;
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class DelayQuestionWorkspaceMachine : IWorkspaceMachine
    {
        private readonly IWorkspaceMachine _inner;
        private readonly Func<string, CancellationToken, Func<Task<bool>>, Task<bool>> _onQuestionRespond;
        private readonly Action<IWorkspaceMachine> _onStateChanged;
        private readonly Action<IWorkspaceMachine> _onSessionsChanged;
        private readonly Action<IWorkspaceMachine> _onSubagentsChanged;
        private readonly Action<IWorkspaceMachine> _onPendingChanged;
        private readonly Action<IWorkspaceMachine, RemoteNotificationChange?> _onNotificationsChanged;

        public DelayQuestionWorkspaceMachine(IWorkspaceMachine inner, Func<string, CancellationToken, Func<Task<bool>>, Task<bool>> onQuestionRespond)
        {
            _inner = inner;
            _onQuestionRespond = onQuestionRespond;
            _onStateChanged = _ => StateChanged?.Invoke(this);
            _onSessionsChanged = _ => SessionsChanged?.Invoke(this);
            _onSubagentsChanged = _ => SubagentsChanged?.Invoke(this);
            _onPendingChanged = _ => PendingChanged?.Invoke(this);
            _onNotificationsChanged = (_, change) => NotificationsChanged?.Invoke(this, change);
            _inner.StateChanged += _onStateChanged;
            _inner.SessionsChanged += _onSessionsChanged;
            _inner.SubagentsChanged += _onSubagentsChanged;
            _inner.PendingChanged += _onPendingChanged;
            _inner.NotificationsChanged += _onNotificationsChanged;
        }

        public MachineSpec Machine => _inner.Machine;
        public MachineConnectionState State => _inner.State;
        public string? Detail => _inner.Detail;
        public HostInfo? Info => _inner.Info;
        public HostHelloResponse? Hello => _inner.Hello;
        public IReadOnlyList<RemoteSessionSummary> Sessions => _inner.Sessions;
        public RemotePendingList Pending => _inner.Pending;
        public RemoteNotifyPage? Notifications => _inner.Notifications;
        public int UnreadNotifications => _inner.UnreadNotifications;
        public IWorkspaceMachineNetwork Network => _inner.Network;
        public event Action<IWorkspaceMachine>? StateChanged;
        public event Action<IWorkspaceMachine>? SessionsChanged;
        public event Action<IWorkspaceMachine>? SubagentsChanged;
        public event Action<IWorkspaceMachine>? PendingChanged;
        public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged;
        public void Start() => _inner.Start();
        public void RequestReconnect() => _inner.RequestReconnect();
        public Task WaitSettledAsync(CancellationToken cancellationToken) => _inner.WaitSettledAsync(cancellationToken);

        public async Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
        {
            var lease = await _inner.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
            return lease with { Client = new DelayQuestionWorkspaceHost(lease.Client, _inner.Machine.Name, _onQuestionRespond) };
        }

        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => _inner.SubscribeAsync(sessionId, fromSeq, cancellationToken);

        public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken, Func<IWorkspaceHost, CancellationToken, Task>? prepare = null)
            => _inner.AttachPtyAsync(ptyId, input, output, cancellationToken, prepare);

        public async ValueTask DisposeAsync()
        {
            _inner.StateChanged -= _onStateChanged;
            _inner.SessionsChanged -= _onSessionsChanged;
            _inner.SubagentsChanged -= _onSubagentsChanged;
            _inner.PendingChanged -= _onPendingChanged;
            _inner.NotificationsChanged -= _onNotificationsChanged;
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class DelayQuestionWorkspaceHost(
        IWorkspaceHost inner,
        string machineName,
        Func<string, CancellationToken, Func<Task<bool>>, Task<bool>> onQuestionRespond) : IWorkspaceHost
    {
        public HostHelloResponse Hello => inner.Hello;
        public bool Supports(string capability) => inner.Supports(capability);
        public Task<long> PingAsync(CancellationToken cancellationToken = default) => inner.PingAsync(cancellationToken);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default) => inner.InfoAsync(cancellationToken);
        public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default) => inner.ShutdownAsync(cancellationToken);
        public IWorkspaceAgents Agent => inner.Agent;
        public T? GetCapability<T>() where T : class => inner.GetCapability<T>();
        public IWorkspaceFiles Files => inner.Files;
        public IWorkspaceGit Git => inner.Git;
        public IWorkspaceNotifications Notifications => inner.Notifications;
        public IWorkspaceSessionEditing SessionEditing => inner.SessionEditing;
        public IWorkspacePlugins Plugins => inner.Plugins;
        public IWorkspaceNetwork Network => inner.Network;
        public IWorkspaceTerminals Pty => inner.Pty;
        public IWorkspaceSoftware Software => inner.Software;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) => inner.ListSessionsAsync(cancellationToken);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => inner.CreateSessionAsync(cwd, cancellationToken, route, provider);
        public Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken = default) => inner.CreateSessionAsync(request, cancellationToken);
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => inner.ResumeSessionAsync(sessionId, cancellationToken, route, provider);
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => inner.GetSessionSnapshotAsync(sessionId, cancellationToken);
        public Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default) => inner.GetSessionSnapshotFromAsync(sessionId, fromEvent, cancellationToken);
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default) => inner.SubscribeAsync(sessionId, fromSeq, cancellationToken);
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default) => inner.SendMessageAsync(sessionId, text, images, cancellationToken);
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, string? messageId, CancellationToken cancellationToken = default) => inner.SendMessageAsync(sessionId, text, images, messageId, cancellationToken);
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => inner.InterruptAsync(sessionId, cancellationToken);
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => inner.ListToolsAsync(sessionId, cancellationToken);
        public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => inner.PendingChangesAsync(cancellationToken);
        public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => inner.RespondApprovalAsync(requestId, allow, reason, cancellationToken, rememberForSession, cancelled);

        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null)
            => onQuestionRespond(machineName, cancellationToken, () => inner.RespondQuestionAsync(requestId, answers, cancellationToken, status, reason));

        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => inner.ListPendingAsync(cancellationToken);
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => inner.ListHostSessionsAsync(cancellationToken);
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => inner.HostSessionChangesAsync(cancellationToken);
        public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default) => inner.SubagentChangesAsync(cancellationToken);
    }
}
