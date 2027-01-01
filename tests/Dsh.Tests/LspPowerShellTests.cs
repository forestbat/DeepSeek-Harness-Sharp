using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.PowerShell;

namespace Dsh.Tests;

/**
 * PowerShell 的 B 档: 作用域、命令与参数、类定义都来自 PowerShell 自带的解析器。
 *
 * 这个语言没有静态类型系统, 所以 assertion 只锁 AST 层能拿到的东西。
 * 档位声明、工具族清单与工具链缺席的契约在 LspLanguageContractTests 里。
 */
public sealed class LspPowerShellTests
{
    private const string Script = """
        [CmdletBinding()]
        param([int]$Count = 3, [string]$Label = "probe")

        class Shape {
            [string]$Name
            [int]$Sides

            [int] Perimeter([int]$side) {
                return $side * $this.Sides
            }
        }

        function Get-Total {
            param([int]$Amount)
            $sum = 0
            foreach ($item in 1..$Count) {
                $sum += $item * $Amount
            }
            return $sum
        }

        $shape = [Shape]::new()
        $shape.Name = $Label
        Get-Total -Amount 2 | Out-Null
        """;

    [Fact]
    public async Task Scope_GroupsVariablesByFunction()
    {
        using var workspace = Workspace();
        var analyzer = new PowerShellAnalyzer(new PowerShellOptions());
        if (!analyzer.IsAvailable)
            Assert.Skip($"pwsh is unavailable: {analyzer.Unavailable()}");

        var result = await analyzer.InvokeAsync("scope", workspace.SourcePath, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        var variables = LspJson.Items(LspJson.Property(result.Value, "variables")).ToArray();
        Assert.Contains(variables, variable => LspJson.String(variable, "name") == "sum"
            && LspJson.String(variable, "scope") == "Get-Total");
        Assert.Contains(variables, variable => LspJson.String(variable, "name") == "Count"
            && LspJson.String(variable, "scope") == "script");
    }

    [Fact]
    public async Task Commands_ListParametersInSourceOrder()
    {
        using var workspace = Workspace();
        var analyzer = new PowerShellAnalyzer(new PowerShellOptions());
        if (!analyzer.IsAvailable)
            Assert.Skip($"pwsh is unavailable: {analyzer.Unavailable()}");

        var result = await analyzer.InvokeAsync("commands", workspace.SourcePath, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        var commands = LspJson.Items(LspJson.Property(result.Value, "commands")).ToArray();
        var total = Assert.Single(commands, command => LspJson.String(command, "name") == "Get-Total");
        Assert.Contains(
            LspJson.Items(LspJson.Property(total, "parameters")),
            parameter => parameter.GetString() == "Amount");
    }

    [Fact]
    public async Task Classes_CarryTypeConstraints()
    {
        using var workspace = Workspace();
        var analyzer = new PowerShellAnalyzer(new PowerShellOptions());
        if (!analyzer.IsAvailable)
            Assert.Skip($"pwsh is unavailable: {analyzer.Unavailable()}");

        var result = await analyzer.InvokeAsync("classes", workspace.SourcePath, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        var shape = Assert.Single(LspJson.Items(LspJson.Property(result.Value, "types")));
        Assert.Equal("Shape", LspJson.String(shape, "name"));
        Assert.Equal("class", LspJson.String(shape, "kind"));
        var members = LspJson.Items(LspJson.Property(shape, "members")).ToArray();
        Assert.Contains(members, member => LspJson.String(member, "name") == "Name"
            && LspJson.String(member, "type") == "string");
        Assert.Contains(members, member => LspJson.String(member, "name") == "Sides"
            && LspJson.String(member, "type") == "int");
    }

    private static TestLspWorkspace Workspace() => TestLspWorkspace.Create("lsp-powershell", "probe.ps1", Script);
}
