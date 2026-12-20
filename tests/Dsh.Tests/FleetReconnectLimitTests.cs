using Dsh.Boot;
using Dsh.Fleet;
using Dsh.Runtime;
using Dsh.Runtime.Logging;

namespace Dsh.Tests;

/**
 * 断线重连的上限来自 settings.yaml 的 fleet.reconnect_max_attempts, 且只有报错/心跳超时才算失败:
 * 连续失败触顶后停在离线等用户重试, 不能无限重连。这里用没有宿主进程的空 home 制造建连报错。
 */
[Collection(SerialProcessCollection.Name)]
public sealed class FleetReconnectLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Settings_ReadsTheReconnectLimitFromFleetSection()
    {
        var home = TempTree.CreateDirectory("reconnect-settings");
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.yaml"), "fleet:\n  machines: []\n  reconnect_max_attempts: 3\n");
            var config = new MachineStore(new HarnessHome(home)).Load();
            Assert.Equal(3, Assert.IsType<ReconnectSettings>(config.Reconnect).MaxAttempts);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    [Fact]
    public void Settings_ReadsTheProbeInterval_AndZeroDisablesTheProbe()
    {
        var home = TempTree.CreateDirectory("reconnect-probe-settings");
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.yaml"), "fleet:\n  machines: []\n  reconnect_probe_seconds: 15\n");
            var probe = Assert.IsType<ReconnectSettings>(new MachineStore(new HarnessHome(home)).Load().Reconnect).ProbeInterval;
            File.WriteAllText(Path.Combine(home, "settings.yaml"), "fleet:\n  machines: []\n  reconnect_probe_seconds: 0\n");
            var off = Assert.IsType<ReconnectSettings>(new MachineStore(new HarnessHome(home)).Load().Reconnect).ProbeInterval;
            Assert.Equal(TimeSpan.FromSeconds(15), probe);
            Assert.Equal(TimeSpan.Zero, off);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    /**
     * 触顶之后不再有密集重连, 但低频探测会按配置的间隔自己放行下一轮:
     * 用户什么都不做, 停止提示也应出现第二次。
     */
    [Fact]
    public async Task Reconnect_ProbesAgainAfterTheConfiguredInterval()
    {
        var home = TempTree.CreateDirectory("reconnect-probe");
        try
        {
            var options = new FleetOptions
            {
                ClientName = "reconnect-probe",
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectMaxAttempts = 2,
                ReconnectProbeInterval = TimeSpan.FromMilliseconds(200),
            };
            await using var connection = new MachineConnection(MachineSpec.Local(home, "dead"), options);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stops = 0;
            connection.StateChanged += _ =>
            {
                if (connection.Detail?.Contains("已停止重试", StringComparison.Ordinal) == true
                    && Interlocked.Increment(ref stops) == 2)
                    second.TrySetResult();
            };
            connection.Start();

            await second.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(2, Volatile.Read(ref stops));
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    /** 探测间隔配成 0 时只有用户动作能放行: 停在离线上等一段时间不应再出现第二次停止提示。 */
    [Fact]
    public async Task Reconnect_WithProbeDisabled_StaysParkedUntilTheUserActs()
    {
        var home = TempTree.CreateDirectory("reconnect-no-probe");
        try
        {
            var options = new FleetOptions
            {
                ClientName = "reconnect-no-probe",
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectMaxAttempts = 2,
                ReconnectProbeInterval = TimeSpan.Zero,
            };
            await using var connection = new MachineConnection(MachineSpec.Local(home, "dead"), options);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stops = 0;
            connection.StateChanged += _ =>
            {
                if (connection.Detail?.Contains("已停止重试", StringComparison.Ordinal) == true
                    && Interlocked.Increment(ref stops) == 1)
                    stopped.TrySetResult();
            };
            connection.Start();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            await Task.Delay(400, Ct);
            Assert.Equal(1, Volatile.Read(ref stops));
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    /**
     * 用户下一次动作就是复位入口: 触顶后不重启 GUI 也能重新连, 但重连次数本身仍受上限约束。
     */
    [Fact]
    public async Task Reconnect_ResumesWhenAUserActionWaitsForTheConnection()
    {
        var home = TempTree.CreateDirectory("reconnect-user-action");
        try
        {
            var options = new FleetOptions
            {
                ClientName = "reconnect-user-action",
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectMaxAttempts = 3,
            };
            await using var connection = new MachineConnection(MachineSpec.Local(home, "dead"), options);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.StateChanged += _ =>
            {
                if (connection.Detail?.Contains("已停止重试", StringComparison.Ordinal) == true)
                    stopped.TrySetResult();
            };
            connection.Start();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // 用户发起的等待会放行一轮重连: 状态表离开"已停止重试", 由用户自己取消等待。
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var waiting = connection.WaitConnectedAsync(cancel.Token);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline
                && connection.Detail?.Contains("已停止重试", StringComparison.Ordinal) == true)
                await Task.Delay(20, Ct);
            Assert.DoesNotContain("已停止重试", connection.Detail ?? "", StringComparison.Ordinal);

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    [Fact]
    public async Task Reconnect_StopsAfterTheConfiguredFailures_AndResumesOnRetry()
    {
        var home = TempTree.CreateDirectory("reconnect-limit");
        try
        {
            var options = new FleetOptions
            {
                ClientName = "reconnect-limit",
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectMaxAttempts = 3,
            };
            await using var connection = new MachineConnection(MachineSpec.Local(home, "dead"), options);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stops = 0;
            connection.StateChanged += _ =>
            {
                if (connection.Detail?.Contains("已停止重试", StringComparison.Ordinal) == true)
                {
                    Interlocked.Increment(ref stops);
                    stopped.TrySetResult();
                }
                else if (stopped.Task.IsCompleted)
                {
                    resumed.TrySetResult();
                }
            };
            connection.Start();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // 触顶之后不再有新的尝试: 停留一段时间, 停止提示只应出现过一次。
            await Task.Delay(300, Ct);
            Assert.Equal(1, Volatile.Read(ref stops));
            Assert.Equal(MachineConnectionState.Offline, connection.State);

            connection.RequestReconnect();
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    /** 同一建连失败连续重复时日志只保留首条、周期摘要与恢复; 状态事件仍逐次发出。 */
    [Fact]
    public async Task Reconnect_RepeatedSameFailure_AggregatesStateLogs()
    {
        var home = TempTree.CreateDirectory("reconnect-log-aggregate");
        try
        {
            using var logging = LoggingSetup.Create(new LoggingOptions { Level = "debug" });
            var ctx = new Context(logging);
            var options = new FleetOptions
            {
                ClientName = "reconnect-log-aggregate",
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectMaxAttempts = 0,
                Log = ctx.LoggerFor("fleet"),
            };
            await using var connection = new MachineConnection(MachineSpec.Local(home, "dead"), options);
            var transitions = 0;
            connection.StateChanged += _ => Interlocked.Increment(ref transitions);
            connection.Start();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && Volatile.Read(ref transitions) < 80)
                await Task.Delay(20, Ct);
            var stateChanges = Volatile.Read(ref transitions);
            Assert.True(stateChanges >= 80, $"expected repeated transition cycles, got {stateChanges}");
            var lines = logging.Memory.Snapshot()
                .Where(message => message.Text.Contains("machine dead:", StringComparison.Ordinal))
                .Select(message => message.Text)
                .ToList();
            Assert.Contains(lines, line => line.Contains("still failing after 20 reconnect attempts", StringComparison.Ordinal));
            Assert.True(lines.Count < stateChanges / 4, $"expected aggregated log lines, got {lines.Count} for {stateChanges} state changes");
        }
        finally
        {
            TempTree.Delete(home);
        }
    }
}