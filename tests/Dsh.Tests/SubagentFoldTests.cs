using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Dsh.Core;
using Dsh.Gui.ViewModels;
using Dsh.Sdk;

namespace Dsh.Tests;

/** 子代理只读视图的展开/折叠稳定性: 被点的那条消息必须停在原屏幕位置。 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class SubagentFoldTests
{
    private const double Tolerance = 2;

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.85)]
    [InlineData(1.0)]
    public async Task ExpandingAndCollapsingResult_KeepsClickedMessageInPlace(double fraction) => await HeadlessGui.RunAsync(async () =>
    {
        await using var scene = await ChatScene.CreateAsync();
        var store = scene.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var child = SubagentTestData.AddChild(
            store,
            scene.Environment.Agent.Id,
            "fold-scroll",
            createdAt: 1,
            toolTurns: 18,
            resultLines: 16);

        var panel = scene.ViewModel.Subagents;
        panel.SetRoot(scene.Environment.Agent.Id);
        await panel.RefreshAsync();
        await panel.OpenCommand.ExecuteAsync(panel.Nodes.Single(node => node.Id == child.Id));
        scene.PumpAll(4);

        Assert.True(panel.IsViewing);
        var list = scene.SubagentList;
        var scroll = Assert.IsType<ScrollViewer>(list.Scroll);
        scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height) * fraction);
        scene.PumpAll(3);

        var button = FindVisibleResultFoldButton(list, scroll, preferLast: fraction >= 0.85);
        var message = Assert.IsType<MessageViewModel>(button.DataContext);
        Assert.False(message.IsExpanded, "precondition: result starts folded");
        var before = TopOf(list, scroll, message);
        Tap(scene.Window, button);
        scene.PumpAll(6);

        Assert.True(message.IsExpanded, "fold button should expand the result");
        Assert.True(Math.Abs(TopOf(list, scroll, message) - before) <= Tolerance,
            $"expand moved clicked item {before:0} -> {TopOf(list, scroll, message):0}");

        var collapse = FindFoldButton(list, message);
        Tap(scene.Window, collapse);
        scene.PumpAll(6);

        Assert.False(message.IsExpanded, "fold button should collapse the result");
        Assert.True(Math.Abs(TopOf(list, scroll, message) - before) <= Tolerance,
            $"collapse moved clicked item {before:0} -> {TopOf(list, scroll, message):0}");
    }, TimeSpan.FromMinutes(5));

    [Fact]
    public async Task ExpandingResultTallerThanViewport_KeepsItInPlace() => await HeadlessGui.RunAsync(async () =>
    {
        await using var scene = await ChatScene.CreateAsync();
        var store = scene.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var child = SubagentTestData.AddChild(
            store,
            scene.Environment.Agent.Id,
            "fold-tall",
            createdAt: 1,
            toolTurns: 12,
            resultLines: 120);

        var panel = scene.ViewModel.Subagents;
        panel.SetRoot(scene.Environment.Agent.Id);
        await panel.RefreshAsync();
        await panel.OpenCommand.ExecuteAsync(panel.Nodes.Single(node => node.Id == child.Id));
        scene.PumpAll(4);

        var list = scene.SubagentList;
        var scroll = Assert.IsType<ScrollViewer>(list.Scroll);
        scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height) * 0.5);
        scene.PumpAll(3);

        var button = FindVisibleResultFoldButton(list, scroll, preferLast: false);
        var message = Assert.IsType<MessageViewModel>(button.DataContext);
        var before = TopOf(list, scroll, message);
        Tap(scene.Window, button);
        var worst = 0d;
        for (var frame = 0; frame < 10; frame++)
        {
            scene.PumpAll(1);
            var item = list.GetVisualDescendants().OfType<ListBoxItem>()
                .FirstOrDefault(candidate => ReferenceEquals(candidate.DataContext, message));
            Assert.True(item is not null, "expanded tall result was recycled out of the viewport");
            worst = Math.Max(worst, Math.Abs(item!.TranslatePoint(default, scroll)!.Value.Y - before));
        }

        Assert.True(message.IsExpanded);
        Assert.True(worst <= Tolerance, $"expanding a tall result moved it {before:0} -> {before + worst:0}");
        var height = list.GetVisualDescendants().OfType<ListBoxItem>()
            .First(candidate => ReferenceEquals(candidate.DataContext, message)).Bounds.Height;
        Assert.True(height > scroll.Viewport.Height,
            $"precondition: expanded result should be taller than viewport ({height:0} vs {scroll.Viewport.Height:0})");
    }, TimeSpan.FromMinutes(5));

    [Fact]
    public async Task CollapsingExpandedResultWhileAtTail_KeepsItInPlace() => await HeadlessGui.RunAsync(async () =>
    {
        await using var scene = await ChatScene.CreateAsync();
        var store = scene.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var child = SubagentTestData.AddChild(
            store,
            scene.Environment.Agent.Id,
            "fold-tail-collapse",
            createdAt: 1,
            toolTurns: 18,
            resultLines: 6);

        var panel = scene.ViewModel.Subagents;
        panel.SetRoot(scene.Environment.Agent.Id);
        await panel.RefreshAsync();
        await panel.OpenCommand.ExecuteAsync(panel.Nodes.Single(node => node.Id == child.Id));
        scene.PumpAll(4);

        var list = scene.SubagentList;
        var scroll = Assert.IsType<ScrollViewer>(list.Scroll);
        scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        scene.PumpAll(3);

        var resultButton = FindVisibleResultFoldButton(list, scroll, preferLast: true);
        var message = Assert.IsType<MessageViewModel>(resultButton.DataContext);
        Tap(scene.Window, resultButton);
        scene.PumpAll(4);
        Assert.True(message.IsExpanded);

        scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        scene.PumpAll(3);
        var collapse = FindFoldButton(list, message);
        var buttonTop = collapse.TranslatePoint(default, scroll)!.Value.Y;
        Assert.True(buttonTop > 0 && buttonTop < scroll.Viewport.Height - 40,
            $"precondition: collapse button should stay visible at tail, got {buttonTop:0} / {scroll.Viewport.Height:0}");
        var before = TopOf(list, scroll, message);
        Tap(scene.Window, collapse);
        scene.PumpAll(6);

        Assert.False(message.IsExpanded);
        Assert.True(Math.Abs(TopOf(list, scroll, message) - before) <= Tolerance,
            $"collapsing at tail moved clicked item {before:0} -> {TopOf(list, scroll, message):0}");
    }, TimeSpan.FromMinutes(5));

    private static Button FindVisibleResultFoldButton(ListBox list, ScrollViewer scroll, bool preferLast)
    {
        var viewport = scroll.Viewport.Height;
        var buttons = list.GetVisualDescendants().OfType<Button>()
            .Where(button => button is { IsEffectivelyVisible: true }
                && button.DataContext is MessageViewModel { Kind: MessageKind.Result, IsFoldable: true })
            .Where(button => button.TranslatePoint(default, scroll) is { } top
                && top.Y > 40 && top.Y < viewport - 80)
            .OrderBy(button => button.TranslatePoint(default, scroll)!.Value.Y)
            .ToList();
        Assert.True(buttons.Count > 0, "the subagent viewport has no visible result fold button");
        return preferLast ? buttons[^1] : buttons[buttons.Count / 2];
    }

    private static Button FindFoldButton(ListBox list, MessageViewModel message)
        => list.GetVisualDescendants().OfType<Button>()
            .First(button => button.IsEffectivelyVisible
                && ReferenceEquals(button.DataContext, message)
                && button.GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.Text == message.FoldLabel));

    private static double TopOf(ListBox list, ScrollViewer scroll, MessageViewModel message)
    {
        var item = list.GetVisualDescendants().OfType<ListBoxItem>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.DataContext, message));
        Assert.True(item is not null, "clicked subagent item is not realized");
        return item!.TranslatePoint(default, scroll)!.Value.Y;
    }

    private static void Tap(Window window, Button button)
    {
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }
}
