using Dsh.Plugins;

namespace Dsh.SessionQuery;

/** 会话检索的可配置项: 默认命中数与调用方最多可请求的命中数。 */
[DshPluginSettings]
public sealed record SessionQueryConfig
{
    /** 单次检索默认返回的命中条数 */
    public int DefaultLimit { get; init; } = 20;

    /** 调用方最多可请求的命中条数 */
    public int MaxLimit { get; init; } = 100;

    /** 插件参数(settings.yaml 的 defaultLimit/maxLimit)或已绑定实例; 缺省取声明默认值。 */
    public static SessionQueryConfig Resolve(object? config)
    {
        var defaults = new SessionQueryConfig();
        var resolved = config switch
        {
            null => defaults,
            SessionQueryConfig typed => typed,
            IReadOnlyDictionary<string, object?> dict => new SessionQueryConfig
            {
                DefaultLimit = IntOf(dict, "defaultLimit") ?? defaults.DefaultLimit,
                MaxLimit = IntOf(dict, "maxLimit") ?? defaults.MaxLimit,
            },
            _ => throw new ArgumentException("session query config must be a mapping"),
        };
        return resolved.Validate();
    }

    public SessionQueryConfig Validate()
    {
        if (MaxLimit < 1)
            throw new ArgumentException("maxLimit must be a positive integer");
        if (DefaultLimit < 1 || DefaultLimit > MaxLimit)
            throw new ArgumentException("defaultLimit must be between 1 and maxLimit");
        return this;
    }

    /** 调用方请求的条数夹到 [1, MaxLimit], 没请求时用 DefaultLimit。 */
    public int ResolveLimit(int? requested)
        => requested is { } count ? Math.Clamp(count, 1, MaxLimit) : DefaultLimit;

    private static int? IntOf(IReadOnlyDictionary<string, object?> dict, string key)
        => dict.GetValueOrDefault(key) switch
        {
            long value => checked((int)value),
            int value => value,
            _ => null,
        };
}
