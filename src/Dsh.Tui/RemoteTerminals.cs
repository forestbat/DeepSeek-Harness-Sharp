using Dsh.Pty;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 终端不在本进程时, 界面要怎么列它、进它、给它发控制消息。
 *
 * 今天的实现只有一种: 终端由 host 持有(`IWorkspaceTerminals`)。这层留着是因为测试要能换成假实现,
 * 不想为了跑界面去起一个真宿主。
 */
internal interface IRemoteTerminals
{
    Task<IReadOnlyList<RemoteTerminal>> ListAsync();

    Task ControlSendAsync(string ptyId, string kind, int paneId, string payload);

    /** 进入某个终端的窗格级订阅: 先按窗格尺寸调整会话, 再订阅它的字节流。 */
    Task<ITerminalBacking> EnterAsync(string ptyId, int rows, int columns);
}

/**
 * 宿主里的终端: 列表来自宿主的会话表, 进入就是 attach 一条订阅, 尺寸走 `host.pty.resize`。
 * 控制消息(pane focus 之类)是常驻 TUI 的窗格协议, 宿主没有这一层, 因此是空实现。
 */
internal sealed class HostTerminals(IWorkspaceHost host) : IRemoteTerminals
{
    public async Task<IReadOnlyList<RemoteTerminal>> ListAsync()
    {
        var sessions = await host.ListHostSessionsAsync().ConfigureAwait(false);
        return
        [
            .. sessions
                .Where(session => session.Kind is HostSessionKinds.Terminal or HostSessionKinds.External)
                .Select(session => new RemoteTerminal
                {
                    Id = session.SessionId,
                    Command = session.Title ?? "",
                    Status = session.Status,
                    StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(session.CreatedAt),
                    AgentSessionId = session.Kind == HostSessionKinds.External ? session.AgentKind : null,
                })
        ];
    }

    public Task ControlSendAsync(string ptyId, string kind, int paneId, string payload) => Task.CompletedTask;

    public async Task<ITerminalBacking> EnterAsync(string ptyId, int rows, int columns)
    {
        // 先定尺寸再订阅: 首批快照就是窗格尺寸下的画面, 免得先按旧尺寸铺屏再重排。
        await host.Pty.ResizePtyAsync(ptyId, columns, rows).ConfigureAwait(false);
        var backing = new HostTerminalBacking(host.Pty, ptyId);
        backing.Attach();
        return backing;
    }
}

/** 没有连上宿主时(单独跑 UI 组件、单元测试)没有"外部终端"可列。 */
internal sealed class UnavailableTerminals : IRemoteTerminals
{
    public static readonly UnavailableTerminals Instance = new();

    public Task<IReadOnlyList<RemoteTerminal>> ListAsync() => Task.FromResult<IReadOnlyList<RemoteTerminal>>([]);

    public Task ControlSendAsync(string ptyId, string kind, int paneId, string payload) => Task.CompletedTask;

    public Task<ITerminalBacking> EnterAsync(string ptyId, int rows, int columns)
        => throw new InvalidOperationException($"pty {ptyId} belongs to a host this process is not connected to");
}



