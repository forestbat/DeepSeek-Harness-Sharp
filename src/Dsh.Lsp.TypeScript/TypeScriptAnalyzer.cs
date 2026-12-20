using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript / JavaScript 的语义来源: 官方编译器 API, 由 Node 子进程承载。
 *
 * 一门语言只有在这三样都在位时才有编译期语义: node、带 JS API 的 typescript 包(lib/typescript.js)、可解析的源码文件。
 * TypeScript 7 是原生端口, 不再发布 lib/typescript.js, 所以这里的发现只认 5.x 的包布局。
 * 缺任何一样就返回 null, 让上层退回服务器文本与 tree-sitter 结构。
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
        CancellationToken cancellationToken = default,
        int depth = 0)
    {
        LastError = null;
        var node = Node();
        if (node is null)
        {
            LastError = Unavailable();
            return null;
        }

        var compiler = CompilerPath(path);
        if (compiler is null)
        {
            // TypeScript 7 起只有原生可执行文件, 没有 lib/typescript.js 这份 JS API。
            LastError = "the typescript package with the JS API (lib/typescript.js) was not found: "
                + "install typescript@5 in the project or globally, or set compilerPath";
            return null;
        }

        var sidecar = new AnalyzerSidecar(
            new SidecarLaunch(node, [EnsureDriver()], Timeout: options.Timeout),
            Name);
        var request = new JsonObject
        {
            ["kind"] = kind,
            ["file"] = Path.GetFullPath(path),
            ["line"] = Math.Max(0, line),
            ["character"] = Math.Max(0, character),
            ["compiler"] = compiler,
            ["depth"] = Math.Max(0, depth),
        };
        var result = await sidecar
            .InvokeAsync(request, Path.GetDirectoryName(Path.GetFullPath(path)), cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
            LastError = sidecar.LastError;
        return result;
    }

    /** 为什么现在给不出编译期语义; null 表示可以。 */
    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the TypeScript analyzer is disabled in configuration";
        if (Install() is not null)
            return null;
        return options.NodePath is { Length: > 0 } configured
            ? $"the configured nodePath '{configured}' is not a usable node executable"
            : "no 'node' found: check the project, NODE_HOME, PATH, or a known install location";
    }

    /** 找到的那一份 node: 供能力报告说明用的是哪一个、从哪一层找到的。 */
    public ToolchainInstall? Install(string? projectDirectory = null)
        => options.Enabled
            ? ToolchainLocator.Locate(new ToolchainQuery("node")
            {
                ExplicitPath = options.NodePath,
                ProjectDirectory = projectDirectory,
                ProjectCandidates = ["node_modules/.bin/node"],
                EnvironmentHomes = ["NODE_HOME", "NVM_HOME", "NVM_SYMLINK"],
                WellKnown = OperatingSystem.IsWindows()
                    ? ["%ProgramFiles%\\nodejs", "%NVM_SYMLINK%", "%LOCALAPPDATA%\\nvs\\*\\*\\x64\\node"]
                    : ["/opt/homebrew/opt/node/bin", "/usr/local/opt/node/bin", "~/.nvm/versions/node/*/bin"],
            })
            : null;

    public string? Node() => Install()?.Executable;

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
        candidates.AddRange(GlobalNodeModules().Select(global => Path.Combine(global, "typescript", "lib", "typescript.js")));
        return candidates.FirstOrDefault(File.Exists);
    }

    /** 全局 node_modules: npm 的默认位置, 加上 node 自己所在目录旁边的那一份。 */
    private IEnumerable<string> GlobalNodeModules()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules");
        }
        else
        {
            yield return "/usr/local/lib/node_modules";
            yield return "/usr/lib/node_modules";
        }

        if (Node() is { } node)
        {
            var bin = Path.GetDirectoryName(node);
            var prefix = bin is null ? null : Path.GetDirectoryName(bin);
            if (prefix is not null)
                yield return Path.Combine(prefix, "lib", "node_modules");
        }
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
