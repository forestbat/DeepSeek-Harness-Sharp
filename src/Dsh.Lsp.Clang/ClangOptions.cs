namespace Dsh.Lsp.Clang;

/**
 * C / C++ 分析器的发现参数。
 *
 * 默认全自动: clang 从 PATH 找。IncludePaths 是给需要额外头文件搜索路径的项目用的。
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
}
