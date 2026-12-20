using Dsh.Boot;
using Dsh.Lsp;
using Dsh.Transport;

namespace Dsh.Host;

internal static class HostStdio
{
    /**
     * LSP 的 stdio 帧以 `Content-Length: ` 开头(头部按 ASCII 写); 宿主自己的帧是 4 字节二进制长度前缀。
     * 于是"这次要服务谁"由**帧格式**决定, 不需要任何"长度上界"常量去猜首字节的数值范围。
     */
    private const string LspFrameHeader = "Content-Length:";

    public static async Task<int> RunAsync(HarnessHome home, string? token)
    {
        using var duplex = TransportConnection.FromStandardIo();
        var prefix = new byte[LspFrameHeader.Length];
        var read = 0;
        while (read < prefix.Length)
        {
            var got = await duplex.ReadAsync(prefix.AsMemory(read)).ConfigureAwait(false);
            if (got == 0)
                break;
            read += got;
        }
        using var input = new PrefixedStream(duplex, prefix[..read]);
        // 一个字节都没有: 对端连上就关了, 没有要服务的对象。
        if (read == 0)
            return 0;
        if (!LooksLikeLspFrame(prefix.AsSpan(0, read)))
        {
            await HostAutostart.EnsureRunningAsync(home, token).ConfigureAwait(false);
            await HostBridge.RunAsync(input, home.Root, CancellationToken.None).ConfigureAwait(false);
            return 0;
        }

        using var app = await ConfigBoot.Compose(new HarnessOptions(home, Directory.GetCurrentDirectory(), IsTui: false, Client: HarnessClientKinds.Host),
            Plugins.Generated.DshPluginCatalog.CreatePluginRuntime).ConfigureAwait(false);
        if (app.Ctx.Get<LspServer>(LspServer.ServiceName, false) is not { } server)
        {
            await Console.Error.WriteLineAsync("dsharp: LSP capability is not active; enable @deepseek-ai/dsh-lsp.");
            return 1;
        }
        return await server.RunStdioAsync(input, input).ConfigureAwait(false);
    }

    private static bool LooksLikeLspFrame(ReadOnlySpan<byte> prefix)
        => prefix.Length >= LspFrameHeader.Length
            && prefix[..LspFrameHeader.Length].SequenceEqual(System.Text.Encoding.ASCII.GetBytes(LspFrameHeader));

    /** 把判别时已经读掉的前缀字节先还回去, 之后落到真正的流上。 */
    private sealed class PrefixedStream(Stream inner, byte[] prefix) : Stream
    {
        private int _consumed;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (CopyPending(buffer) is { } pending) return pending;
            return inner.Read(buffer);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<int>(cancellationToken);
            if (buffer.IsEmpty) return ValueTask.FromResult(0);
            if (CopyPending(buffer.Span) is { } pending) return ValueTask.FromResult(pending);
            return inner.ReadAsync(buffer, cancellationToken);
        }
        /** 还有没还回去的前缀就只还它; 还完了返回 null, 让调用方去读真正的流。 */
        private int? CopyPending(Span<byte> buffer)
        {
            if (_consumed >= prefix.Length) return null;
            var take = Math.Min(buffer.Length, prefix.Length - _consumed);
            prefix.AsSpan(_consumed, take).CopyTo(buffer);
            _consumed += take;
            return take;
        }
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);
    }
}
