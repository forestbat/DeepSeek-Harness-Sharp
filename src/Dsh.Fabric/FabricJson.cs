using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Fabric;

internal static class FabricJson
{
    private static readonly JsonDocumentOptions ResponseOptions = new() { AllowDuplicateProperties = false };

    internal static JsonElement Parse(ReadOnlyMemory<byte> bytes)
    {
        try { return JsonElement.Parse(bytes.Span, ResponseOptions); }
        catch (JsonException) { throw new FabricProtocolException("invalid_frame", "The local response is not valid JSON."); }
    }

    internal static void ValidateResponse(JsonElement response, JsonObject command)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("version", out var version)
            || !version.TryGetInt32(out var number) || number != FabricClient.ApiVersion)
            throw new FabricProtocolException("version_mismatch");
        if (response.TryGetProperty("error", out var error))
        {
            if (error.ValueKind != JsonValueKind.String || !response.TryGetProperty("remediation", out var remediation)
                || remediation.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new FabricProtocolException("invalid_frame");
            throw new FabricProtocolException(error.GetString()!, remediation.GetString());
        }
        ValidateSuccess(response, command);
    }

    private static void ValidateSuccess(JsonElement response, JsonObject command)
    {
        // Stream upgrades reserve replay identity in the subsequent service open frame.
        var expected = command["operation"]?.GetValue<string>() == "stream_open" ? null : command["request_id"]?.GetValue<string>();
        if (!response.TryGetProperty("request_id", out var requestId) || requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
            || requestId.GetString() != expected || !response.TryGetProperty("revision", out var revision) || !revision.TryGetUInt64(out _)
            || !response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !result.TryGetProperty("payload", out _))
            throw new FabricProtocolException("invalid_frame", "The local success envelope is malformed or belongs to a different request.");
    }

    internal static bool IsHex(string? text, int? bytes = null)
        => text is not null && text.Length > 0 && text.Length % 2 == 0 && (bytes is null || text.Length == bytes * 2)
            && text.All(value => value is >= '0' and <= '9' or >= 'a' and <= 'f');
}
