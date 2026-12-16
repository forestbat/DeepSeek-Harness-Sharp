using System.ComponentModel;

namespace Dsh.Collab;

/** 多方协作插件配置项，默认关闭。 */
public sealed class CollabPluginConfig
{
    /** 是否启用多方协作房间插件。 */
    [DefaultValue(false)]
    public bool Enabled { get; set; } = false;

    /** 协作房间与消息的存储目录。 */
    public string? CollabDir { get; set; }

    public static CollabPluginConfig Resolve(object? config)
    {
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new CollabPluginConfig();
        return new CollabPluginConfig
        {
            Enabled = ReadBool(map, "enabled") ?? false,
            CollabDir = ReadString(map, "collabDir"),
        };
    }

    private static bool? ReadBool(IReadOnlyDictionary<string, object?> map, string key)
    {
        foreach (var (k, v) in map)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) && v is bool flag)
                return flag;
        }
        return null;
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
