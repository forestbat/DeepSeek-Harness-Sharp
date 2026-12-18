using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Dsh.Llm.DeepSeek;

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WireRequest))]
[JsonSerializable(typeof(WireThinking))]
[JsonSerializable(typeof(WireOutputConfig))]
[JsonSerializable(typeof(WireMessage))]
[JsonSerializable(typeof(WireTool))]
[JsonSerializable(typeof(WireError))]
[JsonSerializable(typeof(WireErrorBody))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonNode))]
public sealed partial class DeepSeekWireJsonContext : JsonSerializerContext;
