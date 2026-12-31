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
    public const string PaletteCoral = "coral";
    public const string PaletteAurora = "aurora";
    public const string PaletteGraphite = "graphite";
    public const string PaletteForest = "forest";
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

/**
 * 参数快照: 默认值即「零配置可用」的形态。
 * 标了 [DshPluginSettings]: 属性即 settings.yaml 里 plugins."@deepseek-ai/dsh-gui" 的参数面,
 * 默认值用字面量是因为源生成器要据此生成模板(常量引用无法静态求值), 与 GuiSettings 常量保持同值。
 * 构建时据此生成 settings.yaml 模板的参考段, 属性上方的说明会成为模板注释。
 */
[global::Dsh.Plugins.DshPluginSettings]
public sealed record GuiSettingsSnapshot
{
    /** 主题: dark 深色, light 浅色, system 跟随系统 */
    public string Theme { get; init; } = "dark";

    /** 主题配色: coral 深海珊瑚, aurora 深海极光, graphite 石墨蓝, forest 松林绿; 与深浅主题正交组合 */
    public string ThemePalette { get; init; } = "coral";

    /** 界面语言标签, 例如 zh-CN */
    public string Language { get; init; } = "zh-CN";

    /** 窗口背景材质: none 纯色, acrylic 毛玻璃, mica 云母; 平台不支持时自动回退纯色 */
    public string Backdrop { get; init; } = "none";

    /** 自定义壁纸图片的本机绝对路径; 留空表示不用壁纸 */
    [global::Dsh.Plugins.DshPluginSettings(Name = "wallpaper")]
    public string? WallpaperPath { get; init; }

    /** 壁纸不透明度 0..1, 越低越透出窗口材质/桌面 */
    public double WallpaperOpacity { get; init; } = 0.35;

    /** 界面字号, 取值 11..18 */
    public double FontSize { get; init; } = 13.5;

    /** 工作区视图: solution 解决方案视图, filesystem 文件系统视图 */
    public string WorkspaceView { get; init; } = "solution";

    /** 新会话的默认工作区(本机绝对路径); 设置后新会话固定落在本机, 留空表示跟随当前会话的机器与目录, 已有会话的 cwd 不变 */
    public string? DefaultWorkspace { get; init; }

    /** 会话排序: updated 按最近更新, name 按名称 */
    public string SortSessions { get; init; } = "updated";

    /** 仪表盘布局: cards 卡片, details 详情列表 */
    public string DashboardLayout { get; init; } = "cards";

    /** 最近会话显示条数, 取值 1..100 */
    [global::Dsh.Plugins.DshPluginSettings(Name = "recentSessions")]
    public int RecentSessionCount { get; init; } = 20;

    /** 工作区列表只显示有会话的工作区 */
    public bool ShowOnlyWithSessions { get; init; }

    /** 轨迹过滤: all 全部 */
    public string TraceFilter { get; init; } = "all";

    /** 关闭窗口时: tray 最小化到托盘, quit 退出, ask 每次询问 */
    public string CloseAction { get; init; } = "tray";

    /** 侧边栏是否可见 */
    public bool SidebarVisible { get; init; } = true;

    /** 侧边栏导航是否折叠为图标条 */
    public bool SidebarNavigationCollapsed { get; init; }

    /** 侧边栏宽度(像素), 取值 200..480 */
    public double SidebarWidth { get; init; } = 308;

    /** 输入区最小高度(像素), 取值 40..320; 内容更长时输入区仍会自动增高 */
    public double ComposerHeight { get; init; } = 56;

    /** GPU 渲染设置, 重启生效 */
    public GuiGpuSettings Gpu { get; init; } = new();

    /** 主窗口位置与尺寸的记忆 */
    public GuiWindowSettings Window { get; init; } = new();

    public bool GpuEnabled => Gpu.Enabled;

    public string GpuBackend => Gpu.Backend;

    public string GpuAdapter => Gpu.Adapter;

    public bool RememberBounds => Window.RememberBounds;

    public double WindowWidth => Window.Width;

    public double WindowHeight => Window.Height;

    public double? WindowX => Window.X;

    public double? WindowY => Window.Y;

    public bool WindowMaximized => Window.Maximized;

    public static GuiSettingsSnapshot From(IReadOnlyDictionary<string, object?> parameters)
    {
        var gpu = Map(parameters, "gpu");
        var window = Map(parameters, "window");
        return new GuiSettingsSnapshot
        {
            Theme = Text(parameters, "theme") ?? GuiSettings.ThemeDark,
            ThemePalette = Text(parameters, "themePalette") switch
            {
                GuiSettings.PaletteAurora => GuiSettings.PaletteAurora,
                GuiSettings.PaletteGraphite => GuiSettings.PaletteGraphite,
                GuiSettings.PaletteForest => GuiSettings.PaletteForest,
                _ => GuiSettings.PaletteCoral,
            },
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
            SidebarWidth = Clamp(Number(parameters, "sidebarWidth") ?? 308, 200, 480),
            ComposerHeight = Clamp(Number(parameters, "composerHeight") ?? 56, 40, 320),
            Gpu = new GuiGpuSettings
            {
                Enabled = Flag(gpu, "enabled") ?? true,
                Backend = Text(gpu, "backend") ?? "auto",
                Adapter = Text(gpu, "adapter") ?? "auto",
            },
            Window = new GuiWindowSettings
            {
                RememberBounds = Flag(window, "rememberBounds") ?? true,
                Width = Clamp(Number(window, "width") ?? 1440, 900, 8000),
                Height = Clamp(Number(window, "height") ?? 900, 600, 8000),
                X = Number(window, "x"),
                Y = Number(window, "y"),
                Maximized = Flag(window, "maximized") ?? false,
            },
        };
    }

    public Dictionary<string, object?> ToParameters() => new(StringComparer.Ordinal)
    {
        ["theme"] = Theme,
        ["themePalette"] = ThemePalette,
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
        ["composerHeight"] = ComposerHeight,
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

/** settings.yaml 的 gpu 段: GPU 渲染偏好, 重启生效。 */
public sealed record GuiGpuSettings
{
    /** 是否启用 GPU 渲染; 关闭则用软件渲染 */
    public bool Enabled { get; init; } = true;

    /** 渲染后端: auto 自动, 或 opengl / vulkan / software */
    public string Backend { get; init; } = "auto";

    /** 显卡选择: auto 系统默认, 或显卡名称 */
    public string Adapter { get; init; } = "auto";
}

/** settings.yaml 的 window 段: 主窗口位置与尺寸。 */
public sealed record GuiWindowSettings
{
    /** 是否记住窗口位置与尺寸 */
    public bool RememberBounds { get; init; } = true;

    /** 窗口宽度(像素) */
    public double Width { get; init; } = 1440;

    /** 窗口高度(像素) */
    public double Height { get; init; } = 900;

    /** 窗口左上角横坐标; 留空由系统决定 */
    public double? X { get; init; }

    /** 窗口左上角纵坐标; 留空由系统决定 */
    public double? Y { get; init; }

    /** 窗口是否最大化 */
    public bool Maximized { get; init; }
}
