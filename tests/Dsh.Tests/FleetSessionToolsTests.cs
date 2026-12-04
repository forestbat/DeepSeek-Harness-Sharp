using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Fleet;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * machine_* 工具不能被一台连不上的机器拖死。
 *
 * 机器停在上限之后仍在等连接, 工具就一直挂到调用方取消, 最后只剩一句 "A task was canceled"。
 * 这里用没有宿主进程的空 home 造一台脱机机器: 列会话必须立刻把它的状态报出来。
 */
[Collection(SerialProcessCollection.Name)]
public sealed class FleetSessionToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sessions_ReportAnOfflineMachineInsteadOfWaitingForIt()
    {
        using var harness = new Harness();
        var offline = await harness.OfflineMachineAsync("offline-host");

        var answer = await harness.Execute(FleetSessionTools.SessionsTool, new { });

        var text = Assert.Single(answer);
        Assert.Contains("offline-host · 不可用 · 离线", text, StringComparison.Ordinal);
        Assert.Equal(MachineConnectionState.Offline, offline.State);
    }

    [Fact]
    public async Task Send_ToAnOfflineMachineFailsWithItsReason()
    {
        using var harness = new Harness();
        _ = await harness.OfflineMachineAsync("offline-host");

        var (succeeded, text) = await harness.ExecuteWithStatus(
            FleetSessionTools.SendTool,
            new { machine = "offline-host", text = "hello" });

        Assert.False(succeeded);
        Assert.Contains("offline-host 未连接: 离线", text, StringComparison.Ordinal);
    }

    /** 首轮建连也要有上限: 客户端迟迟不 settle 时按各机当前状态报告, 而不是一直等下去。 */
    [Fact]
    public async Task Sessions_GiveUpOnASlowFirstAttemptAndReportTheCurrentState()
    {
        using var harness = new Harness(new SessionToolSettings { ConnectWaitSeconds = 1 });
        harness.BlockSettle = true;
        _ = await harness.OfflineMachineAsync("offline-host");

        var started = DateTime.UtcNow;
        var answer = await harness.Execute(FleetSessionTools.SessionsTool, new { });

        Assert.Contains("offline-host · 不可用 · 离线", Assert.Single(answer), StringComparison.Ordinal);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "a blocked first attempt must not hold the call");
    }

    /** 一台机器一行: 底层错误自带换行, 不能把列表拆成几行。 */
    [Fact]
    public async Task Sessions_KeepOneLinePerMachineEvenWhenTheReasonWraps()
    {
        using var harness = new Harness();
        harness.Register(new StubMachine(
            "offline-host",
            MachineConnectionState.Offline,
            "连续 1 次重连失败，已停止重试（The path /home/runner/work does not exist\nActual value was /home/runner/work）"));

        var answer = await harness.Execute(FleetSessionTools.SessionsTool, new { });

        var line = Assert.Single(answer);
        Assert.Contains("offline-host · 不可用 · 离线 · 连续 1 次重连失败", line, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', line);
    }

    [Fact]
    public void Settings_ReadTheSessionToolThresholds()
    {
        var home = TempTree.CreateDirectory("session-tool-settings");
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.yaml"), """
                fleet:
                  machines: []
                  session_connect_wait_seconds: 3
                  session_list_limit: 7
                """);
            var config = new MachineStore(new HarnessHome(home)).Load();

            Assert.Equal(3, config.SessionTools!.ConnectWaitSeconds);
            Assert.Equal(7, config.SessionTools.ListLimit);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    [Fact]
    public void Settings_DefaultTheSessionToolThresholds()
    {
        var home = TempTree.CreateDirectory("session-tool-defaults");
        try
        {
            File.WriteAllText(Path.Combine(home, "settings.yaml"), "fleet:\n  machines: []\n");
            var defaults = new SessionToolSettings();

            Assert.Equal(defaults, new MachineStore(new HarnessHome(home)).Load().SessionTools);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly Context _ctx;
        private readonly ToolRuntime _tools;
        private readonly List<MachineConnection> _machines = [];
        private readonly string _home;
        private readonly SessionToolSettings _settings;
        private FleetSessionTools? _registration;

        public Harness(SessionToolSettings? settings = null)
        {
            _home = TempTree.CreateDirectory("fleet-session-tools");
            _settings = settings ?? new SessionToolSettings();
            _ctx = new Context();
            _ = new SystemPrompt(_ctx, new SystemPromptConfig());
            _tools = new ToolRuntime(_ctx);
        }

        /** true 时客户端的首轮 settle 永不结束, 用来验工具的等待上限。 */
        public bool BlockSettle { get; set; }

        public void Register(params IWorkspaceMachine[] machines)
            => _registration ??= new FleetSessionTools(
                _ctx,
                _settings,
                () => new FakeClient(machines) { BlockSettle = BlockSettle });

        /** 一台连不到宿主的机器: 空 home 没有宿主进程, 连一次就报错并停在离线。 */
        public async Task<IWorkspaceMachine> OfflineMachineAsync(string name)
        {
            var machine = Path.Combine(_home, name);
            Directory.CreateDirectory(machine);
            var connection = new MachineConnection(MachineSpec.Local(machine, name), new FleetOptions
            {
                ClientName = $"fleet-session-tools-{name}",
                InitialBackoff = TimeSpan.FromMilliseconds(1),
                MaxBackoff = TimeSpan.FromMilliseconds(1),
                ReconnectMaxAttempts = 1,
            });
            _machines.Add(connection);
            connection.Start();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (connection.State != MachineConnectionState.Offline
                || connection.Detail?.Contains("已停止重试", StringComparison.Ordinal) != true)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"machine never settled offline: {connection.State} · {connection.Detail}");
                await Task.Delay(20, Ct);
            }

            Register([.. _machines]);
            return connection;
        }

        public async Task<string[]> Execute(string tool, object arguments)
            => (await ExecuteWithStatus(tool, arguments)).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public async Task<(bool Succeeded, string Text)> ExecuteWithStatus(string tool, object arguments)
        {
            var result = await _tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create($"fleet-{Guid.NewGuid():N}"),
                Name = tool,
                Arguments = JsonSerializer.SerializeToElement(arguments),
                Signal = Ct,
            });
            var text = string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));
            if (result.IsError)
                return (false, text);
            var value = Assert.IsType<ToolExecutionResult.Success>(result).Value;
            return (value.GetProperty("ok").GetBoolean(), value.GetProperty("text").GetString() ?? text);
        }

        public void Dispose()
        {
            _registration?.Dispose();
            foreach (var machine in _machines)
                machine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            TempTree.Delete(_home);
        }
    }

    private sealed class FakeClient(IReadOnlyList<IWorkspaceMachine> machines) : IWorkspaceClient
    {
        public Task WhenDisposed => Task.CompletedTask;
        public event Action? Changed { add { } remove { } }
        public IReadOnlyList<IWorkspaceMachine> Machines { get; } = machines;
        public IWorkspaceMachine? Find(string name) => Machines.FirstOrDefault(machine => machine.Machine.Name == name);
        public void Start() { }

        public Task WaitSettledAsync(CancellationToken cancellationToken)
            => BlockSettle
                ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                : Task.WhenAll(Machines.Select(machine => machine.WaitSettledAsync(cancellationToken)));

        public bool BlockSettle { get; init; }

        public IReadOnlyList<FleetMachineStatus> Statuses() => [];
        public IReadOnlyList<FleetSession> Sessions() => [];
        public IReadOnlyList<FleetMachineGroup> Groups() => [];
        public IReadOnlyList<FleetPendingItem> Pending() => [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /** 只要状态与错误文本的机器: 其余成员在离线用例里不会被读到。 */
    private sealed class StubMachine(string name, MachineConnectionState state, string? detail) : IWorkspaceMachine
    {
        public MachineSpec Machine { get; } = MachineSpec.Local(name: name);
        public MachineConnectionState State { get; } = state;
        public string? Detail { get; } = detail;
        public HostInfo? Info => null;
        public HostHelloResponse? Hello => null;
        public IReadOnlyList<RemoteSessionSummary> Sessions => [];
        public RemotePendingList Pending => throw new NotSupportedException();
        public RemoteNotifyPage? Notifications => null;
        public int UnreadNotifications => 0;
        public IWorkspaceMachineNetwork Network => throw new NotSupportedException();
        public event Action<IWorkspaceMachine>? StateChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? SessionsChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? PendingChanged { add { } remove { } }
        public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged { add { } remove { } }
        public void Start() { }
        public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
            Func<IWorkspaceHost, CancellationToken, Task>? prepare = null)
            => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
