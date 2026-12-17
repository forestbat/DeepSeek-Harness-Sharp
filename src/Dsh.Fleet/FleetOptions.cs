using Dsh.Boot;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Fleet;

/**
 * How a client connects to its machines.
 * ClientName is shown by hosts as the one who answered an approval or question (for example "cli@laptop").
 * StartLocalHost starts the local host when its endpoint is not reachable; the composition root supplies it because only the host executable knows how to launch itself.
 * ArchiveFactory supplies a local release archive for a RID instead of downloading one (offline deployment).
 */
public sealed record FleetOptions
{
    public static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(30);
    /** 心跳间隔比 ssh 自己的 ServerAliveInterval(15s) 齐平: 我们不该比 ssh 更早判死。 */
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultHeartbeatTimeout = TimeSpan.FromSeconds(30);
    /** 连续这么多次心跳失败才判死: 业务挤在 rpc 通道上时, 一次迟到不等于主机没了。 */
    public const int DefaultHeartbeatFailureLimit = 2;

    public string ClientName { get; init; } = $"fleet@{Environment.MachineName}";

    public DeploySettings Deploy { get; init; } = new();

    public OutboundProxy LocalProxy { get; init; } = new();

    /** Acquires a shared route before this client's consumers start; disposal always awaits its release. */
    public Func<CancellationToken, ValueTask<IAsyncDisposable>>? AcquireOutboundRoute { get; init; }

    public Dsh.Boot.HarnessHome? LocalHome { get; init; }

    public ISshTransportAdapter? SshTransportAdapter { get; init; }

    /** Process-local DI/test override for the `wsl.exe` executable path; not exposed via user settings.yaml. */
    public string? WslExecutablePath { get; init; }

    public bool AutoReconnect { get; init; } = true;

    public TimeSpan InitialBackoff { get; init; } = DefaultInitialBackoff;

    public TimeSpan MaxBackoff { get; init; } = DefaultMaxBackoff;

    public TimeSpan HeartbeatInterval { get; init; } = DefaultHeartbeatInterval;

    public TimeSpan HeartbeatTimeout { get; init; } = DefaultHeartbeatTimeout;

    public int HeartbeatFailureLimit { get; init; } = DefaultHeartbeatFailureLimit;

    /** 连续失败(建连报错或心跳超时)达到该次数就停止密集重连, 0 表示不限; 由 settings.yaml 的 fleet.reconnect_max_attempts 提供。 */
    public int ReconnectMaxAttempts { get; init; } = ReconnectSettings.DefaultMaxAttempts;

    /** 停下之后每隔这么久再探一轮, 0 表示只等用户动作; 由 settings.yaml 的 fleet.reconnect_probe_seconds 提供。 */
    public TimeSpan ReconnectProbeInterval { get; init; } = ReconnectSettings.DefaultProbeInterval;

    /** 连接生命周期日志(状态迁移、断因、心跳延迟、重试次数); 为 null 时不记录。 */
    public Logger? Log { get; init; }

    /** 一次操作的时限: 建连(ssh 认证、握手、host.info、初始投影)与一次性操作(诊断一步、出口探测、远端命令); 由 fleet.timeout_seconds 提供。 */
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(FleetSettings.DefaultTimeoutSeconds);

    public Func<MachineSpec, CancellationToken, Task>? StartLocalHost { get; init; }

    public Func<DeploySettings, string, CancellationToken, Task<string>>? ArchiveFactory { get; init; }

    /** Exponential backoff: the initial delay doubled per consecutive failure, capped at MaxBackoff. */
    public TimeSpan Backoff(int failures)
    {
        var factor = Math.Pow(2, Math.Min(failures, MaxDoublings));
        return TimeSpan.FromTicks((long)Math.Min(MaxBackoff.Ticks, InitialBackoff.Ticks * factor));
    }

    /** Beyond this many doublings the delay is far above any sensible cap; it also keeps the factor finite. */
    private const int MaxDoublings = 30;
}
