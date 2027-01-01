using System.Text;
using Dsh.Pty;

namespace Dsh.Tests;

/**
 * PTY 用例共用的"读到标记为止": 逐块读, 出现标记就提前返回; 超时或流结束也把已读到的文本还给调用方去断言。
 * 会话、订阅、控制台流三处的取块方式不同(ReadAsync / Channel / Stream), 等待语义只有这一份。
 */
internal static class TestPtyReadUntil
{
    /** 一次读的最大字节数, 与产品侧各读取点一致; 只是取块粒度, 不是等待判据。 */
    private const int ReadBufferBytes = 4096;

    /** 从会话输出读(并发读也安全: 每次 ReadAsync 从产品的待读缓冲取一块)。 */
    public static async Task<string> ReadAsync(PtySession session, string marker, TimeSpan timeout)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeoutSource.CancelAfter(timeout);
        var text = new StringBuilder();
        var buffer = new byte[ReadBufferBytes];
        try
        {
            while (!Reached(text, marker))
            {
                var read = await session.ReadAsync(buffer, timeoutSource.Token);
                if (read == 0)
                    break;
                text.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException)
        {
        }
        return text.ToString();
    }

    /** 从窗格订阅的输出通道读(订阅不独占会话, 别处仍在为同一会话取块)。 */
    public static async Task<string> ReadAsync(PtySessionSubscription subscription, string marker, TimeSpan timeout)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeoutSource.CancelAfter(timeout);
        var text = new StringBuilder();
        try
        {
            while (!Reached(text, marker))
            {
                if (!await subscription.Output.WaitToReadAsync(timeoutSource.Token))
                    break;
                while (subscription.Output.TryRead(out var chunk))
                    text.Append(Encoding.UTF8.GetString(chunk));
            }
        }
        catch (OperationCanceledException)
        {
        }
        return text.ToString();
    }

    /** 直接从控制台输出流读(ConPty 子进程的直连流, 不经过 PtySession)。 */
    public static async Task<string> ReadAsync(Stream stream, string marker, CancellationToken cancellationToken)
    {
        var buffer = new byte[ReadBufferBytes];
        var text = new List<byte>();
        while (!Encoding.UTF8.GetString(text.ToArray()).Contains(marker, StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            text.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        return Encoding.UTF8.GetString(text.ToArray());
    }

    private static bool Reached(StringBuilder text, string marker)
        => text.ToString().Contains(marker, StringComparison.Ordinal);
}