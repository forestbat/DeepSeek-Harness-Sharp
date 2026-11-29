using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;

namespace Dsh.Lsp.Java;

/**
 * Java 的语义来源: javac 自己的 com.sun.source API, 由 JDK 的 java 以单文件源码方式运行。
 *
 * 必须是 JDK 而不是 JRE: 判据是 java 旁边有 javac。
 * 找不到合格 JDK 时整层缺席, 由 B 档 profile 兜住。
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
        return Java() is null
            ? "no JDK found: java must sit next to javac (set JavaPath or JAVA_HOME)"
            : null;
    }

    /** 第一个合格 JDK 的 java 可执行文件。 */
    public string? Java()
    {
        foreach (var candidate in Candidates())
        {
            if (File.Exists(candidate) && Sibling(candidate, "javac") is not null)
                return candidate;
        }

        return null;
    }

    private IEnumerable<string> Candidates()
    {
        // 显式指定就是唯一答案: 指错了应当报不可用, 而不是悄悄换成另一个 JDK。
        if (!string.IsNullOrWhiteSpace(options.JavaPath))
        {
            yield return options.JavaPath;
            yield break;
        }

        var home = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(home))
            yield return Path.Combine(home, "bin", Executable("java"));
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Directory.Exists(directory))
                yield return Path.Combine(directory, Executable("java"));
        }

        foreach (var installation in JetBrainsInstallations())
            yield return Path.Combine(installation, "jbr", "bin", Executable("java"));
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

    private static string Executable(string name)
        => OperatingSystem.IsWindows() ? $"{name}.exe" : name;

    private static string? Sibling(string java, string name)
    {
        var directory = Path.GetDirectoryName(java);
        if (directory is null)
            return null;
        var candidate = Path.Combine(directory, Executable(name));
        return File.Exists(candidate) ? candidate : null;
    }

    public async Task<JsonElement?> InvokeAsync(
        string kind,
        string path,
        int line,
        int character,
        CancellationToken cancellationToken = default)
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
