using Dsh.Lsp.Configuration;

namespace Dsh.Lsp.Clang;

/**
 * C / C++ 分析器的发现参数。
 *
 * 默认全自动: 显式路径 > LLVM_HOME > PATH > 各平台的常见安装位置。
 * IncludePaths 是给需要额外头文件搜索路径的项目用的。
 */
public sealed record ClangOptions(
    bool Enabled = true,
    string? ClangPath = null,
    string Standard = "c++20",
    string? Target = null,
    IReadOnlyList<string>? IncludePaths = null,
    int MaxDumpChars = 64 * 1024 * 1024,
    TimeSpan? Timeout = null)
{
    /** 含标准库头文件的翻译单元 dump 会到几十 MB, 默认超时按分钟算。 */
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

    public static ClangOptions Resolve(object? config)
        => config is not IReadOnlyDictionary<string, object?> map
            ? new ClangOptions()
            : new ClangOptions(
                AdapterSettings.Bool(map, "enabled", true),
                AdapterSettings.Path(map, "clangPath"),
                AdapterSettings.String(map, "standard") ?? "c++20",
                AdapterSettings.String(map, "target"),
                AdapterSettings.Strings(map, "includePaths"),
                AdapterSettings.Int(map, "maxDumpChars", 64 * 1024 * 1024),
                AdapterSettings.Seconds(map, "timeoutSeconds"));
}
