using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Llm;

namespace Dsh.Tests;

/**
 * 回合在跑时发出去的用户消息。
 *
 * 它先进宿主 inbox(`agent/inbox/spliced`), 还不是 user/message 事件; 界面必须把它画成"⏸ 已排队",
 * 否则用户发完什么都看不到, 会以为那条提示丢了 —— 这是 TUI 早就有、GUI 先前缺的那一段。
 * 回合取走之后队列少一条、日志多一条 user/message, 气泡随之换成普通用户消息(不重复)。
 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class GuiQueuedUserMessageTests
{
    private const string QueuedText = "等这个工具跑完再接着看这条";

    [Fact]
    public async Task QueuedMessage_IsDrawnWhileTheTurnRuns_AndGoesAwayWhenTheTurnActs()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            var session = environment.Agent.Session;
            session.Append(new TurnStartPayload(1));
            // 走真实的入队路径(宿主 Followup 用的就是它): 日志里落一条 agent/inbox/spliced。
            environment.Agent.Inbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText(QueuedText));

            // 视图模型都留到最后: 释放它会把手里那份 fleet 一起关掉, 而下面还要再开几次会话。
            var running = new MainViewModel(environment.App, await environment.OpenChatAsync());
            await running.ProjectionCompleted;
            var queued = Assert.Single(running.Messages, message => message.IsQueued);
            Assert.Equal(MessageViewModel.QueuedRoleLabel, queued.RoleLabel);
            Assert.Equal("你", queued.Role);
            Assert.Equal(QueuedText, queued.Text);
            Assert.True(running.IsBusy);

            // 回合把队列取走: splice 少一条, 同时日志里落下一条真正的 user/message。
            session.Append(new InboxSplicePayload(InboxTargets.NextTurn, 0, 1, []));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText(QueuedText)), new SurfaceOp.Append());

            var claimed = new MainViewModel(environment.App, await environment.OpenChatAsync());
            await claimed.ProjectionCompleted;
            Assert.DoesNotContain(claimed.Messages, message => message.IsQueued);
            var user = Assert.Single(claimed.Messages, message => message.Kind == MessageKind.User);
            Assert.Equal(QueuedText, user.Text);
            Assert.Equal("你", user.RoleLabel);

            // 用户按停: 宿主按 keepInbox=false 清空队列, 已经画出来的排队气泡也得跟着收掉。
            environment.Agent.Inbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText("按停之后作废"));
            var again = new MainViewModel(environment.App, await environment.OpenChatAsync());
            await again.ProjectionCompleted;
            Assert.Single(again.Messages, message => message.IsQueued);

            environment.Agent.Inbox.Clear();
            var cleared = new MainViewModel(environment.App, await environment.OpenChatAsync());
            await cleared.ProjectionCompleted;
            Assert.DoesNotContain(cleared.Messages, message => message.IsQueued);
        });

    /** 队列不是事件的一部分, 所以它必须跟着投影缓存走, 否则关掉 GUI 再打开那条提示就"消失"了。 */
    [Fact]
    public async Task QueuedMessage_SurvivesTheProjectionCache()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            environment.Agent.Session.Append(new TurnStartPayload(1));
            environment.Agent.Inbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText(QueuedText));
            var cache = ProjectionCache.ForHome(environment.App.Home.Root);
            var id = environment.Agent.Id;

            // 只关会话不释放视图模型: 释放它会把环境共用的 fleet 一起关掉, 后面还要再开一次。
            var first = await environment.OpenChatAsync(id, cache);
            var fresh = new MainViewModel(environment.App, first);
            await fresh.ProjectionCompleted;
            Assert.Single(fresh.Messages, message => message.IsQueued);
            await fresh.SaveProjectionAsync();
            first.Dispose();

            var stored = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, long.MaxValue);
            Assert.NotNull(stored);
            var entry = Assert.Single(stored.Queued);
            Assert.Equal(InboxTargets.NextTurn, entry.Target);
            Assert.Equal(QueuedText, entry.Text);
            // 排队气泡不进 Messages: 存进去会让恢复出来多一条一模一样的气泡。
            Assert.DoesNotContain(stored.Messages, message => message.Text == QueuedText);

            var second = await environment.OpenChatAsync(id, cache);
            Assert.NotNull(second.CachedProjection);
            var restored = new MainViewModel(environment.App, second);
            await restored.ProjectionCompleted;
            var queued = Assert.Single(restored.Messages, message => message.IsQueued);
            Assert.Equal(QueuedText, queued.Text);
        });

    /**
     * 空闲时投递会被立刻取走(日志里紧跟着 turn/start 与"取走")。
     * 那种情况不画"⏸ 已排队": 否则每条普通消息都会先闪一下排队标记。
     */
    [Fact]
    public async Task InboxSplice_WithoutARunningTurn_IsNotDrawn()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            environment.Agent.Session.Append(
                new InboxSplicePayload(InboxTargets.NextTurn, 0, 0, [MessageFactory.CreateUserText(QueuedText)]));

            var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            Assert.DoesNotContain(viewModel.Messages, message => message.IsQueued);
        });

    /** 用户在回合中途发消息走的就是这条实时流: 入队当场就该出现在视口底部。 */
    [Fact]
    public async Task InboxInsert_OnTheLiveStream_DrawsTheQueuedBubble()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            environment.Agent.Session.Append(new TurnStartPayload(1));
            var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            Assert.DoesNotContain(viewModel.Messages, message => message.IsQueued);

            environment.Agent.Inbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText(QueuedText));

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Messages,
                () => viewModel.Messages.Any(message => message.IsQueued),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            var queued = Assert.Single(viewModel.Messages, message => message.IsQueued);
            Assert.Equal(MessageViewModel.QueuedRoleLabel, queued.RoleLabel);
            Assert.Equal(QueuedText, queued.Text);
        });

    /**
     * 回合收尾时队列里还留着东西(按停保住的"后台完成"通知、或预算用尽后只入队的通知):
     * 那些气泡不能再顶着"⏸ 已排队"留在转录末尾 —— 这一回合不会再取走它, 界面只能显示现状。
     */
    [Fact]
    public async Task QueuedBubble_GoesAwayWhenTheTurnEnds()
        => await HeadlessGui.RunAsync(async () =>
        {
            await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
            environment.Agent.Session.Append(new TurnStartPayload(1));
            var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());
            environment.Agent.Inbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText(QueuedText));
            await GuiTestEnvironment.WaitForAsync(
                viewModel.Messages,
                () => viewModel.Messages.Any(message => message.IsQueued),
                () => GuiTestEnvironment.DescribeChatState(viewModel));

            environment.Agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

            await GuiTestEnvironment.WaitForAsync(
                viewModel.Messages,
                () => !viewModel.Messages.Any(message => message.IsQueued),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            Assert.False(viewModel.IsBusy);
        });
}
