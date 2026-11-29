namespace Dsh.Lsp.Go;

/**
 * Go 分析器的发现参数。
 *
 * 默认全自动: go 从 PATH 找, 分析器源码内嵌在程序集里, 首次编译后走 Go 构建缓存。
 */
public sealed record GoOptions(
    bool Enabled = true,
    string GoPath = "go",
    TimeSpan? Timeout = null)
{
    /** 首次 go run 要编译 x/tools, 比后续调用慢得多, 所以默认超时按分钟算。 */
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(180);
}
