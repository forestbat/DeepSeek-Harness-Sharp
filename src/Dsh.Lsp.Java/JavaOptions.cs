using Dsh.Lsp.Configuration;

namespace Dsh.Lsp.Java;

/**
 * Java 分析器的发现参数。
 *
 * 默认全自动: 显式路径 > JAVA_HOME > PATH > 已知安装位置(JetBrains 自带 JDK、常见 JDK 发行版)。
 * 只接受 JDK (java 旁边有 javac), 因为语义来自 javac 的树 API。
 */
public sealed record JavaOptions(
    bool Enabled = true,
    string? JavaPath = null,
    TimeSpan? Timeout = null)
{
    /** 单文件源码模式首次运行要编译分析器本身, 比后续调用慢。 */
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    public static JavaOptions Resolve(object? config)
        => config is not IReadOnlyDictionary<string, object?> map
            ? new JavaOptions()
            : new JavaOptions(
                AdapterSettings.Bool(map, "enabled", true),
                AdapterSettings.Path(map, "javaPath"),
                AdapterSettings.Seconds(map, "timeoutSeconds"));
}
