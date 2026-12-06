using System.Text.Json.Nodes;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime;

/** Shared protocol identifiers, limits, status codes, and CBOR frame helpers for the Fabric runtime. */
internal static class FabricProtocolConstants
{
    public const string ControlAlpn = "fabric/control/1";
    public const string ServiceAlpn = "fabric/service/1";
    public const string RuntimeVersion = "1.0.0-dsh";

    public const int MaxLocalFrameBytes = 65_536;
    public const int MaxSnapshotChunkBytes = 16_384;
    public const int MaxServicePayloadBytes = 65_540;
    public const int MaxControlFrameBytes = 1_048_576;

    public const byte OkStatus = 0;
    public const byte InvalidInputStatus = 1;
    public const byte UnavailableStatus = 2;
    public const byte UnauthorizedStatus = 3;
    public const byte NotFoundStatus = 4;
    public const byte ConflictStatus = 5;
    public const byte CancelledStatus = 6;
    public const byte ShutdownStatus = 7;
    public const byte InternalErrorStatus = 8;
    public const byte TooLargeStatus = 25;
    public const byte IntegrityMismatchStatus = 32;

    public const string InvitationPrefix = "fabric-inv1.";

    private static readonly IReadOnlyDictionary<ulong, string> FamilyNamesByCode = new Dictionary<ulong, string>
    {
        [2] = "files",
        [3] = "transfer",
        [4] = "exec",
        [5] = "shell",
        [6] = "proxy",
        [7] = "process",
        [8] = "agent",
        [9] = "service",
    };

    private static readonly IReadOnlyDictionary<string, ulong> FamilyCodesByName = new Dictionary<string, ulong>(StringComparer.Ordinal)
    {
        ["files"] = 2,
        ["transfer"] = 3,
        ["exec"] = 4,
        ["shell"] = 5,
        ["proxy"] = 6,
        ["process"] = 7,
        ["agent"] = 8,
        ["service"] = 9,
    };

    public static string? FamilyName(ulong code)
        => FamilyNamesByCode.GetValueOrDefault(code);

    public static ulong? FamilyCode(string name)
        => FamilyCodesByName.TryGetValue(name, out var code) ? code : null;

    public static FabricServiceFrame RejectFrame(byte status)
        => new(FabricFrameKind.Reject, new byte[] { status });

    public static FabricServiceFrame AcceptFrame(JsonNode? body = null)
        => new(FabricFrameKind.Accept, FabricCbor.Encode(body ?? new JsonArray()));

    public static FabricServiceFrame OutcomeOkFrame(JsonNode? result)
        => new(FabricFrameKind.Outcome, FabricCbor.Encode(new JsonObject
        {
            ["0"] = 0,
            ["1"] = result?.DeepClone(),
        }));

    public static FabricServiceFrame OutcomeErrorFrame(byte status)
        => new(FabricFrameKind.Outcome, FabricCbor.Encode(new JsonObject
        {
            ["0"] = status,
            ["1"] = null,
        }));

    public static FabricServiceFrame DataFrame(byte channel, ReadOnlySpan<byte> data)
    {
        var payload = new byte[1 + data.Length];
        payload[0] = channel;
        data.CopyTo(payload.AsSpan(1));
        return new FabricServiceFrame(FabricFrameKind.Data, payload);
    }

    public static FabricServiceFrame EndFrame(byte channel)
        => new(FabricFrameKind.End, new byte[] { channel });

    public static FabricServiceFrame ControlFrame(JsonNode body)
        => new(FabricFrameKind.Control, FabricCbor.Encode(body));

    public static FabricServiceFrame ControlRawFrame(ReadOnlyMemory<byte> payload)
        => new(FabricFrameKind.Control, payload);

    public static ulong ReadUInt64(JsonNode? node)
    {
        if (node is not JsonValue value)
            throw new FabricApiException("invalid_request", "Expected unsigned integer.");
        if (value.TryGetValue<ulong>(out var u64))
            return u64;
        if (value.TryGetValue<long>(out var i64) && i64 >= 0)
            return (ulong)i64;
        if (value.TryGetValue<int>(out var i32) && i32 >= 0)
            return (ulong)i32;
        throw new FabricApiException("invalid_request", "Invalid unsigned integer value.");
    }
}
