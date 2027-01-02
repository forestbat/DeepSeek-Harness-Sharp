using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace Dsh.Gui.Services;

/**
 * 主题由两轴组成: 深浅变体(dark/light/system, 走 Avalonia ThemeVariant)与配色套装
 * (coral 深海珊瑚 / aurora 深海极光 / graphite 石墨蓝 / forest 松林绿)。
 * 配色只覆盖 Tokens.axaml 里的语义画刷键, 布局、控件与信息密度四套完全一致,
 * 切换配色不会丢任何操作或信息。system 变体下按当前实际深浅取对应一套。
 */
public static class ThemeService
{
    private const double BaseFontSize = 13.5;
    private const double RoundingStep = 0.5;
    private const double StatusFontSize = 11;
    private const double ListFontSize = 12.5;
    private const double BodyFontSize = 13.5;
    private const double TitleFontSize = 16;
    private const double BrandFontSize = 19;
    private const string StatusKey = "FontSize.Status";
    private const string ListKey = "FontSize.List";
    private const string BodyKey = "FontSize.Body";
    private const string TitleKey = "FontSize.Title";
    private const string BrandKey = "FontSize.Brand";

    /** 一套配色在某个深浅变体下的全部语义色。 */
    private sealed record Palette(
        string Window, string Sidebar, string Chat, string Card, string Inset,
        string Hover, string Selected, string Border,
        string TextPrimary, string TextSecondary, string TextTertiary,
        string Accent, string AccentHover, string AccentSoft,
        string GradientFrom, string GradientMid, string GradientTo,
        string AuroraFrom, string AuroraMid, string AuroraTo);

    private static readonly IReadOnlyDictionary<(string Palette, bool Dark), Palette> Palettes =
        new Dictionary<(string, bool), Palette>
        {
            // 深海珊瑚(默认): 深蓝绿基底 + 珊瑚橙强调, 与 Tokens.axaml 的 Dark 字典同值。
            [(GuiSettings.PaletteCoral, true)] = new(
                "#0A1622", "#E610202F", "#0A1622", "#F016293C", "#0D1C2A",
                "#1B3049", "#243A56", "#23405A",
                "#E8F1F5", "#A9BCCB", "#71879A",
                "#FF7A59", "#FF9273", "#3A2A26",
                "#E85D3D", "#FF7A59", "#FFB199",
                "#0E2233", "#0A1622", "#08131D"),
            [(GuiSettings.PaletteCoral, false)] = new(
                "#FAF3EF", "#F3E7DF", "#FAF3EF", "#FFFFFF", "#F6E9E1",
                "#F1DFD3", "#F5D5C6", "#EAD5C8",
                "#2B1B14", "#6B4A3A", "#97755F",
                "#D94F30", "#C24327", "#FBE3D8",
                "#D94F30", "#F0704A", "#F59B78",
                "#F9E8DD", "#FAF3EF", "#F3E4D8"),
            // 深海极光: 蓝紫墨色基底 + 蓝→紫→青渐变。
            [(GuiSettings.PaletteAurora, true)] = new(
                "#0B0E1A", "#E6131830", "#0B0E1A", "#F0161D38", "#10162B",
                "#1F2745", "#28325C", "#2A3560",
                "#E9ECFA", "#A6AED6", "#6E78A6",
                "#6E8BFF", "#8AA2FF", "#232C52",
                "#4D6BFE", "#8B5CF6", "#22D3EE",
                "#141B3A", "#0B0E1A", "#0A1A26"),
            [(GuiSettings.PaletteAurora, false)] = new(
                "#F4F6FD", "#EAEEFA", "#F4F6FD", "#FFFFFF", "#E6EBF9",
                "#DFE6F7", "#D2DCF6", "#D8DFF2",
                "#161C36", "#4E587F", "#5E6A94",
                "#3F5AEB", "#2F49D6", "#DCE4FF",
                "#3F5AEB", "#7C3AED", "#0891B2",
                "#E2E9FC", "#F4F6FD", "#E2F2FA"),
            // 石墨蓝: 中性深灰基底 + 单一 DeepSeek 蓝强调。
            [(GuiSettings.PaletteGraphite, true)] = new(
                "#141414", "#E61C1C1C", "#141414", "#F0212121", "#1A1A1A",
                "#2A2A2A", "#333A52", "#333333",
                "#ECECEC", "#A8A8A8", "#767676",
                "#4D6BFE", "#6B84FF", "#232A45",
                "#4D6BFE", "#4D6BFE", "#7A93FF",
                "#1A1A1A", "#141414", "#101014"),
            [(GuiSettings.PaletteGraphite, false)] = new(
                "#F5F5F5", "#EBEBEB", "#F5F5F5", "#FFFFFF", "#EDEDED",
                "#E2E2E2", "#D8DEFA", "#DDDDDD",
                "#1A1A1A", "#555555", "#7A7A7A",
                "#3F5AEB", "#2F49D6", "#DCE4FF",
                "#3F5AEB", "#4D6BFE", "#7A93FF",
                "#ECEEF5", "#F5F5F5", "#E8EAF2"),
            // 松林绿: 深绿基底 + 薄荷绿强调。
            [(GuiSettings.PaletteForest, true)] = new(
                "#0C1A14", "#E611241B", "#0C1A14", "#F0152B20", "#10231A",
                "#1B3628", "#22452F", "#234434",
                "#E6F2EA", "#A3BFAE", "#6F8C7B",
                "#2FBF8F", "#4AD1A4", "#173A2B",
                "#1FA97A", "#2FBF8F", "#7FE3BE",
                "#122A1E", "#0C1A14", "#081510"),
            [(GuiSettings.PaletteForest, false)] = new(
                "#F2F7F3", "#E4EFE7", "#F2F7F3", "#FFFFFF", "#E6F0E9",
                "#DCEAE0", "#CBE5D4", "#CFE0D4",
                "#14261B", "#43594B", "#687E6E",
                "#12805C", "#0D6B4C", "#D3EDDF",
                "#12805C", "#1FA97A", "#4CC79B",
                "#E0EFE4", "#F2F7F3", "#E4F2E8"),
        };

    private static string _currentPalette = GuiSettings.PaletteCoral;
    private static bool _variantHooked;

    public static void Apply(Application app, GuiSettingsSnapshot settings)
    {
        _currentPalette = settings.ThemePalette;
        if (!_variantHooked)
        {
            _variantHooked = true;
            // 深浅变体被外部切换(系统主题/测试)时, 按新变体重刷当前配色,
            // 否则调色板画刷会盖住另一变体的语义色, 深浅看起来完全一样。
            app.ActualThemeVariantChanged += (_, _) =>
            {
                var isDark = app.ActualThemeVariant != ThemeVariant.Light;
                var p = Palettes.GetValueOrDefault((_currentPalette, isDark))
                    ?? Palettes[(GuiSettings.PaletteCoral, isDark)];
                ApplyPalette(app, p);
            };
        }
        app.RequestedThemeVariant = settings.Theme.Trim().ToLowerInvariant() switch
        {
            GuiSettings.ThemeLight => ThemeVariant.Light,
            GuiSettings.ThemeSystem => ThemeVariant.Default,
            _ => ThemeVariant.Dark,
        };
        var dark = settings.Theme.Trim().ToLowerInvariant() switch
        {
            GuiSettings.ThemeLight => false,
            GuiSettings.ThemeSystem => app.ActualThemeVariant != ThemeVariant.Light,
            _ => true,
        };
        var palette = Palettes.GetValueOrDefault((settings.ThemePalette, dark))
            ?? Palettes[(GuiSettings.PaletteCoral, dark)];
        ApplyPalette(app, palette);
        var scale = settings.FontSize / BaseFontSize;
        app.Resources[StatusKey] = RoundToStep(StatusFontSize * scale);
        app.Resources[ListKey] = RoundToStep(ListFontSize * scale);
        app.Resources[BodyKey] = RoundToStep(BodyFontSize * scale);
        app.Resources[TitleKey] = RoundToStep(TitleFontSize * scale);
        app.Resources[BrandKey] = RoundToStep(BrandFontSize * scale);
    }

    private static void ApplyPalette(Application app, Palette palette)
    {
        var resources = app.Resources;
        resources["Brush.Bg.Window"] = Brush(palette.Window);
        resources["Brush.Bg.Sidebar"] = Brush(palette.Sidebar);
        resources["Brush.Bg.Chat"] = Brush(palette.Chat);
        resources["Brush.Bg.Card"] = Brush(palette.Card);
        resources["Brush.Bg.Inset"] = Brush(palette.Inset);
        resources["Brush.Bg.Hover"] = Brush(palette.Hover);
        resources["Brush.Bg.Selected"] = Brush(palette.Selected);
        resources["Brush.Border.Subtle"] = Brush(palette.Border);
        resources["Brush.Text.Primary"] = Brush(palette.TextPrimary);
        resources["Brush.Text.Secondary"] = Brush(palette.TextSecondary);
        resources["Brush.Text.Tertiary"] = Brush(palette.TextTertiary);
        resources["Brush.Accent"] = Brush(palette.Accent);
        resources["Brush.Accent.Hover"] = Brush(palette.AccentHover);
        resources["Brush.Accent.Soft"] = Brush(palette.AccentSoft);
        resources["Brush.Accent.Gradient"] = Gradient(palette.GradientFrom, palette.GradientMid, palette.GradientTo);
        resources["Brush.Bg.Aurora"] = Gradient(palette.AuroraFrom, palette.AuroraMid, palette.AuroraTo);
    }

    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));

    private static LinearGradientBrush Gradient(string from, string mid, string to) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse(from), 0),
            new GradientStop(Color.Parse(mid), 0.55),
            new GradientStop(Color.Parse(to), 1),
        ],
    };

    private static double RoundToStep(double value)
        => Math.Round(value / RoundingStep, MidpointRounding.AwayFromZero) * RoundingStep;
}
