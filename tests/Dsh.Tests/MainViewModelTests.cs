using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using Dsh.Boot;
using Dsh.Compaction;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Agent;
using Dsh.Sdk;
using Dsh.Subagent;
using Dsh.Workspace;

namespace Dsh.Tests;

/** 主窗口视图模型的行为: 页面/标签切换、会话分组、命令通道、轨迹选中。 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class MainViewModelTests
{
    [Fact]
    public async Task PageTabAndSidebarCommands_SwitchState() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        Assert.True(viewModel.IsDashboardPage);
        Assert.False(viewModel.IsChatPage);
        viewModel.ShowSettingsCommand.Execute(null);
        Assert.True(viewModel.IsSettingsPage);
        viewModel.GoBackCommand.Execute(null);
        Assert.True(viewModel.IsDashboardPage);
        viewModel.ShowMarketCommand.Execute(null);
        Assert.True(viewModel.IsMarketPage);
        viewModel.ShowChatCommand.Execute(null);
        Assert.True(viewModel.IsChatPage);
        viewModel.GoBackCommand.Execute(null);
        Assert.True(viewModel.IsChatPage);
        viewModel.ShowDashboardCommand.Execute(null);
        Assert.True(viewModel.IsDashboardPage);

        Assert.False(viewModel.IsTraceTab);
        viewModel.ShowTraceCommand.Execute(null);
        Assert.True(viewModel.IsTraceTab);
        viewModel.ShowConversationCommand.Execute(null);
        Assert.False(viewModel.IsTraceTab);

        Assert.True(viewModel.IsSidebarVisible);
        viewModel.ToggleSidebarCommand.Execute(null);
        Assert.False(viewModel.IsSidebarVisible);
        viewModel.ToggleSidebarCommand.Execute(null);
        Assert.True(viewModel.IsSidebarVisible);
    });

    [Fact]
    public async Task AttachImage_AddsAttachmentAndSubmitsImageBlock() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        viewModel.AttachImage("shot.png", png, 4, 2);

        var attachment = Assert.Single(viewModel.Attachments);
        Assert.True(viewModel.HasAttachments);
        Assert.Equal("shot.png", attachment.Name);

        viewModel.Composer.Input = "look at this";
        await viewModel.SubmitCommand.ExecuteAsync(null);
        await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
            () => viewModel.Messages.Any(message => message.Kind == MessageKind.User && !message.IsQueued),
            () => GuiTestEnvironment.DescribeChatState(viewModel));

        Assert.Empty(viewModel.Attachments);
        Assert.False(viewModel.HasAttachments);

        var userMessage = environment.Agent.Session.SnapshotEvents()
            .Select(sessionEvent => sessionEvent.Data)
            .OfType<UserMessagePayload>()
            .Select(payload => payload.Message)
            .LastOrDefault(message => message.Content.Any(block => block is ImageBlock));
        Assert.NotNull(userMessage);
        Assert.Contains(userMessage.Content, block => block is ImageBlock);
        Assert.Contains(userMessage.Content, block => block is TextBlock { Text: "look at this" });
    });

    [Fact]
    public async Task Prompt_DoesNotAttachImagesReferencedInsideTextFiles() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        environment.CancelBeforeModelRequest();
        var cwd = environment.Agent.Session.Header.Cwd;
        Assert.NotNull(cwd);
        var image = Path.Combine(cwd, "shot.png");
        await File.WriteAllBytesAsync(image, OnePixelPng, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(cwd, "notes.md"),
            "见 shot.png 附图",
            TestContext.Current.CancellationToken);

        const string prompt = "read @notes.md";
        viewModel.Composer.Input = prompt;
        await viewModel.SubmitCommand.ExecuteAsync(null);
        await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
            () => viewModel.Messages.Any(message => message.Kind == MessageKind.User && !message.IsQueued),
            () => GuiTestEnvironment.DescribeChatState(viewModel));
        await GuiTestEnvironment.PumpAsync(environment.Agent.WhenIdle());

        var events = environment.Agent.Session.SnapshotEvents();
        var message = Assert.Single(events.Select(item => item.Data).OfType<UserMessagePayload>(),
            payload => payload.Message.Source is UserMessageSource).Message;
        Assert.Contains(message.Content, block => block is TextBlock text && text.Text == prompt);
        Assert.DoesNotContain(message.Content, block => block is TextBlock text && text.Text.Contains("shot.png", StringComparison.Ordinal));
        Assert.DoesNotContain(message.Content, block => block is ImageBlock);
        Assert.Contains(events,
            item => item.Data is TurnEndPayload { Reason: TurnEndReason.Aborted { Reason: AgentCancelCause.User } });
    });

    [Fact]
    public async Task OpenSession_FromSettingsOrMarket_ReturnsToChatPage() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var node = viewModel.Workspaces.SelectMany(workspace => workspace.Sessions).First();

        viewModel.ShowSettingsCommand.Execute(null);
        Assert.True(viewModel.IsSettingsPage);
        viewModel.OpenSessionCommand.Execute(node);
        Assert.True(viewModel.IsChatPage);
        Assert.Same(node, viewModel.SelectedSession);

        viewModel.ShowMarketCommand.Execute(null);
        Assert.True(viewModel.IsMarketPage);
        viewModel.OpenSessionCommand.Execute(node);
        Assert.True(viewModel.IsChatPage);
    });

    [Fact]
    public async Task NewSession_FromSettingsPage_ReturnsToChatPage() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        viewModel.ShowSettingsCommand.Execute(null);

        viewModel.NewSessionCommand.Execute(null);

        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.SelectedSession is { } selected && selected.SessionId != environment.Agent.Id);
        Assert.True(viewModel.IsChatPage);
        Assert.NotNull(viewModel.SelectedSession);
        Assert.NotEqual(environment.Agent.Id, viewModel.SelectedSession!.SessionId);
    });

    [Fact]
    public async Task NewSession_WithLocalDefaultWorkspace_LeavesRemoteSessionForLocalMachine() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var alias = MachineSpec.Local(environment.App.Home.Root, "remote-alias");
        new MachineStore(environment.App.Home).Save(FleetConfig.Empty with { Machines = [alias] });
        var chat = await environment.OpenChatAsync();
        var remote = chat.Fleet.Find(alias.Name);
        Assert.NotNull(remote);
        await GuiTestEnvironment.PumpAsync(remote!.WaitConnectedAsync(TestContext.Current.CancellationToken));
        var originalId = chat.Id.Value;
        await GuiTestEnvironment.PumpAsync(chat.SwitchToAsync(alias.Name, originalId, HostSessionKinds.Harness, TestContext.Current.CancellationToken));
        Assert.Equal(alias.Name, chat.Machine);
        var workspace = Directory.CreateDirectory(Path.Combine(environment.App.Home.Root, "local-workspace")).FullName;
        var settings = new GuiSettings(environment.App.Home);
        settings.Save(settings.Load() with { DefaultWorkspace = workspace });

        await using var viewModel = new MainViewModel(environment.App, chat);
        viewModel.NewSessionCommand.Execute(null);

        await GuiTestEnvironment.WaitForAsync((INotifyPropertyChanged)viewModel,
            () => viewModel.CurrentSessionId.Value != originalId);
        Assert.Equal(MachineSpec.LocalName, chat.Machine);
        Assert.Equal(workspace, chat.Header.Cwd);
    });

    [Fact]
    public void NewSessionTarget_PrefersExplicitLocalWorkspaceOverRemoteSession()
    {
        Assert.Equal((MachineSpec.LocalName, @"D:\work"), MainViewModel.NewSessionTarget("remote", "/home/dev/project", @"D:\work"));
        Assert.Equal(("remote", "/home/dev/project"), MainViewModel.NewSessionTarget("remote", "/home/dev/project", null));
        Assert.Equal(("remote", RemotePaths.Home), MainViewModel.NewSessionTarget("remote", null, null));
        Assert.Equal((MachineSpec.LocalName, @"D:\work"), MainViewModel.NewSessionTarget(MachineSpec.LocalName, @"D:\other", @"D:\work"));
        Assert.Equal((MachineSpec.LocalName, Environment.CurrentDirectory), MainViewModel.NewSessionTarget(MachineSpec.LocalName, null, null));
    }

    [Fact]
    public async Task HostBusyStateLost_ResetsOnlyWhenHostOrSessionIsGone()
    {
        await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateAsync();
            await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            environment.Agent.Session.Append(new TurnStartPayload(1));
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.IsBusy);

            viewModel.OnChatFailed("宿主进程已退出");

            Assert.False(viewModel.IsBusy);
            Assert.Equal("宿主进程已退出", viewModel.StatusText);
            Assert.True(MainViewModel.HostBusyStateLost(false, new RemoteSessionSummary { Status = HostSessionStatuses.Running }));
            Assert.True(MainViewModel.HostBusyStateLost(true, null));
            Assert.True(MainViewModel.HostBusyStateLost(true, new RemoteSessionSummary { Status = HostSessionStatuses.Exited }));
            Assert.False(MainViewModel.HostBusyStateLost(true, new RemoteSessionSummary { Status = HostSessionStatuses.Running }));
            Assert.False(MainViewModel.HostBusyStateLost(true, new RemoteSessionSummary { Status = HostSessionStatuses.WaitingForUser }));
            Assert.False(MainViewModel.HostBusyStateLost(true, new RemoteSessionSummary { Status = HostSessionStatuses.Idle }));
        });
    }

    [Fact]
    public async Task OpeningFromDashboard_ShowsChatPageBeforeTheSwitchCompletes() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        var created = await (await chat.ClientAsync()).CreateSessionAsync(
            chat.Header.Cwd ?? environment.App.Home.Root, TestContext.Current.CancellationToken);
        await using var viewModel = new MainViewModel(environment.App, chat);
        await GuiTestEnvironment.WaitForAsync(viewModel.Workspace.Fleet,
            () => viewModel.Workspace.Fleet.Find(MachineSpec.LocalName)!.Sessions.Any(session => session.SessionId == created.Id));
        viewModel.Workspace.Dashboard.Refresh();
        var card = viewModel.Workspace.Dashboard.Find(MachineSpec.LocalName, created.Id);
        Assert.NotNull(card);
        viewModel.ShowDashboardCommand.Execute(null);

        viewModel.Workspace.Dashboard.OpenCommand.Execute(card);

        Assert.True(viewModel.IsChatPage);
        await GuiTestEnvironment.WaitForAsync((INotifyPropertyChanged)viewModel,
            () => viewModel.CurrentSessionId.Value == created.Id);
    });

    /** 时间线的 GUI 入口: 消息带序号, 跳转只在本地滚, 回退与分叉落到服务端命令。 */
    [Fact]
    public async Task TimelineActions_JumpRevertAndForkTakeTheMessageSeq() => await HeadlessGui.RunAsync(async () =>
    {
        // 回退会截断会话, 不能碰同类的共享组合: 用隔离环境, 否则会污染其它用例的事件流。
        // 检查点在隔离环境里会去写 home 下的 git 仓库(被 ACL 拒), 会挡住回退; 这条用例只验证时间线语义, 关掉它。
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync($"""
            {GuiTestEnvironment.HomeSettings}
            plugins:
              "@deepseek-ai/dsh-checkpoints":
                enabled: false
            """);
        var session = environment.Agent.Session;
        session.Append(new TurnStartPayload(1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("keep me")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        session.Append(new TurnStartPayload(2));
        var target = session.Append(new UserMessagePayload(MessageFactory.CreateUserText("drop me")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
        session.Append(new TurnStartPayload(3));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("drop me too")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(3, new TurnEndReason.Completed()));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.Messages.Count(message => message.HasTimelineEntry) == 3);

        var message = Assert.Single(viewModel.Messages, item => item.Seq == target.Seq);
        MessageViewModel? scrolled = null;
        viewModel.ScrollRequested += requested => scrolled = requested;

        viewModel.JumpToMessageCommand.Execute(message);
        Assert.Same(message, scrolled);

        await viewModel.RevertToMessageCommand.ExecuteAsync(message);
        await GuiTestEnvironment.WaitForAsync(
            (INotifyCollectionChanged)viewModel.Messages,
            () => viewModel.Messages.Count(item => item.HasTimelineEntry) == 1,
            () => GuiTestEnvironment.DescribeChatState(viewModel));
        Assert.Equal(["keep me"], viewModel.Messages.Where(item => item.IsUser).Select(item => item.Text));
        // 被回退的那条原文回输入区: 用户接下来就是改它再发, 而不是留在转录里当一条"卡住"的消息。
        Assert.Equal("drop me", viewModel.Composer.Input);
        Assert.False(viewModel.IsBusy, "截断之后没有回合在跑, 停止按钮不该继续显示");
    });
    /** 分叉要经 host 的 /timestamp 命令真的落盘, 并且分叉出的会话能直接打开(不是让用户自己去翻列表)。 */
    [Fact]
    public async Task ForkAtMessage_CreatesASessionAndOpensIt() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var session = environment.Agent.Session;
        session.Append(new TurnStartPayload(1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("first")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        session.Append(new TurnStartPayload(2));
        var target = session.Append(new UserMessagePayload(MessageFactory.CreateUserText("second")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
        session.Append(new TurnStartPayload(3));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("third")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(3, new TurnEndReason.Completed()));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.Messages.Count(message => message.HasTimelineEntry) == 3);
        var message = Assert.Single(viewModel.Messages, item => item.Seq == target.Seq);

        await viewModel.ForkAtMessageCommand.ExecuteAsync(message);

        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.SelectedSession is { } node && node.SessionId.Value != session.Id.Value);
        // 标题沿用父会话的标题(不是 uuid), 后面带被分叉的位置。
        var parentTitle = session.Header.Title;
        Assert.NotNull(parentTitle);
        Assert.StartsWith($"fork of {parentTitle} @", viewModel.SelectedSession!.Title, StringComparison.Ordinal);
        // 新会话里只有被选中那条之前的内容, 它自己的原文回到新会话的输入区。
        Assert.Equal(["first"], viewModel.Messages.Where(item => item.IsUser).Select(item => item.Text));
        Assert.Equal("second", viewModel.Composer.Input);
    });

    /**
     * 一条会话里写到一半的内容不许跟着用户进下一条会话, 否则很容易把草稿发给错的会话。
     * 草稿本身不能丢: 切回去还要在。
     */
    [Fact]
    public async Task SwitchingSessions_KeepsDraftInItsOwnSession() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var first = viewModel.SelectedSession!;
        viewModel.Composer.Input = "只属于第一条会话的草稿";
        viewModel.Composer.CaretIndex = 3;

        viewModel.NewSessionCommand.Execute(null);
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.SelectedSession is { } selected && selected.SessionId != first.SessionId);
        Assert.Equal("", viewModel.Composer.Input);

        var second = viewModel.SelectedSession!;
        viewModel.Composer.Input = "第二条会话的草稿";
        viewModel.SelectedSession = first;
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.Composer.Input == "只属于第一条会话的草稿");
        Assert.Equal(3, viewModel.Composer.CaretIndex);

        viewModel.SelectedSession = second;
        await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.Composer.Input == "第二条会话的草稿");
    });

    /** 附件同样不许跟着切换会话跑: 图片是发给当前会话的, 换了会话就没了归属。 */
    [Fact]
    public async Task SwitchingSessions_KeepsAttachmentsInTheirOwnSession() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var first = viewModel.SelectedSession!;
        viewModel.AttachImage("draft.png", OnePixelPng, 1, 1);
        Assert.Single(viewModel.Attachments);
        Assert.True(viewModel.HasAttachments);

        viewModel.NewSessionCommand.Execute(null);
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.SelectedSession is { } selected && selected.SessionId != first.SessionId);
        Assert.Empty(viewModel.Attachments);
        Assert.False(viewModel.HasAttachments);

        viewModel.SelectedSession = first;
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.SelectedSession?.SessionId == first.SessionId && viewModel.Attachments.Count > 0);
        Assert.Single(viewModel.Attachments);
        Assert.True(viewModel.HasAttachments);
    });

    /**
     * 徽标必须跟到"subagent 工具开跑"这一刻: 只看宿主会话列表的话, 无头子代理在升档前不进列表,
     * 徽标就一直是 0, 要等到下一个回合某个把它写进店的时机才跳出来 —— 用户在这期间无从判断子代理起没起来。
     */
    [Fact]
    public async Task SubagentBadge_RefreshesOnTheToolCall_WithoutWaitingForTheNextTurn() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var runtime = environment.App.Ctx.Get<SubagentRuntime>(SubagentRuntime.ServiceName)!;
        var run = await runtime.StartAsync("spawn", new SubagentStartRequest
        {
            Parent = environment.Agent,
            Label = "badge-live",
            Prompt = [new TextBlock("badge live")],
            Signal = TestContext.Current.CancellationToken,
        });
        try
        {
            var session = environment.Agent.Session;
            var callId = ToolCallId.Create($"call-badge-{run.Id.Value}");
            session.Append(new TurnStartPayload(1));
            var callSeq = session.Seq;
            session.Append(new ToolCallPayload(1, 1, callId, ISubagentService.DefaultToolName, """{"description":"badge-live"}"""));
            session.Append(
                new ToolResultPayload(1, 1, MessageFactory.CreateToolResultMessage(callId, [new TextBlock("done")], false)),
                new SurfaceOp.Append(),
                [callSeq]);
            session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

            await GuiTestEnvironment.WaitForAsync(viewModel.Subagents, () => viewModel.Subagents.Badge == "1");
            Assert.Equal(run.Id, Assert.Single(viewModel.Subagents.Nodes).Id);
            Assert.True(viewModel.Subagents.Nodes[0].IsLive);
        }
        finally { await run.DisposeAsync(); }
    });

    /** 时间轴的数据来自宿主(整段会话), 不是"已渲染多少"。 */
    [Fact]
    public async Task TimelineComesFromTheHostAndCoversEveryUserMessage() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var session = environment.Agent.Session;
        session.Append(new TurnStartPayload(1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("第一条给我的问题")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        await GuiTestEnvironment.WaitForAsync(viewModel.TimelineEntries, () => viewModel.TimelineEntries.Count == 1);
        var entry = Assert.Single(viewModel.TimelineEntries);
        Assert.Contains("第一条给我的问题", entry.Preview, StringComparison.Ordinal);
        Assert.True(viewModel.TimelineTotalEvents > entry.Seq);
    });

    /** 1x1 透明 PNG: 附件存储只认字节, 不需要真的图片解码。 */
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [Fact]
    public async Task Sessions_GroupedByWorkspace_AndMarkCurrentSessionSelected() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var workspace = Assert.Single(viewModel.Workspaces);
        Assert.NotEmpty(workspace.Name);
        var node = Assert.Single(workspace.Sessions);
        Assert.Equal(environment.Agent.Id, node.SessionId);
        Assert.Same(node, viewModel.SelectedSession);
        Assert.True(node.IsSelected);
        Assert.True(node.IsLive);
    });

    /** 侧栏"运行中"指示由后台会话的 TurnStart/TurnEnd 驱动, 不限于当前显示会话。 */
    [Fact]
    public async Task SessionNode_TracksRunningState_FromTurnEvents() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = await GuiTestEnvironment.CreateAsync();
        await using var environmentScope = environment;
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var session = environment.Agent.Session;
        var node = viewModel.Workspaces.SelectMany(workspace => workspace.Sessions).First(item => item.SessionId == session.Id);
        Assert.False(node.IsRunning);

        viewModel.NewSessionCommand.Execute(null);
        await GuiTestEnvironment.WaitForAsync(viewModel,
            () => viewModel.SelectedSession is { } selected && selected.SessionId != session.Id);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var remove = environment.Agent.Ctx.OnWaterfall<AgentPreStepNotification>((notification, _) =>
        {
            entered.TrySetResult();
            return new ValueTask<object?>(release.Task.WaitAsync(notification.Payload.Signal));
        });
        try
        {
            environment.Agent.Followup(MessageFactory.CreateUserText("Verify the background session running indicator."));
            await GuiTestEnvironment.PumpAsync(entered.Task);
            await GuiTestEnvironment.WaitForAsync(node, () => node.IsRunning);
            Assert.Equal(AgentStatus.Running, environment.Agent.Status);
            Assert.True(FindNode(viewModel, session.Id)!.IsRunning);

            release.TrySetResult(new PreStepDecision.Reject());
            await GuiTestEnvironment.PumpAsync(environment.Agent.WhenIdle());
            await GuiTestEnvironment.WaitForAsync(node, () => !node.IsRunning);
            Assert.Equal(AgentStatus.Idle, environment.Agent.Status);
            Assert.False(FindNode(viewModel, session.Id)!.IsRunning);
            Assert.DoesNotContain(session.SnapshotEvents(), item => item.Data is StepStartPayload);
        }
        finally
        {
            release.TrySetResult(new PreStepDecision.Reject());
            remove();
            await GuiTestEnvironment.PumpAsync(environment.Agent.WhenIdle());
        }
    });

    /** 交付物清单: 打开会话时从日志回放, 之后跟随新声明与回退。 */
    [Fact]
    public async Task Deliverables_ReplayFromLog_ThenFollowLiveEventsAndRevert() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = GuiTestEnvironment.CreateBlocking();
        await using var environmentScope = environment;
        var session = environment.Agent.Session;
        var report = Path.Combine(session.Header.Cwd!, "report.docx");
        var data = Path.Combine(session.Header.Cwd!, "data.xlsx");
        await File.WriteAllTextAsync(report, "report", TestContext.Current.CancellationToken);
        session.Append(new DeliverablesPresentedPayload(1, ToolCallId.Create("call-1"), [new PresentedFile(report, "报告")]));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var replayed = Assert.Single(viewModel.Deliverables.Items);
        Assert.Equal((report, "报告", true), (replayed.Path, replayed.Description, replayed.Exists));
        Assert.Equal("1", viewModel.Deliverables.Badge);
        Assert.Contains(viewModel.TraceItems, item => item.Title == "交付物 1 个");

        var cut = session.Seq;
        session.Append(new DeliverablesPresentedPayload(1, ToolCallId.Create("call-2"), [new PresentedFile(data)]));
        await GuiTestEnvironment.WaitForAsync(viewModel.Deliverables.Items, () => viewModel.Deliverables.Items.Count == 2);
        Assert.False(viewModel.Deliverables.Items[1].Exists);

        Assert.NotNull(session.Revert(cut));
        await GuiTestEnvironment.WaitForAsync(viewModel.Deliverables.Items, () => viewModel.Deliverables.Items.Count == 1);
        Assert.Equal(report, Assert.Single(viewModel.Deliverables.Items).Path);
    });


    /** 回退是只追加的事件(阶段 4a): 界面按它收掉那一段, 日志本身不变短。 */
    [Fact]
    public async Task RevertEvent_DropsTheTailButKeepsTheLog() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        session.Append(new TurnStartPayload(1));
        session.Append(new StepStartPayload(1, 1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("第一轮留下")), new SurfaceOp.Append());
        var boundary = session.Seq;
        session.Append(new TurnStartPayload(2));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("第二轮要被回退")), new SurfaceOp.Append());
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        Assert.Contains(viewModel.Messages, message => message.Text.Contains("第二轮要被回退", StringComparison.Ordinal));
        var before = session.Seq;

        Assert.NotNull(session.Revert(boundary, "test"));

        await GuiTestEnvironment.WaitForAsync(
            viewModel.Messages,
            () => viewModel.Messages.All(message => !message.Text.Contains("第二轮要被回退", StringComparison.Ordinal)));
        Assert.Contains(viewModel.Messages, message => message.Text.Contains("第一轮留下", StringComparison.Ordinal));
        Assert.Contains(viewModel.TraceItems, item => item.Title == $"回退到 #{boundary} 之前");
        // 只追加: 日志比回退前更长, 被回退的事件仍在日志里。
        Assert.Equal(before + 1, session.Seq);
        Assert.Contains(session.SnapshotEvents(), ev => ev.Data is UserMessagePayload payload
            && payload.Message.Content.OfType<TextBlock>().Any(block => block.Text == "第二轮要被回退"));
    });

    [Fact]
    public async Task SnapshotReplay_MapsEventsToMessagesAndTrace() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var session = environment.Agent.Session;
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("你好")), new SurfaceOp.Append());
        session.Append(new TurnStartPayload(1));
        session.Append(new RequestContextPayload("test", "test-model"));
        session.Append(new ToolCallPayload(1, 1, ToolCallId.Create("call-1"), "bash", """{"command":"ls"}"""));
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        Assert.Collection(
            viewModel.Messages,
            message => Assert.Equal(MessageKind.User, message.Kind),
            message => Assert.Equal(MessageKind.Tool, message.Kind));
        Assert.Contains(viewModel.TraceItems, item => item.Kind == TraceKind.Turn);
        Assert.Contains(viewModel.TraceItems, item => item.Kind == TraceKind.Context);
        Assert.Contains(viewModel.TraceItems, item => item.Kind == TraceKind.Tool);
        Assert.False(viewModel.IsBusy);
    });

    /** 模型偶尔会给出重复键的参数 JSON: 展示层必须容错, 不能让一条 tool/call 事件把整个 GUI 带崩。 */
    [Fact]
    public async Task LiveToolCall_ToleratesDuplicateKeysInArguments() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var session = environment.Agent.Session;
        session.Append(new TurnStartPayload(1));
        session.Append(new ToolCallPayload(1, 1, ToolCallId.Create("call-dup"), "bash",
            """{"command":"Get-Process","command":"Get-Date","description":"重复键"}"""));

        await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
            () => viewModel.Messages.Any(message => message.Kind == MessageKind.Tool),
            () => GuiTestEnvironment.DescribeChatState(viewModel));

        var tool = Assert.Single(viewModel.Messages, message => message.Kind == MessageKind.Tool);
        Assert.Equal("Get-Date\ndescription: 重复键", tool.Detail);
    });

    /** 运行时上下文注入只应出现一行: 请求元数据(request/context)不重复进正文, 插件名也不该再补一个 @。 */
    [Fact]
    public async Task PluginInjectedContext_RendersSingleRow() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var session = environment.Agent.Session;
        session.Append(
            new UserMessagePayload(MessageFactory.CreateUserMessage(
                [new TextBlock("runtime context")],
                new PluginMessageSource("@deepseek-ai/dsh-system-prompt"))),
            new SurfaceOp.Append());
        session.Append(new RequestContextPayload("openai-compatible", "deepseek-v4-flash"));

        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var message = Assert.Single(viewModel.Messages);
        Assert.Equal(MessageKind.Context, message.Kind);
        Assert.Equal("上下文注入 · @deepseek-ai/dsh-system-prompt", message.Text);
        Assert.False(message.HasRole);
        Assert.False(message.IsExpanded);
        Assert.True(message.ShowPreview);
        Assert.False(message.ShowDetail);
        Assert.Contains(viewModel.TraceItems, item => item.Title.StartsWith("请求上下文", StringComparison.Ordinal));
    });

    [Fact]
    public async Task SelectTraceItem_MarksSelectionAndRequestsScroll() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var session = environment.Agent.Session;
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("你好")), new SurfaceOp.Append());
        session.Append(new TurnStartPayload(1));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        MessageViewModel? scrolled = null;
        viewModel.ScrollRequested += message => scrolled = message;
        var trace = viewModel.TraceItems.First(item => item.Kind == TraceKind.Turn);
        viewModel.SelectTraceItemCommand.Execute(trace);

        Assert.True(trace.IsSelected);
        Assert.Same(viewModel.Messages[^1], scrolled);
    });

    [Fact]
    public async Task Submit_SlashCommand_RunsThroughCommandsService() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.Composer.Input = "/plugins";
        await viewModel.SubmitCommand.ExecuteAsync(null);

        Assert.Equal("", viewModel.Composer.Input);
        var message = Assert.Single(viewModel.Messages);
        Assert.Equal(MessageKind.System, message.Kind);
        Assert.Contains("dsh-", message.Text);
    });

    [Fact]
    public async Task CompactionFeed_ExposesBusyProgressThenSummaryAndCompletion() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        var session = environment.Agent.Session;
        var compactionId = CompactionId.Create("cmp-gui");
        session.Append(new CompactionStartPayload(compactionId, null, null));
        await using var viewModel = new MainViewModel(environment.App, chat);
        await GuiTestEnvironment.WaitForAsync(
            (INotifyCollectionChanged)viewModel.Messages,
            () => viewModel.IsBusy && viewModel.Messages.Any(message => message.Kind == MessageKind.Context),
            () => GuiTestEnvironment.DescribeChatState(viewModel));

        const string summaryText = "GUI 压缩摘要正文";
        session.Append(new CompactionSummaryPayload(
            compactionId,
            null,
            [new TextBlock(summaryText)],
            new ShadowedRange(0, 10),
            [0, 1, 2, 3],
            4321,
            "deepseek-official",
            "deepseek-v4-flash"));
        session.Append(new CompactionEndPayload(compactionId, null, null));
        await GuiTestEnvironment.WaitForAsync((INotifyPropertyChanged)viewModel, () => !viewModel.IsBusy);
        Assert.Single(viewModel.Messages, message =>
            message.Kind == MessageKind.Context && message.Detail == summaryText);
    });

    /** 压缩检查点的正文已经由摘要行渲染过, 再当成上下文注入会让同一段摘要出现两次。 */
    [Fact]
    public async Task CompactionCheckpointMessage_IsNotRenderedTwiceAsContextInjection() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        var session = environment.Agent.Session;
        var compactionId = CompactionId.Create("cmp-gui-dupe");
        session.Append(new CompactionStartPayload(compactionId, null, null));
        session.Append(new CompactionSummaryPayload(
            compactionId, null, [new TextBlock("唯一摘要戊")], new ShadowedRange(0, 5), [0, 1], 100,
            "deepseek-official", "deepseek-v4-flash"));
        session.Append(
            new UserMessagePayload(new UserMessage
            {
                Id = MessageFactory.NewId(),
                Content = [new TextBlock("唯一摘要戊")],
                Source = CompactionCheckpoint.Source(compactionId),
            }),
            new SurfaceOp.Append());
        session.Append(new CompactionEndPayload(compactionId, null, null));
        await GuiTestEnvironment.PumpAsync(chat.ReloadAsync());
        await using var viewModel = new MainViewModel(environment.App, chat);

        Assert.Single(viewModel.Messages, message =>
            message.Text.Contains("唯一摘要戊", StringComparison.Ordinal)
            || message.Detail.Contains("唯一摘要戊", StringComparison.Ordinal));
    });

    /**
     * 命令结果属于发起它的那条会话。
     * 现场(图 2): 会话 A 里跑 /compact(要几分钟), 期间切到 B, 结束时 "Compacted ... tokens" 被追加进了 B 的转录。
     */
    [Fact]
    public async Task CommandResult_StaysOutOfTheSessionTheUserSwitchedTo() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        var second = await CreateSecondSessionAsync(environment, chat);
        var (started, release, sessions) = RegisterSlowCommand(environment, "slowcommand");
        await using var viewModel = new MainViewModel(environment.App, chat);
        var origin = viewModel.CurrentSessionId;

        viewModel.Composer.Input = "/slowcommand";
        var running = viewModel.SubmitCommand.ExecuteAsync(null);
        await GuiTestEnvironment.PumpAsync(started);
        Assert.Equal([origin], sessions);

        await SwitchToSessionAsync(viewModel, second);
        release.SetResult();
        await GuiTestEnvironment.PumpAsync(running);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(second, viewModel.CurrentSessionId);
        Assert.DoesNotContain(viewModel.Messages, message =>
            message.Text.Contains("慢命令结果乙", StringComparison.Ordinal));
    });

    /**
     * 长命令(压缩可以跑几分钟)在一条会话里跑着时, 提交不能被它挡死:
     * 否则 SubmitCommand 的 CanExecute 为 false, 另一条会话连回车都按不出去, 两条会话就不可能同时压缩。
     */
    [Fact]
    public async Task Submit_RunsTheCommandsOfTwoSessionsConcurrently() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        var second = await CreateSecondSessionAsync(environment, chat);
        var (started, release, sessions) = RegisterSlowCommand(environment, "slowcommand");
        await using var viewModel = new MainViewModel(environment.App, chat);
        var origin = viewModel.CurrentSessionId;

        viewModel.Composer.Input = "/slowcommand";
        var first = viewModel.SubmitCommand.ExecuteAsync(null);
        await GuiTestEnvironment.PumpAsync(started);
        Assert.True(viewModel.SubmitCommand.CanExecute(null), "命令还在跑时提交必须仍然按得下去");

        await SwitchToSessionAsync(viewModel, second);
        viewModel.Composer.Input = "/slowcommand";
        var other = viewModel.SubmitCommand.ExecuteAsync(null);
        await WaitUntilAsync(() =>
        {
            lock (sessions)
                return sessions.Count == 2;
        });
        Assert.Contains(origin, sessions);
        Assert.Contains(second, sessions);

        release.SetResult();
        await GuiTestEnvironment.PumpAsync(Task.WhenAll(first, other));
    });

    /** 状态栏那句"正在压缩上下文…"必须随压缩结束收回去: 原先没人清, 它会一直挂到下一次改状态为止。 */
    [Fact]
    public async Task CompactionProgress_LeavesTheStatusBarWhenCompactionEnds() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        await using var viewModel = new MainViewModel(environment.App, chat);
        var compactionId = CompactionId.Create("cmp-status");
        environment.Agent.Session.Append(new CompactionStartPayload(compactionId, null, null));
        await GuiTestEnvironment.WaitForAsync(
            (INotifyPropertyChanged)viewModel,
            () => viewModel.StatusText == "正在压缩上下文…");

        environment.Agent.Session.Append(new CompactionEndPayload(compactionId, null, null));
        await GuiTestEnvironment.WaitForAsync(
            (INotifyPropertyChanged)viewModel,
            () => viewModel.StatusText != "正在压缩上下文…");

        Assert.Equal("准备就绪", viewModel.StatusText);
        Assert.False(viewModel.IsBusy);
    });

    /** 上一条会话在压, 不代表切过去的那条也在压: 压缩提示不能跟着用户跑到别的会话的状态栏里。 */
    [Fact]
    public async Task CompactionProgress_DoesNotFollowTheUserToAnotherSession() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var chat = await environment.OpenChatAsync();
        var second = await CreateSecondSessionAsync(environment, chat);
        await using var viewModel = new MainViewModel(environment.App, chat);
        environment.Agent.Session.Append(new CompactionStartPayload(CompactionId.Create("cmp-other"), null, null));
        await GuiTestEnvironment.WaitForAsync(
            (INotifyPropertyChanged)viewModel,
            () => viewModel.StatusText == "正在压缩上下文…");

        await SwitchToSessionAsync(viewModel, second);

        Assert.NotEqual("正在压缩上下文…", viewModel.StatusText);
        Assert.False(viewModel.IsBusy);
    });

    /** 第二个会话: 走宿主真实的建会话通道, 它才会进侧栏目录。 */
    private static async Task<SessionId> CreateSecondSessionAsync(GuiTestEnvironment environment, HostChatSession chat)
    {
        var cwd = chat.Header.Cwd ?? environment.Agent.Session.Header.Cwd ?? Environment.CurrentDirectory;
        var created = await (await chat.ClientAsync()).CreateSessionAsync(cwd, cancellationToken: TestContext.Current.CancellationToken);
        return SessionId.Create(created.Id);
    }

    /** 像用户点侧栏那样切会话: 选中节点触发切换, 等界面确实跟上了那条会话。 */
    private static async Task SwitchToSessionAsync(MainViewModel viewModel, SessionId id)
    {
        await WaitUntilAsync(() =>
        {
            viewModel.RefreshSessionsCommand.Execute(null);
            return FindNode(viewModel, id) is not null;
        });
        viewModel.SelectedSession = FindNode(viewModel, id);
        await GuiTestEnvironment.WaitForAsync((INotifyPropertyChanged)viewModel, () => viewModel.CurrentSessionId == id);
    }

    /** 宿主上注册一条慢命令: 模拟跑几分钟的 /compact, 期间用户可以切会话。 */
    private static (Task Started, TaskCompletionSource Release, List<SessionId> Sessions) RegisterSlowCommand(
        GuiTestEnvironment environment, string name)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessions = new List<SessionId>();
        environment.App.Ctx.Get<CommandsService>(CommandsService.ServiceName)!.Register(new CommandDefinition
        {
            Name = name,
            Description = "测试用的慢命令",
            Handler = async invocation =>
            {
                lock (sessions)
                    sessions.Add(invocation.Agent.Session.Id);
                started.TrySetResult();
                await release.Task;
                return new CommandResult.Success("慢命令结果乙");
            },
        });
        return (started.Task, release, sessions);
    }

    /** 等一个普通条件成立(这条链条上没有集合/属性通知可挂)。 */
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            if (condition())
                return;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.Fail("condition was not reached");
    }
    [Fact]
    public async Task Submit_TextMessage_IsRenderedOnceFromSessionEvent() => await HeadlessGui.RunAsync(async () =>
        {
            var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            await using var environmentScope = environment;
            await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

            viewModel.Composer.Input = "你好";
            await viewModel.SubmitCommand.ExecuteAsync(null);

            // Host events may arrive before the RPC reply; verify the eventual single rendered user message.
            await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                () => viewModel.Messages.Any(message => message.Kind == MessageKind.User && !message.IsQueued),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            var rendered = Assert.Single(viewModel.Messages, message => message.Kind == MessageKind.User);
            Assert.Contains("你好", rendered.Text, StringComparison.Ordinal);
            Assert.Single(environment.Agent.Session.SnapshotEvents().Select(item => item.Data).OfType<UserMessagePayload>(),
                payload => payload.Message.Content.OfType<TextBlock>().Any(block => block.Text == "你好"));
        });

    [Fact]
    public async Task Submit_EmptyInput_DoesNothing() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.Composer.Input = "   ";
        await viewModel.SubmitCommand.ExecuteAsync(null);

        Assert.Empty(viewModel.Messages);
        Assert.False(viewModel.IsBusy);
    });

    [Fact]
    public async Task SettingsFacade_WritesSafetySettingsThroughSingleEntry() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.Settings.UpdateSafety(autoApprove: true,
            new Dictionary<string, PermissionMatcher> { ["deny-delete"] = new() { Dialect = "posix", Args = new() { ["command"] = "rm -rf /*" } } },
            new Dictionary<string, PermissionMatcher> { ["allow-write"] = new() { Tool = ["write"] } });

        var reloaded = viewModel.Settings.Load();
        var safety = Assert.IsType<SafetySettings>(reloaded.Safety);
        Assert.True(safety.AutoApprove);
        Assert.Equal("rm -rf /*", safety.Blacklist["deny-delete"].Args["command"]);
        Assert.Equal(["write"], safety.Whitelist["allow-write"].Tool);
        Assert.True(File.Exists(viewModel.Settings.SettingsPath));
    });

    [Fact]
    public async Task RestoredSession_KeepsListedAndReplayable() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var sessionId = environment.Agent.Id;
        environment.Agent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("第一条")), new SurfaceOp.Append());
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(environment.Agent.Session);

        await using var restarted = await environment.RestartAsync();
        await using var viewModel = new MainViewModel(restarted.App, await restarted.OpenChatAsync(sessionId));

        Assert.Collection(viewModel.Messages, message => Assert.Equal("第一条", message.Text));
        var nodes = viewModel.Workspaces.SelectMany(workspace => workspace.Sessions).ToList();
        var node = Assert.Single(nodes, candidate => candidate.SessionId == sessionId);
        Assert.Equal(sessionId, viewModel.CurrentSessionId);
        Assert.True(node.IsLive);
    });


    /** 内容命中: 标题/workspace 不匹配时靠 FTS 命中, 并带出摘要; 关闭搜索后复位。 */
    [Fact]
    public async Task SessionSearch_ContentHit_CarriesSnippet_AndResetsOnClose() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var environmentScope = environment;
        environment.Agent.Session.Append(
            new UserMessagePayload(MessageFactory.CreateUserText("baseline session title")), new SurfaceOp.Append());
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        environment.Agent.Session.Append(
            new UserMessagePayload(MessageFactory.CreateUserText("unique-platypus-token")), new SurfaceOp.Append());
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(environment.Agent.Session);

        Assert.False(viewModel.IsSearchOpen);
        viewModel.ToggleSearchCommand.Execute(null);
        Assert.True(viewModel.IsSearchOpen);
        viewModel.SearchText = "platypus";

        if (FindNode(viewModel, environment.Agent.Id) is null)
            await GuiTestEnvironment.WaitForAsync(viewModel.Workspaces, () => FindNode(viewModel, environment.Agent.Id) is not null);
        var node = FindNode(viewModel, environment.Agent.Id);
        Assert.NotNull(node);
        if (!node.HasMatchSnippet)
            await GuiTestEnvironment.WaitForAsync(node, () => node.HasMatchSnippet);

        Assert.Contains("platypus", node.MatchSnippet);

        viewModel.ToggleSearchCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(viewModel.IsSearchOpen);
        Assert.Equal("", viewModel.SearchText);
        Assert.True(FindNode(viewModel, environment.Agent.Id) is { HasMatchSnippet: false });
    });

    [Fact]
    public async Task SessionSearch_LateStaleResponse_DoesNotPolluteNewQueryOrCloseSearch() => await HeadlessGui.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("srchrace", ct);
        await using var gui = await GuiTestEnvironment.CreateIsolatedAsync();
        var options = FleetConnectionTests.TestOptions with { ClientName = "ux-gui-search-race" };
        var platypusEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var platypusRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var walrusFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var targetSessionId = "";

        await using var fleet = new FleetWorkspace(new SearchInterceptWorkspaceServices(
            new FleetWorkspaceServices(
                new MachineStore(gui.App.Home),
                options,
                () => new FleetClient([MachineSpec.Local(host.Root)], options)),
            (query, _, _) =>
            {
                if (string.Equals(query, "platypus", StringComparison.Ordinal))
                {
                    platypusEntered.TrySetResult();
                    return WaitAndReturnStaleAsync(platypusRelease.Task, targetSessionId);
                }
                if (string.Equals(query, "walrus", StringComparison.Ordinal))
                {
                    walrusFinished.TrySetResult();
                    return Task.FromResult<IReadOnlyList<RemoteSessionSearchHit>>([]);
                }
                return Task.FromResult<IReadOnlyList<RemoteSessionSearchHit>>([]);
            }));
        fleet.Start();
        var chat = await HostChatSession.OpenAsync(fleet, host.Environment.App.Home.Root, null, ct);
        targetSessionId = chat.Id.Value;
        await using var viewModel = new MainViewModel(gui.App, chat);
        await GuiTestEnvironment.WaitForAsync(viewModel.Workspaces, () => FindNode(viewModel, chat.Id) is not null);

        // 1. Late response for query A ("platypus") arriving after query B ("walrus") completed must not pollute _contentMatches.
        viewModel.ToggleSearchCommand.Execute(null);
        viewModel.SearchText = "platypus";
        await GuiTestEnvironment.PumpAsync(platypusEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));

        viewModel.SearchText = "walrus";
        await GuiTestEnvironment.PumpAsync(walrusFinished.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
        platypusRelease.TrySetResult();
        await GuiTestEnvironment.PumpAsync(Task.Delay(100, ct));
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(viewModel.Workspaces);
        viewModel.SearchText = "";
        Dispatcher.UIThread.RunJobs();
        Assert.True(FindNode(viewModel, chat.Id) is { HasMatchSnippet: false });

        // 2. Late response arriving after closing search must not write snippets or throw ObjectDisposedException.
        platypusEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        platypusRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.SearchText = "platypus";
        await GuiTestEnvironment.PumpAsync(platypusEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));
        viewModel.ToggleSearchCommand.Execute(null);
        platypusRelease.TrySetResult();
        await GuiTestEnvironment.PumpAsync(Task.Delay(100, ct));
        Dispatcher.UIThread.RunJobs();

        Assert.False(viewModel.IsSearchOpen);
        Assert.True(FindNode(viewModel, chat.Id) is { HasMatchSnippet: false });

        static async Task<IReadOnlyList<RemoteSessionSearchHit>> WaitAndReturnStaleAsync(Task release, string sessionId)
        {
            await release.ConfigureAwait(false);
            return [new RemoteSessionSearchHit(sessionId, 1, SessionEventTypes.UserMessage, "stale platypus hit")];
        }
    });

    private sealed class SearchInterceptWorkspaceServices(
        IWorkspaceServices inner,
        Func<string, int, CancellationToken, Task<IReadOnlyList<RemoteSessionSearchHit>>> onSearch) : IWorkspaceServices
    {
        public HarnessHome? LocalHome => inner.LocalHome;
        public IMachineCatalog Store => inner.Store;
        public IMachineAdministration Administration => inner.Administration;
        public IWorkspaceClient CreateClient() => new SearchInterceptWorkspaceClient(inner.CreateClient(), onSearch);
        public IWorkspaceProxyProbe CreateProxyProbe() => inner.CreateProxyProbe();
        public Task SelectBorrowedOutboundAsync(string? machine, CancellationToken cancellationToken) => inner.SelectBorrowedOutboundAsync(machine, cancellationToken);
        public Task<ProxyProbeResult> ProbeBorrowedOutboundAsync(string machine, Guid operationId, CancellationToken cancellationToken) => inner.ProbeBorrowedOutboundAsync(machine, operationId, cancellationToken);
    }

    private sealed class SearchInterceptWorkspaceClient : IWorkspaceClient
    {
        private readonly IWorkspaceClient _inner;
        private readonly IReadOnlyList<SearchInterceptWorkspaceMachine> _machines;
        private readonly Action _onChanged;

        public SearchInterceptWorkspaceClient(
            IWorkspaceClient inner,
            Func<string, int, CancellationToken, Task<IReadOnlyList<RemoteSessionSearchHit>>> onSearch)
        {
            _inner = inner;
            _machines = [.. inner.Machines.Select(machine => new SearchInterceptWorkspaceMachine(machine, onSearch))];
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

    private sealed class SearchInterceptWorkspaceMachine : IWorkspaceMachine
    {
        private readonly IWorkspaceMachine _inner;
        private readonly Func<string, int, CancellationToken, Task<IReadOnlyList<RemoteSessionSearchHit>>> _onSearch;
        private readonly Action<IWorkspaceMachine> _onStateChanged;
        private readonly Action<IWorkspaceMachine> _onSessionsChanged;
        private readonly Action<IWorkspaceMachine> _onSubagentsChanged;
        private readonly Action<IWorkspaceMachine> _onPendingChanged;
        private readonly Action<IWorkspaceMachine, RemoteNotificationChange?> _onNotificationsChanged;

        public SearchInterceptWorkspaceMachine(
            IWorkspaceMachine inner,
            Func<string, int, CancellationToken, Task<IReadOnlyList<RemoteSessionSearchHit>>> onSearch)
        {
            _inner = inner;
            _onSearch = onSearch;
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
            return lease with { Client = new SearchInterceptWorkspaceHost(lease.Client, _onSearch) };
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

    private sealed class SearchInterceptWorkspaceHost(
        IWorkspaceHost inner,
        Func<string, int, CancellationToken, Task<IReadOnlyList<RemoteSessionSearchHit>>> onSearch) : IWorkspaceHost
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
        public IWorkspaceSessionEditing SessionEditing { get; } = new SearchInterceptSessionEditing(inner.SessionEditing, onSearch);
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
        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => inner.RespondQuestionAsync(requestId, answers, cancellationToken, status, reason);
        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => inner.ListPendingAsync(cancellationToken);
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => inner.ListHostSessionsAsync(cancellationToken);
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => inner.HostSessionChangesAsync(cancellationToken);
        public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default) => inner.SubagentChangesAsync(cancellationToken);
    }

    private sealed class SearchInterceptSessionEditing(
        IWorkspaceSessionEditing inner,
        Func<string, int, CancellationToken, Task<IReadOnlyList<RemoteSessionSearchHit>>> onSearch) : IWorkspaceSessionEditing
    {
        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken = default) => inner.ExecuteSessionCommandAsync(sessionId, line, cancellationToken);
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken = default) => inner.ListSessionCommandsAsync(sessionId, cancellationToken);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken = default) => inner.RenameSessionAsync(sessionId, title, cancellationToken);
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => inner.DeleteSessionAsync(sessionId, cancellationToken);
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken = default) => inner.SetSessionApprovalPolicyAsync(sessionId, policy, cancellationToken);
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken = default) => inner.ListSubagentsAsync(rootSessionId, cancellationToken);
        public Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(string sessionId, CancellationToken cancellationToken = default) => inner.SessionTimelineAsync(sessionId, cancellationToken);
        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken = default) => onSearch(query, limit, cancellationToken);
        public Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken = default) => inner.EditQueuedMessageAsync(sessionId, messageId, text, cancellationToken);
        public Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken = default) => inner.CancelQueuedMessageAsync(sessionId, messageId, cancellationToken);
        public Task<RemoteSessionSummary> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn = null, bool? manualUnread = null, CancellationToken cancellationToken = default) => inner.SetSessionReadStateAsync(sessionId, acknowledgeThroughTurn, manualUnread, cancellationToken);
    }

    private static SessionNodeViewModel? FindNode(MainViewModel viewModel, SessionId id)
        => viewModel.Workspaces.SelectMany(group => group.Sessions).FirstOrDefault(node => node.SessionId == id)
            ?? viewModel.FileSystemNodes.SelectMany(group => group.Sessions).FirstOrDefault(node => node.SessionId == id);

    [Fact]
    public async Task ApprovalRequest_ReachesUnifiedDecisionWindow() => await HeadlessGui.RunAsync(async () =>
        {
            var environment = await GuiTestEnvironment.CreateAsync();
            await using var environmentScope = environment;
            await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            DecisionViewModel? seen = null;
            viewModel.DecisionRequested += decision =>
            {
                seen = decision;
                return Task.FromResult<object?>(ApprovalOutcome.AllowedOnce);
            };
            var approval = environment.App.Ctx.Get<ApprovalService>(ApprovalService.ServiceName)!;
            environment.Agent.Session.Append(new TurnStartPayload(1));

            var request = approval.Request(
                new ApprovalRequest(environment.Agent, "bash", ToolCallId.Create("call-1"), null, """{"command":"ls -la"}"""),
                default);
            var outcome = await PumpAsync(request);

            Assert.Equal(ApprovalOutcome.AllowedOnce, outcome);
            Assert.NotNull(seen);
            Assert.True(seen.IsApproval);
            Assert.Equal("bash", seen.ToolName);
            Assert.Equal("ls -la", seen.Command);
        });

    [Fact]
    public async Task UserQuestion_ReachesUnifiedDecisionWindow() => await HeadlessGui.RunAsync(async () =>
        {
            var environment = await GuiTestEnvironment.CreateAsync();
            await using var environmentScope = environment;
            await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            viewModel.DecisionRequested += decision => Task.FromResult<object?>(new AskUserQuestionAnswer(
                [new AskUserQuestionAnswerItem(decision.Questions[0].Item.Id, ["继续"])]));
            var questions = environment.App.Ctx.Get<UserQuestionService>(UserQuestionService.ServiceName)!;

            var ask = questions.Ask(new AskUserQuestionRequest(
                [new AskUserQuestionItem("q1", "继续吗？", Options: [new AskUserQuestionOption("继续"), new AskUserQuestionOption("停下")])],
                environment.Agent));
            var answer = await PumpAsync(ask);

            Assert.Equal("继续", Assert.Single(answer.Answers).Selected[0]);
        });

    [Fact]
    public async Task TraceFilter_NarrowsTraceView_WithoutDroppingItems() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var session = environment.Agent.Session;
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("你好")), new SurfaceOp.Append());
        session.Append(new TurnStartPayload(1));
        session.Append(new RequestContextPayload("test", "test-model"));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var filter = viewModel.TraceFilters.First(candidate => candidate.Kind == TraceKind.Context);
        viewModel.SelectTraceFilterCommand.Execute(filter);

        Assert.All(viewModel.TraceView, item => Assert.Equal(TraceKind.Context, item.Kind));
        Assert.Contains(viewModel.TraceItems, item => item.Kind == TraceKind.Turn);
    });

    [Fact]
    public async Task SearchText_FiltersSessions() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        Assert.NotEmpty(viewModel.Workspaces);

        viewModel.SearchText = "不存在的关键词";

        Assert.Empty(viewModel.Workspaces);
        viewModel.SearchText = "";
        Assert.NotEmpty(viewModel.Workspaces);
    });

    [Fact]
    public async Task Suggestions_OfferCommandsAndSessionMentions() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.Composer.Input = "/mo";

        Assert.True(viewModel.IsSuggestionOpen);
        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == "/model");

        viewModel.Composer.Input = $"@{environment.Agent.Id.Value[..6]}";
        viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(suggestion => suggestion.Label == $"@{environment.Agent.Id.Value}"));

        Assert.True(viewModel.IsSuggestionOpen);
        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == $"@{environment.Agent.Id.Value}");
    });

    /**
     * `/timestamp` 的补全: 先给动作, 再给本会话用户消息的 `#seq`。
     * 序号必须来自真实时间线, 否则补全里会出现执行时被拒绝的目标。
     */
    [Fact]
    public async Task TimestampSuggestions_OfferActionsThenRealSeqs() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        session.Append(new TurnStartPayload(1));
        var first = session.Append(new UserMessagePayload(MessageFactory.CreateUserText("first prompt")), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.Messages.Any(item => item.Seq == first.Seq));

        viewModel.Composer.Input = "/timestamp ";

        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == "/timestamp jump");
        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == "/timestamp revert");
        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == "/timestamp fork");

        // 补全器会裁掉参数末尾空格, 所以"刚选完动作"就直接给序号候选。
        viewModel.Composer.Input = "/timestamp jump ";
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(suggestion => suggestion.Label.StartsWith("/timestamp jump #", StringComparison.Ordinal)));
        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == $"/timestamp jump #{first.Seq}");
        // 不是用户消息的序号不该出现在候选里。
        Assert.All(viewModel.Suggestions, suggestion => Assert.StartsWith("/timestamp jump #", suggestion.Label, StringComparison.Ordinal));
    });

    /** 引用补全只看光标处的未完成 @token: 引用之后继续打提示词, 菜单必须收起。 */
    [Fact]
    public async Task MentionSuggestions_CloseOncePromptFollowsTheReference() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await WriteReferencedFileAsync(environment, "notes.md", "见附图说明");

        viewModel.Composer.Input = "@notes";
        viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(suggestion => suggestion.Label == "@notes.md"));

        Assert.True(viewModel.IsSuggestionOpen);
        Assert.Contains(viewModel.Suggestions, suggestion => suggestion.Label == "@notes.md");

        viewModel.Composer.Input = "@notes.md 请修改这个文件";
        viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;

        Assert.False(viewModel.IsSuggestionOpen);
        Assert.Empty(viewModel.Suggestions);
    });

    /** 选中引用候选只替换光标处的 token, 用户已经打在 token 之后的提示词必须保留。 */
    [Fact]
    public async Task ConfirmMention_KeepsPromptTypedAfterToken() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await WriteReferencedFileAsync(environment, "notes.md", "见附图说明");

        viewModel.Composer.Input = "@notes 请修改这个文件";
        viewModel.Composer.CaretIndex = "@notes".Length;
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(suggestion => suggestion.Label == "@notes.md"));

        var candidate = Assert.Single(viewModel.Suggestions, suggestion => suggestion.Label == "@notes.md");
        viewModel.ConfirmSuggestionCommand.Execute(candidate);

        Assert.Equal("@notes.md  请修改这个文件", viewModel.Composer.Input);
        Assert.Equal("@notes.md ".Length, viewModel.Composer.CaretIndex);
        Assert.False(viewModel.IsSuggestionOpen);
    });

    /** 引用之后接着打的提示词必须能整段发出, 不能被补全菜单吞掉。 */
    [Fact]
    public async Task Submit_KeepsPromptTypedAfterReference() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await WriteReferencedFileAsync(environment, "notes.md", "见附图说明");

        viewModel.Composer.Input = "参考 @notes.md 请修改这个文件";
        viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
        Assert.False(viewModel.IsSuggestionOpen);

        await viewModel.SubmitCommand.ExecuteAsync(null);

        static bool HasPrompt(UserMessagePayload payload)
            => payload.Message.Content.Any(block =>
                block is TextBlock text && text.Text.Contains("请修改这个文件", StringComparison.Ordinal));
        await GuiTestEnvironment.WaitForAsync(
            viewModel.Messages,
            () => environment.Agent.Session.SnapshotEvents()
                .Select(sessionEvent => sessionEvent.Data)
                .OfType<UserMessagePayload>()
                .Any(HasPrompt),
            () => GuiTestEnvironment.DescribeChatState(viewModel));
        Assert.Equal("", viewModel.Composer.Input);
    });

    private static Task WriteReferencedFileAsync(GuiTestEnvironment environment, string name, string content)
    {
        var cwd = environment.Agent.Session.Header.Cwd ?? throw new InvalidOperationException("session has no cwd");
        return File.WriteAllTextAsync(Path.Combine(cwd, name), content, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConfirmSuggestion_PrefersClickedItem_OverKeyboardIndex() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        viewModel.Composer.Input = "/";

        Assert.True(viewModel.IsSuggestionOpen);
        Assert.True(viewModel.Suggestions.Count > 1);
        var clicked = viewModel.Suggestions[1];
        viewModel.ConfirmSuggestionCommand.Execute(clicked);

        Assert.Equal(clicked.InsertText, viewModel.Composer.Input);

        viewModel.Composer.Input = "/";
        var first = viewModel.Suggestions[0];
        viewModel.ConfirmSuggestionCommand.Execute(null);

        Assert.Equal(first.InsertText, viewModel.Composer.Input);
    });

    [Fact]
    public async Task CommitRename_WritesThroughPersistence_AndSyncsTitle() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var node = viewModel.Workspaces.SelectMany(workspace => workspace.Sessions).First();

        viewModel.BeginRenameCommand.Execute(node);
        node.RenameDraft = " 新名字 ";
        await viewModel.CommitRenameCommand.ExecuteAsync(node);

        var persistence = environment.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!;
        Assert.Equal("新名字", persistence.Stat(environment.Agent.Id)?.Header.Title);
        Assert.Equal("新名字", environment.Agent.Session.Header.Title);
        Assert.Equal("新名字", viewModel.SessionTitle);
        var refreshed = viewModel.Workspaces.SelectMany(workspace => workspace.Sessions).First();
        Assert.Equal("新名字", refreshed.Title);
    });

    [Fact]
    public async Task ModelLabels_FollowRequestHeaderPayload() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = await GuiTestEnvironment.CreateAsync();
        await using var environmentScope = environment;
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        Assert.Equal("/", viewModel.Composer.ModelLabel);
        Assert.Equal("推理", viewModel.Composer.ReasoningLabel);

        environment.Agent.Session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("other", "other-model", ReasoningEffortId.Create("high"))),
            RequestHeaderReasons.Change,
            true));
        await GuiTestEnvironment.WaitForAsync(viewModel.Composer, () => viewModel.Composer.ModelLabel == "other/other-model");

        Assert.Equal("other/other-model", viewModel.Composer.ModelLabel);
        Assert.Equal("high", viewModel.Composer.ReasoningLabel);
    });

    [Fact]
    public async Task SwitchCommand_Updates_Labels_For_Multi_Segment_Model() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync("""
            logging:
              file: false
            providers:
              pa:
                type: openai-compatible
                options:
                  baseUrl: https://example.invalid
                  apiKey: sk-test
                models:
                  m1: {}
                  aion-labs/aion-3.0-mini: {}
            """);
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        await viewModel.SwitchModelCommand.ExecuteAsync("pa/aion-labs/aion-3.0-mini");

        Assert.Equal("pa/aion-labs/aion-3.0-mini", viewModel.Composer.ModelLabel);
    });

    /**
     * 推理档位跟着当前会话的模型走, 不是全局默认模型: 否则换到另一个模型后浮层里还是旧模型的档位,
     * 选中会被 /reasoning 拒掉(用户实测: 切到中转站模型后点 "max" 报 does not support reasoning effort)。
     */
    [Fact]
    public async Task Reasoning_Efforts_Follow_The_Session_Model() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync("""
            logging:
              file: false
            global_default_model: deepseek/deepseek-flash
            providers:
              deepseek:
                type: openai-compatible
                options:
                  baseUrl: https://api.deepseek.com
                  apiKey: sk-test
                models:
                  deepseek-flash: {}
              relay:
                type: openai-compatible
                options:
                  baseUrl: https://example.invalid/v1
                  apiKey: sk-test
                models:
                  unknown-model: {}
            """);
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.RefreshReasoningEfforts();
        Assert.Contains("high", viewModel.Preferences.ReasoningEfforts);

        environment.Agent.Session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("relay", "unknown-model")),
            RequestHeaderReasons.Change,
            true));
        await GuiTestEnvironment.WaitForAsync(viewModel.Composer, () => viewModel.Composer.ModelLabel == "relay/unknown-model");
        viewModel.RefreshReasoningEfforts();

        Assert.Empty(viewModel.Preferences.ReasoningEfforts);
    });

    [Fact]
    public async Task SwitchReasoningCommand_Updates_Label_For_Flagged_Model() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync("""
            logging:
              file: false
            providers:
              deepseek:
                type: openai-compatible
                options:
                  baseUrl: https://api.deepseek.com
                  apiKey: sk-test
                models:
                  deepseek-flash:
                    name: DeepSeek Flash
            """);
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        environment.Agent.Session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("deepseek", "deepseek-flash", ReasoningEffortId.Create("max"))),
            RequestHeaderReasons.Change,
            true));

        await GuiTestEnvironment.WaitForAsync(viewModel.Composer, () => viewModel.Composer.ReasoningLabel == "max");
        Assert.Equal("max", viewModel.Composer.ReasoningLabel);
    });

    [Fact]
    public async Task AssistantMessages_AreLabeledWithCurrentModel() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        session.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig("other", "other-model")),
            RequestHeaderReasons.Change));
        session.Append(new AssistantMessagePayload(
            1,
            1,
            MessageFactory.CreateAssistantMessage([new TextBlock("回答")], "other", "other-model")),
            new SurfaceOp.Append());

        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        var assistant = Assert.Single(viewModel.Messages, message => message.Kind == MessageKind.Assistant);
        Assert.Equal("other-model", assistant.Role);
    });

    [Fact]
    public async Task WorkspaceView_SwitchPersistsIntoGuiParameters() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.SetWorkspaceViewCommand.Execute("filesystem");

        Assert.True(viewModel.IsFileSystemView);
        Assert.Equal(GuiSettings.ViewFilesystem, viewModel.Gui.Load().WorkspaceView);
    });

    [Fact]
    public async Task DeleteCurrentSession_IsRefused() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        var node = Assert.Single(viewModel.Workspaces.SelectMany(workspace => workspace.Sessions));

        await viewModel.DeleteSessionCommand.ExecuteAsync(node);

        Assert.Equal("不能删除当前正在使用的会话", viewModel.StatusText);
    });

    private static Task<T> PumpAsync<T>(Task<T> task) => GuiTestEnvironment.PumpAsync(task);
}
