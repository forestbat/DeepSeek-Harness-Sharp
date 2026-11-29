namespace Dsh.Lsp.PowerShell;

/**
 * PowerShell 分析器的发现参数。
 *
 * 默认全自动: pwsh 从 PATH 找。这个语言没有静态类型系统, 所以工具给的是 AST 级结构。
 */
public sealed record PowerShellOptions(
    bool Enabled = true,
    string PwshPath = "pwsh",
    TimeSpan? Timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
}