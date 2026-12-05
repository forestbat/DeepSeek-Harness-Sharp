using Dsh.Boot;
using Dsh.Fleet;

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

            await connection.RetryAsync();
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }
}