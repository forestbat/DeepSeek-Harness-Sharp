using System.Globalization;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Dsh.Gui.Controls;

/** Hit-testable node region projected into canvas control coordinates. */
public readonly record struct TopologyHitTarget(string Id, string Kind, Rect Bounds, Point Center, double Radius);

/** Theme-resolved avionics color palette shared across topology canvases. */
internal sealed class TopologyPalette
{
    private static readonly double[] DashedPattern = [5.0, 4.0];
    private static readonly double[] DottedPattern = [2.5, 4.0];

    public required bool IsDark { get; init; }
    public required IImmutableBrush BackdropFill { get; init; }
    public required IImmutableBrush BackdropInnerGlow { get; init; }
    public required IImmutableBrush SurfaceFill { get; init; }
    public required IImmutableBrush SurfaceElevatedFill { get; init; }
    public required IImmutableBrush GlassPanelFill { get; init; }
    public required IImmutableBrush CobaltBrush { get; init; }
    public required IImmutableBrush CobaltSoftBrush { get; init; }
    public required IImmutableBrush CyanBrush { get; init; }
    public required IImmutableBrush CyanSoftBrush { get; init; }
    public required IImmutableBrush SuccessBrush { get; init; }
    public required IImmutableBrush SuccessSoftBrush { get; init; }
    public required IImmutableBrush AmberBrush { get; init; }
    public required IImmutableBrush AmberSoftBrush { get; init; }
    public required IImmutableBrush ErrorBrush { get; init; }
    public required IImmutableBrush ErrorSoftBrush { get; init; }
    public required IImmutableBrush TextPrimary { get; init; }
    public required IImmutableBrush TextSecondary { get; init; }
    public required IImmutableBrush TextTertiary { get; init; }
    public required IImmutableBrush TextOnAccent { get; init; }
    public required IPen GridRingPen { get; init; }
    public required IPen GridAxisPen { get; init; }
    public required IPen NodeBorderPen { get; init; }
    public required IPen SelectedBorderPen { get; init; }
    public required IPen HoveredBorderPen { get; init; }
    public required IPen ControlAlpnPen { get; init; }
    public required IPen ServiceAlpnPen { get; init; }
    public required IPen ServiceAlpnHighlightPen { get; init; }
    public required IPen AmberFirewallPen { get; init; }
    public required IPen MutedLinkPen { get; init; }

    public static TopologyPalette ForTheme(bool isDark)
        => isDark ? DarkPalette : LightPalette;

    private static readonly TopologyPalette DarkPalette = BuildDark();
    private static readonly TopologyPalette LightPalette = BuildLight();

    private static TopologyPalette BuildDark()
    {
        var cobalt = Brush(0xFF4D6BFE);
        var cyan = Brush(0xFF22D3EE);
        var amber = Brush(0xFFD29922);
        var border = Brush(0xFF334361);
        return new TopologyPalette
        {
            IsDark = true,
            BackdropFill = Brush(0xFF0A0D14),
            BackdropInnerGlow = Brush(0x184D6BFE),
            SurfaceFill = Brush(0xFA171F2E),
            SurfaceElevatedFill = Brush(0xFC1F293E),
            GlassPanelFill = Brush(0xE6111722),
            CobaltBrush = cobalt,
            CobaltSoftBrush = Brush(0x2E4D6BFE),
            CyanBrush = cyan,
            CyanSoftBrush = Brush(0x2822D3EE),
            SuccessBrush = Brush(0xFF3FB950),
            SuccessSoftBrush = Brush(0x283FB950),
            AmberBrush = amber,
            AmberSoftBrush = Brush(0x2ED29922),
            ErrorBrush = Brush(0xFFF85149),
            ErrorSoftBrush = Brush(0x2AF85149),
            TextPrimary = Brush(0xFFECECEC),
            TextSecondary = Brush(0xFFA4B0C6),
            TextTertiary = Brush(0xFF6B778E),
            TextOnAccent = Brush(0xFFFFFFFF),
            GridRingPen = new ImmutablePen(Brush(0xFF1B2437), 1.0),
            GridAxisPen = new ImmutablePen(Brush(0xFF1D283E), 1.0, new ImmutableDashStyle(DottedPattern, 0)),
            NodeBorderPen = new ImmutablePen(border, 1.25),
            SelectedBorderPen = new ImmutablePen(cyan, 2.0),
            HoveredBorderPen = new ImmutablePen(cobalt, 2.0),
            ControlAlpnPen = new ImmutablePen(Brush(0xCCB48828), 1.4, new ImmutableDashStyle(DashedPattern, 0), PenLineCap.Round),
            ServiceAlpnPen = new ImmutablePen(Brush(0xCC22D3EE), 1.8, lineCap: PenLineCap.Round),
            ServiceAlpnHighlightPen = new ImmutablePen(cyan, 2.6, lineCap: PenLineCap.Round),
            AmberFirewallPen = new ImmutablePen(amber, 1.8, new ImmutableDashStyle(DashedPattern, 0), PenLineCap.Round),
            MutedLinkPen = new ImmutablePen(Brush(0x883A4763), 1.1, new ImmutableDashStyle(DottedPattern, 0)),
        };
    }

    private static TopologyPalette BuildLight()
    {
        var cobalt = Brush(0xFF3B5BDB);
        var cyan = Brush(0xFF0891B2);
        var amber = Brush(0xFFB45309);
        var border = Brush(0xFFCBD5E1);
        return new TopologyPalette
        {
            IsDark = false,
            BackdropFill = Brush(0xFFF6F8FC),
            BackdropInnerGlow = Brush(0x123B5BDB),
            SurfaceFill = Brush(0xFAFFFFFF),
            SurfaceElevatedFill = Brush(0xFCF1F5FE),
            GlassPanelFill = Brush(0xF2FFFFFF),
            CobaltBrush = cobalt,
            CobaltSoftBrush = Brush(0x1E3B5BDB),
            CyanBrush = cyan,
            CyanSoftBrush = Brush(0x1E0891B2),
            SuccessBrush = Brush(0xFF1A7F37),
            SuccessSoftBrush = Brush(0x1E1A7F37),
            AmberBrush = amber,
            AmberSoftBrush = Brush(0x22D97706),
            ErrorBrush = Brush(0xFFCF222E),
            ErrorSoftBrush = Brush(0x1ECF222E),
            TextPrimary = Brush(0xFF0F172A),
            TextSecondary = Brush(0xFF475569),
            TextTertiary = Brush(0xFF64748B),
            TextOnAccent = Brush(0xFFFFFFFF),
            GridRingPen = new ImmutablePen(Brush(0xFFDCE4F0), 1.0),
            GridAxisPen = new ImmutablePen(Brush(0xFFD1DCEB), 1.0, new ImmutableDashStyle(DottedPattern, 0)),
            NodeBorderPen = new ImmutablePen(border, 1.25),
            SelectedBorderPen = new ImmutablePen(cyan, 2.2),
            HoveredBorderPen = new ImmutablePen(cobalt, 2.0),
            ControlAlpnPen = new ImmutablePen(Brush(0xCCB45309), 1.4, new ImmutableDashStyle(DashedPattern, 0), PenLineCap.Round),
            ServiceAlpnPen = new ImmutablePen(Brush(0xCC0891B2), 1.8, lineCap: PenLineCap.Round),
            ServiceAlpnHighlightPen = new ImmutablePen(cyan, 2.6, lineCap: PenLineCap.Round),
            AmberFirewallPen = new ImmutablePen(amber, 1.9, new ImmutableDashStyle(DashedPattern, 0), PenLineCap.Round),
            MutedLinkPen = new ImmutablePen(Brush(0x9994A3B8), 1.1, new ImmutableDashStyle(DottedPattern, 0)),
        };
    }

    public static ImmutableSolidColorBrush Brush(uint argb)
        => new(argb);

    public static ImmutableSolidColorBrush BrushWithAlpha(Color baseColor, byte alpha)
        => new(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
}

/** Shared geometry, Bezier interpolation, and text drawing helpers for topology canvases. */
internal static class TopologyDrawingPrimitives
{
    public static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    public static readonly Typeface UiTypeface = new("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, Noto Sans CJK SC, sans-serif");
    public static readonly Typeface UiBoldTypeface = new(UiTypeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold);
    public static readonly Typeface MonoTypeface = new("Cascadia Code, JetBrains Mono, Consolas, Noto Sans Mono, monospace");
    public static readonly Typeface MonoBoldTypeface = new(MonoTypeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

    public static FormattedText CreateText(string text, double size, IBrush brush, bool mono = false, bool bold = false, double maxWidth = 0)
    {
        var typeface = (mono, bold) switch
        {
            (true, true) => MonoBoldTypeface,
            (true, false) => MonoTypeface,
            (false, true) => UiBoldTypeface,
            _ => UiTypeface,
        };
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush);
        if (maxWidth > 0)
        {
            formatted.MaxTextWidth = maxWidth;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        return formatted;
    }

    public static void DrawCenteredText(DrawingContext context, string text, Point center, double size, IBrush brush, bool mono = false, bool bold = false)
    {
        var formatted = CreateText(text, size, brush, mono, bold);
        context.DrawText(formatted, new Point(center.X - formatted.Width / 2, center.Y - formatted.Height / 2));
    }

    public static void DrawPill(DrawingContext context, Rect rect, IBrush fill, IPen? border, string text, double fontSize, IBrush textBrush, bool mono = false, bool bold = true)
    {
        var radius = rect.Height / 2;
        context.DrawRectangle(fill, border, rect, radius, radius);
        DrawCenteredText(context, text, rect.Center, fontSize, textBrush, mono, bold);
    }

    public static Point EvaluateCubicBezier(Point p0, Point p1, Point p2, Point p3, double t)
    {
        var u = 1.0 - t;
        var tt = t * t;
        var uu = u * u;
        var uuu = uu * u;
        var ttt = tt * t;
        var x = uuu * p0.X + 3 * uu * t * p1.X + 3 * u * tt * p2.X + ttt * p3.X;
        var y = uuu * p0.Y + 3 * uu * t * p1.Y + 3 * u * tt * p2.Y + ttt * p3.Y;
        return new Point(x, y);
    }

    public static (Point Control1, Point Control2) ComputeArcControls(Point start, Point end, double curvature)
    {
        var mid = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3)
            return (start, end);
        var nx = -dy / len * curvature;
        var ny = dx / len * curvature;
        var c1 = new Point((start.X + mid.X) / 2 + nx, (start.Y + mid.Y) / 2 + ny);
        var c2 = new Point((mid.X + end.X) / 2 + nx, (mid.Y + end.Y) / 2 + ny);
        return (c1, c2);
    }

    public static void DrawCubicBezier(DrawingContext context, IPen pen, Point start, Point c1, Point c2, Point end)
    {
        var geometry = new StreamGeometry();
        using (var geo = geometry.Open())
        {
            geo.BeginFigure(start, isFilled: false);
            geo.CubicBezierTo(c1, c2, end, isStroked: true);
            geo.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    public static void DrawArcSegment(DrawingContext context, IPen pen, Point center, double radius, double startDeg, double sweepDeg)
    {
        if (radius <= 0 || Math.Abs(sweepDeg) < 0.5)
            return;
        var clampedSweep = Math.Clamp(sweepDeg, -359.5, 359.5);
        var startRad = DegreesToRadians(startDeg);
        var endRad = DegreesToRadians(startDeg + clampedSweep);
        var start = new Point(center.X + Math.Cos(startRad) * radius, center.Y + Math.Sin(startRad) * radius);
        var end = new Point(center.X + Math.Cos(endRad) * radius, center.Y + Math.Sin(endRad) * radius);
        var isLargeArc = Math.Abs(clampedSweep) > 180.0;
        var direction = clampedSweep >= 0 ? SweepDirection.Clockwise : SweepDirection.CounterClockwise;
        var geometry = new StreamGeometry();
        using (var geo = geometry.Open())
        {
            geo.BeginFigure(start, isFilled: false);
            geo.ArcTo(end, new Size(radius, radius), 0, isLargeArc, direction, isStroked: true);
            geo.EndFigure(isClosed: false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    public static void DrawShieldIcon(DrawingContext context, Point center, double size, IBrush fill, IPen stroke)
    {
        var half = size / 2;
        var geometry = new StreamGeometry();
        using (var geo = geometry.Open())
        {
            geo.BeginFigure(new Point(center.X, center.Y - half), isFilled: true);
            geo.LineTo(new Point(center.X + half * 0.85, center.Y - half * 0.62), isStroked: true);
            geo.LineTo(new Point(center.X + half * 0.78, center.Y + half * 0.12), isStroked: true);
            geo.LineTo(new Point(center.X, center.Y + half), isStroked: true);
            geo.LineTo(new Point(center.X - half * 0.78, center.Y + half * 0.12), isStroked: true);
            geo.LineTo(new Point(center.X - half * 0.85, center.Y - half * 0.62), isStroked: true);
            geo.EndFigure(isClosed: true);
        }
        context.DrawGeometry(fill, stroke, geometry);
    }

    public static string ShortId(string? id, int prefix = 8, int suffix = 4)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "未绑定";
        var trimmed = id.Trim();
        if (trimmed.Length <= prefix + suffix + 3)
            return trimmed;
        return $"{trimmed[..prefix]}…{trimmed[^suffix..]}";
    }

    public static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;

    public static string? HitTest(IReadOnlyList<TopologyHitTarget> targets, Point point)
    {
        for (var i = targets.Count - 1; i >= 0; i--)
        {
            var target = targets[i];
            if (target.Radius > 0)
            {
                var dx = point.X - target.Center.X;
                var dy = point.Y - target.Center.Y;
                if (dx * dx + dy * dy <= target.Radius * target.Radius)
                    return target.Id;
            }
            if (target.Bounds.Contains(point))
                return target.Id;
        }
        return null;
    }
}
