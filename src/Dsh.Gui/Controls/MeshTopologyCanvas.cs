using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Dsh.Gui.ViewModels;

namespace Dsh.Gui.Controls;

/** Multi-domain agent mesh constellation canvas with SafetyGate firewall, wake pulses, and progressive trust rings. */
public sealed class MeshTopologyCanvas : Control
{
    private const double MinZoom = 0.55;
    private const double MaxZoom = 2.40;
    private const double ZoomStep = 0.12;
    private const double ClickDragTolerance = 6.0;
    private const double AnimationFrameMs = 45.0;
    private const double AnimationPhaseStep = 0.015;
    private const double FallbackWidth = 980.0;
    private const double FallbackHeight = 430.0;

    public static readonly StyledProperty<MeshTopologySnapshot?> GraphProperty =
        AvaloniaProperty.Register<MeshTopologyCanvas, MeshTopologySnapshot?>(nameof(Graph));

    public static readonly StyledProperty<string?> SelectedNodeIdProperty =
        AvaloniaProperty.Register<MeshTopologyCanvas, string?>(
            nameof(SelectedNodeId),
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<MeshNodeCategory> CategoryFilterProperty =
        AvaloniaProperty.Register<MeshTopologyCanvas, MeshNodeCategory>(nameof(CategoryFilter), defaultValue: MeshNodeCategory.All);

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<MeshTopologyCanvas, double>(
            nameof(Zoom),
            defaultValue: 1.0,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<Point> PanOffsetProperty =
        AvaloniaProperty.Register<MeshTopologyCanvas, Point>(nameof(PanOffset));

    public static readonly StyledProperty<bool> AnimationEnabledProperty =
        AvaloniaProperty.Register<MeshTopologyCanvas, bool>(nameof(AnimationEnabled), defaultValue: true);

    private readonly List<TopologyHitTarget> _hitTargets = [];
    private readonly DispatcherTimer _animationTimer;
    private double _phase;
    private string? _hoveredNodeId;
    private bool _isPanning;
    private bool _dragMoved;
    private Point _pressPoint;
    private Point _panAtPress;

    static MeshTopologyCanvas()
    {
        AffectsRender<MeshTopologyCanvas>(
            GraphProperty,
            SelectedNodeIdProperty,
            CategoryFilterProperty,
            ZoomProperty,
            PanOffsetProperty,
            AnimationEnabledProperty);
    }

    public MeshTopologyCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        _animationTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(AnimationFrameMs), DispatcherPriority.Render, OnAnimationTick);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public MeshTopologySnapshot? Graph
    {
        get => GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public string? SelectedNodeId
    {
        get => GetValue(SelectedNodeIdProperty);
        set => SetValue(SelectedNodeIdProperty, value);
    }

    public MeshNodeCategory CategoryFilter
    {
        get => GetValue(CategoryFilterProperty);
        set => SetValue(CategoryFilterProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, Math.Clamp(value, MinZoom, MaxZoom));
    }

    public Point PanOffset
    {
        get => GetValue(PanOffsetProperty);
        set => SetValue(PanOffsetProperty, value);
    }

    public bool AnimationEnabled
    {
        get => GetValue(AnimationEnabledProperty);
        set => SetValue(AnimationEnabledProperty, value);
    }

    public IReadOnlyList<TopologyHitTarget> HitTargets => _hitTargets;

    public int HitTargetCount => _hitTargets.Count;

    public event Action<string>? NodeActivated;

    public void ResetView()
    {
        Zoom = 1.0;
        PanOffset = default;
    }

    public void AdvanceAnimation(double deltaPhase = 0.08)
    {
        _phase = (_phase + deltaPhase) % 1.0;
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateAnimationState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _animationTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == AnimationEnabledProperty || change.Property == GraphProperty)
            UpdateAnimationState();
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(
            double.IsInfinity(availableSize.Width) ? FallbackWidth : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? FallbackHeight : availableSize.Height);

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width <= 2 || size.Height <= 2)
            return;

        var palette = TopologyPalette.ForTheme(ResolveIsDark());
        context.FillRectangle(palette.BackdropFill, new Rect(size));

        var snapshot = Graph ?? MeshSnapshotProjector.Empty;
        var layout = ComputeLayout(size, snapshot);
        UpdateHitTargets(layout);

        DrawDomainBackdrop(context, palette, layout);
        DrawSafetyGateFirewall(context, palette, layout);
        DrawEdges(context, palette, snapshot, layout);
        DrawNodes(context, palette, layout);
        DrawHud(context, palette, size, layout);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;
        _pressPoint = point.Position;
        _panAtPress = PanOffset;
        _isPanning = true;
        _dragMoved = false;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        if (_isPanning)
        {
            var delta = pos - _pressPoint;
            if (Math.Abs(delta.X) > ClickDragTolerance || Math.Abs(delta.Y) > ClickDragTolerance)
                _dragMoved = true;
            if (_dragMoved)
                PanOffset = _panAtPress + delta;
            return;
        }

        var hit = TopologyDrawingPrimitives.HitTest(_hitTargets, pos);
        if (!string.Equals(_hoveredNodeId, hit, StringComparison.Ordinal))
        {
            _hoveredNodeId = hit;
            Cursor = hit is not null ? TopologyDrawingPrimitives.HandCursor : null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isPanning)
            return;
        _isPanning = false;
        if (Equals(e.Pointer.Captured, this))
            e.Pointer.Capture(null);

        if (!_dragMoved)
        {
            var hit = TopologyDrawingPrimitives.HitTest(_hitTargets, e.GetPosition(this));
            if (hit is not null)
            {
                SelectedNodeId = hit;
                NodeActivated?.Invoke(hit);
            }
        }
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredNodeId is not null)
        {
            _hoveredNodeId = null;
            Cursor = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var oldZoom = Zoom;
        var nextZoom = Math.Clamp(oldZoom + (e.Delta.Y > 0 ? ZoomStep : -ZoomStep), MinZoom, MaxZoom);
        if (Math.Abs(nextZoom - oldZoom) < 1e-4)
            return;
        var cursor = e.GetPosition(this);
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var ratio = nextZoom / oldZoom;
        PanOffset = new Point(
            (cursor.X - center.X) - ((cursor.X - center.X - PanOffset.X) * ratio),
            (cursor.Y - center.Y) - ((cursor.Y - center.Y - PanOffset.Y) * ratio));
        Zoom = nextZoom;
        e.Handled = true;
    }

    private bool ResolveIsDark()
    {
        var variant = ActualThemeVariant;
        if (variant == ThemeVariant.Default && Application.Current is { } app)
            variant = app.ActualThemeVariant;
        return variant != ThemeVariant.Light;
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        _phase = (_phase + AnimationPhaseStep) % 1.0;
        InvalidateVisual();
    }

    private void UpdateAnimationState()
    {
        var shouldRun = AnimationEnabled
            && IsVisible
            && this.VisualRoot is not null
            && (Graph?.Nodes.Any(n => n.IsActive) ?? false);
        if (shouldRun)
        {
            if (!_animationTimer.IsEnabled)
                _animationTimer.Start();
        }
        else if (_animationTimer.IsEnabled)
        {
            _animationTimer.Stop();
        }
    }

    private void UpdateHitTargets(MeshLayout layout)
    {
        _hitTargets.Clear();
        foreach (var placed in layout.PlacedNodes.Values)
            _hitTargets.Add(new TopologyHitTarget(placed.Item.NodeId, placed.Item.Kind, placed.Bounds, placed.Center, placed.HitRadius));
    }

    private MeshLayout ComputeLayout(Size size, MeshTopologySnapshot snapshot)
    {
        var zoom = Math.Clamp(Zoom, MinZoom, MaxZoom);
        var origin = new Point(size.Width / 2 + PanOffset.X, size.Height / 2 + PanOffset.Y);
        Point Map(double nx, double ny) => new(
            origin.X + (nx - 0.5) * size.Width * zoom,
            origin.Y + (ny - 0.5) * size.Height * zoom);

        var zoneChannels = new Rect(Map(0.015, 0.04), Map(0.226, 0.86));
        var zoneAgents = new Rect(Map(0.282, 0.04), Map(0.562, 0.61));
        var zoneRooms = new Rect(Map(0.578, 0.04), Map(0.76, 0.61));
        var zoneBackends = new Rect(Map(0.282, 0.685), Map(0.76, 0.955));
        var zoneDiscovered = new Rect(Map(0.775, 0.04), Map(0.985, 0.88));
        var firewallX = Map(0.254, 0.5).X;
        var shieldCenter = new Point(firewallX, Map(0.254, 0.36).Y);

        var placed = new Dictionary<string, PlacedNode>(StringComparer.Ordinal);
        PlaceColumnNodes(snapshot.Nodes.Where(n => n.Category == MeshNodeCategory.Channels).ToList(), zoneChannels, 174, 42, placed);
        PlaceGridNodes(snapshot.Nodes.Where(n => n.Category == MeshNodeCategory.Agents).ToList(), zoneAgents, 126, 44, placed);
        PlaceColumnNodes(snapshot.Nodes.Where(n => n.Category == MeshNodeCategory.Rooms).ToList(), zoneRooms, 148, 46, placed);
        PlaceBackends(snapshot.Nodes.Where(n => n.Category == MeshNodeCategory.Backends).ToList(), zoneBackends, placed);
        PlaceColumnNodes(snapshot.Nodes.Where(n => n.Category == MeshNodeCategory.Discovered).ToList(), zoneDiscovered, 164, 52, placed);

        return new MeshLayout(size, zoneChannels, zoneAgents, zoneRooms, zoneBackends, zoneDiscovered, firewallX, shieldCenter, placed);
    }

    private static void PlaceColumnNodes(
        List<MeshNodeItem> items,
        Rect zone,
        double nodeWidth,
        double nodeHeight,
        Dictionary<string, PlacedNode> output)
    {
        if (items.Count == 0)
            return;
        var usableTop = zone.Top + 36;
        var usableHeight = Math.Max(40, zone.Height - 48);
        var step = items.Count == 1 ? 0 : usableHeight / Math.Max(1, items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var y = items.Count == 1 ? zone.Center.Y + 8 : usableTop + (i + 0.5) * step;
            var center = new Point(zone.Center.X, y);
            var clampedW = Math.Min(nodeWidth, Math.Max(92, zone.Width - 20));
            var bounds = new Rect(center.X - clampedW / 2, center.Y - nodeHeight / 2, clampedW, nodeHeight);
            output[items[i].NodeId] = new PlacedNode(items[i], center, bounds, 0);
        }
    }

    private static void PlaceGridNodes(
        List<MeshNodeItem> items,
        Rect zone,
        double nodeWidth,
        double nodeHeight,
        Dictionary<string, PlacedNode> output)
    {
        if (items.Count == 0)
            return;
        var columns = items.Count > 2 && zone.Width >= 200 ? 2 : 1;
        var rows = (int)Math.Ceiling(items.Count / (double)columns);
        var usableTop = zone.Top + 36;
        var usableHeight = Math.Max(40, zone.Height - 42);
        for (var i = 0; i < items.Count; i++)
        {
            var col = i % columns;
            var row = i / columns;
            var x = columns == 1 ? zone.Center.X : zone.Left + (col + 0.5) * (zone.Width / columns);
            var y = rows == 1 ? zone.Center.Y + 8 : usableTop + (row + 0.5) * (usableHeight / rows);
            var center = new Point(x, y);
            var clampedW = Math.Min(nodeWidth, Math.Max(90, zone.Width / columns - 12));
            var bounds = new Rect(center.X - clampedW / 2, center.Y - nodeHeight / 2, clampedW, nodeHeight);
            output[items[i].NodeId] = new PlacedNode(items[i], center, bounds, 0);
        }
    }

    private static void PlaceBackends(List<MeshNodeItem> items, Rect zone, Dictionary<string, PlacedNode> output)
    {
        if (items.Count == 0)
            return;
        var step = zone.Width / items.Count;
        var width = Math.Min(98.0, Math.Max(68.0, step - 4));
        const double height = 38.0;
        var bandCenterY = zone.Top + 30 + Math.Max(22.0, (zone.Height - 36) / 2.0);
        for (var i = 0; i < items.Count; i++)
        {
            var arcOffset = Math.Sin(Math.PI * (i + 0.5) / items.Count) * 4.0;
            var center = new Point(zone.Left + (i + 0.5) * step, bandCenterY + arcOffset);
            var bounds = new Rect(center.X - width / 2, center.Y - height / 2, width, height);
            output[items[i].NodeId] = new PlacedNode(items[i], center, bounds, 0);
        }
    }

    private static void DrawDomainBackdrop(DrawingContext context, TopologyPalette palette, MeshLayout layout)
    {
        const double step = 36.0;
        for (var x = step; x < layout.Size.Width; x += step)
            context.DrawLine(palette.GridAxisPen, new Point(x, 0), new Point(x, layout.Size.Height));

        DrawZoneCard(context, palette, layout.ZoneChannels, "外部通道 · ExternalAgent", palette.AmberSoftBrush, palette.AmberFirewallPen);
        DrawZoneCard(context, palette, layout.ZoneAgents, "持久智能体 · Agents", null, palette.GridRingPen);
        DrawZoneCard(context, palette, layout.ZoneRooms, "协作室 · Rooms", null, palette.GridRingPen);
        DrawZoneCard(context, palette, layout.ZoneBackends, "执行后端 · Backends", null, palette.GridRingPen);
        DrawZoneCard(context, palette, layout.ZoneDiscovered, "外部发现 · Discovery", null, palette.GridRingPen);
    }

    private static void DrawZoneCard(DrawingContext context, TopologyPalette palette, Rect zone, string title, IBrush? tint, IPen border)
    {
        var fill = tint ?? TopologyPalette.BrushWithAlpha(
            palette.IsDark ? Color.FromUInt32(0xFF141923) : Color.FromUInt32(0xFFFFFFFF),
            palette.IsDark ? (byte)86 : (byte)150);
        context.DrawRectangle(fill, border, zone, 12, 12);
        var label = TopologyDrawingPrimitives.CreateText(title, 10.5, palette.TextSecondary, bold: true, maxWidth: Math.Max(20, zone.Width - 24));
        context.DrawText(label, new Point(zone.Left + 12, zone.Top + 9));
    }

    private static void DrawSafetyGateFirewall(DrawingContext context, TopologyPalette palette, MeshLayout layout)
    {
        var top = new Point(layout.FirewallX, layout.ZoneChannels.Top);
        var bottom = new Point(layout.FirewallX, layout.ZoneChannels.Bottom);
        context.DrawLine(palette.AmberFirewallPen, top, bottom);

        var shieldPos = layout.ShieldCenter;
        context.DrawEllipse(palette.AmberSoftBrush, null, shieldPos, 24, 24);
        TopologyDrawingPrimitives.DrawShieldIcon(context, shieldPos, 26, palette.AmberSoftBrush, new ImmutablePen(palette.AmberBrush, 2.0));
        TopologyDrawingPrimitives.DrawCenteredText(context, "!", shieldPos, 12.5, palette.AmberBrush, bold: true);

        var tagWidth = 128.0;
        var tagLeft = Math.Min(shieldPos.X - tagWidth / 2, layout.ZoneBackends.Left - tagWidth - 10);
        var tagRect = new Rect(Math.Max(8, tagLeft), layout.ZoneChannels.Bottom + 6, tagWidth, 20);
        context.DrawRectangle(palette.SurfaceFill, null, tagRect, 10, 10);
        TopologyDrawingPrimitives.DrawPill(context, tagRect, palette.AmberSoftBrush, new ImmutablePen(palette.AmberBrush, 1.1), "SafetyGate 不可绕过", 9.5, palette.AmberBrush, bold: true);
    }

    private void DrawEdges(DrawingContext context, TopologyPalette palette, MeshTopologySnapshot snapshot, MeshLayout layout)
    {
        var focusNode = _hoveredNodeId ?? SelectedNodeId;
        var safeBounds = new Rect(layout.FirewallX + 10, layout.ZoneAgents.Top + 26, Math.Max(40, layout.Size.Width - layout.FirewallX - 20), Math.Max(40, layout.Size.Height - layout.ZoneAgents.Top - 34));
        List<Rect> headerObstacles =
        [
            ZoneHeaderRect(layout.ZoneChannels),
            ZoneHeaderRect(layout.ZoneAgents),
            ZoneHeaderRect(layout.ZoneRooms),
            ZoneHeaderRect(layout.ZoneBackends),
            ZoneHeaderRect(layout.ZoneDiscovered),
        ];

        foreach (var edge in snapshot.Edges)
        {
            if (!layout.PlacedNodes.TryGetValue(edge.SourceId, out var source) || !layout.PlacedNodes.TryGetValue(edge.TargetId, out var target))
                continue;
            if (!IsEdgeVisible(source.Item, target.Item))
                continue;

            var nodeObstacles = CollectNodeObstacles(layout, edge.SourceId, edge.TargetId);
            var isHighlighted = focusNode is not null
                && (string.Equals(edge.SourceId, focusNode, StringComparison.Ordinal)
                    || string.Equals(edge.TargetId, focusNode, StringComparison.Ordinal));

            if (edge.IsExternalTainted)
                DrawTaintedFirewallRoute(context, palette, layout, source, target, nodeObstacles, headerObstacles, safeBounds, isHighlighted, edge.IsActive);
            else
                DrawStandardRoute(context, palette, source, target, edge, nodeObstacles, headerObstacles, safeBounds, isHighlighted);
        }
    }

    private void DrawTaintedFirewallRoute(
        DrawingContext context,
        TopologyPalette palette,
        MeshLayout layout,
        PlacedNode source,
        PlacedNode target,
        IReadOnlyList<Rect> nodeObstacles,
        IReadOnlyList<Rect> headerObstacles,
        Rect safeBounds,
        bool highlighted,
        bool active)
    {
        var pen = highlighted
            ? new ImmutablePen(palette.AmberBrush, 2.4, lineCap: PenLineCap.Round)
            : palette.AmberFirewallPen;
        var p0In = FaceAnchor(source.Bounds, 0.99, 0.5);
        var gate = layout.ShieldCenter;
        var (c1In, c2In) = TopologyDrawingPrimitives.ComputeArcControls(p0In, gate, -10);
        TopologyDrawingPrimitives.DrawCubicBezier(context, pen, p0In, c1In, c2In, gate);

        var gateBox = new Rect(gate.X - 10, gate.Y - 10, 20, 20);
        var shieldSafeTop = layout.ZoneAgents.Top + 26;
        var shieldSafeBounds = new Rect(
            gate.X - 4,
            shieldSafeTop,
            Math.Max(40, safeBounds.Right - gate.X + 4),
            Math.Max(40, safeBounds.Bottom - shieldSafeTop));
        var sign = target.Center.Y < gate.Y ? -1.0 : 1.0;
        var (p0Out, c1Out, c2Out, p3Out) = FindClearRoute(gateBox, target.Bounds, sign, nodeObstacles, headerObstacles, shieldSafeBounds, fixedStart: gate);
        TopologyDrawingPrimitives.DrawCubicBezier(context, pen, p0Out, c1Out, c2Out, p3Out);

        if (active)
        {
            var pt = _phase < 0.5
                ? TopologyDrawingPrimitives.EvaluateCubicBezier(p0In, c1In, c2In, gate, _phase * 2.0)
                : TopologyDrawingPrimitives.EvaluateCubicBezier(p0Out, c1Out, c2Out, p3Out, (_phase - 0.5) * 2.0);
            context.DrawEllipse(palette.AmberBrush, null, pt, 3.0, 3.0);
        }
    }

    private void DrawStandardRoute(
        DrawingContext context,
        TopologyPalette palette,
        PlacedNode source,
        PlacedNode target,
        MeshEdgeItem edge,
        IReadOnlyList<Rect> nodeObstacles,
        IReadOnlyList<Rect> headerObstacles,
        Rect safeBounds,
        bool highlighted)
    {
        var preferredSign = edge.Kind is "room" or "discovery" ? -1.0 : 1.0;
        var (p0, c1, c2, p3) = FindClearRoute(source.Bounds, target.Bounds, preferredSign, nodeObstacles, headerObstacles, safeBounds);
        var pen = highlighted
            ? palette.ServiceAlpnHighlightPen
            : (edge.IsActive ? palette.ServiceAlpnPen : palette.MutedLinkPen);
        TopologyDrawingPrimitives.DrawCubicBezier(context, pen, p0, c1, c2, p3);
        if (edge.IsActive)
        {
            var pt = TopologyDrawingPrimitives.EvaluateCubicBezier(p0, c1, c2, p3, _phase);
            context.DrawEllipse(palette.CyanBrush, null, pt, 2.6, 2.6);
        }
    }

    private static List<Rect> CollectNodeObstacles(MeshLayout layout, string sourceId, string targetId)
    {
        List<Rect> result = [];
        foreach (var placed in layout.PlacedNodes.Values)
        {
            if (string.Equals(placed.Item.NodeId, sourceId, StringComparison.Ordinal)
                || string.Equals(placed.Item.NodeId, targetId, StringComparison.Ordinal))
                continue;
            result.Add(placed.Bounds.Inflate(3.5));
        }
        return result;
    }

    private static Rect ZoneHeaderRect(Rect zone)
        => new(zone.Left + 8, zone.Top + 4, Math.Max(20, zone.Width - 16), 24);

    private static Point FaceAnchor(Rect rect, double fx, double fy)
        => new(rect.Left + rect.Width * fx, rect.Top + rect.Height * fy);

    private static (Point P0, Point C1, Point C2, Point P3) FindClearRoute(
        Rect sourceBounds,
        Rect targetBounds,
        double preferredSign,
        IReadOnlyList<Rect> nodeObstacles,
        IReadOnlyList<Rect> headerObstacles,
        Rect safeBounds,
        Point? fixedStart = null)
    {
        var candidates = BuildCandidateRoutes(sourceBounds, targetBounds, preferredSign, fixedStart);
        var best = candidates[0];
        var bestScore = double.MaxValue;
        foreach (var candidate in candidates)
        {
            var score = EvaluateRoutePenalty(candidate.P0, candidate.C1, candidate.C2, candidate.P3, candidate.CurveCost, nodeObstacles, headerObstacles, safeBounds);
            if (score < bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return (best.P0, best.C1, best.C2, best.P3);
    }

    private static List<(Point P0, Point C1, Point C2, Point P3, double CurveCost)> BuildCandidateRoutes(
        Rect sourceBounds,
        Rect targetBounds,
        double preferredSign,
        Point? fixedStart)
    {
        var (p0, p3) = ResolvePrimaryAnchors(sourceBounds, targetBounds, fixedStart);
        List<(Point P0, Point C1, Point C2, Point P3, double CurveCost)> candidates = [];

        double[] magnitudes = fixedStart is null ? [14.0, 38.0, 68.0, 96.0] : [12.0, 28.0, 48.0];
        double[] signs = [preferredSign, -preferredSign];
        foreach (var mag in magnitudes)
        {
            foreach (var sign in signs)
            {
                var (c1, c2) = TopologyDrawingPrimitives.ComputeArcControls(p0, p3, sign * mag);
                candidates.Add((p0, c1, c2, p3, mag * 0.25));
            }
        }

        var c1Horiz = new Point(p0.X + (p3.X - p0.X) * 0.72, p0.Y);
        var c2Horiz = new Point(p3.X, p0.Y + (p3.Y - p0.Y) * 0.32);
        candidates.Add((p0, c1Horiz, c2Horiz, p3, 24.0));

        if (fixedStart is { } fs)
        {
            var corridorEntry = FaceAnchor(targetBounds, 0.01, 0.5);
            candidates.Add((fs, new Point(fs.X + (corridorEntry.X - fs.X) * 0.5, fs.Y), new Point(fs.X + (corridorEntry.X - fs.X) * 0.76, fs.Y), corridorEntry, 18.0));
            var edgeFy = fs.Y <= targetBounds.Center.Y ? 0.01 : 0.99;
            var edgeTarget = FaceAnchor(targetBounds, 0.5, edgeFy);
            candidates.Add((fs, new Point(fs.X + (edgeTarget.X - fs.X) * 0.55, fs.Y), new Point(edgeTarget.X - 18, fs.Y + (edgeTarget.Y - fs.Y) * 0.35), edgeTarget, 22.0));
            return candidates;
        }

        AddCorridorArches(sourceBounds, targetBounds, candidates);
        return candidates;
    }

    private static (Point P0, Point P3) ResolvePrimaryAnchors(Rect sourceBounds, Rect targetBounds, Point? fixedStart)
    {
        var dx = targetBounds.Center.X - sourceBounds.Center.X;
        var dy = targetBounds.Center.Y - sourceBounds.Center.Y;
        if (fixedStart is { } start)
        {
            var end = Math.Abs(dx) >= Math.Abs(dy) * 0.85
                ? (dx >= 0 ? FaceAnchor(targetBounds, 0.01, 0.5) : FaceAnchor(targetBounds, 0.99, 0.5))
                : (dy >= 0 ? FaceAnchor(targetBounds, 0.5, 0.01) : FaceAnchor(targetBounds, 0.5, 0.99));
            return (start, end);
        }

        if (Math.Abs(dx) >= Math.Abs(dy) * 1.15)
        {
            return dx >= 0
                ? (FaceAnchor(sourceBounds, 0.99, 0.5), FaceAnchor(targetBounds, 0.01, 0.5))
                : (FaceAnchor(sourceBounds, 0.01, 0.5), FaceAnchor(targetBounds, 0.99, 0.5));
        }

        return dy >= 0
            ? (FaceAnchor(sourceBounds, 0.5, 0.99), FaceAnchor(targetBounds, 0.5, 0.01))
            : (FaceAnchor(sourceBounds, 0.5, 0.01), FaceAnchor(targetBounds, 0.5, 0.99));
    }

    private static void AddCorridorArches(
        Rect sourceBounds,
        Rect targetBounds,
        List<(Point P0, Point C1, Point C2, Point P3, double CurveCost)> candidates)
    {
        var topA = FaceAnchor(sourceBounds, 0.5, 0.01);
        var topB = FaceAnchor(targetBounds, 0.5, 0.01);
        var botA = FaceAnchor(sourceBounds, 0.5, 0.99);
        var botB = FaceAnchor(targetBounds, 0.5, 0.99);

        foreach (var lift in new[] { 26.0, 42.0, 62.0 })
        {
            var apexY = Math.Min(topA.Y, topB.Y) - lift;
            candidates.Add((topA, new Point(topA.X + (topB.X - topA.X) * 0.25, apexY), new Point(topA.X + (topB.X - topA.X) * 0.75, apexY), topB, lift * 0.3));
            var floorY = Math.Max(botA.Y, botB.Y) + lift;
            candidates.Add((botA, new Point(botA.X + (botB.X - botA.X) * 0.25, floorY), new Point(botA.X + (botB.X - botA.X) * 0.75, floorY), botB, lift * 0.3));
        }

        var vertEndFy = sourceBounds.Center.Y <= targetBounds.Center.Y ? 0.01 : 0.99;
        var vertTarget = FaceAnchor(targetBounds, 0.5, vertEndFy);
        foreach (var sideOffset in new[] { 44.0, 72.0 })
        {
            var leftStart = FaceAnchor(sourceBounds, 0.01, 0.5);
            var leftX = Math.Min(leftStart.X, vertTarget.X) - sideOffset;
            candidates.Add((leftStart, new Point(leftX, leftStart.Y + (vertTarget.Y - leftStart.Y) * 0.25), new Point(leftX, leftStart.Y + (vertTarget.Y - leftStart.Y) * 0.75), vertTarget, sideOffset * 0.3));

            var rightStart = FaceAnchor(sourceBounds, 0.99, 0.5);
            var rightX = Math.Max(rightStart.X, vertTarget.X) + sideOffset;
            candidates.Add((rightStart, new Point(rightX, rightStart.Y + (vertTarget.Y - rightStart.Y) * 0.25), new Point(rightX, rightStart.Y + (vertTarget.Y - rightStart.Y) * 0.75), vertTarget, sideOffset * 0.3));
        }
    }

    private static double EvaluateRoutePenalty(
        Point p0,
        Point c1,
        Point c2,
        Point p3,
        double curveCost,
        IReadOnlyList<Rect> nodeObstacles,
        IReadOnlyList<Rect> headerObstacles,
        Rect safeBounds)
    {
        const int sampleCount = 16;
        var penalty = curveCost;
        for (var i = 1; i <= sampleCount; i++)
        {
            var t = i / (double)(sampleCount + 1);
            var pt = TopologyDrawingPrimitives.EvaluateCubicBezier(p0, c1, c2, p3, t);
            if (!safeBounds.Contains(pt))
                penalty += 2500.0;
            foreach (var obs in nodeObstacles)
            {
                if (obs.Contains(pt))
                    penalty += 1200.0;
            }
            foreach (var hdr in headerObstacles)
            {
                if (hdr.Contains(pt))
                    penalty += 280.0;
            }
        }
        return penalty;
    }

    private void DrawNodes(DrawingContext context, TopologyPalette palette, MeshLayout layout)
    {
        foreach (var placed in layout.PlacedNodes.Values)
        {
            var node = placed.Item;
            var dimmed = CategoryFilter != MeshNodeCategory.All && node.Category != CategoryFilter;
            var isSelected = string.Equals(SelectedNodeId, node.NodeId, StringComparison.Ordinal);
            var isHovered = string.Equals(_hoveredNodeId, node.NodeId, StringComparison.Ordinal);

            if (node.Category == MeshNodeCategory.Agents && node.IsActive && !dimmed)
                DrawWakePulse(context, palette, placed.Bounds);

            var border = isSelected
                ? palette.SelectedBorderPen
                : (isHovered ? palette.HoveredBorderPen
                    : (node.IsExternalTainted ? palette.AmberFirewallPen : palette.NodeBorderPen));
            var fill = isSelected ? palette.SurfaceElevatedFill : palette.SurfaceFill;
            context.DrawRectangle(fill, border, placed.Bounds, 10, 10);

            if (node.Category == MeshNodeCategory.Discovered)
                DrawDiscoveredNode(context, palette, placed, dimmed);
            else if (node.Category == MeshNodeCategory.Channels)
                DrawChannelNode(context, palette, placed);
            else
                DrawStandardNode(context, palette, placed, dimmed);
        }
    }

    private void DrawWakePulse(DrawingContext context, TopologyPalette palette, Rect bounds)
    {
        var expand = 3.0 + _phase * 7.0;
        var alpha = (byte)Math.Clamp((int)((1.0 - _phase) * 110), 0, 110);
        var ringBrush = TopologyPalette.BrushWithAlpha(Color.FromUInt32(0xFF3FB950), alpha);
        context.DrawRectangle(null, new ImmutablePen(ringBrush, 1.5), bounds.Inflate(expand), 12, 12);
    }

    private static void DrawStandardNode(DrawingContext context, TopologyPalette palette, PlacedNode placed, bool dimmed)
    {
        var node = placed.Item;
        var rect = placed.Bounds;
        var textMain = dimmed ? palette.TextTertiary : palette.TextPrimary;
        var textSub = dimmed ? palette.TextTertiary : palette.TextSecondary;
        var dotBrush = node.IsError ? palette.ErrorBrush : (node.IsActive ? palette.SuccessBrush : palette.TextTertiary);

        var compact = rect.Width < 96;
        context.DrawEllipse(dotBrush, null, new Point(rect.Left + (compact ? 8 : 9), rect.Top + 14), 3.4, 3.4);
        context.DrawText(TopologyDrawingPrimitives.CreateText(node.Title, compact ? 9.4 : 10.0, textMain, bold: true, maxWidth: Math.Max(20, rect.Width - (compact ? 16 : 20))), new Point(rect.Left + (compact ? 14 : 16), rect.Top + 6));

        if (rect.Width >= 112 && !string.IsNullOrEmpty(node.Badge))
        {
            var badgeText = node.Badge.Length > 10 ? node.Badge[..10] : node.Badge;
            var pillWidth = Math.Min(60.0, rect.Width * 0.48);
            var pill = new Rect(rect.Right - pillWidth - 6, rect.Bottom - 19, pillWidth, 14);
            var pillFill = node.IsActive ? palette.SuccessSoftBrush : palette.CobaltSoftBrush;
            var pillFg = node.IsActive ? palette.SuccessBrush : palette.TextSecondary;
            TopologyDrawingPrimitives.DrawPill(context, pill, pillFill, null, badgeText, 7.8, pillFg, mono: true);
            var subMaxWidth = Math.Max(20, rect.Width - pillWidth - 20);
            context.DrawText(TopologyDrawingPrimitives.CreateText(node.Subtitle, 8.8, textSub, maxWidth: subMaxWidth), new Point(rect.Left + 9, rect.Bottom - 17));
        }
        else
        {
            var sub = !string.IsNullOrEmpty(node.Badge) ? node.Badge : node.Subtitle;
            context.DrawText(TopologyDrawingPrimitives.CreateText(sub, 8.6, textSub, maxWidth: Math.Max(20, rect.Width - 16)), new Point(rect.Left + 10, rect.Bottom - 16));
        }
    }

    private static void DrawChannelNode(DrawingContext context, TopologyPalette palette, PlacedNode placed)
    {
        var node = placed.Item;
        var rect = placed.Bounds;
        TopologyDrawingPrimitives.DrawShieldIcon(context, new Point(rect.Left + 15, rect.Top + 15), 14, palette.AmberSoftBrush, new ImmutablePen(palette.AmberBrush, 1.4));
        context.DrawText(TopologyDrawingPrimitives.CreateText(node.Title, 10.2, palette.TextPrimary, bold: true, maxWidth: Math.Max(20, rect.Width - 36)), new Point(rect.Left + 27, rect.Top + 7));
        context.DrawText(TopologyDrawingPrimitives.CreateText("ExternalAgent · 隔离", 8.8, palette.AmberBrush, bold: true, maxWidth: Math.Max(20, rect.Width - 20)), new Point(rect.Left + 10, rect.Bottom - 17));
    }

    private static void DrawDiscoveredNode(DrawingContext context, TopologyPalette palette, PlacedNode placed, bool dimmed)
    {
        var node = placed.Item;
        var rect = placed.Bounds;
        var ringCenter = new Point(rect.Left + 22, rect.Center.Y);
        const double ringRadius = 12.0;

        for (var seg = 0; seg < node.TrustTotalCount; seg++)
        {
            var startDeg = -90.0 + seg * (360.0 / node.TrustTotalCount) + 4;
            var sweepDeg = (360.0 / node.TrustTotalCount) - 8;
            var granted = seg < node.TrustGrantedCount;
            var segBrush = node.IsError
                ? palette.ErrorBrush
                : (granted ? (node.IsActive ? palette.SuccessBrush : palette.AmberBrush) : palette.TextTertiary);
            TopologyDrawingPrimitives.DrawArcSegment(context, new ImmutablePen(segBrush, 2.8, lineCap: PenLineCap.Round), ringCenter, ringRadius, startDeg, sweepDeg);
        }

        TopologyDrawingPrimitives.DrawCenteredText(context, $"{node.TrustGrantedCount}/{node.TrustTotalCount}", ringCenter, 8.5, palette.TextPrimary, mono: true, bold: true);
        var textColor = dimmed ? palette.TextTertiary : palette.TextPrimary;
        var textMaxWidth = Math.Max(20, rect.Width - 48);
        context.DrawText(TopologyDrawingPrimitives.CreateText(node.Title, 11.0, textColor, bold: true, maxWidth: textMaxWidth), new Point(rect.Left + 41, rect.Top + 8));
        context.DrawText(TopologyDrawingPrimitives.CreateText(node.Badge, 9.2, node.IsActive ? palette.SuccessBrush : palette.AmberBrush, mono: true, bold: true, maxWidth: textMaxWidth), new Point(rect.Left + 41, rect.Bottom - 20));
    }

    private void DrawHud(DrawingContext context, TopologyPalette palette, Size size, MeshLayout layout)
    {
        var zoomRect = new Rect(size.Width - 76, size.Height - 36, 62, 24);
        TopologyDrawingPrimitives.DrawPill(context, zoomRect, palette.GlassPanelFill, palette.NodeBorderPen, $"{(int)Math.Round(Zoom * 100)}%", 10.0, palette.TextSecondary, mono: true);

        if (_hoveredNodeId is { } hoveredId && layout.PlacedNodes.TryGetValue(hoveredId, out var hovered))
        {
            var hudRect = new Rect(
                Math.Clamp(hovered.Center.X - 110, 14, Math.Max(14, size.Width - 244)),
                Math.Max(10, hovered.Bounds.Top - 48),
                230,
                40);
            context.DrawRectangle(palette.GlassPanelFill, palette.HoveredBorderPen, hudRect, 8, 8);
            context.DrawText(TopologyDrawingPrimitives.CreateText($"{hovered.Item.Title} · {hovered.Item.Badge}", 10.5, palette.TextPrimary, bold: true), new Point(hudRect.Left + 10, hudRect.Top + 6));
            context.DrawText(TopologyDrawingPrimitives.CreateText(hovered.Item.Subtitle, 9.5, hovered.Item.IsExternalTainted ? palette.AmberBrush : palette.CyanBrush), new Point(hudRect.Left + 10, hudRect.Top + 21));
        }
    }

    private bool IsEdgeVisible(MeshNodeItem source, MeshNodeItem target)
        => CategoryFilter == MeshNodeCategory.All
           || source.Category == CategoryFilter
           || target.Category == CategoryFilter;

    private sealed record PlacedNode(MeshNodeItem Item, Point Center, Rect Bounds, double HitRadius);

    private sealed record MeshLayout(
        Size Size,
        Rect ZoneChannels,
        Rect ZoneAgents,
        Rect ZoneRooms,
        Rect ZoneBackends,
        Rect ZoneDiscovered,
        double FirewallX,
        Point ShieldCenter,
        Dictionary<string, PlacedNode> PlacedNodes);
}
