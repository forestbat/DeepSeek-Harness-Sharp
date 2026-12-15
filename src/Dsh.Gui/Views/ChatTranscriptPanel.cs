using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Generators;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Dsh.Gui.Views;

/**
 * 消息列表的虚拟化堆栈: **视口窗口里的项一直留着, 高度变了只重排, 不回收重建**。
 *
 * 自带的 VirtualizingStackPanel 只要某个已实体化项的高度变了(流式正文每长高一行就满足),
 * 就把区间起点判为不可信, 改用"已实体化项的平均高度"重新估锚点; 估出来的锚点一旦落到实体化区间之外
 * 就回收所有项, 下一趟布局再按这个错锚点重建模板 —— 于是每帧都在拆建整屏消息。
 * 实测 7166 条消息的会话里流式一条回复: 单次文本更新会重建 6-10 个消息模板, 耗时数百毫秒。
 *
 * 这里的规则只有一条: 窗口(视口 + CacheLength 缓冲)里的项留在原地, 跟着高度变化重排;
 * 滑进窗口才建容器, 滑出窗口才回收。坐标不靠每次重新铺一遍: 窗口首项的位置 `_startU` 是锚,
 * 量过的项用实测高度逐项累加, 没量过的才按已量过项的中位数估 —— 于是末尾追加内容时,
 * 整份历史的坐标不会被"平均行高"的跳动改来改去(高度只增不改, 视口不会因为估算变化往后退)。
 */
public sealed class ChatTranscriptPanel : VirtualizingPanel
{
    public static readonly StyledProperty<double> CacheLengthProperty =
        AvaloniaProperty.Register<ChatTranscriptPanel, double>(
            nameof(CacheLength), 0.0, validate: value => value is >= 0 and <= 2);

    private readonly Dictionary<int, Control> _realized = [];
    private readonly List<double> _heights = [];
    private readonly List<double> _positions = [];
    private readonly List<double> _samples = [];
    /** 视口在内容坐标系里的矩形(由 EffectiveViewportChanged 更新)。 */
    private Rect _viewport;
    /** 没量过的项按它估高度: 已量过项的中位数。 */
    private double _estimate;
    private double _availableWidth;
    /** 当前已实体化的连续区间与区间首项的绝对位置(坐标锚点)。 */
    private int _first = -1;
    private int _last = -1;
    private double _startU;
    private int _pinned = -1;
    private bool _isInLayout;
    private IScrollAnchorProvider? _scrollAnchorProvider;

    public ChatTranscriptPanel()
    {
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    public double CacheLength
    {
        get => GetValue(CacheLengthProperty);
        set => SetValue(CacheLengthProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scrollAnchorProvider = this.GetVisualAncestors().OfType<IScrollAnchorProvider>().FirstOrDefault();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _scrollAnchorProvider = null;
        ResetWindow();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        base.OnItemsControlChanged(oldValue);
        ResetWindow();
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                var added = e.NewItems?.Count ?? 0;
                ShiftForInsert(Math.Clamp(e.NewStartingIndex, 0, Math.Max(0, items.Count - added)), added, items.Count);
                break;
            case NotifyCollectionChangedAction.Remove:
                var removed = e.OldItems?.Count ?? 0;
                for (var offset = 0; offset < removed; offset += 1)
                    Recycle(e.OldStartingIndex + offset);
                ShiftForRemove(e.OldStartingIndex, removed, items.Count);
                break;
            case NotifyCollectionChangedAction.Replace:
                var replaced = e.NewItems?.Count ?? 0;
                for (var offset = 0; offset < replaced; offset += 1)
                {
                    var index = e.NewStartingIndex + offset;
                    Recycle(index);
                    if (index >= 0 && index < _heights.Count)
                        _heights[index] = double.NaN;
                }
                break;
            default:
                ResetWindow();
                break;
        }
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _isInLayout = true;
        try
        {
            var items = Items;
            if (items.Count == 0)
            {
                ResetWindow();
                return default;
            }
            _availableWidth = double.IsInfinity(availableSize.Width) ? Bounds.Width : availableSize.Width;
            SyncHeights(items.Count);
            var measuredWidth = 0.0;
            var visited = new HashSet<(int First, int Last)>();
            while (true)
            {
                var window = WindowFor(items.Count, FillPositions(items.Count));
                if (window.First < 0)
                    break;
                // 同一次排版里窗口重复出现 = 估算高度没有唯一固定点: 把出现过的窗口并成一段量完就收工, 下一趟窗口落在哪边都有实体化项。
                var cycled = !visited.Add(window);
                if (cycled)
                    window = (visited.Min(entry => entry.First), visited.Max(entry => entry.Last));
                var anchorIndex = _first;
                var anchorStart = _startU;
                var placedAt = _positions[window.First];
                RecycleOutside(window.First, window.Last);
                for (var index = window.First; index <= window.Last; index += 1)
                {
                    var child = Realize(items, index);
                    child.Measure(new Size(_availableWidth, double.PositiveInfinity));
                    measuredWidth = Math.Max(measuredWidth, child.DesiredSize.Width);
                    _heights[index] = child.DesiredSize.Height;
                }
                _first = window.First;
                _last = window.Last;
                _startU = anchorIndex >= window.First && anchorIndex <= window.Last
                    // 旧首项还在新窗口里: 钉住它的位置, 向上扩窗时已量过的项不会被新测出的高度挪走。
                    ? anchorStart - SpanHeight(window.First, anchorIndex)
                    : placedAt;
                UpdateEstimate();
                if (cycled || WindowFor(items.Count, FillPositions(items.Count)) == window)
                    break;
            }
            return new Size(measuredWidth, FillPositions(items.Count));
        }
        finally
        {
            _isInLayout = false;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _isInLayout = true;
        try
        {
            FillPositions(_heights.Count);
            foreach (var (index, child) in _realized)
            {
                var rect = new Rect(0, _positions[index], finalSize.Width, HeightOf(index));
                child.Arrange(rect);
                if (child.IsVisible && _viewport.Intersects(rect))
                    _scrollAnchorProvider?.RegisterAnchorCandidate(child);
            }
            return finalSize;
        }
        finally
        {
            _isInLayout = false;
        }
    }

    protected override Control? ScrollIntoView(int index)
    {
        var items = Items;
        if (_isInLayout || index < 0 || index >= items.Count || !IsEffectivelyVisible)
            return null;
        if (_realized.TryGetValue(index, out var realized))
        {
            realized.BringIntoView();
            return realized;
        }
        if (this.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() is not { } scroll)
            return null;
        SyncHeights(items.Count);
        FillPositions(items.Count);
        var top = _positions[index];
        var container = Realize(items, index);
        var width = _availableWidth > 0 ? _availableWidth : Math.Max(Bounds.Width, scroll.Viewport.Width);
        container.Measure(new Size(width, double.PositiveInfinity));
        _heights[index] = container.DesiredSize.Height;
        UpdateEstimate();
        FillPositions(items.Count);
        container.Arrange(new Rect(0, _positions[index], width, HeightOf(index)));
        // 这一项此刻还不在视口里, 接下来的排版不能把它当窗口外的项回收掉。
        _pinned = index;
        try
        {
            UpdateLayout();
            if (container.TranslatePoint(default, scroll) is { } position)
            {
                var height = container.Bounds.Height;
                var maximum = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
                var target = scroll.Offset.Y;
                if (position.Y < 0)
                    target += position.Y;
                else if (position.Y + height > scroll.Viewport.Height)
                    target += position.Y + height - scroll.Viewport.Height;
                target = Math.Clamp(target, 0, maximum);
                if (target != scroll.Offset.Y)
                {
                    scroll.Offset = new Vector(scroll.Offset.X, target);
                    UpdateLayout();
                }
            }
        }
        finally
        {
            _pinned = -1;
        }
        return _realized.TryGetValue(index, out var kept) ? kept : null;
    }

    protected override Control? ContainerFromIndex(int index)
        => _realized.TryGetValue(index, out var container) ? container : null;

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (index, item) in _realized)
            if (ReferenceEquals(item, container))
                return index;
        return -1;
    }

    protected override IEnumerable<Control>? GetRealizedContainers() => _realized.Values;

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var count = Items.Count;
        if (count == 0)
            return null;
        var fromControl = from as Control;
        if (fromControl is null && direction is not (NavigationDirection.First or NavigationDirection.Last))
            return null;
        var fromIndex = fromControl is null ? -1 : IndexFromContainer(fromControl);
        var toIndex = direction switch
        {
            NavigationDirection.First => 0,
            NavigationDirection.Last => count - 1,
            NavigationDirection.Next or NavigationDirection.Down or NavigationDirection.Right => fromIndex + 1,
            NavigationDirection.Previous or NavigationDirection.Up or NavigationDirection.Left => fromIndex - 1,
            _ => fromIndex,
        };
        if (toIndex < 0 || toIndex >= count)
        {
            if (!wrap)
                return null;
            toIndex = toIndex < 0 ? count - 1 : 0;
        }
        return toIndex == fromIndex ? fromControl : ScrollIntoView(toIndex);
    }

    /** 视口变了: 只要新的窗口还落在已实体化范围内, 什么都不用做(子项已摆在绝对坐标上, 内容由 ScrollContentPresenter 平移)。 */
    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var viewport = e.EffectiveViewport.Intersect(new Rect(Bounds.Size));
        if (viewport == _viewport)
            return;
        _viewport = viewport;
        if (!CoversViewport(viewport))
            InvalidateMeasure();
    }

    private bool CoversViewport(Rect viewport)
    {
        if (_heights.Count == 0 || viewport.Height <= 0)
            return true;
        if (_heights.Count < _realized.Count || _heights.Count == 0)
            return false;
        var extent = FillPositions(_heights.Count);
        var window = WindowFor(_heights.Count, extent);
        if (window.First < 0)
            return true;
        for (var index = window.First; index <= window.Last; index += 1)
            if (!_realized.ContainsKey(index))
                return false;
        return true;
    }

    /** 与视口(外扩 CacheLength 个视口高度)相交的项区间; 一个都没有时取最靠近的一端。 */
    private (int First, int Last) WindowFor(int count, double extent)
    {
        if (count == 0)
            return (-1, -1);
        if (_viewport.Height <= 0 || extent <= 0)
            return (0, 0);
        var buffer = _viewport.Height * Math.Max(0, CacheLength);
        var top = _viewport.Top - buffer;
        var bottom = _viewport.Bottom + buffer;
        var first = -1;
        var last = -1;
        for (var index = 0; index < count; index += 1)
        {
            var position = _positions[index];
            var end = _positions[index + 1];
            if (end >= top && position <= bottom)
            {
                if (first < 0)
                    first = index;
                last = index;
            }
            else if (first >= 0 && position > bottom)
            {
                break;
            }
        }
        if (first >= 0)
            return (first, last);
        return _viewport.Top <= 0 ? (0, 0) : (count - 1, count - 1);
    }

    /** 按当前高度表与坐标锚点填 `_positions`(项顶端位置), 返回整份内容的末端位置(extent)。 */
    private double FillPositions(int count)
    {
        if (_positions.Count < count + 1)
            _positions.AddRange(Enumerable.Repeat(0.0, count + 1 - _positions.Count));
        var y = StartPosition(count);
        for (var index = 0; index < count; index += 1)
        {
            _positions[index] = y;
            y += HeightOf(index);
        }
        _positions[count] = y;
        return y;
    }

    /** 第 0 项的绝对位置: 由锚点(首项位置 `_startU`)向后倒推没量过的项。 */
    private double StartPosition(int count)
    {
        if (_first < 0 || _first >= count)
            return 0;
        var position = _startU;
        for (var index = 0; index < _first; index += 1)
            position -= HeightOf(index);
        return position;
    }

    private double SpanHeight(int from, int toExclusive)
    {
        var height = 0.0;
        for (var index = from; index < toExclusive; index += 1)
            height += HeightOf(index);
        return height;
    }

    private double HeightOf(int index)
        => index >= 0 && index < _heights.Count && !double.IsNaN(_heights[index]) ? _heights[index] : _estimate;

    private void UpdateEstimate()
    {
        _samples.Clear();
        foreach (var height in _heights)
            if (!double.IsNaN(height) && height > 0)
                _samples.Add(height);
        if (_samples.Count == 0)
        {
            _estimate = 0;
            return;
        }
        _samples.Sort();
        _estimate = _samples[_samples.Count / 2];
    }

    private void SyncHeights(int count)
    {
        if (_heights.Count < count)
            _heights.AddRange(Enumerable.Repeat(double.NaN, count - _heights.Count));
        else if (_heights.Count > count)
            _heights.RemoveRange(count, _heights.Count - count);
    }

    private Control Realize(IReadOnlyList<object?> items, int index)
    {
        if (_realized.TryGetValue(index, out var existing))
            return existing;
        var generator = ItemContainerGenerator
            ?? throw new InvalidOperationException("ChatTranscriptPanel is not attached to an ItemsControl.");
        var item = items[index];
        Control container;
        if (generator.NeedsContainer(item, index, out var recycleKey))
        {
            container = generator.CreateContainer(item, index, recycleKey!);
            generator.PrepareItemContainer(container, item, index);
            AddInternalChild(container);
            generator.ItemContainerPrepared(container, item, index);
        }
        else
        {
            container = (Control)item!;
            generator.PrepareItemContainer(container, item, index);
            AddInternalChild(container);
            generator.ItemContainerPrepared(container, item, index);
        }
        _realized[index] = container;
        return container;
    }

    private void Recycle(int index)
    {
        if (!_realized.Remove(index, out var child))
            return;
        _scrollAnchorProvider?.UnregisterAnchorCandidate(child);
        ItemContainerGenerator?.ClearItemContainer(child);
        RemoveInternalChild(child);
    }

    private void RecycleOutside(int first, int last)
    {
        if (_realized.Count == 0)
            return;
        List<int>? stale = null;
        foreach (var index in _realized.Keys)
        {
            if (index == _pinned)
                continue;
            if (index < first || index > last || index >= _heights.Count)
                (stale ??= []).Add(index);
        }
        if (stale is null)
            return;
        foreach (var index in stale)
            Recycle(index);
    }

    private void ResetWindow()
    {
        foreach (var index in _realized.Keys.ToList())
            Recycle(index);
        _heights.Clear();
        _positions.Clear();
        _first = -1;
        _last = -1;
        _startU = 0;
        _estimate = 0;
        _pinned = -1;
    }

    private void ShiftForInsert(int at, int count, int newCount)
    {
        var oldCount = newCount - count;
        if (_heights.Count == oldCount)
        {
            _heights.AddRange(Enumerable.Repeat(double.NaN, count));
            if (at < oldCount)
            {
                for (var index = _heights.Count - 1; index >= at + count; index -= 1)
                    _heights[index] = _heights[index - count];
                for (var index = at; index < at + count; index += 1)
                    _heights[index] = double.NaN;
            }
        }
        else
        {
            _heights.Clear();
        }
        if (at <= _first)
        {
            _first += count;
            _last += count;
        }
        else if (at <= _last)
        {
            // 窗口中间插入了项: 窗口不能再当连续的已量区间, 丢掉重建。
            _first = -1;
            _last = -1;
        }
        if (_realized.Count == 0)
            return;
        var moved = new Dictionary<int, Control>(_realized.Count);
        foreach (var (index, child) in _realized)
        {
            if (index < at)
            {
                moved[index] = child;
                continue;
            }
            moved[index + count] = child;
            ItemContainerGenerator?.ItemContainerIndexChanged(child, index, index + count);
        }
        _realized.Clear();
        foreach (var (index, child) in moved)
            _realized[index] = child;
    }

    private void ShiftForRemove(int from, int count, int newCount)
    {
        if (_realized.Count > 0)
        {
            var moved = new Dictionary<int, Control>(_realized.Count);
            foreach (var (index, child) in _realized)
            {
                if (index < from)
                {
                    moved[index] = child;
                    continue;
                }
                if (index >= from + count)
                {
                    moved[index - count] = child;
                    ItemContainerGenerator?.ItemContainerIndexChanged(child, index, index - count);
                }
            }
            _realized.Clear();
            foreach (var (index, child) in moved)
                _realized[index] = child;
        }
        if (_heights.Count == newCount + count)
            _heights.RemoveRange(from, count);
        else
            _heights.Clear();
        _first = -1;
        _last = -1;
    }
}
