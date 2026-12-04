using Dsh.Lsp.Configuration;

namespace Dsh.Lsp.Go;

/**
 * Go 分析器的发现参数。
 *
 * 默认全自动: 显式路径 > GOROOT > PATH > 已知安装位置(Windows 下 sdk\go* 与 ~\go\bin)。
 * 分析器源码内嵌在程序集里, 首次编译后走 Go 构建缓存。
 */
public sealed record GoOptions(
    bool Enabled = true,
    string? GoPath = null,
    TimeSpan? Timeout = null)
{
    /** 首次 go run 要编译 x/tools, 比后续调用慢得多, 所以默认超时按分钟算。 */
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(180);

    public static GoOptions Resolve(object? config)
        => config is not IReadOnlyDictionary<string, object?> map
            ? new GoOptions()
            : new GoOptions(
                AdapterSettings.Bool(map, "enabled", true),
                AdapterSettings.Path(map, "goPath"),
                AdapterSettings.Seconds(map, "timeoutSeconds"));
}
