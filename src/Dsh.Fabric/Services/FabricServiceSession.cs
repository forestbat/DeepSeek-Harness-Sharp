using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Text.Json.Nodes;

namespace Dsh.Fabric.Services;

public enum FabricFrameKind : byte { Open = 1, Accept, Reject, Data, End, Control, Outcome, Cancel }

public readonly record struct FabricServiceFrame(FabricFrameKind Kind, ReadOnlyMemory<byte> Payload)
{
    public JsonNode? DecodeCbor() => FabricCbor.Decode(Payload);
    public byte Channel => Kind is FabricFrameKind.Data or FabricFrameKind.End
        ? Payload.Span[0] : throw new InvalidOperationException("Frame has no channel.");
    public ReadOnlyMemory<byte> Data => Kind is FabricFrameKind.Data
        ? Payload[1..] : throw new InvalidOperationException("Frame has no channel data.");
}

/// <summary>Distinguishes a refusal before admission from a failed or indeterminate operation.</summary>
public sealed class FabricServiceException(byte status, bool rejected, string message, Exception? inner = null)
    : IOException($"{message} (status: {status}, rejected: {rejected}).", inner)
{
    public byte Status { get; } = status;
    public bool Rejected { get; } = rejected;
    public bool OutcomeUnknown => Status == 10;
}

/// <summary>One native operation, with independent serialized reads and writes and no semantic retry.</summary>
public sealed class FabricServiceSession : IAsyncDisposable
{
    public const int MaximumDataLength = 65_536;
    private const int HeaderLength = 5;
    private const int MaximumHeaderPayload = 16_384;
    private const byte InvalidInputStatus = 2;
    private const byte OutcomeUnknownStatus = 10;
    private readonly Stream _stream;
    private readonly bool _opaqueControls;
    private readonly FabricServiceResponseState _response;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly byte[] _writeHeader = new byte[HeaderLength + 1];
    private readonly HashSet<byte> _endedInputs = [];
    private readonly HashSet<byte> _endedOutputs = [];
    private bool _accepted;
    private volatile bool _terminal;
    private bool _writeFailed;
    private bool _disposed;

    internal FabricServiceSession(Stream stream, string service, JsonNode body)
        : this(stream, service, new FabricServiceResponseState(service, body)) { }

    private FabricServiceSession(Stream stream, string service, FabricServiceResponseState response)
    {
        _stream = stream;
        Service = service;
        _opaqueControls = service == "service";
        _response = response;
    }

    public string Service { get; }
    public bool IsTerminal => _terminal;

    public static async Task<FabricServiceSession> OpenAsync(FabricClient client, string targetEndpointId,
        string service, string requestId, JsonNode body, CancellationToken cancellationToken = default)
    {
        var payload = EncodeOpen(targetEndpointId, service, requestId, body);
        var response = new FabricServiceResponseState(service, body);
        var stream = await client.OpenServiceStreamAsync(targetEndpointId, service, requestId, cancellationToken);
        var session = new FabricServiceSession(stream, service, response);
        try
        {
            await session.WriteAsync(FabricFrameKind.Open, payload, cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    public static byte[] EncodeOpen(string targetEndpointId, string service, string requestId, JsonNode body)
    {
        var endpoint = DecodeIdentifier(targetEndpointId, 32);
        var request = DecodeIdentifier(requestId, 16);
        var code = service switch
        {
            "files" => 2, "transfer" => 3, "exec" => 4, "shell" => 5,
            "proxy" => 6, "process" => 7, "agent" => 8, "service" => 9,
            _ => throw new ArgumentException("Unknown Fabric service family.", nameof(service))
        };
        var header = new JsonObject
        {
            ["0"] = new JsonArray(1, 0), ["1"] = FabricCbor.Bytes(request),
            ["2"] = FabricCbor.Bytes(endpoint), ["3"] = code, ["4"] = body.DeepClone()
        };
        var payload = FabricCbor.Encode(header);
        ValidateLength(FabricFrameKind.Open, payload.Length);
        return payload;
    }

    public static byte[] DecodeIdentifier(string value, int byteLength)
    {
        if (value.Length != byteLength * 2 || value.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Fabric identifiers require canonical lowercase hexadecimal.", nameof(value));
        return Convert.FromHexString(value);
    }

    public async Task<FabricServiceFrame> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _readGate.WaitAsync(cancellationToken);
        try
        {
            if (_terminal) throw new InvalidOperationException("The service operation has ended.");
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await ReadIncomingAsync(cancellationToken);
        }
        finally { _readGate.Release(); }
    }

    private async Task<FabricServiceFrame> ReadIncomingAsync(CancellationToken cancellationToken)
    {
        try
        {
            var frame = await FabricServiceFraming.ReadAsync(_stream, cancellationToken);
            ValidateIncoming(frame);
            return frame;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException or CborContentException
            or InvalidOperationException or FormatException or OverflowException or ArgumentException)
        {
            await DisposeAsync();
            if (error is OperationCanceledException or FabricServiceException) throw;
            var malformed = error is not IOException || error is InvalidDataException;
            throw new FabricServiceException(malformed ? InvalidInputStatus : OutcomeUnknownStatus, false,
                malformed ? "The service sent an invalid response." : "Service stream ended without a terminal outcome.", error);
        }
    }

    private void ValidateIncoming(FabricServiceFrame frame)
    {
        if (!_accepted && frame.Kind is not (FabricFrameKind.Accept or FabricFrameKind.Reject or FabricFrameKind.Outcome))
            throw new InvalidDataException("Expected service admission or terminal response.");
        switch (frame.Kind)
        {
            case FabricFrameKind.Accept:
                if (_accepted) throw new InvalidDataException("Repeated service admission.");
                _response.ValidateAccept(frame.DecodeCbor());
                _accepted = true;
                break;
            case FabricFrameKind.Reject:
                if (_accepted) throw new InvalidDataException("A service cannot reject after admission.");
                ValidateStatus(frame.Payload.Span[0]);
                _terminal = true;
                throw new FabricServiceException(frame.Payload.Span[0], true, "Target refused the service operation.");
            case FabricFrameKind.Outcome: ValidateOutcome(frame); break;
            case FabricFrameKind.Data or FabricFrameKind.End:
                _response.ValidateFrame(frame);
                if (frame.Channel > 2 || _endedOutputs.Contains(frame.Channel))
                    throw new InvalidDataException("Unknown or ended service channel.");
                if (frame.Kind == FabricFrameKind.End) _endedOutputs.Add(frame.Channel);
                break;
            case FabricFrameKind.Control:
                _response.ValidateFrame(frame);
                if (!_opaqueControls) frame.DecodeCbor();
                break;
            default: throw new InvalidDataException("Invalid server service frame.");
        }
    }

    private void ValidateOutcome(FabricServiceFrame frame)
    {
        var envelope = frame.DecodeCbor() as JsonObject ?? throw new InvalidDataException("Invalid service outcome.");
        if (envelope.Count != 2 || !envelope.ContainsKey("1")) throw new InvalidDataException("Invalid service outcome envelope.");
        var status = envelope["0"]?.GetValue<ulong>() ?? throw new InvalidDataException("Missing service status.");
        if (status > byte.MaxValue) throw new InvalidDataException("Invalid service status.");
        if (status != 0)
        {
            ValidateStatus((byte)status);
            if (envelope["1"] is not null) throw new InvalidDataException("Failed outcome must have a null result.");
            _terminal = true;
            throw new FabricServiceException((byte)status, false, "Service operation failed.");
        }
        _response.ValidateSuccess(envelope["1"]);
        _terminal = true;
    }

    private static void ValidateStatus(byte status)
    {
        if (status is not (>= 1 and <= 10 or >= 16 and <= 26 or >= 32 and <= 34 or 48 or >= 64 and <= 66
            or >= 80 and <= 84 or >= 96 and <= 101))
            throw new InvalidDataException("Unknown service status.");
    }

    /// <summary>Sends data from the supplied memory, which must remain unchanged until the operation completes.</summary>
    public async Task SendDataAsync(byte channel, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (channel > 2 || _endedInputs.Contains(channel)) throw new InvalidOperationException("Channel is unavailable for input.");
            if (_response.IsHostedCall && channel != 0) throw new InvalidOperationException("Hosted input must use channel 0.");
            if (!_accepted) throw new InvalidOperationException("Read service admission before sending data.");
            while (!bytes.IsEmpty)
            {
                var count = Math.Min(bytes.Length, MaximumDataLength);
                await WriteFrameAsync(FabricFrameKind.Data, bytes[..count], cancellationToken, dataChannel: channel);
                bytes = bytes[count..];
            }
        }
        finally { _writeGate.Release(); }
    }

    public async Task EndAsync(byte channel = 0, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (_response.IsHostedCall && channel != 0) throw new InvalidOperationException("Hosted input must use channel 0.");
            if (!_accepted || channel > 2 || !_endedInputs.Add(channel)) throw new InvalidOperationException("Channel cannot be ended.");
            await WriteFrameAsync(FabricFrameKind.End, new byte[] { channel }, cancellationToken);
        }
        finally { _writeGate.Release(); }
    }

    public Task ControlAsync(JsonNode control, CancellationToken cancellationToken = default)
    {
        if (!_accepted) throw new InvalidOperationException("Read service admission before sending control.");
        return WriteAsync(FabricFrameKind.Control, FabricCbor.Encode(control), cancellationToken);
    }

    /// <summary>Sends control bytes from memory that must remain unchanged until the operation completes.</summary>
    public Task ControlBytesAsync(ReadOnlyMemory<byte> control, CancellationToken cancellationToken = default)
    {
        if (!_accepted || !_response.IsHostedCall)
            throw new InvalidOperationException("Opaque controls require an admitted hosted service call.");
        return WriteAsync(FabricFrameKind.Control, control, cancellationToken);
    }

    public Task CancelAsync(CancellationToken cancellationToken = default)
        => WriteAsync(FabricFrameKind.Cancel, ReadOnlyMemory<byte>.Empty, cancellationToken);

    private async Task WriteAsync(FabricFrameKind kind, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try { await WriteFrameAsync(kind, payload, cancellationToken); }
        finally { _writeGate.Release(); }
    }

    private async Task WriteFrameAsync(FabricFrameKind kind, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken, byte? dataChannel = null)
    {
        var channelLength = dataChannel.HasValue ? 1 : 0;
        var payloadLength = payload.Length + channelLength;
        ValidateLength(kind, payloadLength);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_terminal) throw new InvalidOperationException("The service operation has ended.");
            if (_writeFailed) throw new FabricServiceException(OutcomeUnknownStatus, false, "Service write failed; operation outcome is unknown.");
            _writeHeader[0] = (byte)kind;
            BinaryPrimitives.WriteUInt32BigEndian(_writeHeader.AsSpan(1), (uint)payloadLength);
            if (dataChannel is { } channel) _writeHeader[HeaderLength] = channel;
            await _stream.WriteAsync(_writeHeader.AsMemory(0, HeaderLength + channelLength), cancellationToken);
            await _stream.WriteAsync(payload, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await DisposeAsync();
            throw;
        }
        catch (IOException error) when (error is not FabricServiceException)
        {
            // Keep the receive half open so a concurrent ReadAsync can still observe an early terminal Outcome buffered on the stream.
            _writeFailed = true;
            throw new FabricServiceException(OutcomeUnknownStatus, false, "Service write failed; operation outcome is unknown.", error);
        }
    }

    public static void ValidateLength(FabricFrameKind kind, long length)
    {
        var valid = kind switch
        {
            FabricFrameKind.Open or FabricFrameKind.Accept or FabricFrameKind.Control => length is >= 1 and <= MaximumHeaderPayload,
            FabricFrameKind.Outcome => length is >= 1 and <= MaximumDataLength,
            FabricFrameKind.Data => length is >= 2 and <= MaximumDataLength + 1,
            FabricFrameKind.End or FabricFrameKind.Reject => length == 1,
            FabricFrameKind.Cancel => length == 0,
            _ => false
        };
        if (!valid) throw new InvalidDataException("Invalid service frame kind or payload length.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stream.DisposeAsync();
    }
}
