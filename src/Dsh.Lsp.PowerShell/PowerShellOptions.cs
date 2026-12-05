using Dsh.Lsp.Configuration;

namespace Dsh.Lsp.PowerShell;

/**
 * PowerShell 分析器的发现参数。
 *
 * 默认全自动: pwsh 走发现链(项目 > PATH > 已知安装位置)。这个语言没有静态类型系统, 所以工具给的是 AST 级结构。
 */
public sealed record PowerShellOptions(
    bool Enabled = true,
    string? PwshPath = null,
    TimeSpan? Timeout = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public static PowerShellOptions Resolve(object? config)
        => config is not IReadOnlyDictionary<string, object?> map
            ? new PowerShellOptions()
            : new PowerShellOptions(
                AdapterSettings.Bool(map, "enabled", true),
                AdapterSettings.Path(map, "pwshPath"),
                AdapterSettings.Seconds(map, "timeoutSeconds"));
}
