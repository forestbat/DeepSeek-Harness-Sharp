using Dsh.Boot;
using Dsh.Plugins;

namespace Dsh.Gui.Services;

/**
 * GUI 插件自己的参数段: settings.yaml -> plugins."@deepseek-ai/dsh-gui"。
 * 参数缺失一律退回默认值, 不因手改配置把界面卡住; 写回走 HarnessSettings.SavePlugins, 保留文件其余内容。
 */
public sealed class GuiSettings(HarnessHome home)
{
    public const string Package = "@deepseek-ai/dsh-gui";

    public const string ThemeDark = "dark";
    public const string ThemeLight = "light";
    public const string ThemeSystem = "system";
    public const string CloseTray = "tray";
    public const string CloseQuit = "quit";
    public const string CloseAsk = "ask";
    public const string ViewSolution = "solution";
    public const string ViewFilesystem = "filesystem";
    public const string SortUpdated = "updated";
    public const string SortName = "name";
    public const string TraceAll = "all";
    public const string BackdropNone = "none";
    public const string BackdropAcrylic = "acrylic";
    public const string BackdropMica = "mica";
    public const string LayoutCards = "cards";
    public const string LayoutDetails = "details";

    public const double MinFontSize = 11;
    public const double MaxFontSize = 18;

    /** How remote hosts show this GUI when it answers an approval or question. */
    public static string RemoteClientName { get; } = $"gui@{Environment.MachineName}";

    public event Action? Changed;

    public GuiSettingsSnapshot Load()
        => GuiSettingsSnapshot.From(Parameters());

    public void Save(GuiSettingsSnapshot snapshot)
    {
        var settings = HarnessSettings.Load(home);
        var existing = settings.Plugins.GetValueOrDefault(Package);
        settings.Plugins[Package] = (existing ?? new PluginSetting()) with { Parameters = snapshot.ToParameters() };
        settings.SavePlugins(home);
        Changed?.Invoke();
    }

    private Dictionary<string, object?> Parameters()
        => HarnessSettings.Load(home).Plugins.GetValueOrDefault(Package)?.Parameters ?? [];
}

/** 参数快照: 默认值即「零配置可用」的形态。 */
public sealed record GuiSettingsSnapshot
{
    public string Theme { get; init; } = GuiSettings.ThemeDark;

    public string Language { get; init; } = "zh-CN";

    /** 窗口背景材质: none 纯色, acrylic 毛玻璃, mica 云母; 平台不支持时自动回退纯色。 */
    public string Backdrop { get; init; } = GuiSettings.BackdropNone;

    /** 自定义壁纸图片的本机绝对路径; null 表示不用壁纸。 */
    public string? WallpaperPath { get; init; }

    /** 壁纸不透明度 0..1, 越低越透出主题底色。 */
    public double WallpaperOpacity { get; init; } = 0.35;

    public double FontSize { get; init; } = 13.5;

    public string WorkspaceView { get; init; } = GuiSettings.ViewSolution;

    /** 新会话的默认工作区(本机绝对路径); 设置后新会话固定落在本机, null 表示跟随当前会话的机器与目录。已有会话的 cwd 不变。 */
    public string? DefaultWorkspace { get; init; }

    public string SortSessions { get; init; } = GuiSettings.SortUpdated;

    public string DashboardLayout { get; init; } = GuiSettings.LayoutCards;

    public int RecentSessionCount { get; init; } = 20;

    public bool ShowOnlyWithSessions { get; init; }

    public string TraceFilter { get; init; } = GuiSettings.TraceAll;

    public string CloseAction { get; init; } = GuiSettings.CloseTray;

    public bool SidebarVisible { get; init; } = true;

    public bool SidebarNavigationCollapsed { get; init; }

    public double SidebarWidth { get; init; } = 300;

    public bool GpuEnabled { get; init; } = true;

    public string GpuBackend { get; init; } = "auto";

    public string GpuAdapter { get; init; } = "auto";

    public bool RememberBounds { get; init; } = true;

    public double WindowWidth { get; init; } = 1440;

    public double WindowHeight { get; init; } = 900;

    public double? WindowX { get; init; }

    public double? WindowY { get; init; }

    public bool WindowMaximized { get; init; }

    public static GuiSettingsSnapshot From(IReadOnlyDictionary<string, object?> parameters)
    {
        var gpu = Map(parameters, "gpu");
        var window = Map(parameters, "window");
        return new GuiSettingsSnapshot
        {
            Theme = Text(parameters, "theme") ?? GuiSettings.ThemeDark,
            Language = Text(parameters, "language") ?? "zh-CN",
            Backdrop = Text(parameters, "backdrop") switch
            {
                GuiSettings.BackdropAcrylic => GuiSettings.BackdropAcrylic,
                GuiSettings.BackdropMica => GuiSettings.BackdropMica,
                _ => GuiSettings.BackdropNone,
            },
            WallpaperPath = Text(parameters, "wallpaper"),
            WallpaperOpacity = Clamp(Number(parameters, "wallpaperOpacity") ?? 0.35, 0, 1),
            FontSize = Clamp(Number(parameters, "fontSize") ?? 13.5, GuiSettings.MinFontSize, GuiSettings.MaxFontSize),
            WorkspaceView = Text(parameters, "workspaceView") ?? GuiSettings.ViewSolution,
            DefaultWorkspace = Text(parameters, "defaultWorkspace"),
            SortSessions = Text(parameters, "sortSessions") ?? GuiSettings.SortUpdated,
            DashboardLayout = Text(parameters, "dashboardLayout") is GuiSettings.LayoutDetails ? GuiSettings.LayoutDetails : GuiSettings.LayoutCards,
            RecentSessionCount = (int)Clamp(Number(parameters, "recentSessions") ?? 20, 1, 100),
            ShowOnlyWithSessions = Flag(parameters, "showOnlyWithSessions") ?? false,
            TraceFilter = Text(parameters, "traceFilter") ?? GuiSettings.TraceAll,
            CloseAction = Text(parameters, "closeAction") ?? GuiSettings.CloseTray,
            SidebarVisible = Flag(parameters, "sidebarVisible") ?? true,
            SidebarNavigationCollapsed = Flag(parameters, "sidebarNavigationCollapsed") ?? false,
            SidebarWidth = Clamp(Number(parameters, "sidebarWidth") ?? 300, 200, 480),
            GpuEnabled = Flag(gpu, "enabled") ?? true,
            GpuBackend = Text(gpu, "backend") ?? "auto",
            GpuAdapter = Text(gpu, "adapter") ?? "auto",
            RememberBounds = Flag(window, "rememberBounds") ?? true,
            WindowWidth = Clamp(Number(window, "width") ?? 1440, 900, 8000),
            WindowHeight = Clamp(Number(window, "height") ?? 900, 600, 8000),
            WindowX = Number(window, "x"),
            WindowY = Number(window, "y"),
            WindowMaximized = Flag(window, "maximized") ?? false,
        };
    }

    public Dictionary<string, object?> ToParameters() => new(StringComparer.Ordinal)
    {
        ["theme"] = Theme,
        ["language"] = Language,
        ["backdrop"] = Backdrop,
        ["wallpaper"] = WallpaperPath,
        ["wallpaperOpacity"] = WallpaperOpacity,
        ["fontSize"] = FontSize,
        ["workspaceView"] = WorkspaceView,
        ["defaultWorkspace"] = DefaultWorkspace,
        ["sortSessions"] = SortSessions,
        ["dashboardLayout"] = DashboardLayout,
        ["recentSessions"] = RecentSessionCount,
        ["showOnlyWithSessions"] = ShowOnlyWithSessions,
        ["traceFilter"] = TraceFilter,
        ["closeAction"] = CloseAction,
        ["sidebarVisible"] = SidebarVisible,
        ["sidebarNavigationCollapsed"] = SidebarNavigationCollapsed,
        ["sidebarWidth"] = SidebarWidth,
        ["gpu"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["enabled"] = GpuEnabled,
            ["backend"] = GpuBackend,
            ["adapter"] = GpuAdapter,
        },
        ["window"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["rememberBounds"] = RememberBounds,
            ["width"] = WindowWidth,
            ["height"] = WindowHeight,
            ["x"] = WindowX,
            ["y"] = WindowY,
            ["maximized"] = WindowMaximized,
        },
    };

    private static IReadOnlyDictionary<string, object?> Map(IReadOnlyDictionary<string, object?> source, string key)
        => source.GetValueOrDefault(key) as IReadOnlyDictionary<string, object?> ?? new Dictionary<string, object?>();

    private static string? Text(IReadOnlyDictionary<string, object?> source, string key)
        => source.GetValueOrDefault(key) is string text && text.Length > 0 ? text : null;

    private static bool? Flag(IReadOnlyDictionary<string, object?> source, string key)
        => source.GetValueOrDefault(key) as bool?;

    private static double? Number(IReadOnlyDictionary<string, object?> source, string key)
        => source.GetValueOrDefault(key) switch
        {
            double value => value,
            long value => value,
            int value => value,
            _ => null,
        };

    private static double Clamp(double value, double minimum, double maximum)
        => Math.Clamp(value, minimum, maximum);
}
