using System.Collections;
using System.Text.Json.Nodes;

namespace Dsh.Llm;

/** provider options.requestBody 的 JSON 树转换与深合并: 用户字段覆盖默认请求体里的同名键。 */
public static class RequestBodyOverrides
{
    public static JsonObject? ToJsonObject(IReadOnlyDictionary<string, object?>? body)
    {
        if (body is null || body.Count == 0)
            return null;
        var result = new JsonObject();
        foreach (var (key, value) in body)
            result[key] = ToNode(value);
        return result;
    }

    /** settings 里的 YAML 值树 → 可写回 settings 的普通 JSON 值树(CLI 参数解析用)。 */
    public static object? ToPlain(JsonNode? node) => node switch
    {
        null => null,
        JsonObject map => map.ToDictionary(pair => pair.Key, pair => ToPlain(pair.Value), StringComparer.Ordinal),
        JsonArray items => items.Select(ToPlain).ToList(),
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonValue value when value.TryGetValue<bool>(out var flag) => flag,
        JsonValue value when value.TryGetValue<long>(out var integer) => integer,
        JsonValue value when value.TryGetValue<double>(out var floating) => floating,
        _ => node.ToJsonString(),
    };

    public static void Merge(JsonObject target, JsonObject? overrides)
    {
        if (overrides is null)
            return;
        foreach (var (key, value) in overrides)
        {
            if (value is JsonObject custom && target[key] is JsonObject existing)
            {
                Merge(existing, custom);
                continue;
            }
            target[key] = value?.DeepClone();
        }
    }

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string text => JsonValue.Create(text),
        bool flag => JsonValue.Create(flag),
        IDictionary<string, object?> map => ToObject(map),
        IReadOnlyDictionary<string, object?> map => ToObject(map),
        IEnumerable items when value is not string => ToArray(items),
        sbyte or byte or short or ushort or int or uint or long or ulong => JsonValue.Create(Convert.ToInt64(value)),
        float or double or decimal => JsonValue.Create(Convert.ToDouble(value)),
        _ => JsonValue.Create(value.ToString()),
    };

    private static JsonObject ToObject(IEnumerable<KeyValuePair<string, object?>> pairs)
    {
        var result = new JsonObject();
        foreach (var (key, value) in pairs)
            result[key] = ToNode(value);
        return result;
    }

    private static JsonArray ToArray(IEnumerable items)
    {
        var result = new JsonArray();
        foreach (var item in items)
            result.Add(ToNode(item));
        return result;
    }
}
