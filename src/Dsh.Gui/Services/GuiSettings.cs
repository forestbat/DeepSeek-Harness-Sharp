using System.Collections.Concurrent;
using Dsh.Boot;
using Dsh.Plugins;

namespace Dsh.Gui.Services;

/**
 * GUI 插件自己的参数段: settings.yaml -> plugins."@deepseek-ai/dsh-gui"。
 * 参数缺失一律退回默认值, 不因手改配置把界面卡住; 写回走 HarnessSettings.SavePlugins, 保留文件其余内容。
 */
public sealed class GuiSettings(HarnessHome home)
{
    private static readonly ConcurrentDictionary<string, long> SaveGenerations = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly Lock _cacheGate = new();
    private readonly string _settingsKey = Path.GetFullPath(home.SettingsFile);
    private GuiSettingsSnapshot? _cached;
    private long _cachedGeneration = -1;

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
    public const string LayoutCards = "cards";
    public const string LayoutDetails = "details";

    public const double MinFontSize = 11;
    public const double MaxFontSize = 18;

    /** How remote hosts show this GUI when it answers an approval or question. */
    public static string RemoteClientName { get; } = $"gui@{Environment.MachineName}";

    public event Action? Changed;

    public GuiSettingsSnapshot Load()
    {
        var generation = CurrentGeneration();
        lock (_cacheGate)
        {
            if (_cached is not null && _cachedGeneration == generation)
                return _cached;
            _cached = GuiSettingsSnapshot.From(Parameters());
            _cachedGeneration = CurrentGeneration();
            return _cached;
        }
    }

    public void InvalidateCache()
    {
        lock (_cacheGate)
        {
            _cached = null;
            _cachedGeneration = -1;
        }
    }

    public void Save(GuiSettingsSnapshot snapshot)
    {
        var parameters = snapshot.ToParameters();
        var settings = HarnessSettings.Load(home);
        var existing = settings.Plugins.GetValueOrDefault(Package);
        settings.Plugins[Package] = (existing ?? new PluginSetting()) with { Parameters = parameters };
        settings.SavePlugins(home);
        var normalized = GuiSettingsSnapshot.From(parameters);
        var nextGeneration = SaveGenerations.AddOrUpdate(_settingsKey, 1, static (_, value) => value + 1);
        lock (_cacheGate)
        {
            _cached = normalized;
            _cachedGeneration = nextGeneration;
        }
        Changed?.Invoke();
    }

    private long CurrentGeneration() => SaveGenerations.GetValueOrDefault(_settingsKey, 0);

    private Dictionary<string, object?> Parameters()
        => HarnessSettings.Load(home).Plugins.GetValueOrDefault(Package)?.Parameters ?? [];
}

/** 参数快照: 默认值即「零配置可用」的形态。 */
public sealed record GuiSettingsSnapshot
{
    public string Theme { get; init; } = GuiSettings.ThemeDark;

    public string Language { get; init; } = "zh-CN";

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
