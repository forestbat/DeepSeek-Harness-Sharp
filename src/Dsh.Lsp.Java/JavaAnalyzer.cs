using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Java;

/**
 * Java 的语义来源: javac 自己的 com.sun.source API, 由 JDK 的 java 以单文件源码方式运行。
 *
 * 必须是 JDK 而不是 JRE: 判据是 java 旁边有 javac。
 * 找不到合格 JDK 时整层缺席, 该语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class JavaAnalyzer(JavaOptions options)
{
    private const string DriverResource = "Dsh.Lsp.Java.analyzer.Analyzer.java";
    private string? _driver;

    public string Name => "javac-tree-api";

    public string? LastError { get; private set; }

    public bool IsAvailable => Unavailable() is null;

    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the Java analyzer is disabled in configuration";
        if (Install() is not null)
            return null;
        return options.JavaPath is { Length: > 0 } configured
            ? $"the configured javaPath '{configured}' is not a JDK: java must sit next to javac"
            : "no JDK found: check JAVA_HOME, PATH, or a known install location";
    }

    /** 找到的那一份 JDK: 供能力报告说明用的是哪一个、从哪一层找到的。 */
    public ToolchainInstall? Install()
        => options.Enabled
            ? ToolchainLocator.Locate(new ToolchainQuery("java")
            {
                ExplicitPath = options.JavaPath,
                EnvironmentHomes = ["JAVA_HOME"],
                RequiredSiblings = ["javac"],
                WellKnown = WellKnownDirectories(),
            })
            : null;

    public string? Java() => Install()?.Executable;

    private static IReadOnlyList<string> WellKnownDirectories()
    {
        if (!OperatingSystem.IsWindows())
            return ["/usr/lib/jvm/*/bin", "~/.sdkman/candidates/java/current/bin", "/opt/homebrew/opt/openjdk/bin"];
        return
        [
            "%ProgramFiles%\\Java\\jdk*\\bin",
            "%ProgramFiles%\\Eclipse Adoptium\\jdk*\\bin",
            "%ProgramFiles%\\Microsoft\\jdk*\\bin",
            "%ProgramFiles%\\Zulu\\zulu*\\bin",
            .. JetBrainsInstallations().Select(installation => Path.Combine(installation, "jbr", "bin")),
        ];
    }

    /** JetBrains 运行时自带完整 JDK, 没有别的 JDK 时也能给出真正的 javac 语义。 */
    private static IEnumerable<string> JetBrainsInstallations()
    {
        if (!OperatingSystem.IsWindows())
            yield break;
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            var jetbrains = Path.Combine(root, "JetBrains");
            if (!Directory.Exists(jetbrains))
                continue;
            foreach (var installation in Directory.EnumerateDirectories(jetbrains))
                yield return installation;
        }
    }

    public async Task<JsonElement?> InvokeAsync(
        string kind,
        string path,
        int line,
        int character,
        CancellationToken cancellationToken = default,
        int depth = 0)
    {
        LastError = null;
        var java = Java();
        if (java is null)
        {
            LastError = Unavailable();
            return null;
        }

        var sidecar = new AnalyzerSidecar(
            new SidecarLaunch(java, [EnsureDriver(), "-XX:TieredStopAtLevel=1", "-Xshare:auto"], Timeout: options.Timeout ?? JavaOptions.DefaultTimeout),
            Name);
        var request = new JsonObject
        {
            ["kind"] = kind,
            ["file"] = Path.GetFullPath(path),
            ["line"] = Math.Max(0, line),
            ["character"] = Math.Max(0, character),
            ["depth"] = Math.Max(0, depth),
        };
        var result = await sidecar.InvokeAsync(request, Path.GetDirectoryName(Path.GetFullPath(path)), cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
            LastError = sidecar.LastError;
        return result;
    }

    private string EnsureDriver()
    {
        if (_driver is not null)
            return _driver;
        var directory = Path.Combine(Path.GetTempPath(), "dsh-lsp", "java-analyzer");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Analyzer.java");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(DriverResource)
            ?? throw new InvalidOperationException($"missing embedded resource {DriverResource}");
        using var output = File.Create(path);
        stream.CopyTo(output);
        _driver = path;
        return path;
    }
}
