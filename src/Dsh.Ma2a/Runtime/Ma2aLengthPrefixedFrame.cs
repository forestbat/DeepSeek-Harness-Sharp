using System.Buffers.Binary;
using Dsh.Ma2a.Runtime.Iroh;
using Dsh.Ma2a.Services;

namespace Dsh.Ma2a.Runtime;

internal readonly record struct LocalIpcFrame(ulong Correlation, byte[] Payload);

/** Framing and bidirectional stream relay helpers for Local IPC, Control, and Service streams. */
internal static class Ma2aLengthPrefixedFrame
{
    public static async Task<LocalIpcFrame?> ReadLocalAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[12];
        var read = await ReadHeaderOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (!read)
            return null;

        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
        if (length == 0 || length > Ma2aProtocolConstants.MaxLocalFrameBytes)
            throw new InvalidDataException($"Invalid local IPC frame length: {length}.");

        var correlation = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4, 8));
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new LocalIpcFrame(correlation, payload);
    }

    public static async Task WriteLocalAsync(Stream stream, ulong correlation, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > Ma2aProtocolConstants.MaxLocalFrameBytes)
            throw new InvalidDataException($"Local IPC response frame exceeds {Ma2aProtocolConstants.MaxLocalFrameBytes} bytes.");

        var packet = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), checked((uint)payload.Length));
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(4, 8), correlation);
        payload.Span.CopyTo(packet.AsSpan(12));
        await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]?> ReadControlAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await ReadHeaderOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (length == 0 || length > Ma2aProtocolConstants.MaxControlFrameBytes)
            throw new InvalidDataException($"Invalid control frame length: {length}.");

        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    public static async Task WriteControlAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length == 0 || payload.Length > Ma2aProtocolConstants.MaxControlFrameBytes)
            throw new InvalidDataException($"Control frame exceeds {Ma2aProtocolConstants.MaxControlFrameBytes} bytes.");

        var packet = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), checked((uint)payload.Length));
        payload.Span.CopyTo(packet.AsSpan(4));
        await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Ma2aServiceFrame?> TryReadServiceFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        if (!await ReadHeaderOrEofAsync(stream, header, cancellationToken).ConfigureAwait(false))
            return null;

        var kind = (Ma2aFrameKind)header[0];
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
        if (length > Ma2aProtocolConstants.MaxServicePayloadBytes)
            throw new InvalidDataException($"Service frame exceeds {Ma2aProtocolConstants.MaxServicePayloadBytes} bytes.");

        var payload = new byte[length];
        if (length > 0)
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return new Ma2aServiceFrame(kind, payload);
    }

    public static async Task WriteServiceFrameAsync(Stream stream, Ma2aServiceFrame frame, CancellationToken cancellationToken)
    {
        if (frame.Payload.Length > Ma2aProtocolConstants.MaxServicePayloadBytes)
            throw new InvalidDataException($"Outgoing service frame exceeds {Ma2aProtocolConstants.MaxServicePayloadBytes} bytes.");

        var packet = new byte[5 + frame.Payload.Length];
        packet[0] = (byte)frame.Kind;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(1, 4), checked((uint)frame.Payload.Length));
        frame.Payload.Span.CopyTo(packet.AsSpan(5));
        await stream.WriteAsync(packet, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /** Bidirectional relay between local IPC stream (after `stream_open` ACK) and remote `ma2a/service/1` bi-stream. */
    public static async Task RelayBidirectionalAsync(Stream localStream, IrohBiStream remoteStream, CancellationToken cancellationToken)
    {
        using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var upstream = PumpLocalToRemoteAsync(localStream, remoteStream, relayCts, cancellationToken);
        var downstream = PumpRemoteToLocalAsync(remoteStream, localStream, relayCts.Token);
        await Task.WhenAll(upstream, downstream).ConfigureAwait(false);
    }

    private static async Task PumpLocalToRemoteAsync(
        Stream localStream,
        IrohBiStream remoteStream,
        CancellationTokenSource relayCts,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[65_545];
        try
        {
            while (true)
            {
                var read = await localStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                await remoteStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try { await remoteStream.FinishSendAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
            // Once the local client disconnects, downstream can no longer deliver frames; cancel so the remote stream closes immediately.
            try { await relayCts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
        }
    }

    private static async Task PumpRemoteToLocalAsync(IrohBiStream remoteStream, Stream localStream, CancellationToken cancellationToken)
    {
        var buffer = new byte[65_545];
        try
        {
            while (true)
            {
                var read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                await localStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await localStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task<bool> ReadHeaderOrEofAsync(Stream stream, byte[] header, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < header.Length)
        {
            var count = await stream.ReadAsync(header.AsMemory(offset, header.Length - offset), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                if (offset == 0)
                    return false;
                throw new EndOfStreamException("Unexpected end of stream mid-frame.");
            }
            offset += count;
        }
        return true;
    }
}
