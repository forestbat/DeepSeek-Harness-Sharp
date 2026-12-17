namespace Dsh.Collab;

/** 多方协作插件配置项，功能开关由 plugins."@deepseek-ai/dsh-collab".enabled 控制。 */
public sealed class CollabPluginConfig
{
    /** 协作房间与消息的存储目录。 */
    public string? CollabDir { get; set; }

    public static CollabPluginConfig Resolve(object? config)
    {
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new CollabPluginConfig();
        return new CollabPluginConfig
        {
            CollabDir = ReadString(map, "collabDir"),
        };
    }

    private static string? ReadString(IReadOnlyDictionary<string, object?> map, string key)
    {
        foreach (var (k, v) in map)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) && v is string text && !string.IsNullOrWhiteSpace(text))
                return text;
        }
        return null;
    }
}
