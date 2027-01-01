using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Agent;

namespace Dsh.Tests;

/** Ordinary Chat uses the same authenticated Host transport as other clients, not a GUI AgentRegistry. */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class GuiHostChatIntegrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdinaryChat_CreatesOnlyOnHost_AndBroadcastsComposerImagesAndCommands()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gc", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var observer = await host.ConnectAsync("other-client", Ct);
        await using var fleet = Fleet(host, gui);
        var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, null, Ct);
        for (var attempt = 0; attempt < 100 && !chat.Commands.Any(command => command.Name == "goal"); attempt++)
        {
            await chat.RefreshCommandsAsync();
            if (!chat.Commands.Any(command => command.Name == "goal"))
                await Task.Delay(50, Ct);
        }
        Assert.Contains(chat.Commands, command => command.Name == "goal");
        await HeadlessGui.RunAsync(async () =>
        {
            var agents = gui.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            var before = agents.List().Count;
            await using var viewModel = new MainViewModel(gui.App, chat);
            var id = viewModel.CurrentSessionId.Value;
            Assert.Equal(before, agents.List().Count);
            Assert.Contains(await observer.ListHostSessionsAsync(Ct), session => session.SessionId == id && session.Kind == HostSessionKinds.Harness);

            viewModel.Composer.Input = "/goal";
            await GuiTestEnvironment.PumpAsync(viewModel.SubmitCommand.ExecuteAsync(null));
            await GuiTestEnvironment.WaitForAsync(viewModel,
                () => viewModel.Messages.Any(message => message.Kind == MessageKind.System && message.Text.Contains("no current goal", StringComparison.Ordinal)));
            var snapshot = await observer.GetSessionSnapshotAsync(id, Ct);
            Assert.Contains(snapshot.Events, item => item.Type == "command/run");
            Assert.Contains(snapshot.Events, item => item.Type == "command/done");

            var png = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3 };
            viewModel.AttachImage("clipboard.png", png, 3, 2);
            viewModel.Composer.Input = "ordinary local chat";
            await GuiTestEnvironment.PumpAsync(viewModel.SubmitCommand.ExecuteAsync(null));
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                () => viewModel.Messages.Any(message => message.Kind == MessageKind.User && !message.IsQueued && message.Text.Contains("ordinary local chat", StringComparison.Ordinal)),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            Assert.Single(viewModel.Messages, message => message.Kind == MessageKind.User && !message.IsQueued && message.Text.Contains("ordinary local chat", StringComparison.Ordinal));
            Assert.Empty(viewModel.Attachments);
            snapshot = await observer.GetSessionSnapshotAsync(id, Ct);
            var user = Assert.Single(snapshot.Events.Select(item => item.Data)
                .OfType<UserMessagePayload>(), item => item.Message.Content.OfType<Dsh.Llm.TextBlock>().Any(text => text.Text == "ordinary local chat"));
            Assert.Contains(user.Message.Content, block => block is ImageBlock { Attachment.Width: 3, Attachment.Height: 2 });
            Assert.Equal(before, agents.List().Count);
        });
    }

    [Fact]
    public async Task WorkspaceHarnessCard_SwitchesTheMainChatShell()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gw", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Root, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            var started = await viewModel.Workspace.Actions.StartAsync(
                "local",
                new RemoteAgentStartRequest(HostAgentKinds.Dsharp, host.Root, Title: "main-chat-route"),
                Ct);
            await GuiTestEnvironment.WaitForAsync(viewModel.Workspace.Dashboard,
                () => viewModel.Workspace.Dashboard.Find("local", started.SessionId) is not null);

            viewModel.Workspace.OpenSession("local", started.SessionId);
            await GuiTestEnvironment.WaitForAsync(viewModel,
                () => viewModel.CurrentSessionId.Value == started.SessionId && viewModel.Page == AppPage.Chat);
            Assert.Null(viewModel.Workspace.ActiveSession);
        });
    }

    [Fact]
    public async Task ClosingGui_DetachesOnly_AndPendingTaskCanBeAnsweredByAnotherClient()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gl", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var observer = await host.ConnectAsync("survivor", Ct);
        string id = "";
        Task<ApprovalOutcome>? waiting = null;
        WorkspaceHostLease detachedLease = default;
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, null, Ct);
            detachedLease = await fleet.Find(MachineSpec.LocalName)!.WaitConnectedAsync(Ct);
            await using (var viewModel = new MainViewModel(gui.App, chat))
            {
                id = viewModel.CurrentSessionId.Value;
                var agent = (AgentLoopAgent)host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(SessionId.Create(id))!;
                // Host work must not capture the GUI dispatcher that this test deliberately detaches.
                waiting = Task.Run(() => RemoteHostMultiClientTests.RaiseApprovalAsync(host, agent, "bash"), Ct);
                await GuiTestEnvironment.WaitForAsync(viewModel.Workspace.Notifications.Pending,
                    () => viewModel.Workspace.Notifications.Pending.Any(item => item.SessionId == id));
            }
            Dispatcher.UIThread.RunJobs();
        });
        Assert.True(detachedLease.Lifetime.IsCancellationRequested);
        await detachedLease.Closed.WaitAsync(Ct);
        Assert.NotNull(waiting);
        Assert.False(waiting.IsCompleted);
        var request = Assert.Single((await observer.ListPendingAsync(Ct)).Approvals, item => item.SessionId == id);
        Assert.True(await observer.RespondApprovalAsync(request.RequestId, true, cancellationToken: Ct));
        Assert.Equal(ApprovalOutcome.AllowedOnce, await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Contains(await observer.ListHostSessionsAsync(Ct), session => session.SessionId == id && session.Status != HostSessionStatuses.Exited);
        await observer.Agent.StopAgentAsync(id, Ct);
        Assert.Contains(await observer.ListHostSessionsAsync(Ct), session => session.SessionId == id && session.Status == HostSessionStatuses.Exited);
    }

    [Fact]
    public async Task PersistedPreFleetChat_IsResumedByHostWithSameIdentityAndFullTranscript()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gm", TestContext.Current.CancellationToken);
        var legacy = host.Environment.Agent.Session;
        var id = legacy.Id.Value;
        legacy.Append(new UserMessagePayload(MessageFactory.CreateUserText("persisted before fleet")), new SurfaceOp.Append());
        await host.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(legacy);
        await host.RestartHostAsync(Ct);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var observer = await host.ConnectAsync("migration-observer", Ct);
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, id, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            Assert.Equal(id, viewModel.CurrentSessionId.Value);
            Assert.Contains(viewModel.Messages, message => message.Kind == MessageKind.User && message.Text == "persisted before fleet");
            Assert.Contains(await observer.ListHostSessionsAsync(Ct), session => session.SessionId == id);
            Assert.DoesNotContain(gui.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.List(), agent => agent.Id.Value == id);
        });
    }

    /** Host 列出历史会话: 磁盘上的会话(前一个进程写的)必须在, 没写过事件的空会话不在。 */
    [Fact]
    public async Task HostSessionList_KeepsDiskHistory_AndSkipsSessionsWithoutEvents()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gl", TestContext.Current.CancellationToken);
        var persisted = host.Environment.Agent.Session;
        persisted.Append(new UserMessagePayload(MessageFactory.CreateUserText("历史会话")), new SurfaceOp.Append());
        await host.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(persisted);
        await host.RestartHostAsync(Ct);
        var client = await host.ConnectAsync("history-reader", Ct);

        var history = await client.ListSessionsAsync(Ct);
        Assert.Contains(history, session => session.Id == persisted.Id.Value);

        var empty = await client.CreateSessionAsync(host.Environment.App.Home.Root, Ct);
        Assert.DoesNotContain(await client.ListSessionsAsync(Ct), session => session.Id == empty.Id);
    }

    /** 启动 GUI 不新建会话: Host 重启后会话只剩磁盘日志, 未指定会话的打开必须恢复同工作区最近一次会话。 */
    [Fact]
    public async Task OpeningChat_WithoutSession_ResumesWorkspaceHistory_AfterHostRestart()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gs", Ct);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var cwd = host.Environment.Agent.Session.Header.Cwd!;

        string id;
        await using (var fleet = Fleet(host, gui))
        {
            using var chat = await HostChatSession.OpenAsync(fleet, cwd, null, Ct);
            id = chat.Id.Value;
            var store = host.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
            var session = store.Get(chat.Id)!;
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText("启动时不要新建会话")), new SurfaceOp.Append());
            await store.Flush(session);
        }
        await host.RestartHostAsync(Ct);

        await using var reopened = Fleet(host, gui);
        using var resumed = await HostChatSession.OpenAsync(reopened, cwd, null, Ct);
        Assert.Equal(id, resumed.Id.Value);
    }

    /** 同一个 Host 内重复打开: 还没写过事件的会话也必须在原会话上继续, 不能每次启动再建一个。 */
    [Fact]
    public async Task OpeningChat_WithoutSession_ReusesTheLiveSessionWithoutEvents()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gt", Ct);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var cwd = host.Environment.Agent.Session.Header.Cwd!;
        await using var fleet = Fleet(host, gui);

        string first;
        using (var chat = await HostChatSession.OpenAsync(fleet, cwd, null, Ct))
            first = chat.Id.Value;
        using (var again = await HostChatSession.OpenAsync(fleet, cwd, null, Ct))
            Assert.Equal(first, again.Id.Value);
    }

    [Fact]
    public async Task HostRevert_RebuildsRichChatProjection_WithoutKeepingDiscardedMessages()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gr", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            var agent = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(viewModel.CurrentSessionId)!;
            var keepCount = agent.Session.Seq;
            agent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("discarded tail")), new SurfaceOp.Append());
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () => viewModel.Messages.Any(message => message.Text == "discarded tail"));
            Assert.NotNull(agent.Session.Revert(keepCount));
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () => viewModel.Messages.All(message => message.Text != "discarded tail"));
            agent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("replacement after revert")), new SurfaceOp.Append());
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages, () => viewModel.Messages.Any(message => message.Text == "replacement after revert"));
            Assert.Single(viewModel.Messages, message => message.Text == "replacement after revert");
            Assert.DoesNotContain(viewModel.Messages, message => message.Text == "discarded tail");
        });
    }

    [Fact]
    public async Task AnotherClientAnswer_ClosesOrdinaryChatDecisionDialog_AndWinsOnce()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gd", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var observer = await host.ConnectAsync("answering-client", Ct);
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            var shown = new TaskCompletionSource<DecisionViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.DecisionRequested += decision =>
            {
                decision.Closed += value => closed.TrySetResult(value.Result);
                shown.TrySetResult(decision);
                return closed.Task;
            };
            var agent = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(viewModel.CurrentSessionId)!;
            var waiting = RemoteHostMultiClientTests.RaiseApprovalAsync(host, agent, "bash");
            var dialog = await GuiTestEnvironment.PumpAsync(shown.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.True(dialog.IsApproval);
            var pending = await RemoteHostMultiClientTests.NextAsync(observer.PendingChangesAsync(Ct), change => change.Pending.Approvals.Any(item => item.SessionId == viewModel.CurrentSessionId.Value));
            var request = Assert.Single(pending.Pending.Approvals, item => item.SessionId == viewModel.CurrentSessionId.Value);
            Assert.True(await observer.RespondApprovalAsync(request.RequestId, true, cancellationToken: Ct));
            Assert.Equal(ApprovalOutcome.Cancelled, await GuiTestEnvironment.PumpAsync(closed.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct)));
            Assert.Equal(ApprovalOutcome.AllowedOnce, await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.True(dialog.IsClosed);
            Assert.True(dialog.IsSuperseded);
            dialog.AllowAlwaysCommand.Execute(null);
            Assert.Equal(ApprovalOutcome.Cancelled, dialog.Result);
            Assert.False(await observer.RespondApprovalAsync(request.RequestId, false, cancellationToken: Ct));
            var change = await RemoteHostMultiClientTests.NextAsync(observer.PendingChangesAsync(Ct), item => item.Resolution?.RequestId == request.RequestId);
            Assert.Empty(change.Pending.Approvals);
            Assert.Empty(change.Pending.Questions);
            Assert.Equal(("answering-client", PendingResolutions.Allowed), (change.Resolution!.ResolvedBy, change.Resolution.Resolution));
        });
    }

    [Theory(Timeout = 120000)]
    [InlineData("answered")]
    [InlineData("dismissed")]
    [InlineData("remote")]
    public async Task OrdinaryChat_QuestionResultsCarryStatus_AndResolvedDialogsCannotSubmitAgain(string resolution)
    {
        await using var host = await HarnessHostFixture.CreateAsync("gqq", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var observer = await host.ConnectAsync("question-peer", Ct);
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, null, Ct);
            await using var viewModel = new MainViewModel(gui.App, chat);
            var shown = new TaskCompletionSource<DecisionViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.DecisionRequested += decision =>
            {
                decision.Closed += value => closed.TrySetResult(value.Result);
                shown.TrySetResult(decision);
                return closed.Task;
            };
            var agent = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(viewModel.CurrentSessionId)!;
            var service = host.Environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;
            var other = service.Ask(new([new("other", "Another session", Options: [new("Leave pending")])], host.Environment.Agent), Ct);
            await GuiTestEnvironment.WaitForAsync(viewModel.Workspace.Notifications.Pending,
                () => viewModel.Workspace.Notifications.Pending.Any(item => item.SessionId == host.Environment.Agent.Id.Value));
            Assert.False(shown.Task.IsCompleted);
            var waiting = service.Ask(new AskUserQuestionRequest(
            [
                new("choice", "Choose", Options: [new("Go", Value: "go", Default: true)], AllowCustom: false),
                new("notes", "Explain"),
            ], agent), Ct);
            var dialog = await GuiTestEnvironment.PumpAsync(shown.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
            var request = Assert.Single((await observer.ListPendingAsync(Ct)).Questions, item => item.SessionId == viewModel.CurrentSessionId.Value);
            Assert.Equal(request.RequestId, dialog.RequestId);
            Assert.Equal(request.RequestId, dialog.Questions[0].State.Prompt.RequestId);
            dialog.Questions[1].CustomText = "Local answer";
            if (resolution == "remote")
                Assert.True(await observer.RespondQuestionAsync(request.RequestId,
                    [new("choice", ["go"], null), new("notes", [], "Peer answer")], Ct));
            else if (resolution == "dismissed")
                dialog.CancelCommand.Execute(null);
            else
                dialog.SubmitCommand.Execute(null);
            var answer = await GuiTestEnvironment.PumpAsync(waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct));
            await GuiTestEnvironment.PumpAsync(closed.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct));
            Assert.True(dialog.IsClosed);
            Assert.False(dialog.CanSubmit);
            var original = dialog.Result;
            dialog.SubmitCommand.Execute(null);
            Assert.Same(original, dialog.Result);
            Assert.False(await observer.RespondQuestionAsync(request.RequestId, [], Ct, "dismissed", "user_cancelled"));
            Assert.Equal(resolution == "dismissed", answer.IsDismissed);
            if (answer.IsDismissed)
            {
                Assert.Empty(answer.Answers);
                Assert.Equal("user_cancelled", answer.Reason);
            }
            else
            {
                Assert.Equal(["go"], answer.Answers[0].Selected);
                Assert.Equal(resolution == "remote" ? "Peer answer" : "Local answer", answer.Answers[1].Custom);
            }
            var otherRequest = Assert.Single((await observer.ListPendingAsync(Ct)).Questions);
            Assert.Equal(host.Environment.Agent.Id.Value, otherRequest.SessionId);
            Assert.False(other.IsCompleted);
            Assert.True(await observer.RespondQuestionAsync(otherRequest.RequestId, [], Ct, "dismissed", "user_cancelled"));
            Assert.True((await other.WaitAsync(TimeSpan.FromSeconds(5), Ct)).IsDismissed);
        });
    }

    [Fact]
    public async Task KeyboardComposer_RebindsAfterReattach_AndSendsOrdinaryChatToHost()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gk", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var observer = await host.ConnectAsync("keyboard-observer", Ct);
        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = Fleet(host, gui);
            var chat = await HostChatSession.OpenAsync(fleet, host.Environment.Agent.Session.Header.Cwd!, null, Ct);
            var preferences = new GuiSettings(gui.App.Home);
            preferences.Save(preferences.Load() with { CloseAction = GuiSettings.CloseQuit });
            var window = new MainWindow(gui.App, chat);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            try
            {
                window.Show();
                var viewModel = window.ViewModel!;
                Assert.True(viewModel.IsDashboardPage);
                viewModel.ShowChatCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var view = Assert.Single(window.GetVisualDescendants().OfType<ChatView>());
                var parent = Assert.IsType<Grid>(view.Parent);
                var index = parent.Children.IndexOf(view);
                // Keep DataContext unchanged across unload/reload to exercise rebinding, not a context-change workaround.
                view.DataContext = viewModel;
                parent.Children.Remove(view);
                Dispatcher.UIThread.RunJobs();
                parent.Children.Insert(index, view);
                Dispatcher.UIThread.RunJobs();
                var input = view.FindControl<TextBox>("InputBox")!;
                Assert.True(input.IsEffectivelyVisible);
                Assert.True(input.Focus());
                window.KeyTextInput("typed through the ordinary composer");
                Assert.Equal("typed through the ordinary composer", viewModel.Composer.Input);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                if (viewModel.SubmitCommand.ExecutionTask is { } submission)
                    await GuiTestEnvironment.PumpAsync(submission);
                await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                    () => viewModel.Messages.Any(message => message.Kind == MessageKind.User
                        && !message.IsQueued
                        && message.Text.Contains("typed through the ordinary composer", StringComparison.Ordinal)),
                    () => GuiTestEnvironment.DescribeChatState(viewModel));
                var snapshot = await observer.GetSessionSnapshotAsync(viewModel.CurrentSessionId.Value, Ct);
                Assert.Single(viewModel.Messages, message => message.Kind == MessageKind.User
                    && !message.IsQueued
                    && message.Text.Contains("typed through the ordinary composer", StringComparison.Ordinal));
                Assert.Single(snapshot.Events.Select(item => item.Data).OfType<UserMessagePayload>(),
                    user => user.Message.Content.OfType<Dsh.Llm.TextBlock>().Any(block => block.Text == "typed through the ordinary composer"));
                // Schedule close ahead of the queued sticky scroll without reentering message projection.
                viewModel.MessagesChanged += () =>
                {
                    if (viewModel.Messages.Any(message => message.Text == "last message before closing"))
                        Dispatcher.UIThread.Post(window.Close, DispatcherPriority.Send);
                };
                var agent = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(viewModel.CurrentSessionId)!;
                agent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("last message before closing")), new SurfaceOp.Append());
                await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                    () => viewModel.Messages.Any(message => message.Text == "last message before closing"));
                Dispatcher.UIThread.RunJobs();
                await GuiTestEnvironment.PumpAsync(closed.Task.WaitAsync(Ct));
                Assert.False(window.IsVisible);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /**
     * 打开会话就把整段历史取齐: 不许"只剩尾巴"。
     *
     * 界面上的滚动条量与时间轴刻度都来自已加载的消息 —— 少一段历史, 用户既滚不过去也跳不过去,
     * 而且没有任何操作能把那段历史叫回来。所以这条用例不滚不跳, 只打开就要求首条事件序号为 0。
     */
    [Fact]
    public async Task OpeningASession_LoadsTheWholeHistory_WithoutAnyUserAction()
    {
        await using var host = await HarnessHostFixture.CreateAsync("gp", TestContext.Current.CancellationToken);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var id = host.Environment.Agent.Session.Id;
        var session = host.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(id)!.Session;
        // 造够三页多的事件: 直接写进宿主里那条活会话(界面要的是历史, 不是真实回合)。
        for (var turn = 1; session.Seq < 45_000; turn += 1)
        {
            session.Append(new TurnStartPayload(turn));
            session.Append(new StepStartPayload(turn, 1));
            session.Append(new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"chunk {session.Seq}\n")));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"第 {turn} 个问题")), new SurfaceOp.Append());
        }
        var total = session.Seq;
        var userMessages = SessionTimeline.UserMessages(session).Count;

        await using var fleet = Fleet(host, gui);
        await HeadlessGui.RunAsync(async () =>
        {
            using var chat = await HostChatSession.OpenAsync(fleet, host.Root, id.Value, Ct);
            await chat.HistoryReadyAsync();
            Assert.True(chat.HasWholeHistory, "打开会话必须带整段历史");
            Assert.Equal(0, chat.Events[0].Seq);
            Assert.Equal(total - 1, chat.Events[^1].Seq);
            // 时间轴的刻度来自用户消息: 整段都在, 刻度才可能覆盖全部。
            Assert.Equal(userMessages, SessionTimeline.FromEvents(chat.Events).Count);
        });
    }

    private static FleetWorkspace Fleet(HarnessHostFixture host, GuiTestEnvironment gui)
    {
        var options = FleetConnectionTests.TestOptions with { ClientName = "ordinary-gui-chat" };
        return new FleetWorkspace(new FleetWorkspaceServices(new MachineStore(gui.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
    }
}
