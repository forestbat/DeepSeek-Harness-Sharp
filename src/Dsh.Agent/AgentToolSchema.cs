using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm;

namespace Dsh.Agent;

/** Shared AOT-safe JSON schema builders and typed argument readers for agent tools. */
public static class AgentToolSchema
{
    public static JsonObject Prop(string type, string? description = null)
    {
        var obj = new JsonObject { ["type"] = type };
        if (description is not null)
            obj["description"] = description;
        return obj;
    }

    public static JsonObject Prop(string type, string? description, params IReadOnlyList<string> enumValues)
    {
        var obj = Prop(type, description);
        if (enumValues.Count > 0)
        {
            var array = new JsonArray();
            foreach (var item in enumValues)
                array.Add(item);
            obj["enum"] = array;
        }
        return obj;
    }

    public static JsonObject ObjectSchema(JsonObject properties, bool disallowExtra = true, params string[] required)
    {
        var schema = new JsonObject { ["type"] = "object" };
        if (disallowExtra)
            schema["additionalProperties"] = false;
        if (required.Length > 0)
        {
            var requiredArray = new JsonArray();
            foreach (var item in required)
                requiredArray.Add(item);
            schema["required"] = requiredArray;
        }
        schema["properties"] = properties;
        return schema;
    }

    public static JsonObject ObjectSchema(string[] required, JsonObject properties, bool disallowExtra = true)
        => ObjectSchema(properties, disallowExtra, required);

    public static ToolOutputDefinition ObjectOutput(Func<JsonElement, string> summarize)
        => new(new JsonObject { ["type"] = "object" }, (_, value) => [new TextBlock(summarize(value))]);

    public static ToolOutputDefinition ObjectOutput(JsonObject schema, Func<JsonElement, string> summarize)
        => new(schema, (_, value) => [new TextBlock(summarize(value))]);

    public static ToolOutputDefinition JsonOutput(JsonObject schema)
        => new(schema, static (_, value) => [new TextBlock(value.GetRawText())]);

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

    public static bool BoolOr(JsonElement args, string name, bool fallback)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : fallback;

    public static int? IntOr(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out var value)
            ? value
            : null;

    public static long? LongOr(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt64(out var value)
            ? value
            : null;
}
