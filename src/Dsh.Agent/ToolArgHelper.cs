using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm;

namespace Dsh.Agent;

/** Shared JSON argument readers, schema builders, and output formatters for agent-related tools. */
public static class ToolArgHelper
{
    public static string RequireString(JsonElement args, string name)
        => OptionalString(args, name)
            ?? throw new ArgumentException($"\"{name}\" must be a non-empty string");

    public static string? OptionalString(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String
            && prop.GetString() is { Length: > 0 } value
            ? value
            : null;

    public static bool? BoolArg(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    public static bool BoolOr(JsonElement args, string name, bool fallback)
        => BoolArg(args, name) ?? fallback;

    public static int? IntOr(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            ? prop.GetInt32()
            : null;

    public static long? LongOr(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            ? prop.GetInt64()
            : null;

    public static JsonObject ObjectSchema(string[] required, JsonObject properties)
    {
        var requiredArray = new JsonArray();
        foreach (var item in required)
            requiredArray.Add(item);
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = requiredArray,
            ["properties"] = properties,
        };
    }

    public static JsonObject EmptyObjectSchema()
        => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject(),
            ["additionalProperties"] = false,
        };

    public static JsonObject ParseSchema(string json)
        => JsonNode.Parse(json)!.AsObject();

    public static ToolOutputDefinition JsonOutput(JsonObject schema)
        => new(schema, static (_, value) => [new TextBlock(value.GetRawText())]);

    public static ToolOutputDefinition ObjectOutput(Func<JsonElement, string> summarize)
        => new(new JsonObject { ["type"] = "object" }, (_, value) => [new TextBlock(summarize(value))]);
}
