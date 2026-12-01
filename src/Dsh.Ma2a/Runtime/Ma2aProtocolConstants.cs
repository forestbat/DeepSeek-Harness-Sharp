using System.Text.Json.Nodes;
using Dsh.Ma2a.Services;

namespace Dsh.Ma2a.Runtime;

/** Shared protocol identifiers, limits, status codes, and CBOR frame helpers for the MA2A runtime. */
internal static class Ma2aProtocolConstants
{
    public const string ControlAlpn = "ma2a/control/1";
    public const string ServiceAlpn = "ma2a/service/1";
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

    public const string InvitationPrefix = "ma2a-inv1.";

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

    public static Ma2aServiceFrame RejectFrame(byte status)
        => new(Ma2aFrameKind.Reject, new byte[] { status });

    public static Ma2aServiceFrame AcceptFrame(JsonNode? body = null)
        => new(Ma2aFrameKind.Accept, Ma2aCbor.Encode(body ?? new JsonArray()));

    public static Ma2aServiceFrame OutcomeOkFrame(JsonNode? result)
        => new(Ma2aFrameKind.Outcome, Ma2aCbor.Encode(new JsonObject
        {
            ["0"] = 0,
            ["1"] = result?.DeepClone(),
        }));

    public static Ma2aServiceFrame OutcomeErrorFrame(byte status)
        => new(Ma2aFrameKind.Outcome, Ma2aCbor.Encode(new JsonObject
        {
            ["0"] = status,
            ["1"] = null,
        }));

    public static Ma2aServiceFrame DataFrame(byte channel, ReadOnlySpan<byte> data)
    {
        var payload = new byte[1 + data.Length];
        payload[0] = channel;
        data.CopyTo(payload.AsSpan(1));
        return new Ma2aServiceFrame(Ma2aFrameKind.Data, payload);
    }

    public static Ma2aServiceFrame EndFrame(byte channel)
        => new(Ma2aFrameKind.End, new byte[] { channel });

    public static Ma2aServiceFrame ControlFrame(JsonNode body)
        => new(Ma2aFrameKind.Control, Ma2aCbor.Encode(body));

    public static Ma2aServiceFrame ControlRawFrame(ReadOnlyMemory<byte> payload)
        => new(Ma2aFrameKind.Control, payload);

    public static ulong ReadUInt64(JsonNode? node)
    {
        if (node is not JsonValue value)
            throw new Ma2aApiException("invalid_request", "Expected unsigned integer.");
        if (value.TryGetValue<ulong>(out var u64))
            return u64;
        if (value.TryGetValue<long>(out var i64) && i64 >= 0)
            return (ulong)i64;
        if (value.TryGetValue<int>(out var i32) && i32 >= 0)
            return (ulong)i32;
        throw new Ma2aApiException("invalid_request", "Invalid unsigned integer value.");
    }
}
