using Dsh.Lsp.CSharp;

namespace Dsh.Tests;

/** C# adapter 的 Roslyn 工具链判定: 版本合得上才算可用, 合不上要说清差在哪。 */
public sealed class RoslynToolchainTests
{
    [Fact]
    public void AcceptsRealAdapterInstallation()
    {
        var adapter = FindAdapter();
        Assert.NotNull(adapter);
        Assert.Null(RoslynToolchain.CheckCompatibility(adapter, Path.GetDirectoryName(adapter)!));
    }

    [Fact]
    public void ReportsMissingRoslynAssemblies()
    {
        var adapter = FindAdapter();
        Assert.NotNull(adapter);
        var empty = Path.Combine(AppContext.BaseDirectory, "probe-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            Assert.NotNull(RoslynToolchain.CheckCompatibility(adapter, empty));
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public void ReportsInvalidAdapter()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "invalid-adapter-" + Guid.NewGuid().ToString("N") + ".dll");
        File.WriteAllText(path, "not a managed assembly");
        try
        {
            var error = RoslynToolchain.CheckCompatibility(path, AppContext.BaseDirectory);
            Assert.Contains("not a", error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReportsRoslynVersionMismatch()
    {
        var adapter = FindAdapter();
        Assert.NotNull(adapter);
        var sdk = FindRiderRoslyn();
        if (sdk is null)
            return;

        var error = RoslynToolchain.CheckCompatibility(adapter, sdk);
        Assert.NotNull(error);
        Assert.Contains("required", error, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindAdapter()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "src",
                "Dsh.Lsp.CSharp",
                "bin",
                "Debug",
                BuildTargetFramework.Value,
                "Dsh.Lsp.CSharp.dll");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }

        return null;
    }

    private static string? FindRiderRoslyn()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var jetBrains = Path.Combine(programFiles, "JetBrains");
        if (!Directory.Exists(jetBrains))
            return null;
        foreach (var installation in Directory.EnumerateDirectories(jetBrains, "JetBrains Rider*"))
        {
            var sdk = Path.Combine(installation, "lib", "ReSharperHost", "windows-x64", "dotnet", "sdk");
            if (!Directory.Exists(sdk))
                continue;
            foreach (var version in Directory.EnumerateDirectories(sdk).OrderDescending())
            {
                var roslyn = Path.Combine(version, "Roslyn", "bincore");
                if (File.Exists(Path.Combine(roslyn, "Microsoft.CodeAnalysis.dll")))
                    return roslyn;
            }
        }

        return null;
    }
}
