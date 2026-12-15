using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;

namespace Dsh.Tests;

/**
 * 消息列表面板的行为契约: 项长高不重建已实体化的控件(流式每帧长高一行也不许拆建整屏),
 * 追加/插入/删除之后剩下的项仍绑在同一条消息上, 滚到远处才按需实体化。
 *
 * 回归的背景: 每帧把已实体化项回收重建, 一次文本更新要拆建整屏消息模板(实测数百毫秒), 流式期间点不动。
 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class ChatTranscriptPanelTests
{
    [Fact]
    public async Task GrowingItem_KeepsTheRealizedControls() => await HeadlessGui.RunAsync(() =>
    {
        var items = Messages(30);
        var (window, list, scroll) = Show(items);
        try
        {
            scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            Pump(window);
            var streamed = items[^1];
            var before = RealizedSnapshot(list);
            Assert.NotEmpty(before);
            Assert.True(before.ContainsKey(streamed), "precondition: the tail item must be realized at the bottom");
            var heightBefore = before[streamed].Bounds.Height;

            streamed.Text = string.Join('\n', Enumerable.Repeat("加长后的正文行", 40));
            Pump(window);

            var after = RealizedSnapshot(list);
            foreach (var (message, control) in before)
                Assert.Same(control, after[message]);
            Assert.True(after[streamed].Bounds.Height > heightBefore,
                "precondition: the streamed item must have grown");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task AppendingItems_KeepsTheRealizedControls() => await HeadlessGui.RunAsync(() =>
    {
        var items = Messages(4);
        var (window, list, _) = Show(items);
        try
        {
            var before = RealizedSnapshot(list);
            Assert.Equal(items.Count, before.Count);
            items.Add(new MessageViewModel("助手", "新到的一条消息", MessageKind.Assistant, false));
            Pump(window);
            var after = RealizedSnapshot(list);
            foreach (var (message, control) in before)
                Assert.Same(control, after[message]);
            Assert.True(after.ContainsKey(items[^1]), "the appended item must be realized when it lands in the window");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task InsertingAndRemoving_KeepsContainersBoundToTheirMessages() => await HeadlessGui.RunAsync(() =>
    {
        var items = Messages(20);
        var (window, list, _) = Show(items);
        try
        {
            var inserted = new MessageViewModel("用户", "插到最前面的一条", MessageKind.User, false);
            items.Insert(0, inserted);
            Pump(window);
            AssertBound(list, items);

            items.RemoveAt(0);
            Pump(window);
            AssertBound(list, items);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task ScrollIntoView_RealizesAnItemOutsideTheWindow() => await HeadlessGui.RunAsync(() =>
    {
        var items = Messages(300);
        var (window, list, scroll) = Show(items);
        try
        {
            var target = items[250];
            Assert.Null(list.ContainerFromIndex(250));
            list.ScrollIntoView(target);
            Pump(window);
            var container = list.ContainerFromIndex(250);
            Assert.NotNull(container);
            Assert.Same(target, container.DataContext);
            Assert.True(scroll.Offset.Y > 0, "precondition: bringing a far item into view must scroll the list");
            Assert.True(container.TranslatePoint(default, scroll) is { } position
                && position.Y + container.Bounds.Height > -1 && position.Y < scroll.Viewport.Height + 1,
                "the item brought into view must sit inside the viewport");
            Assert.True(list.GetRealizedContainers().Count() < items.Count,
                "scrolling to a far item must not materialize the whole list");
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    /** 滚动条拖到最顶/最底: 第一条与最后一条必须真的实体化并出现在视口里, 不能停在空白或中间项。 */
    [Fact]
    public async Task ScrollingToBothEnds_RevealsTheFirstAndLastItems() => await HeadlessGui.RunAsync(() =>
    {
        var items = Messages(300);
        var (window, list, scroll) = Show(items);
        try
        {
            for (var pass = 0; pass < 3; pass++)
            {
                scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                Pump(window);
            }
            AssertVisible(list, scroll, items, items.Count - 1);

            for (var pass = 0; pass < 3; pass++)
            {
                scroll.Offset = new Vector(0, 0);
                Pump(window);
            }
            AssertVisible(list, scroll, items, 0);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    private static void AssertVisible(ListBox list, ScrollViewer scroll, ObservableCollection<MessageViewModel> items, int index)
    {
        var container = list.ContainerFromIndex(index);
        Assert.NotNull(container);
        Assert.Same(items[index], container.DataContext);
        Assert.True(container.TranslatePoint(default, scroll) is { } position
            && position.Y + container.Bounds.Height > -1
            && position.Y < scroll.Viewport.Height + 1,
            $"item {index} must be visible (offset {scroll.Offset.Y:0}, extent {scroll.Extent.Height:0}, "
            + $"viewport {scroll.Viewport.Height:0}, top {container.TranslatePoint(default, scroll)?.Y:0})");
    }

    private static ObservableCollection<MessageViewModel> Messages(int count)
    {
        var items = new ObservableCollection<MessageViewModel>();
        for (var index = 0; index < count; index += 1)
            items.Add(new MessageViewModel("助手", $"消息 {index}: 用来把列表撑得比一屏长。", MessageKind.Assistant, false));
        return items;
    }

    private static (Window Window, ListBox List, ScrollViewer Scroll) Show(IEnumerable<MessageViewModel> items)
    {
        var list = new ListBox
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => new ChatTranscriptPanel()),
            ItemTemplate = new FuncDataTemplate<MessageViewModel>((message, _) => new TextBlock
            {
                [!TextBlock.TextProperty] = new Binding(nameof(MessageViewModel.Text)),
                TextWrapping = TextWrapping.Wrap,
            }),
        };
        var window = new Window { Width = 480, Height = 360, Content = list };
        window.Show();
        Pump(window);
        return (window, list, Assert.IsType<ScrollViewer>(list.Scroll));
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        Dispatcher.UIThread.RunJobs();
    }

    /** 已实体化的消息 → 该项模板里的 TextBlock 控件实例(容器被回收重建时实例会换掉)。 */
    private static Dictionary<MessageViewModel, TextBlock> RealizedSnapshot(ListBox list)
    {
        var snapshot = new Dictionary<MessageViewModel, TextBlock>(ReferenceEqualityComparer.Instance);
        foreach (var item in list.GetVisualDescendants().OfType<ListBoxItem>())
        {
            if (item.DataContext is not MessageViewModel message)
                continue;
            var text = item.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault();
            if (text is not null)
                snapshot[message] = text;
        }
        return snapshot;
    }

    private static void AssertBound(ListBox list, IReadOnlyList<MessageViewModel> items)
    {
        var realized = 0;
        foreach (var item in list.GetVisualDescendants().OfType<ListBoxItem>())
        {
            var index = list.IndexFromContainer(item);
            if (index < 0 || item.DataContext is not MessageViewModel message)
                continue;
            Assert.Same(items[index], message);
            realized += 1;
        }
        Assert.True(realized > 0, "precondition: at least one item must be realized");
    }
}
