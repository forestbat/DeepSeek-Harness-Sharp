using Dsh.Lsp.Configuration;

namespace Dsh.Lsp.Swift;

/**
 * Swift 分析器的发现与运行参数。
 *
 * 默认全自动: swiftc 走发现链(显式路径 > PATH > 已知安装位置); Windows 上还要有 SDK, 否则标准库加不进来。
 * 一次 dump 覆盖模块内所有传入文件, 所以按「目标文件 + 同目录兄弟文件」组成一次调用。
 */
public sealed record SwiftOptions(
    bool Enabled = true,
    string? SwiftcPath = null,
    string? SdkPath = null,
    bool IncludeSiblings = true,
    int MaxModuleFiles = 40,
    int MaxDumpChars = 64 * 1024 * 1024,
    TimeSpan? Timeout = null)
{
    /** 同步解析整个模块的头文件与标准库, 首次调用慢, 所以默认超时按分钟算。 */
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    public static SwiftOptions Resolve(object? config)
        => config is not IReadOnlyDictionary<string, object?> map
            ? new SwiftOptions()
            : new SwiftOptions(
                AdapterSettings.Bool(map, "enabled", true),
                AdapterSettings.Path(map, "swiftcPath"),
                AdapterSettings.Path(map, "sdkPath"),
                AdapterSettings.Bool(map, "includeSiblings", true),
                AdapterSettings.Int(map, "maxModuleFiles", 40),
                AdapterSettings.Int(map, "maxDumpChars", 64 * 1024 * 1024),
                AdapterSettings.Seconds(map, "timeoutSeconds"));
}
