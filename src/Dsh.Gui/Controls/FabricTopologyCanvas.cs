using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Dsh.Gui.ViewModels;

namespace Dsh.Gui.Controls;

/** Orbital radar topology canvas rendering Host hub, Space arcs, Peers, and dual ALPN links. */
public sealed class FabricTopologyCanvas : Control
{
    private const double MinZoom = 0.55;
    private const double MaxZoom = 2.40;
    private const double ZoomStep = 0.12;
    private const double ClickDragTolerance = 6.0;
    private const double AnimationFrameMs = 40.0;
    private const double AnimationPhaseStep = 0.014;
    private const double HubRadius = 38.0;
    private const double PeerNodeWidth = 172.0;
    private const double PeerNodeHeight = 56.0;
    private const double SpacePillWidth = 116.0;
    private const double SpacePillHeight = 24.0;
    private const double FallbackWidth = 860.0;
    private const double FallbackHeight = 520.0;

    private static readonly uint[] SpaceColorHexes =
    [
        0xFF4D6BFE,
        0xFF22D3EE,
        0xFF3FB950,
        0xFFA78BFA,
        0xFFD29922,
    ];

    public static readonly StyledProperty<FabricTopologySnapshot?> GraphProperty =
        AvaloniaProperty.Register<FabricTopologyCanvas, FabricTopologySnapshot?>(nameof(Graph));

    public static readonly StyledProperty<string?> SelectedNodeIdProperty =
        AvaloniaProperty.Register<FabricTopologyCanvas, string?>(
            nameof(SelectedNodeId),
            defaultValue: "hub",
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<FabricTopologyCanvas, double>(
            nameof(Zoom),
            defaultValue: 1.0,
            defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public static readonly StyledProperty<Point> PanOffsetProperty =
        AvaloniaProperty.Register<FabricTopologyCanvas, Point>(nameof(PanOffset));

    public static readonly StyledProperty<bool> AnimationEnabledProperty =
        AvaloniaProperty.Register<FabricTopologyCanvas, bool>(nameof(AnimationEnabled), defaultValue: true);

    private readonly List<TopologyHitTarget> _hitTargets = [];
    private readonly DispatcherTimer _animationTimer;
    private double _phase;
    private string? _hoveredNodeId;
    private bool _isPanning;
    private bool _dragMoved;
    private Point _pressPoint;
    private Point _panAtPress;

    static FabricTopologyCanvas()
    {
        AffectsRender<FabricTopologyCanvas>(GraphProperty, SelectedNodeIdProperty, ZoomProperty, PanOffsetProperty, AnimationEnabledProperty);
    }

    public FabricTopologyCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        _animationTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(AnimationFrameMs), DispatcherPriority.Render, OnAnimationTick);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public FabricTopologySnapshot? Graph
    {
        get => GetValue(GraphProperty);
        set => SetValue(GraphProperty, value);
    }

    public string? SelectedNodeId
    {
        get => GetValue(SelectedNodeIdProperty);
        set => SetValue(SelectedNodeIdProperty, value);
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

        var snapshot = Graph ?? FabricSnapshotProjector.Empty;
        var layout = ComputeLayout(size, snapshot);
        UpdateHitTargets(layout);

        DrawPolarCoordinateSystem(context, palette, layout);
        DrawSpaceOrbitArcs(context, palette, layout, snapshot);
        DrawLinks(context, palette, layout, snapshot);
        DrawHubNode(context, palette, layout, snapshot);
        DrawSpaceBadges(context, palette, layout);
        DrawPeerNodes(context, palette, layout);
        DrawOverlayHud(context, palette, size, snapshot, layout);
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
            && (Graph?.Online ?? false);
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

    private void UpdateHitTargets(FabricLayout layout)
    {
        _hitTargets.Clear();
        _hitTargets.Add(new TopologyHitTarget(
            "hub",
            "hub",
            new Rect(layout.HubCenter.X - HubRadius, layout.HubCenter.Y - HubRadius, HubRadius * 2, HubRadius * 2),
            layout.HubCenter,
            HubRadius + 6));

        foreach (var space in layout.Spaces)
            _hitTargets.Add(new TopologyHitTarget($"space:{space.Node.SpaceId}", "space", space.BadgeBounds, space.BadgeBounds.Center, 0));

        foreach (var peer in layout.Peers)
            _hitTargets.Add(new TopologyHitTarget($"peer:{peer.Node.EndpointId}", "peer", peer.Bounds, peer.Center, 0));
    }

    private FabricLayout ComputeLayout(Size size, FabricTopologySnapshot snapshot)
    {
        var zoom = Math.Clamp(Zoom, MinZoom, MaxZoom);
        var center = new Point(size.Width / 2 + PanOffset.X, size.Height / 2 + PanOffset.Y);
        var baseRadius = Math.Min(size.Width, size.Height) * 0.42 * zoom;
        var innerOrbit = Math.Max(96.0 * zoom, baseRadius * 0.44);
        var outerOrbit = Math.Max(184.0 * zoom, baseRadius * 0.88);
        var spacePlacements = LayoutSpaces(snapshot, center, innerOrbit);
        var peerPlacements = LayoutPeers(snapshot, spacePlacements, center, outerOrbit);
        return new FabricLayout(center, innerOrbit, outerOrbit, baseRadius, spacePlacements, peerPlacements);
    }

    private static List<SpacePlacement> LayoutSpaces(FabricTopologySnapshot snapshot, Point center, double innerOrbit)
    {
        var placements = new List<SpacePlacement>();
        var count = snapshot.Spaces.Count;
        if (count == 0)
            return placements;

        var stepDeg = 360.0 / count;
        var spanDeg = count == 1 ? 300.0 : Math.Max(26.0, stepDeg - 18.0);
        for (var i = 0; i < count; i++)
        {
            var startDeg = -90.0 + i * stepDeg - spanDeg / 2.0;
            var midDeg = startDeg + spanDeg / 2.0;
            var midRad = TopologyDrawingPrimitives.DegreesToRadians(midDeg);
            var badgeCenter = new Point(center.X + Math.Cos(midRad) * innerOrbit, center.Y + Math.Sin(midRad) * innerOrbit);
            var badgeBounds = new Rect(badgeCenter.X - SpacePillWidth / 2, badgeCenter.Y - SpacePillHeight / 2, SpacePillWidth, SpacePillHeight);
            var colorHex = SpaceColorHexes[i % SpaceColorHexes.Length];
            placements.Add(new SpacePlacement(snapshot.Spaces[i], startDeg, spanDeg, midDeg, badgeBounds, colorHex));
        }
        return placements;
    }

    private static List<PeerPlacement> LayoutPeers(
        FabricTopologySnapshot snapshot,
        List<SpacePlacement> spaces,
        Point center,
        double outerOrbit)
    {
        var placements = new List<PeerPlacement>();
        if (snapshot.Peers.Count == 0)
            return placements;

        var spaceMap = spaces.ToDictionary(s => s.Node.SpaceId, StringComparer.Ordinal);
        var grouped = snapshot.Peers.GroupBy(p => p.PrimarySpaceId, StringComparer.Ordinal).ToList();
        var fallbackIndex = 0;

        foreach (var group in grouped)
        {
            var items = group.ToList();
            if (!string.IsNullOrEmpty(group.Key) && spaceMap.TryGetValue(group.Key, out var space))
            {
                var sectorSpan = Math.Max(36.0, space.SweepDeg * 0.86);
                for (var i = 0; i < items.Count; i++)
                {
                    var offset = items.Count == 1 ? 0.0 : ((double)i / (items.Count - 1) - 0.5) * sectorSpan;
                    var angleDeg = space.MidDeg + offset;
                    var radiusOffset = items.Count > 3 && i % 2 == 1 ? outerOrbit * 1.12 : outerOrbit;
                    placements.Add(CreatePeerPlacement(items[i], center, radiusOffset, angleDeg, space.ColorHex));
                }
            }
            else
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var angleDeg = -90.0 + (fallbackIndex * (360.0 / Math.Max(1, snapshot.Peers.Count)));
                    fallbackIndex++;
                    placements.Add(CreatePeerPlacement(items[i], center, outerOrbit, angleDeg, SpaceColorHexes[0]));
                }
            }
        }
        return placements;
    }

    private static PeerPlacement CreatePeerPlacement(FabricPeerNode peer, Point center, double radius, double angleDeg, uint accentHex)
    {
        var rad = TopologyDrawingPrimitives.DegreesToRadians(angleDeg);
        var pos = new Point(center.X + Math.Cos(rad) * radius, center.Y + Math.Sin(rad) * radius);
        var bounds = new Rect(pos.X - PeerNodeWidth / 2, pos.Y - PeerNodeHeight / 2, PeerNodeWidth, PeerNodeHeight);
        return new PeerPlacement(peer, pos, bounds, angleDeg, accentHex);
    }

    private static void DrawPolarCoordinateSystem(DrawingContext context, TopologyPalette palette, FabricLayout layout)
    {
        context.DrawEllipse(palette.BackdropInnerGlow, null, layout.HubCenter, layout.OuterOrbit * 1.18, layout.OuterOrbit * 1.18);
        var rings = new[] { layout.InnerOrbit * 0.58, layout.InnerOrbit, layout.OuterOrbit, layout.OuterOrbit * 1.18 };
        foreach (var radius in rings)
            context.DrawEllipse(null, palette.GridRingPen, layout.HubCenter, radius, radius);

        for (var deg = 0; deg < 360; deg += 45)
        {
            var rad = TopologyDrawingPrimitives.DegreesToRadians(deg);
            var inner = new Point(layout.HubCenter.X + Math.Cos(rad) * (HubRadius + 10), layout.HubCenter.Y + Math.Sin(rad) * (HubRadius + 10));
            var outer = new Point(layout.HubCenter.X + Math.Cos(rad) * (layout.OuterOrbit * 1.18), layout.HubCenter.Y + Math.Sin(rad) * (layout.OuterOrbit * 1.18));
            context.DrawLine(palette.GridAxisPen, inner, outer);
            if (deg % 90 == 0)
            {
                var labelPos = new Point(layout.HubCenter.X + Math.Cos(rad) * (layout.OuterOrbit * 1.18 + 14), layout.HubCenter.Y + Math.Sin(rad) * (layout.OuterOrbit * 1.18 + 14));
                TopologyDrawingPrimitives.DrawCenteredText(context, $"{deg:000}°", labelPos, 9.5, palette.TextTertiary, mono: true);
            }
        }
    }

    private void DrawSpaceOrbitArcs(DrawingContext context, TopologyPalette palette, FabricLayout layout, FabricTopologySnapshot snapshot)
    {
        foreach (var space in layout.Spaces)
        {
            var spaceColor = Color.FromUInt32(space.ColorHex);
            var isSelected = SelectedMatches(space.Node.SpaceId);
            var arcBrush = TopologyPalette.BrushWithAlpha(spaceColor, isSelected ? (byte)220 : (byte)115);
            var arcPen = new ImmutablePen(arcBrush, isSelected ? 4.5 : 3.0, lineCap: PenLineCap.Round);
            TopologyDrawingPrimitives.DrawArcSegment(context, arcPen, layout.HubCenter, layout.InnerOrbit, space.StartDeg, space.SweepDeg);
        }

        bool SelectedMatches(string spaceId)
            => string.Equals(SelectedNodeId, $"space:{spaceId}", StringComparison.Ordinal)
               || string.Equals(_hoveredNodeId, $"space:{spaceId}", StringComparison.Ordinal);
    }

    private void DrawLinks(DrawingContext context, TopologyPalette palette, FabricLayout layout, FabricTopologySnapshot snapshot)
    {
        foreach (var peer in layout.Peers)
        {
            var peerId = $"peer:{peer.Node.EndpointId}";
            var isHighlighted = string.Equals(SelectedNodeId, peerId, StringComparison.Ordinal)
                || string.Equals(_hoveredNodeId, peerId, StringComparison.Ordinal);
            var start = layout.HubCenter;
            var end = peer.Center;
            var distance = Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2));
            var curvature = Math.Clamp(distance * 0.14, 18.0, 52.0);

            var (c1Ctrl, c2Ctrl) = TopologyDrawingPrimitives.ComputeArcControls(start, end, -curvature);
            var controlPen = peer.Node.ControlSynced || snapshot.Online
                ? (isHighlighted ? new ImmutablePen(palette.AmberBrush, 2.0, new ImmutableDashStyle([6.0, 4.0], -_phase * 20), PenLineCap.Round) : palette.ControlAlpnPen)
                : palette.MutedLinkPen;
            TopologyDrawingPrimitives.DrawCubicBezier(context, controlPen, start, c1Ctrl, c2Ctrl, end);

            var (c1Svc, c2Svc) = TopologyDrawingPrimitives.ComputeArcControls(start, end, curvature);
            var servicePen = peer.Node.Connected
                ? (isHighlighted ? palette.ServiceAlpnHighlightPen : palette.ServiceAlpnPen)
                : palette.MutedLinkPen;
            TopologyDrawingPrimitives.DrawCubicBezier(context, servicePen, start, c1Svc, c2Svc, end);

            if (peer.Node.Connected || peer.Node.ServiceStreamActive)
            {
                var p1 = TopologyDrawingPrimitives.EvaluateCubicBezier(start, c1Svc, c2Svc, end, _phase);
                var p2 = TopologyDrawingPrimitives.EvaluateCubicBezier(start, c1Svc, c2Svc, end, (_phase + 0.5) % 1.0);
                context.DrawEllipse(palette.CyanSoftBrush, null, p1, 6.5, 6.5);
                context.DrawEllipse(palette.CyanBrush, null, p1, 3.0, 3.0);
                context.DrawEllipse(palette.CyanBrush, null, p2, 2.5, 2.5);
            }

            if (peer.Node.ControlSynced)
            {
                var syncPoint = TopologyDrawingPrimitives.EvaluateCubicBezier(start, c1Ctrl, c2Ctrl, end, (1.0 - _phase + 0.3) % 1.0);
                context.DrawEllipse(palette.AmberBrush, null, syncPoint, 2.4, 2.4);
            }
        }
    }

    private void DrawHubNode(DrawingContext context, TopologyPalette palette, FabricLayout layout, FabricTopologySnapshot snapshot)
    {
        var isSelected = string.Equals(SelectedNodeId, "hub", StringComparison.Ordinal);
        var isHovered = string.Equals(_hoveredNodeId, "hub", StringComparison.Ordinal);
        var center = layout.HubCenter;

        if (snapshot.Online)
        {
            var pulseRadius = HubRadius + 8 + (_phase * 18.0);
            var alpha = (byte)Math.Clamp((int)((1.0 - _phase) * 95), 0, 95);
            var pulseBrush = TopologyPalette.BrushWithAlpha(Color.FromUInt32(0xFF4D6BFE), alpha);
            context.DrawEllipse(null, new ImmutablePen(pulseBrush, 1.5), center, pulseRadius, pulseRadius);
        }

        context.DrawEllipse(palette.CobaltSoftBrush, null, center, HubRadius + 10, HubRadius + 10);
        var borderPen = isSelected ? palette.SelectedBorderPen : (isHovered ? palette.HoveredBorderPen : new ImmutablePen(palette.CobaltBrush, 2.2));
        context.DrawEllipse(palette.SurfaceElevatedFill, borderPen, center, HubRadius, HubRadius);
        context.DrawEllipse(snapshot.Online ? palette.SuccessBrush : palette.TextTertiary, null, new Point(center.X + HubRadius * 0.68, center.Y - HubRadius * 0.68), 5.0, 5.0);

        TopologyDrawingPrimitives.DrawCenteredText(context, "Dsh.Host", new Point(center.X, center.Y - 11), 11.5, palette.TextPrimary, bold: true);
        TopologyDrawingPrimitives.DrawCenteredText(context, TopologyDrawingPrimitives.ShortId(snapshot.LocalEndpointId, 6, 4), new Point(center.X, center.Y + 4), 10.0, palette.CyanBrush, mono: true, bold: true);
        TopologyDrawingPrimitives.DrawCenteredText(context, snapshot.Online ? "ONLINE" : "OFFLINE", new Point(center.X, center.Y + 18), 8.5, snapshot.Online ? palette.SuccessBrush : palette.TextTertiary, mono: true, bold: true);
    }

    private void DrawSpaceBadges(DrawingContext context, TopologyPalette palette, FabricLayout layout)
    {
        foreach (var space in layout.Spaces)
        {
            var nodeId = $"space:{space.Node.SpaceId}";
            var isSelected = string.Equals(SelectedNodeId, nodeId, StringComparison.Ordinal);
            var isHovered = string.Equals(_hoveredNodeId, nodeId, StringComparison.Ordinal);
            var spaceColor = Color.FromUInt32(space.ColorHex);
            var border = isSelected
                ? palette.SelectedBorderPen
                : (isHovered ? palette.HoveredBorderPen : new ImmutablePen(TopologyPalette.BrushWithAlpha(spaceColor, 180), 1.3));
            var fill = isSelected ? palette.CobaltSoftBrush : palette.SurfaceElevatedFill;
            var label = $"{space.Node.Name} ({space.Node.MemberCount})";
            TopologyDrawingPrimitives.DrawPill(context, space.BadgeBounds, fill, border, label, 10.5, palette.TextPrimary, bold: true);
        }
    }

    private void DrawPeerNodes(DrawingContext context, TopologyPalette palette, FabricLayout layout)
    {
        foreach (var peer in layout.Peers)
        {
            var nodeId = $"peer:{peer.Node.EndpointId}";
            var isSelected = string.Equals(SelectedNodeId, nodeId, StringComparison.Ordinal);
            var isHovered = string.Equals(_hoveredNodeId, nodeId, StringComparison.Ordinal);
            var rect = peer.Bounds;
            var border = isSelected
                ? palette.SelectedBorderPen
                : (isHovered ? palette.HoveredBorderPen : palette.NodeBorderPen);

            context.DrawRectangle(palette.SurfaceFill, border, rect, 10, 10);

            var statusBrush = peer.Node.Connected
                ? (peer.Node.PathKind == "relay" ? palette.AmberBrush : palette.SuccessBrush)
                : palette.TextTertiary;
            var dotCenter = new Point(rect.Left + 13, rect.Top + 15);
            context.DrawEllipse(statusBrush, null, dotCenter, 4.2, 4.2);

            var title = TopologyDrawingPrimitives.CreateText(peer.Node.DisplayName, 11.5, palette.TextPrimary, bold: true, maxWidth: rect.Width - 78);
            context.DrawText(title, new Point(rect.Left + 23, rect.Top + 7));

            var pathText = peer.Node.PathKind switch
            {
                "mdns" => "mDNS",
                "direct" => "QUIC",
                "relay" => "RELAY",
                _ => "IDLE",
            };
            var pathPill = new Rect(rect.Right - 48, rect.Top + 7, 40, 16);
            var pathFill = peer.Node.Connected ? palette.CyanSoftBrush : palette.CobaltSoftBrush;
            var pathForeground = peer.Node.Connected ? palette.CyanBrush : palette.TextTertiary;
            TopologyDrawingPrimitives.DrawPill(context, pathPill, pathFill, null, pathText, 8.6, pathForeground, mono: true);

            var idText = TopologyDrawingPrimitives.CreateText(TopologyDrawingPrimitives.ShortId(peer.Node.EndpointId, 8, 6), 9.5, palette.TextSecondary, mono: true, maxWidth: rect.Width - 20);
            context.DrawText(idText, new Point(rect.Left + 10, rect.Top + 23));

            DrawServiceHealthStrip(context, palette, new Point(rect.Left + 12, rect.Bottom - 11), peer.Node.Services);
        }
    }

    private static void DrawServiceHealthStrip(DrawingContext context, TopologyPalette palette, Point origin, IReadOnlyList<FabricServiceHealthItem> services)
    {
        for (var i = 0; i < services.Count; i++)
        {
            var svc = services[i];
            var dotCenter = new Point(origin.X + 4 + i * 20, origin.Y);
            var brush = !svc.Authorized
                ? palette.TextTertiary
                : (svc.Healthy ? palette.SuccessBrush : palette.AmberBrush);
            context.DrawEllipse(brush, null, dotCenter, 3.3, 3.3);
        }
    }

    private void DrawOverlayHud(DrawingContext context, TopologyPalette palette, Size size, FabricTopologySnapshot snapshot, FabricLayout layout)
    {
        var legendRect = new Rect(14, size.Height - 40, 326, 26);
        context.DrawRectangle(palette.GlassPanelFill, palette.NodeBorderPen, legendRect, 8, 8);
        context.DrawLine(palette.ControlAlpnPen, new Point(legendRect.Left + 12, legendRect.Center.Y), new Point(legendRect.Left + 34, legendRect.Center.Y));
        context.DrawText(TopologyDrawingPrimitives.CreateText("fabric/control/1", 10.0, palette.TextSecondary, mono: true), new Point(legendRect.Left + 40, legendRect.Top + 6));
        context.DrawLine(palette.ServiceAlpnPen, new Point(legendRect.Left + 168, legendRect.Center.Y), new Point(legendRect.Left + 190, legendRect.Center.Y));
        context.DrawText(TopologyDrawingPrimitives.CreateText("fabric/service/1", 10.0, palette.TextSecondary, mono: true), new Point(legendRect.Left + 196, legendRect.Top + 6));

        var zoomRect = new Rect(size.Width - 76, size.Height - 40, 62, 26);
        TopologyDrawingPrimitives.DrawPill(context, zoomRect, palette.GlassPanelFill, palette.NodeBorderPen, $"{(int)Math.Round(Zoom * 100)}%", 10.5, palette.TextSecondary, mono: true);

        if (_hoveredNodeId is { } hoveredId && layout.Peers.FirstOrDefault(p => $"peer:{p.Node.EndpointId}" == hoveredId) is { } hoveredPeer)
        {
            var hudRect = new Rect(
                Math.Min(hoveredPeer.Center.X + 18, Math.Max(14, size.Width - 260)),
                Math.Max(14, hoveredPeer.Center.Y - 68),
                244,
                56);
            context.DrawRectangle(palette.GlassPanelFill, palette.HoveredBorderPen, hudRect, 8, 8);
            var activeCount = hoveredPeer.Node.Services.Count(s => s.Authorized && s.Healthy);
            context.DrawText(TopologyDrawingPrimitives.CreateText($"{hoveredPeer.Node.DisplayName} · {hoveredPeer.Node.PathKind}", 11.0, palette.TextPrimary, bold: true), new Point(hudRect.Left + 10, hudRect.Top + 8));
            context.DrawText(TopologyDrawingPrimitives.CreateText($"可用服务族 {activeCount}/8 · 点击查看详情", 10.0, palette.CyanBrush), new Point(hudRect.Left + 10, hudRect.Top + 28));
        }

        if (snapshot.Peers.Count == 0)
        {
            var emptyRect = new Rect(size.Width / 2 - 140, size.Height - 82, 280, 30);
            TopologyDrawingPrimitives.DrawPill(context, emptyRect, palette.GlassPanelFill, palette.NodeBorderPen, "暂无远端 Peer · 点击连接或兑换邀请码加入", 11.0, palette.TextSecondary, bold: false);
        }
    }

    private sealed record SpacePlacement(
        FabricSpaceNode Node,
        double StartDeg,
        double SweepDeg,
        double MidDeg,
        Rect BadgeBounds,
        uint ColorHex);

    private sealed record PeerPlacement(
        FabricPeerNode Node,
        Point Center,
        Rect Bounds,
        double AngleDeg,
        uint AccentHex);

    private sealed record FabricLayout(
        Point HubCenter,
        double InnerOrbit,
        double OuterOrbit,
        double OuterRadius,
        List<SpacePlacement> Spaces,
        List<PeerPlacement> Peers);
}
