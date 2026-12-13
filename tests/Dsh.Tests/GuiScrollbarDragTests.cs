using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * GUI 侧的历史滚动: 把右侧滚动条的滑块从头拖到尾、再拖回头, 全程计时。
 *
 * 为什么单独测: GUI 的历史在打开时就整段在手(虚拟化只实体化视口附近那几条), 所以"翻历史"不是读数据,
 * 而是**布局**——拖动时每一帧都要为新落点实体化/回收容器。用户拖得快不快, 取决于这条路径。
 *
 * 数据用真实会话副本(≥2MB), 指针事件走真实的无头窗口, 不直接改 ScrollViewer.Offset ——
 * 后者绕过了滚动条自己的换算, 测不出用户真的在拖滑块时会发生什么。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "RealSessions")]
public sealed class GuiScrollbarDragTests
{
    /** 太小的会话没有可拖的距离; 这是语料下限, 不是被测行为的判据。 */
    private const long MinimumSessionBytes = 2 * 1024 * 1024;

    /** 一次拖拽拆成几步指针移动: 对应"用户快速拖动", 不是判据。 */
    private const int DragSteps = 20;

    /** 拖到头/尾时允许的偏差(像素): 虚拟化会持续修正 Extent 估计, 落点允许差几像素。 */
    private const double EndTolerance = 40;

    /**
     * 单步(一次指针移动 + 一次布局)的上限: 只用来兜住"整条界面冻住"这种病态回归。
     * 真实数字写在报告行里 —— GUI 拖动的成本是**实体化大消息**(工具输出/diff 卡片)的布局,
     * 与拖动机制无关, 因此不是一个该被固定阈值卡住的量。
     */
    private const long MaxStepMilliseconds = 2_000;

    [Fact(Timeout = 1_200_000)]
    public async Task DraggingTheScrollbar_FromHeadToTailAndBack_StaysResponsive()
        => await HeadlessGui.RunAsync(async () =>
        {
            var root = TuiHistoryAcceptanceTests.CorpusRoot();
            if (root is null)
                Assert.Skip("没有真实会话副本(artifacts/real-sessions-copy/sessions 或 ~/.dsh/sessions 都不存在)");
            var pick = TuiHistoryAcceptanceTests.PickSessions(root)
                .Where(candidate => candidate.Bytes >= MinimumSessionBytes)
                .OrderBy(candidate => candidate.Bytes)
                .FirstOrDefault();
            Assert.NotNull(pick);

            var probe = RealSessionProbe.At(
                Path.Combine(root, pick.Project), Path.Combine(root, pick.Project, pick.Id));
            await using var scene = await RealChatScene.CreateAsync(probe);
            scene.Settle();
            Assert.True(scene.Extent > scene.Viewport * 3,
                $"{pick.Id}: 转录必须远高于视口才有可拖的距离(extent {scene.Extent:0}, viewport {scene.Viewport:0})");

            // 会话总是打开在最新处: 先拖到开头, 才有一条完整的"头 → 尾 → 头"行程。
            var toHead = Drag(scene, toBottom: false);
            scene.Pump(3);
            Assert.True(scene.Offset <= EndTolerance,
                $"{pick.Id}: 拖到滑块顶部之后应当停在开头(offset {scene.Offset:0})");

            var toTail = Drag(scene, toBottom: true);
            scene.Pump(3);
            Assert.True(scene.Offset >= scene.MaximumOffset - EndTolerance,
                $"{pick.Id}: 拖到滑块底部之后应当停在末尾(offset {scene.Offset:0}/{scene.MaximumOffset:0})");

            var backToHead = Drag(scene, toBottom: false);
            scene.Pump(3);
            Assert.True(scene.Offset <= EndTolerance,
                $"{pick.Id}: 拖回滑块顶部之后应当停在开头(offset {scene.Offset:0})");

            var line = string.Create(CultureInfo.InvariantCulture,
                $"gui-drag {pick.Id} {pick.Megabytes}MB extent={scene.Extent:0} events={scene.MessageCount}"
                + $" head:{toHead} tail:{toTail} head2:{backToHead}");
            await Console.Out.WriteLineAsync(line, TestContext.Current.CancellationToken);
        });

    /**
     * 按住滑块从当前位置拖到轨道的一端: 每一步都重新读滑块位置并按增量挪指针(与真拖拽一样),
     * 中途虚拟化改 Extent 也不会让指针脱离滑块。
     */
    private static string Drag(RealChatScene scene, bool toBottom)
    {
        var bar = VerticalBar(scene);
        var thumb = bar.GetVisualDescendants().OfType<Thumb>().FirstOrDefault()
            ?? throw new InvalidOperationException("滚动条上没有滑块");
        var trackTop = bar.TranslatePoint(default, scene.Window)!.Value.Y;
        var trackBottom = trackTop + bar.Bounds.Height;
        var grip = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), scene.Window)!.Value;
        var startOffset = scene.Offset;
        scene.Window.MouseDown(grip, MouseButton.Left);
        var clock = Stopwatch.StartNew();
        var slowest = 0L;
        var slowestStep = -1;
        var steps = 0;
        var times = new List<long>();
        for (var step = 0; step < DragSteps; step += 1)
        {
            var move = Stopwatch.StartNew();
            // 目标: 滑块的行程按"轨道长度 - 滑块高度"算, 一次走完 1/DragSteps。
            var travel = Math.Max(1, trackBottom - trackTop - thumb.Bounds.Height);
            var y = toBottom
                ? Math.Min(trackBottom - 1, grip.Y + travel * (step + 1) / DragSteps)
                : Math.Max(trackTop + 1, grip.Y - travel * (step + 1) / DragSteps);
            scene.Window.MouseMove(new Point(grip.X, y));
            scene.Pump(1);
            move.Stop();
            times.Add(move.ElapsedMilliseconds);
            if (move.ElapsedMilliseconds > slowest)
            {
                slowest = move.ElapsedMilliseconds;
                slowestStep = step;
            }
            steps += 1;
        }
        scene.Window.MouseUp(new Point(grip.X, toBottom ? trackBottom - 1 : trackTop + 1), MouseButton.Left);
        clock.Stop();
        var profile = string.Join(",", times);
        Assert.True(steps > 0 && Math.Abs(scene.Offset - startOffset) > 0,
            $"拖拽没有改变视口位置(offset 仍是 {scene.Offset:0})");
        Assert.True(slowest < MaxStepMilliseconds,
            $"拖拽最慢一步 {slowest}ms(第 {slowestStep} 步, 每步: {profile}), 超过 {MaxStepMilliseconds}ms");
        return string.Create(CultureInfo.InvariantCulture,
            $"steps={steps} total={clock.ElapsedMilliseconds}ms slowest={slowest}ms@{slowestStep} profile=[{profile}]");
    }

    private static ScrollBar VerticalBar(RealChatScene scene)
        => scene.Scroll.GetVisualDescendants().OfType<ScrollBar>()
               .FirstOrDefault(candidate => candidate.Orientation == Orientation.Vertical && candidate.IsEffectivelyVisible)
           ?? throw new InvalidOperationException("找不到竖向滚动条");
}
