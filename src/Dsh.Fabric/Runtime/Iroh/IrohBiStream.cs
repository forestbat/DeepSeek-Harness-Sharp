namespace Dsh.Fabric.Runtime.Iroh;

/** Bridges an `iroh` `SendStream` + `RecvStream` pair to a standard .NET asynchronous `FabricPeerStream`. */
internal sealed class IrohBiStream(IrohNativeBindings native, nint sendStream, nint recvStream) : FabricPeerStream
{
    private const ulong ReadPollTimeoutMilliseconds = 250;
    private nint _sendStream = sendStream;
    private nint _recvStream = recvStream;
    private int _sendFinished;
    private int _disposed;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => Volatile.Read(ref _sendFinished) == 0;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (buffer.Length == 0)
            return 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recv = Volatile.Read(ref _recvStream);
            if (recv == 0)
                return 0;

            var rented = new byte[buffer.Length];
            var result = await Task.Run(
                () => native.ReadStreamTimeout(recv, rented, ReadPollTimeoutMilliseconds),
                cancellationToken).ConfigureAwait(false);

            if (result == -2)
                continue;
            if (result == -1)
                throw new IOException("Iroh receive stream failed.");
            if (result == 0)
                return 0;

            var count = checked((int)result);
            rented.AsSpan(0, count).CopyTo(buffer.Span);
            return count;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _sendFinished) != 0)
            throw new IOException("Cannot write after finishing the iroh send stream.");
        if (buffer.Length == 0)
            return;

        var copy = buffer.ToArray();
        var send = Volatile.Read(ref _sendStream);
        var status = await Task.Run(() => native.WriteStream(send, copy), cancellationToken).ConfigureAwait(false);
        if (status != IrohEndpointResult.Ok)
            throw new IOException($"Iroh send stream write failed: {status}");
    }

    public override Task FinishSendAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _sendFinished, 1) != 0)
            return Task.CompletedTask;
        var send = Interlocked.Exchange(ref _sendStream, 0);
        return send == 0
            ? Task.CompletedTask
            : Task.Run(() => native.FinishSendStream(send), CancellationToken.None);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (Interlocked.Exchange(ref _sendFinished, 1) == 0)
        {
            var send = Interlocked.Exchange(ref _sendStream, 0);
            if (send != 0)
                await Task.Run(() => native.FinishSendStream(send)).ConfigureAwait(false);
        }
        var recv = Interlocked.Exchange(ref _recvStream, 0);
        if (recv != 0)
            await Task.Run(() => native.FreeRecvStream(recv)).ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (Interlocked.Exchange(ref _sendFinished, 1) == 0)
        {
            var send = Interlocked.Exchange(ref _sendStream, 0);
            if (send != 0)
                native.FinishSendStream(send);
        }
        var recv = Interlocked.Exchange(ref _recvStream, 0);
        if (recv != 0)
            native.FreeRecvStream(recv);
        base.Dispose(disposing);
    }
}
