namespace Dsh.Channels;

/** 外部渠道与自动化插件配置（plugins."@deepseek-ai/dsh-channels"）。 */
public sealed record ChannelsPluginConfig
{
    /** 外部渠道绑定、触发器与去重日志目录。 */
    public string? ChannelsDir { get; init; }

    /** 本地 webhook 监听地址。 */
    public string ListenHost { get; init; } = "127.0.0.1";

    /** 本地 webhook 监听端口。 */
    public int ListenPort { get; init; }

    /** 完整 webhook 监听前缀 URL。 */
    public string? ListenPrefix { get; init; }

    /** 非回环监听访问令牌（反代注入 Authorization: Bearer 或 X-Webhook-Auth；若同时配置 allowedCidrs，任一满足即放行）。 */
    public string? AuthToken { get; init; }

    /** 非回环监听允许接入的来源 IP/CIDR 白名单（与 authToken 满足其一即可接入，适合平台回调直连）。 */
    public IReadOnlyList<string> AllowedCidrs { get; init; } = [];

    /** 渠道签名密钥与绑定级密钥字典（仅接受平铺字符串值，如 <secretRef>、<secretRef>:encryptKey、<secretRef>:signSecret、<adapterKind>:signSecret、<secretRef>:botToken、<adapterKind>:botToken、<secretRef>:webhookKey、<adapterKind>:webhookKey）。 */
    public Dictionary<string, object?> Secrets { get; init; } = [];

    /** Slack 机器人发送令牌。 */
    public string? SlackBotToken { get; init; }

    /** Discord 机器人发送令牌。 */
    public string? DiscordBotToken { get; init; }

    /** 企业微信机器人发送密钥。 */
    public string? WeComWebhookKey { get; init; }

    public static ChannelsPluginConfig Resolve(object? config)
    {
        if (config is ChannelsPluginConfig typed)
            return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new ChannelsPluginConfig();

        return new ChannelsPluginConfig
        {
            ChannelsDir = StringOf(map, "channelsDir"),
            ListenHost = StringOf(map, "listenHost") ?? "127.0.0.1",
            ListenPort = IntOf(map, "listenPort") ?? 0,
            ListenPrefix = StringOf(map, "listenPrefix"),
            AuthToken = StringOf(map, "authToken"),
            AllowedCidrs = StringListOf(map, "allowedCidrs"),
            Secrets = DictOf(map, "secrets"),
            SlackBotToken = StringOf(map, "slackBotToken"),
            DiscordBotToken = StringOf(map, "discordBotToken"),
            WeComWebhookKey = StringOf(map, "weComWebhookKey"),
        };
    }

    private static IReadOnlyList<string> StringListOf(IReadOnlyDictionary<string, object?> map, string key)
    {
        if (LookupIgnoreCase(map, key) is not IEnumerable<object?> items)
            return [];
        List<string> result = [];
        foreach (var item in items)
        {
            if (item is string text && !string.IsNullOrWhiteSpace(text))
                result.Add(text.Trim());
        }
        return result;
    }

    private static object? LookupIgnoreCase(IReadOnlyDictionary<string, object?> map, string key)
    {
        if (map.TryGetValue(key, out var exact))
            return exact;
        foreach (var pair in map)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value;
        }
        return null;
    }

    private static string? StringOf(IReadOnlyDictionary<string, object?> map, string key)
        => LookupIgnoreCase(map, key) as string;

    private static int? IntOf(IReadOnlyDictionary<string, object?> map, string key)
        => LookupIgnoreCase(map, key) switch
        {
            long longVal => (int)longVal,
            int intVal => intVal,
            _ => null,
        };

    private static Dictionary<string, object?> DictOf(IReadOnlyDictionary<string, object?> map, string key)
    {
        if (LookupIgnoreCase(map, key) is not IReadOnlyDictionary<string, object?> raw)
            return [];
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var pair in raw)
            result[pair.Key] = pair.Value;
        return result;
    }
}
