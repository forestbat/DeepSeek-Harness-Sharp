using System.IO.Pipelines;
using Dsh.Pty;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 终端从哪来: 本进程的 `PtyHost`, 还是 host 的 `IWorkspaceTerminals`。
 *
 * TUI 只负责画和转按键; 终端归 host 之后, 关掉 TUI 不会带走它, GUI 也能看到同一个终端。
 */
internal interface ITerminalProvider
{
    Task<ITerminalBacking> StartAsync(PtyStartInfo info, CancellationToken cancellationToken);

    /** 按 id 接管一个已在运行的终端; 找不到返回 null。 */
    Task<ITerminalBacking?> AttachAsync(string ptyId, CancellationToken cancellationToken);

    IReadOnlyList<PtySessionInfo> List();
}

/** 本进程持有终端(没有 host 的形态: 截图、捕获计划、本地调试)。 */
internal sealed class LocalTerminalProvider : ITerminalProvider
{
    public static readonly LocalTerminalProvider Instance = new();

    public async Task<ITerminalBacking> StartAsync(PtyStartInfo info, CancellationToken cancellationToken)
        => new LocalTerminalBacking(await PtyHost.Default.StartAsync(info, cancellationToken: cancellationToken).ConfigureAwait(false));

    public Task<ITerminalBacking?> AttachAsync(string ptyId, CancellationToken cancellationToken)
        => Task.FromResult<ITerminalBacking?>(
            PtyHost.Default.Get(ptyId) is { } session ? new LocalTerminalBacking(session) : null);

    public IReadOnlyList<PtySessionInfo> List() => PtyHost.Default.List();
}

/** 终端由 host 持有: 关窗只断开本进程的订阅。 */
internal sealed class HostTerminalProvider(IWorkspaceTerminals terminals) : ITerminalProvider
{
    public async Task<ITerminalBacking> StartAsync(PtyStartInfo info, CancellationToken cancellationToken)
    {
        var ptyId = await terminals.StartPtyAsync(
            new RemotePtyStartRequest(
                info.FileName,
                [.. info.Arguments],
                info.WorkingDirectory,
                info.Columns,
                info.Rows,
                Environment: Environment(info.Environment)),
            cancellationToken).ConfigureAwait(false);
        return await AttachAsync(ptyId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"host started pty {ptyId} but does not let this client attach to it");
    }

    public async Task<ITerminalBacking?> AttachAsync(string ptyId, CancellationToken cancellationToken)
    {
        var backing = new HostTerminalBacking(terminals, ptyId);
        try
        {
            backing.Attach();
            await Task.Yield();
            return backing;
        }
        catch (Exception)
        {
            backing.Dispose();
            return null;
        }
    }

    /** 列表由 host 的会话表提供(见 ChatWindow 的总览), 这里只管单个终端的接管。 */
    public IReadOnlyList<PtySessionInfo> List() => [];

    private static IReadOnlyDictionary<string, string>? Environment(IReadOnlyDictionary<string, string?>? environment)
        => environment is null
            ? null
            : environment.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!);
}

/**
 * host 里的终端在本进程的替身: 输入写回 host, 输出是本进程收到的一条订阅。
 * 区别只在传输: 终端在宿主里时走 host 的 JSON-RPC, 在本进程时直接挂在 PtyHost 上。
 */
internal sealed class HostTerminalBacking(IWorkspaceTerminals terminals, string ptyId) : ITerminalBacking
{
    private readonly Pipe _input = new();
    private readonly Pipe _output = new();
    private readonly CancellationTokenSource _lifetime = new();

    public string Command => ptyId;

    public int? ProcessId => null;

    public string PtyId => ptyId;

    public bool Exited { get; private set; }

    /** 订阅在后台跑: 它一直阻塞到那个终端结束, 界面这边只按流读写。 */
    public void Attach()
        => _ = Task.Run(async () =>
        {
            try
            {
                await terminals.AttachPtyAsync(ptyId, _input.Reader.AsStream(), _output.Writer.AsStream(), _lifetime.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 宿主断开或终端已结束: 下面的收尾即可。
            }
            finally
            {
                Exited = true;
                await _output.Writer.CompleteAsync().ConfigureAwait(false);
            }
        }, CancellationToken.None);

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _output.Reader.AsStream().ReadAsync(buffer, cancellationToken);

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        await _input.Writer.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await _input.Writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Resize(int rows, int columns)
        => _ = Task.Run(async () =>
        {
            try
            {
                await terminals.ResizePtyAsync(ptyId, columns, rows, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 终端已结束: 尺寸同步失败不影响收尾。
            }
        }, CancellationToken.None);

    public void Dispose()
    {
        _lifetime.Cancel();
        Exited = true;
        _lifetime.Dispose();
    }
}




