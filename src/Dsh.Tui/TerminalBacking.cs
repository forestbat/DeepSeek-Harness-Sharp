using System.Text;
using Dsh.Pty;

namespace Dsh.Tui;

/**
 * 终端窗格的底层会话: 本地 Dsh.Pty shell 会话(PtyHost), 或宿主里某个终端的窗格级订阅(跨进程远程)。
 * ShellPane 只依赖本契约做渲染/输入路由, 两种来源共用同一套 VT 渲染与按键编码。
 */
internal interface ITerminalBacking : IDisposable
{
    string Command { get; }

    int? ProcessId { get; }

    /** 底层 pty 标识(总览归属与窗格目录用)。 */
    string PtyId { get; }

    bool Exited { get; }

    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);

    void Resize(int rows, int columns);
}

/** 本进程 PTY 会话: 关闭窗格即结束 shell 进程(与 Splitting 开出的临时 shell 语义一致)。 */
internal sealed class LocalTerminalBacking(PtySession session) : ITerminalBacking
{
    public string Command => session.Command;

    public int? ProcessId => session.ProcessId;

    public string PtyId => session.Id.Value;

    public bool Exited => session.Status == PtySessionStatus.Exited;

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => session.ReadAsync(buffer, cancellationToken);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        => session.WriteAsync(data, cancellationToken);

    public void Resize(int rows, int columns)
    {
        try
        {
            session.Resize(rows, columns);
        }
        catch (Exception)
        {
            // 会话已退出时忽略尺寸同步失败
        }
    }

    public void Dispose()
    {
        try
        {
            PtyHost.Default.StopAsync(session.Id.Value).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // 关闭竞态(进程已退出)不阻塞 UI 拆卸
        }

        session.Dispose();
    }
}

