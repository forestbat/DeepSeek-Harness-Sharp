using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript / JavaScript 的语义来源: 官方编译器 API, 由 Node 子进程承载。
 *
 * 一门语言只有在这三样都在位时才算 C 档: node、带 JS API 的 typescript 包(lib/typescript.js)、可解析的源码文件。
 * TypeScript 7 是原生端口, 不再发布 lib/typescript.js, 所以这里的发现只认 5.x 的包布局。
 * 缺任何一样就返回 null, 让上层退回 LSP 文本档。
 */
public sealed class TypeScriptAnalyzer(TypeScriptOptions options)
{
    private const string DriverResource = "Dsh.Lsp.TypeScript.analyzer.cjs";
    private string? _driver;

    public string Name => "typescript-compiler";

    public string? LastError { get; private set; }

    public bool IsAvailable => Unavailable() is null;

    public async Task<JsonElement?> InvokeAsync(
        string kind,
        string path,
        int line,
        int character,
        CancellationToken cancellationToken = default)
    {
        LastError = null;
        var reason = Unavailable();
        if (reason is not null)
        {
            LastError = reason;
            return null;
        }

        var sidecar = new AnalyzerSidecar(
            new SidecarLaunch(options.NodePath, [EnsureDriver()], Timeout: options.Timeout),
            Name);
        var request = new JsonObject
        {
            ["kind"] = kind,
            ["file"] = Path.GetFullPath(path),
            ["line"] = Math.Max(0, line),
            ["character"] = Math.Max(0, character),
            ["compiler"] = CompilerPath(path),
        };
        var result = await sidecar
            .InvokeAsync(request, Path.GetDirectoryName(Path.GetFullPath(path)), cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
            LastError = sidecar.LastError;
        return result;
    }

    /** 为什么这门语言现在做不到 C 档; null 表示可以。 */
    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the TypeScript analyzer is disabled in configuration";
        if (AnalyzerSidecar.Resolve(options.NodePath) is null)
            return $"'{options.NodePath}' is not on PATH";
        return null;
    }

    /** typescript.js 的位置: 配置 > 源码目录上溯 > dsharp 安装目录 > 全局 npm 目录。 */
    public string? CompilerPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(options.CompilerPath))
            return File.Exists(options.CompilerPath) ? options.CompilerPath : null;
        var candidates = new List<string>();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        while (!string.IsNullOrEmpty(directory))
        {
            candidates.Add(Path.Combine(directory, "node_modules", "typescript", "lib", "typescript.js"));
            directory = Path.GetDirectoryName(directory);
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "node_modules", "typescript", "lib", "typescript.js"));
        foreach (var global in GlobalNodeModules())
            candidates.Add(Path.Combine(global, "typescript", "lib", "typescript.js"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> GlobalNodeModules()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules");
            yield break;
        }

        yield return "/usr/local/lib/node_modules";
        yield return "/usr/lib/node_modules";
    }

    private string EnsureDriver()
    {
        if (_driver is not null)
            return _driver;
        var directory = Path.Combine(Path.GetTempPath(), "dsh-lsp");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "typescript-analyzer.cjs");
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(DriverResource)
            ?? throw new InvalidOperationException($"missing embedded resource {DriverResource}");
        using var output = File.Create(path);
        stream.CopyTo(output);
        _driver = path;
        return path;
    }
}
