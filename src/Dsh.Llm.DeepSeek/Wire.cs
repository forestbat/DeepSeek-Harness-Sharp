using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Dsh.Llm.DeepSeek;

public sealed record WireRequest
{
    [JsonPropertyName("model")] public required string Model { get; init; }
    [JsonPropertyName("messages")] public required IReadOnlyList<WireMessage> Messages { get; init; }
    [JsonPropertyName("stream")] public bool Stream => true;
    [JsonPropertyName("max_tokens")] public required int MaxTokens { get; init; }
    [JsonPropertyName("thinking")] public required WireThinking Thinking { get; init; }
    [JsonPropertyName("output_config")] public WireOutputConfig? OutputConfig { get; init; }
    [JsonPropertyName("system")] public string? System { get; init; }
    [JsonPropertyName("tools")] public IReadOnlyList<WireTool>? Tools { get; init; }
    [JsonPropertyName("temperature")] public double? Temperature { get; init; }
    [JsonPropertyName("stop_sequences")] public IReadOnlyList<string>? StopSequences { get; init; }
    [JsonIgnore] internal bool HasToolChanges { get; init; }
}

public sealed record WireThinking([property: JsonPropertyName("type")] string Type);

public sealed record WireOutputConfig([property: JsonPropertyName("effort")] string Effort);

public sealed record WireMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] JsonArray Content);

public sealed record WireTool(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("input_schema")] JsonObject InputSchema,
    [property: JsonPropertyName("defer_loading")] bool? DeferLoading = null);

public sealed class WireError
{
    [JsonPropertyName("error")] public WireErrorBody? Error { get; set; }
}

public sealed class WireErrorBody
{
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
}
