using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Language;

/**
 * 数据语言的专属工具。
 *
 * JSON / XML / YAML 没有类型系统, 给 `_type_system` 只会得到一个永远回答空的工具;
 * 它们的真实强项是结构: JSON Schema 推断与校验、XML 元素树与 XSD 校验、YAML 锚点解析。
 */
public sealed class JsonLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "json";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Dynamic,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.None,
        LanguageMemberKinds.None,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "json_schema",
            Description = "Infer a JSON Schema from a JSON document, or validate a document against a given schema.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                    ["schema_path"] = LspToolSupport.StringParameter("Path to a JSON Schema to validate against instead of inferring one."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = ExecuteAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:json", "JSON schema inference and validation."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        using var instance = JsonDocument.Parse(document.Text);
        var schemaPath = LspJson.String(args, "schema_path");
        if (schemaPath is null)
        {
            return new JsonObject
            {
                ["languageId"] = LanguageId,
                ["metadata"] = LspToolSupport.Metadata("json", false),
                ["schema"] = Infer(instance.RootElement),
            };
        }

        var full = Path.GetFullPath(schemaPath);
        var schema = JsonDocument.Parse(await File.ReadAllTextAsync(full, exec.Signal).ConfigureAwait(false));
        var violations = new List<string>();
        Validate(instance.RootElement, schema.RootElement, "$", violations);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("json-schema", violations.Count > 0, violations.Count > 0 ? "the document does not match the schema" : null),
            ["schemaPath"] = full,
            ["valid"] = violations.Count == 0,
            ["violations"] = new JsonArray(violations.Select(violation => (JsonNode?)violation).ToArray()),
        };
    }

    /** 从实例推断: 对象取所有键的并集并标出哪些键不是每个元素都有。 */
    private static JsonObject Infer(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var properties = new JsonObject();
                var required = new JsonArray();
                foreach (var property in element.EnumerateObject())
                {
                    properties[property.Name] = Infer(property.Value);
                    required.Add(property.Name);
                }

                return new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = properties,
                    ["required"] = required,
                };
            }
            case JsonValueKind.Array:
            {
                var items = new JsonObject();
                if (element.GetArrayLength() > 0)
                {
                    var described = element.EnumerateArray().Select(Infer).ToArray();
                    var distinct = described.Select(item => item.ToJsonString()).Distinct(StringComparer.Ordinal).ToArray();
                    if (distinct.Length == 1)
                        items = described[0];
                    else
                        items = new JsonObject { ["anyOf"] = new JsonArray(described.Select(item => (JsonNode?)item).ToArray()) };
                }

                return new JsonObject { ["type"] = "array", ["items"] = items };
            }
            case JsonValueKind.String:
                return new JsonObject { ["type"] = "string" };
            case JsonValueKind.Number:
                return new JsonObject
                {
                    ["type"] = element.TryGetInt64(out _) ? "integer" : "number",
                };
            case JsonValueKind.True:
            case JsonValueKind.False:
                return new JsonObject { ["type"] = "boolean" };
            case JsonValueKind.Null:
                return new JsonObject { ["type"] = "null" };
            default:
                return new JsonObject();
        }
    }

    /** 只实现 JSON Schema 里能结构化判定的子集: type/required/properties/items/enum。 */
    private static void Validate(JsonElement instance, JsonElement schema, string pointer, List<string> violations)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return;
        if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
        {
            var expected = type.GetString()!;
            if (!Matches(instance, expected))
                violations.Add($"{pointer}: expected {expected}, found {instance.ValueKind}");
        }

        if (instance.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in required.EnumerateArray())
                {
                    if (name.ValueKind == JsonValueKind.String && !instance.TryGetProperty(name.GetString()!, out _))
                        violations.Add($"{pointer}: missing required property '{name.GetString()}'");
                }
            }

            if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in properties.EnumerateObject())
                {
                    if (instance.TryGetProperty(property.Name, out var value))
                        Validate(value, property.Value, $"{pointer}.{property.Name}", violations);
                }
            }
        }

        if (instance.ValueKind == JsonValueKind.Array
            && schema.TryGetProperty("items", out var items)
            && items.ValueKind == JsonValueKind.Object)
        {
            var index = 0;
            foreach (var item in instance.EnumerateArray())
            {
                Validate(item, items, $"{pointer}[{index}]", violations);
                index++;
            }
        }

        if (schema.TryGetProperty("enum", out var allowed) && allowed.ValueKind == JsonValueKind.Array)
        {
            var text = instance.GetRawText();
            if (!allowed.EnumerateArray().Any(candidate => candidate.GetRawText() == text))
                violations.Add($"{pointer}: '{text}' is not one of the allowed values");
        }
    }

    private static bool Matches(JsonElement instance, string expected)
        => expected switch
        {
            "object" => instance.ValueKind == JsonValueKind.Object,
            "array" => instance.ValueKind == JsonValueKind.Array,
            "string" => instance.ValueKind == JsonValueKind.String,
            "number" => instance.ValueKind == JsonValueKind.Number,
            "integer" => instance.ValueKind == JsonValueKind.Number && instance.TryGetInt64(out _),
            "boolean" => instance.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => instance.ValueKind == JsonValueKind.Null,
            _ => true,
        };
}
