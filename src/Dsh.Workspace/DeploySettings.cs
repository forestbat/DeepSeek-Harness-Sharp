namespace Dsh.Workspace;

/** Where the release archive is downloaded during automatic deployment. */
public static class DownloadVia
{
    /** Let the remote download first, fall back to downloading locally and uploading with scp. */
    public const string Auto = "auto";

    /** Download locally and upload with scp. */
    public const string Client = "client";

    /** Only let the remote download. */
    public const string Server = "server";
}

/**
 * Automatic remote deployment preferences, shared by every SSH machine.
 * ReleaseVersion is "latest" or a tag (with or without the v prefix); ServerProxy is only used for remote deployment downloads.
 */
public sealed record DeploySettings
{
    /** The default release source (same as scripts/install.sh). */
    public const string DefaultReleaseBaseUrl = "https://github.com/forestbat/DeepSeek-Harness-Sharp/releases";

    public const string LatestVersion = "latest";

    public bool AutoDeploy { get; init; } = true;

    public string ReleaseBaseUrl { get; init; } = DefaultReleaseBaseUrl;

    public string ReleaseVersion { get; init; } = LatestVersion;

    public string Via { get; init; } = DownloadVia.Auto;

    public string? ServerProxy { get; init; }
}

/** 断线重连策略: 连续失败(建连报错或心跳超时)达到 MaxAttempts 就停止密集重连, 0 表示不限。正常断开不计入。 */
public sealed record ReconnectSettings
{
    public const int DefaultMaxAttempts = 12;

    public static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromMilliseconds(500);

    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(30);

    private const int MaxBackoffDoublings = 30;

    /** 触顶后每隔这么久再试一轮(只探可达性), 0 表示就此停下等用户动作。 */
    public static readonly TimeSpan DefaultProbeInterval = TimeSpan.FromSeconds(60);

    public int MaxAttempts { get; init; } = DefaultMaxAttempts;

    public TimeSpan ProbeInterval { get; init; } = DefaultProbeInterval;

    public static TimeSpan Backoff(int failures)
        => Backoff(DefaultInitialBackoff, DefaultMaxBackoff, failures);

    public static TimeSpan Backoff(TimeSpan initial, TimeSpan max, int failures)
    {
        var factor = Math.Pow(2, Math.Min(Math.Max(0, failures), MaxBackoffDoublings));
        return TimeSpan.FromTicks((long)Math.Min(max.Ticks, initial.Ticks * factor));
    }
}

/** machine_* 工具的阈值: 一台连不上的机器最多等多久, 一次最多列多少会话。 */
public sealed record SessionToolSettings
{
    public const int DefaultConnectWaitSeconds = 20;
    public const int DefaultListLimit = 40;
    public static readonly TimeSpan DefaultConnectWait = TimeSpan.FromSeconds(DefaultConnectWaitSeconds);

    public int ConnectWaitSeconds { get; init; } = DefaultConnectWaitSeconds;

    public int ListLimit { get; init; } = DefaultListLimit;

    public TimeSpan ConnectWait => TimeSpan.FromSeconds(ConnectWaitSeconds);

    public bool IsDefault => this == new SessionToolSettings();
}

/** The persisted fleet configuration: the SSH and extra local machines (the default local machine is implicit) and the deployment preferences. */
public sealed record FleetConfig(
    IReadOnlyList<MachineSpec> Machines,
    DeploySettings Deploy,
    ReconnectSettings? Reconnect = null,
    SessionToolSettings? SessionTools = null,
    TimeSpan? Timeout = null)
{
    public static FleetConfig Empty { get; } = new([], new DeploySettings());

    /** The implicit local machine followed by the configured ones. */
    public IReadOnlyList<MachineSpec> AllMachines() => [MachineSpec.Local(), .. Machines];

    public MachineSpec? Find(string name) => AllMachines().FirstOrDefault(machine => string.Equals(machine.Name, name, StringComparison.Ordinal));
}