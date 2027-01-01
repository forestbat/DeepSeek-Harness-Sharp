using System.IO.Compression;
using System.Text;
using Dsh.Core;

namespace Dsh.Persistence;

/**
 * 扫一份日志里**指定类型**的记录: 复用一块解压缓冲, 逐行只看前缀挑出命中的类型, 其余记录一个字节都不复制。
 *
 * 为什么要有它: 一份大日志的绝大部分是流式 chunk, 而想要的记录只占其中极少数;
 * 为那几类记录把整份日志解成事件代价随日志长度增长, 而这里非命中的行连 JSON 都不进。
 * 每路一条扫描器、一块缓冲用到底, 于是 GC 不再是最贵的一项。
 */
public sealed class SessionRecordScanner
{
    private readonly string[] _types;
    private readonly byte[][] _typeBytes;
    private byte[] _plain = [];

    /** types: 要收的类型名(如 `user/message`): 只有这些类型的记录会被解成事件。 */
    public SessionRecordScanner(params string[] types)
    {
        _types = types;
        _typeBytes = [.. types.Select(Encoding.UTF8.GetBytes)];
    }

    /**
     * 扫一帧(压缩字节): 把它覆盖的 [fromSeq, toSeqExclusive) 里命中类型的记录交给 onEvent。
     *
     * 交出去的事件只在回调期间有效: 它的记录字节指向这块会被下一帧复用的解压缓冲。
     * 要把它留到扫描之后, 用 `ScanOwned`(事件自带一份记录字节)。
     */
    public void Scan(ReadOnlySpan<byte> frameBytes, long fromSeq, long toSeqExclusive, Action<SessionEvent> onEvent,
        CancellationToken cancellationToken = default)
        => ScanCore(frameBytes, fromSeq, toSeqExclusive, onEvent, copyRecord: false, cancellationToken);

    /** 与 `Scan` 相同, 但事件自带一份记录字节: 缓冲被复用之后仍然可读。 */
    public void ScanOwned(ReadOnlySpan<byte> frameBytes, long fromSeq, long toSeqExclusive, List<SessionEvent> into,
        CancellationToken cancellationToken = default)
        => ScanCore(frameBytes, fromSeq, toSeqExclusive, into.Add, copyRecord: true, cancellationToken);

    private void ScanCore(ReadOnlySpan<byte> frameBytes, long fromSeq, long toSeqExclusive, Action<SessionEvent> onEvent,
        bool copyRecord, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ZstandardDecoder.TryGetMaxDecompressedLength(frameBytes, out var max) && max is > 0 and <= int.MaxValue
            && TryDecompressIntoBuffer(frameBytes, (int)max, out var written))
        {
            ScanPlain(_plain.AsMemory(0, written), fromSeq, toSeqExclusive, onEvent, copyRecord);
            return;
        }
        // 帧头没声明明文长度/声明不可信: 走带校验的通用解压, 坏帧照样抛。
        ScanPlain(ZstdFrames.DecompressFrame(frameBytes, 0), fromSeq, toSeqExclusive, onEvent, copyRecord);
    }

    private bool TryDecompressIntoBuffer(ReadOnlySpan<byte> frameBytes, int plaintextBytes, out int written)
    {
        if (_plain.Length < plaintextBytes)
            _plain = new byte[plaintextBytes];
        return ZstandardDecoder.TryDecompress(frameBytes, _plain.AsSpan(0, plaintextBytes), out written)
            && written == plaintextBytes;
    }

    private void ScanPlain(ReadOnlyMemory<byte> plain, long fromSeq, long toSeqExclusive, Action<SessionEvent> onEvent,
        bool copyRecord)
    {
        var span = plain.Span;
        var lineStart = 0;
        while (lineStart < span.Length)
        {
            var newline = span[lineStart..].IndexOf((byte)'\n');
            if (newline < 0)
                break;
            var line = plain.Slice(lineStart, newline);
            lineStart += newline + 1;
            if (line.IsEmpty || !ChunkRows.MightBeRecordOfType(line.Span, _typeBytes))
                continue;
            SessionEvent? sessionEvent;
            try
            {
                // 命中的记录: 要留下时才复制记录字节(帧字节马上会被下一帧的解压覆写)。
                sessionEvent = ChunkRows.AsEventOfType(copyRecord ? line.ToArray() : line, _types);
            }
            catch (FormatException)
            {
                // 一条记录读不出来就是损伤, 不是"整份日志有毒": 损坏的记录本来也不在收的这几类里。
                continue;
            }
            if (sessionEvent is null || sessionEvent.Seq < fromSeq || sessionEvent.Seq >= toSeqExclusive)
                continue;
            onEvent(sessionEvent);
        }
    }
}
