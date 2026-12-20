using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Go;

/**
 * Go 的语义来源: go/types、go/ast、go/cfg 通过一个 Go 子程序给出。
 *
 * 分析器以源码随包发布, 首次运行由 go 工具链编译(之后走构建缓存)。
 * 找不到 go 时整层缺席, 该语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class GoAnalyzer(GoOptions options)
{
    private static readonly string[] DriverResources =
    [
        "Dsh.Lsp.Go.analyzer.main.go",
        "Dsh.Lsp.Go.analyzer.go.mod",
        "Dsh.Lsp.Go.analyzer.go.sum",
    ];

    private static readonly string[] DriverFiles = ["main.go", "go.mod", "go.sum"];

    private string? _directory;

    public string Name => "go-toolchain";

    public string? LastError { get; private set; }

    public bool IsAvailable => Unavailable() is null;

    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the Go analyzer is disabled in configuration";
        if (Install() is not null)
            return null;
        return options.GoPath is { Length: > 0 } configured
            ? $"the configured goPath '{configured}' is not a usable go executable"
            : "no 'go' toolchain found: check the project, GOROOT, PATH, or a known install location";
    }

    /** 找到的那一份 go: 供能力报告说明用的是哪一个、从哪一层找到的。 */
    public ToolchainInstall? Install()
        => options.Enabled
            ? ToolchainLocator.Locate(new ToolchainQuery("go")
            {
                ExplicitPath = options.GoPath,
                EnvironmentHomes = ["GOROOT"],
                WellKnown = OperatingSystem.IsWindows()
                    ? ["%USERPROFILE%\\sdk\\go*\\bin", "%ProgramFiles%\\Go\\bin"]
                    : ["/usr/local/go/bin", "/usr/lib/go/bin"],
            })
            : null;

    public string? Go() => Install()?.Executable;

    public async Task<JsonElement?> InvokeAsync(
        string kind,
        string path,
        int line,
        int byteColumn,
        CancellationToken cancellationToken = default,
        int depth = 0)
    {
        LastError = null;
        var go = Go();
        if (go is null)
        {
            LastError = Unavailable();
            return null;
        }

        var directory = EnsureDriver();
        var sidecar = new AnalyzerSidecar(
            new SidecarLaunch(go, ["run", "."], Timeout: options.Timeout ?? GoOptions.DefaultTimeout),
            Name);
        var request = new JsonObject
        {
            ["kind"] = kind,
            ["file"] = Path.GetFullPath(path),
            ["line"] = Math.Max(0, line),
            ["character"] = Math.Max(0, byteColumn),
            ["depth"] = Math.Max(0, depth),
        };
        var result = await sidecar.InvokeAsync(request, directory, cancellationToken).ConfigureAwait(false);
        if (result is null)
            LastError = sidecar.LastError;
        return result;
    }

    /** 把内嵌的分析器源码还原到缓存目录: go run 需要一个真实的模块目录。 */
    private string EnsureDriver()
    {
        if (_directory is not null)
            return _directory;
        var directory = Path.Combine(Path.GetTempPath(), "dsh-lsp", "go-analyzer");
        Directory.CreateDirectory(directory);
        var assembly = Assembly.GetExecutingAssembly();
        for (var index = 0; index < DriverResources.Length; index++)
        {
            var target = Path.Combine(directory, DriverFiles[index]);
            using var stream = assembly.GetManifestResourceStream(DriverResources[index])
                ?? throw new InvalidOperationException($"missing embedded resource {DriverResources[index]}");
            using var output = File.Create(target);
            stream.CopyTo(output);
        }

        _directory = directory;
        return directory;
    }
}
