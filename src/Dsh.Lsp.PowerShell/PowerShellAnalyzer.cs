using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.PowerShell;

/**
 * PowerShell 的结构来源: PowerShell 自带的 System.Management.Automation.Language 解析器。
 *
 * 不需要额外依赖: pwsh 里已经有这个解析器, 所以以脚本方式调用。
 * 它给的是 AST 级成果 (作用域、命令与参数、类定义与类型约束); PowerShell 没有静态类型系统, 因此没有类型层。
 */
public sealed class PowerShellAnalyzer(PowerShellOptions options)
{
    private const string DriverResource = "Dsh.Lsp.PowerShell.analyzer.ps1";
    private string? _driver;

    public string Name => "powershell-parser";

    public string? LastError { get; private set; }

    public bool IsAvailable => Unavailable() is null;

    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the PowerShell analyzer is disabled in configuration";
        if (Install() is not null)
            return null;
        return options.PwshPath is { Length: > 0 } configured
            ? $"the configured pwshPath '{configured}' is not a usable pwsh executable"
            : "no 'pwsh' found: check PATH or the known install locations";
    }

    /** 找到的那一份 pwsh: 供能力报告说明用的是哪一个、从哪一层找到的。 */
    public ToolchainInstall? Install()
        => options.Enabled
            ? ToolchainLocator.Locate(new ToolchainQuery("pwsh")
            {
                ExplicitPath = options.PwshPath,
                Alternatives = ["powershell"],
                WellKnown = OperatingSystem.IsWindows()
                    ? ["%ProgramFiles%\\PowerShell\\*", "%LOCALAPPDATA%\\Microsoft\\WindowsApps"]
                    : ["/usr/local/bin", "/opt/microsoft/powershell/*"],
            })
            : null;

    public string? Pwsh() => Install()?.Executable;

    public async Task<JsonElement?> InvokeAsync(
        string kind,
        string path,
        CancellationToken cancellationToken = default)
    {
        LastError = null;
        var pwsh = Pwsh();
        if (pwsh is null)
        {
            LastError = Unavailable();
            return null;
        }

        var sidecar = new AnalyzerSidecar(
            new SidecarLaunch(
                pwsh,
                ["-NoProfile", "-NonInteractive", "-NoLogo", "-File", EnsureDriver()],
                Timeout: options.Timeout ?? PowerShellOptions.DefaultTimeout),
            Name);
        var request = new JsonObject
        {
            ["kind"] = kind,
            ["file"] = Path.GetFullPath(path),
        };
        var result = await sidecar
            .InvokeAsync(request, Path.GetDirectoryName(Path.GetFullPath(path)), cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
            LastError = sidecar.LastError;
        return result;
    }

    private string EnsureDriver()
    {
        if (_driver is not null)
            return _driver;
        var directory = Path.Combine(Path.GetTempPath(), "dsh-lsp");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "powershell-analyzer.ps1");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(DriverResource)
            ?? throw new InvalidOperationException($"missing embedded resource {DriverResource}");
        using var output = File.Create(path);
        stream.CopyTo(output);
        _driver = path;
        return path;
    }
}
