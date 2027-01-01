using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Subagent;
using Dsh.Sdk;
using Dsh.Agent;

namespace Dsh.Tests;

/** GUI 子代理列表与只读视图的视图模型行为: 持久化子树、live 翻转、兄弟导航与只读性。 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class SubagentViewModelTests
{
    [Fact]
    public async Task Refresh_ListsPersistentDescendants_WithDepthAndLabel() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        var first = SubagentTestData.AddChild(store, parent, "alpha", createdAt: 1);
        SubagentTestData.AddChild(store, first.Id, "beta", createdAt: 2, depth: 2);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();

        Assert.Equal(2, panel.Nodes.Count);
        Assert.Equal(["alpha", "beta"], panel.Nodes.Select(node => node.DisplayName));
        Assert.Equal(1, panel.Nodes[0].Depth);
        Assert.Equal(2, panel.Nodes[1].Depth);
        Assert.True(panel.Nodes[0].HasChildren);
        Assert.False(panel.Nodes[1].HasChildren);
        Assert.True(panel.HasNodes);
        Assert.Equal("one-shot", panel.Nodes[0].ModeLabel);
    });

    [Fact]
    public async Task Refresh_OverlappingCallers_AwaitPublishedNodesAndEvents() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var child = SubagentTestData.AddChild(store, environment.Agent.Id, "research", createdAt: 1, withToolCall: true);
        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(environment.Agent.Id);

        // Real Host RPCs yield to the dispatcher: a later refresh must join, not invalidate, this caller.
        var first = panel.RefreshAsync();
        var overlapping = panel.RefreshAsync();
        await first;

        Assert.Equal(child.Id, Assert.Single(panel.Nodes).Id);
        var events = panel.FindEvents(child.Id);
        Assert.NotNull(events);
        Assert.Contains(events, item => item.Data is ToolCallPayload { Name: "bash" });
        Assert.Contains(events, item => item.Data is ToolResultPayload result &&
            MessageText.Flatten(result.Message.Content).Contains("child-out"));

        await overlapping;

        Assert.Equal(child.Id, Assert.Single(panel.Nodes).Id);
        var published = panel.FindEvents(child.Id);
        Assert.NotNull(published);
        Assert.Equal(events.Select(item => item.Seq), published.Select(item => item.Seq));
        Assert.Contains(published, item => item.Data is ToolCallPayload { Name: "bash" });
        Assert.Contains(published, item => item.Data is ToolResultPayload result &&
            MessageText.Flatten(result.Message.Content).Contains("child-out"));
    });

    /**
     * 无头子代理在升档之前不进 SessionStore, 但它已经在跑: 列表与徽标必须以运行态为准把它算进来。
     * 只按店里的列表算的话, 界面上要等到下一回合才看得到子代理, 用户这期间无从判断它起没起来。
     */
    [Fact]
    public async Task RunningChildThatNeverEnteredTheStore_IsListedAndCounted() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(environment.Agent.Id);
        await panel.RefreshAsync();
        Assert.Empty(panel.Nodes);

        var runtime = environment.App.Ctx.Get<SubagentRuntime>(SubagentRuntime.ServiceName)!;
        var run = await runtime.StartAsync("spawn", new SubagentStartRequest
        {
            Parent = environment.Agent,
            Label = "unflushed",
            Prompt = [new TextBlock("running without a store flush")],
            Signal = TestContext.Current.CancellationToken,
        });
        try
        {
            await panel.RefreshAsync();
            var node = Assert.Single(panel.Nodes);
            Assert.Equal(run.Id, node.Id);
            Assert.Equal("unflushed", node.Label);
            Assert.True(node.IsLive);
            Assert.Equal("1", panel.Badge);
        }
        finally { await run.DisposeAsync(); }
    });

    [Fact]
    public async Task StartAndEnd_FlipLiveStateAndBadge() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        SubagentTestData.AddChild(store, parent, "beta", createdAt: 2);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();
        Assert.All(panel.Nodes, node => Assert.False(node.IsLive));
        Assert.Equal("0", panel.Badge);

        var runtime = environment.App.Ctx.Get<SubagentRuntime>(SubagentRuntime.ServiceName)!;
        var run = await runtime.StartAsync("spawn", new SubagentStartRequest
        {
            Parent = environment.Agent,
            Label = "alpha",
            Prompt = [new TextBlock("badge lifecycle")],
            Signal = TestContext.Current.CancellationToken,
        });
        try
        {
            // Live ownership lasts until disposal; completing a model request is not a precondition for the badge.
            await store.Flush(run.LocalAgent!.Session);
            await panel.RefreshAsync();
            Assert.True(panel.Nodes.Single(node => node.Id == run.Id).IsLive);
            Assert.Equal(1, panel.LiveCount);
            Assert.Equal("1", panel.Badge);
        }
        finally { await run.DisposeAsync(); }

        await panel.RefreshAsync();
        Assert.False(panel.Nodes.Single(node => node.Id == run.Id).IsLive);
        Assert.Equal(0, panel.LiveCount);
        Assert.Equal("0", panel.Badge);
    });

    /**
     * 只读子代理视图里的消息必须能展开/收起: 否则工具参数与结果在界面上根本看不到。
     *
     * 它以前只画正文/预览, 连折叠按钮都没有 —— 这不是"没刷新", 是模板里根本没给这条交互。
     */
    [Fact]
    public async Task SubagentTranscriptMessages_CanBeFoldedAndExpanded() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        SubagentTestData.AddChild(store, parent, "foldable", createdAt: 1, withToolCall: true);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();
        await panel.OpenCommand.ExecuteAsync(panel.Nodes[0]);

        var tool = Assert.Single(panel.Viewing!.Messages, message => message.Kind == MessageKind.Tool);
        Assert.True(tool.IsFoldable);
        // 工具卡片默认收起, 只显示一行预览; 展开之后命令与结果才出现。
        Assert.False(tool.IsExpanded);
        Assert.True(tool.ShowPreview);
        Assert.False(tool.ShowToolArguments);

        tool.ToggleFoldCommand.Execute(null);
        Assert.True(tool.IsExpanded);
        Assert.True(tool.ShowToolArguments);
        Assert.False(tool.ShowPreview);

        // 结果在只读转录里是独立一条(与主会话的"结果挂到工具卡片"不同), 它自己也要能展开。
        var result = Assert.Single(panel.Viewing.Messages, message => message.Kind == MessageKind.Result);
        Assert.True(result.IsFoldable);
        Assert.False(result.IsExpanded);
        result.ToggleFoldCommand.Execute(null);
        Assert.True(result.IsExpanded);
        Assert.Contains("child-out", result.Text);

        tool.ToggleFoldCommand.Execute(null);
        Assert.False(tool.IsExpanded);
        Assert.True(tool.ShowPreview);
    });

    /**
     * 子代理转录的投影缓存: 第一次打开时写、之后从缓存还原, 且还原出来的内容与新鲜重放一致。
     *
     * 这条缓存与主会话那份是两个文件(只读视图只存消息): 混用会把主会话的轨迹/统计顶掉。
     */
    [Fact]
    public async Task SubagentTranscript_UsesItsOwnProjectionCache_AndRestoresTheSameMessages()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateAsync();
            var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
            var parent = environment.Agent.Id;
            var child = SubagentTestData.AddChild(store, parent, "cached", createdAt: 1, withToolCall: true);

            var texts = new List<IReadOnlyList<string>>();
            var cache = ProjectionCache.ForHome(environment.App.Home.Root);
            for (var round = 0; round < 3; round++)
            {
                using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync(parent, cache));
                panel.SetRoot(parent);
                await panel.RefreshAsync();
                await panel.OpenCommand.ExecuteAsync(panel.Nodes[0]);
                texts.Add([.. panel.Viewing!.Messages.Select(message => $"{message.Kind}:{message.Text}")]);
                panel.CloseCommand.Execute(null);
            }

            Assert.True(Directory.Exists(cache.PathFor(MachineSpec.LocalName, child.Id.Value, "subagent")));
            Assert.False(Directory.Exists(cache.PathFor(MachineSpec.LocalName, child.Id.Value)));
            // 新鲜重放(第一轮) 与 缓存还原(第二/三轮) 必须一致。
            Assert.Equal(texts[0], texts[1]);
            Assert.Equal(texts[0], texts[2]);
            Assert.Contains(texts[0], text => text.Contains("child-out"));
        });

    /**
     * 只落过盘、内存里已经没有的子会话(宿主重启之后就是这个状态)仍要出现在树里。
     *
     * 树是用户唯一能回答"这个会话以前跑过哪些子代理"的地方: 重启就整棵消失, 等于把那段工作记录抹掉。
     */
    /**
     * 宿主把子代理树的变化推给客户端(整条线协议): 界面据此刷新, 不必每秒问一次。
     *
     * 用真实宿主 + 独立连接的客户端: 这条路径的关键正是"推送能穿过线协议", 在进程内直接发通知测不出来。
     */
    [Fact]
    public async Task Host_PushesSubagentTreeChanges()
    {
        await using var host = await HarnessHostFixture.CreateAsync("sub", TestContext.Current.CancellationToken);
        var client = await host.ConnectAsync("subagent-push", TestContext.Current.CancellationToken);
        var changes = client.SubagentChangesAsync(TestContext.Current.CancellationToken);
        var runtime = host.Environment.App.Ctx.Get<SubagentRuntime>(SubagentRuntime.ServiceName)!;
        var parent = (AgentLoopAgent)host.Environment.Agent;

        var run = await runtime.StartAsync("spawn", new SubagentStartRequest
        {
            Parent = parent,
            Label = "pushes",
            Prompt = [new TextBlock("payload")],
            Signal = TestContext.Current.CancellationToken,
        });
        var started = await RemoteHostMultiClientTests.NextAsync(changes, change => change.ChildSession == run.Id.Value);
        Assert.True(started.Live);
        Assert.Equal(parent.Id.Value, started.ParentSession);

        await run.DisposeAsync();
        var ended = await RemoteHostMultiClientTests.NextAsync(changes, change => change.ChildSession == run.Id.Value);
        Assert.False(ended.Live);
    }

    [Fact]
    public async Task Tree_ListsSubagentsThatOnlyLiveOnDisk() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        var child = SubagentTestData.AddChild(store, parent, "archived", createdAt: 1, withToolCall: true);
        await store.Flush(child);
        store.Release(child.Id);
        var persistence = environment.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!;
        Assert.Contains(persistence.List(), snapshot => snapshot.Header.Id == child.Id);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();

        var node = Assert.Single(panel.Nodes, candidate => candidate.Id == child.Id);
        Assert.Equal("archived", node.DisplayName);
        Assert.False(node.IsLive);
        Assert.Equal(0, panel.LiveCount);
    });

    [Fact]
    public async Task Open_RendersChildTranscript_AndCloseHides() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        SubagentTestData.AddChild(store, parent, "alpha", createdAt: 1, withToolCall: true);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();
        Assert.False(panel.IsViewing);

        await panel.OpenCommand.ExecuteAsync(panel.Nodes[0]);

        Assert.True(panel.IsViewing);
        var viewing = panel.Viewing;
        Assert.NotNull(viewing);
        Assert.Contains(viewing.Messages, message => message.Kind == MessageKind.Tool && message.Text.Contains("bash"));
        Assert.Contains(viewing.Messages, message => message.Kind == MessageKind.Result && message.Text.Contains("child-out"));

        panel.CloseCommand.Execute(null);
        Assert.False(panel.IsViewing);
        Assert.Null(panel.Viewing);
        Assert.Null(panel.Current);
    });

    [Fact]
    public async Task PreviousNext_NavigatesSiblings() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        SubagentTestData.AddChild(store, parent, "a", createdAt: 1);
        SubagentTestData.AddChild(store, parent, "b", createdAt: 2);
        SubagentTestData.AddChild(store, parent, "c", createdAt: 3);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();
        await panel.OpenCommand.ExecuteAsync(panel.Nodes[1]);

        Assert.Equal("2 / 3", panel.PositionText);
        Assert.True(panel.CanPrevious);
        Assert.True(panel.CanNext);

        panel.NextCommand.Execute(null);
        await GuiTestEnvironment.WaitForAsync(panel, () => panel.PositionText == "3 / 3");
        Assert.Equal("c", panel.Current!.DisplayName);
        Assert.False(panel.CanNext);

        panel.PreviousCommand.Execute(null);
        await GuiTestEnvironment.WaitForAsync(panel, () => panel.PositionText == "2 / 3");
        panel.PreviousCommand.Execute(null);
        await GuiTestEnvironment.WaitForAsync(panel, () => panel.PositionText == "1 / 3");
        Assert.Equal("a", panel.Current!.DisplayName);
        Assert.False(panel.CanPrevious);
    });

    [Fact]
    public async Task View_NeverWritesToChildSession() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        var child = SubagentTestData.AddChild(store, parent, "alpha", createdAt: 1, withToolCall: true);

        using var panel = new SubagentPanelViewModel(await environment.OpenChatAsync());
        panel.SetRoot(parent);
        await panel.RefreshAsync();
        var before = child.Seq;

        await panel.OpenCommand.ExecuteAsync(panel.Nodes[0]);
        panel.NextCommand.Execute(null);
        panel.PreviousCommand.Execute(null);
        panel.CloseCommand.Execute(null);

        Assert.Equal(before, child.Seq);
    });

    [Fact]
    public async Task LiveChildEvents_AppendToOpenView() => await HeadlessGui.RunAsync(async () =>
    {
        var environment = await GuiTestEnvironment.CreateAsync();
        await using var environmentScope = environment;
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Id;
        var child = SubagentTestData.AddChild(store, parent, "alpha", createdAt: 1);

        await store.Flush(child);
        store.Release(child.Id);
        var chat = await environment.OpenChatAsync();
        await (await chat.ClientAsync()).ResumeSessionAsync(child.Id.Value, TestContext.Current.CancellationToken);
        var live = (AgentLoopAgent)environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(child.Id)!;
        await live.WhenIdle();
        child = live.Session;
        using var panel = new SubagentPanelViewModel(chat);
        panel.SetRoot(parent);
        await panel.RefreshAsync();
        await panel.OpenCommand.ExecuteAsync(panel.Nodes[0]);

        child.Append(new TurnStartPayload(1));
        child.Append(new ToolCallPayload(1, 1, ToolCallId.Create("call-live"), "bash", """{"command":"live"}"""));
        // 工具卡片折叠态只显示工具名, 命令行在 ArgumentText 里。
        await GuiTestEnvironment.WaitForAsync(panel.Viewing!.Messages,
            () => panel.Viewing.Messages.Any(message => message.ArgumentText.Contains("live")));

        Assert.Contains(panel.Viewing!.Messages, message => message.ArgumentText.Contains("live"));
    });

    [Fact]
    public async Task SubagentToolCall_RendersExpandableCard_WithInlineStream() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parent = environment.Agent.Session;
        var child = SubagentTestData.AddChild(store, parent.Id, "research", createdAt: 1, withToolCall: true);
        parent.Append(new TurnStartPayload(1));
        var callSeq = parent.Seq;
        parent.Append(new ToolCallPayload(1, 1, ToolCallId.Create("call-sub"), "subagent",
            """{"description":"research","prompt":"go"}"""));
        parent.Append(
            new ToolResultPayload(1, 1, MessageFactory.CreateToolResultMessage(
                ToolCallId.Create("call-sub"), [new TextBlock("done")], false)),
            new SurfaceOp.Append(),
            [callSeq]);
        parent.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
        await viewModel.ProjectionCompleted;
        await viewModel.Subagents.RefreshAsync();

        var card = Assert.Single(viewModel.Messages, message => message.IsSubagentTool);
        Assert.Contains("research", card.Text);
        Assert.False(card.IsExpanded);
        Assert.False(card.ShowSubagentStream);

        viewModel.ToggleMessageFoldCommand.Execute(card);

        Assert.True(card.IsExpanded);
        Assert.True(card.ShowSubagentStream);
        Assert.Equal(child.Id, card.SubagentSessionId);
        Assert.Contains(card.SubagentStream, message => message.Text.Contains("bash"));
        Assert.Contains(card.SubagentStream, message => message.Text.Contains("child-out"));

        // The refresh owner must still reload live child events after the initial card snapshot.
        store.Release(child.Id);
        var chat = await environment.OpenChatAsync();
        await (await chat.ClientAsync()).ResumeSessionAsync(child.Id.Value, TestContext.Current.CancellationToken);
        var live = (AgentLoopAgent)environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Get(child.Id)!;
        await live.WhenIdle();
        var callId = ToolCallId.Create("call-inline-live");
        live.Session.Append(new TurnStartPayload(2));
        var liveCallSeq = live.Session.Seq;
        live.Session.Append(new ToolCallPayload(2, 1, callId, "bash", """{"command":"inline-live"}"""));
        live.Session.Append(
            new ToolResultPayload(2, 1, MessageFactory.CreateToolResultMessage(callId, [new TextBlock("inline-live-out")], false)),
            new SurfaceOp.Append(),
            [liveCallSeq]);
        await viewModel.Subagents.RefreshAsync();

        Assert.True(card.ShowSubagentStream);
        // 工具卡片折叠态只显示工具名, 命令参数在 ArgumentText 里。
        Assert.Contains(card.SubagentStream, message => message.Kind == MessageKind.Tool && message.ArgumentText.Contains("inline-live"));
        Assert.Contains(card.SubagentStream, message => message.Kind == MessageKind.Result && message.Text.Contains("inline-live-out"));
        Assert.Contains(card.SubagentStream, message => message.Text.Contains("child-out"));

        // Let any in-flight history read finish before closing the local transport and deleting the session.
        viewModel.Subagents.Dispose();
        await viewModel.Subagents.RefreshAsync();
    });
}
