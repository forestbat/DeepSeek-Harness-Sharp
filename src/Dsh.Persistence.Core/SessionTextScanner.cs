using System.IO.Compression;
using Dsh.Core;

namespace Dsh.Persistence;

/**
 * 扫一份日志里的正文事件的工作区: 复用一块解压缓冲, 逐行只看前缀挑出正文记录, 当场解成待索引的行。
 *
 * 为什么要有它: 一份大日志是几十万个小帧、几 GB 明文, 九成以上是流式 chunk(全文索引不收)。
 * 每帧新开一块明文数组、为每个正文事件再拷一份记录字节, 整库扫一遍就是几 GB 的垃圾 —— GC 反而成了最贵的一项;
 * 这里每路一条扫描器、一块缓冲用到底, 非正文行一个字节都不复制。
 */
public sealed class SessionTextScanner
{
    private byte[] _plain = [];

    /** 扫一帧(压缩字节): 把它覆盖的 [fromSeq, toSeqExclusive) 里的正文事件收进 entries。 */
    public void Scan(ReadOnlySpan<byte> frameBytes, long fromSeq, long toSeqExclusive, List<SessionTextEntry> entries,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ZstandardDecoder.TryGetMaxDecompressedLength(frameBytes, out var max) && max is > 0 and <= int.MaxValue
            && TryDecompressIntoBuffer(frameBytes, (int)max, out var written))
        {
            ScanPlain(_plain.AsMemory(0, written), fromSeq, toSeqExclusive, entries);
            return;
        }
        // 帧头没声明明文长度/声明不可信: 走带校验的通用解压, 坏帧照样抛。
        ScanPlain(ZstdFrames.DecompressFrame(frameBytes, 0), fromSeq, toSeqExclusive, entries);
    }

    private bool TryDecompressIntoBuffer(ReadOnlySpan<byte> frameBytes, int plaintextBytes, out int written)
    {
        if (_plain.Length < plaintextBytes)
            _plain = new byte[plaintextBytes];
        return ZstandardDecoder.TryDecompress(frameBytes, _plain.AsSpan(0, plaintextBytes), out written)
            && written == plaintextBytes;
    }

    private static void ScanPlain(ReadOnlyMemory<byte> plain, long fromSeq, long toSeqExclusive, List<SessionTextEntry> entries)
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
            if (line.IsEmpty || !ChunkRows.MightBeTextRecord(line.Span))
                continue;
            if (ChunkRows.AsTextEvent(line) is not { } sessionEvent)
                continue;
            if (sessionEvent.Seq < fromSeq || sessionEvent.Seq >= toSeqExclusive)
                continue;
            // 负载就在这块明文里按需解出来, 转成正文行之后事件对象与切片都可以扔掉(缓冲马上会被下一帧复用)。
            var text = SessionEventText.Of(sessionEvent.Data);
            if (text.Length > 0)
                entries.Add(new SessionTextEntry(sessionEvent.Seq, sessionEvent.Type, text));
        }
    }
}
