namespace Dsh.Lsp.Configuration;

/**
 * 插件参数面的读取原语: settings.yaml 把插件段交给插件时是字典, 这里统一取值与缺省。
 *
 * 只做类型收敛, 不做合法性策略: 值不合法时退回缺省, 由使用方决定要不要报错。
 */
public static class AdapterSettings
{
    public static string? String(IReadOnlyDictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var value) ? value as string : null;

    /** 路径类参数: 空白视同没给, 免得一个空串被当成「显式指定」。 */
    public static string? Path(IReadOnlyDictionary<string, object?> map, string key)
        => String(map, key) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    public static bool Bool(IReadOnlyDictionary<string, object?> map, string key, bool fallback)
        => map.TryGetValue(key, out var value) && value is bool flag ? flag : fallback;

    public static int Int(IReadOnlyDictionary<string, object?> map, string key, int fallback)
        => map.TryGetValue(key, out var value) && value is int number ? number : fallback;

    public static IReadOnlyList<string>? Strings(IReadOnlyDictionary<string, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || value is not IEnumerable<object?> items)
            return null;
        return items.OfType<string>().Where(item => !string.IsNullOrWhiteSpace(item)).ToArray();
    }

    /** 秒数参数转成时长; 非正数视同没给。 */
    public static TimeSpan? Seconds(IReadOnlyDictionary<string, object?> map, string key)
        => Int(map, key, 0) > 0 ? TimeSpan.FromSeconds(Int(map, key, 0)) : null;
}
