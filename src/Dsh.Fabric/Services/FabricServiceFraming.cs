using System.Buffers.Binary;

namespace Dsh.Fabric.Services;

/// <summary>Bounds the native service payload before allocation or reading.</summary>
public static class FabricServiceFraming
{
    private const int HeaderLength = 5;

    public static async Task<FabricServiceFrame> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderLength];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var kind = (FabricFrameKind)header[0];
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
        FabricServiceSession.ValidateLength(kind, length);
        var payload = new byte[(int)length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return new FabricServiceFrame(kind, payload);
    }
}
