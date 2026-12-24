using System.Text.Json.Nodes;

namespace Dsh.Llm.OpenAi;

/** OpenRouter requestBody.provider 路由对象里的供应商筛选字段; 用于从 /models/{id}/endpoints 选出实际候选端点。 */
public sealed record OpenRouterProviderRouting(
    IReadOnlyList<string> Only,
    IReadOnlyList<string> Ignore,
    IReadOnlyList<string> Order,
    bool AllowFallbacks)
{
    public bool HasSelectors => Only.Count > 0 || Ignore.Count > 0 || Order.Count > 0;

    public static OpenRouterProviderRouting? FromRequestBody(JsonObject? requestBody)
    {
        if (requestBody?["provider"] is not JsonObject provider)
            return null;
        var only = Strings(provider, "only");
        var ignore = Strings(provider, "ignore");
        var order = Strings(provider, "order");
        if (only.Count == 0 && ignore.Count == 0 && order.Count == 0)
            return null;
        var allowFallbacks = provider["allow_fallbacks"] is JsonValue value
            && value.TryGetValue<bool>(out var flag)
                ? flag
                : true;
        return new OpenRouterProviderRouting(only, ignore, order, allowFallbacks);
    }

    private static IReadOnlyList<string> Strings(JsonObject provider, string key)
        => provider[key] is JsonArray items
            ? [.. items.OfType<JsonValue>()
                .Select(item => item.TryGetValue<string>(out var text) ? text?.Trim() ?? "" : "")
                .Where(text => text.Length > 0)]
            : [];
}
