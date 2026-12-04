using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Swift;

/**
 * Swift 的语义来源: swiftc 自己的 -dump-ast。
 *
 * 类型、成员签名、声明引用与声明位置都是编译器解析后的结果; 一次调用覆盖传入的全部文件,
 * 所以把目标文件与同目录兄弟文件一起 dump, 模块内的跨文件引用才解析得出来。
 */
public sealed class SwiftAnalyzer(SwiftOptions options)
{
    private readonly ConcurrentDictionary<string, (string Guard, SwiftNode Root)> _cache = new(StringComparer.Ordinal);

    public string Name => "swiftc-ast";

    public string? LastError { get; private set; }

    public bool IsAvailable => Unavailable() is null;

    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the Swift analyzer is disabled in configuration";
        if (Install() is null)
        {
            return options.SwiftcPath is { Length: > 0 } configured
                ? $"the configured swiftcPath '{configured}' is not a usable swiftc executable"
                : "no 'swiftc' found: check the project, PATH, or a known install location";
        }

        // 只有 Windows 需要显式给 -sdk: 其他平台由 swiftc 自己找标准库。
        return OperatingSystem.IsWindows() && Sdk() is null
            ? "swiftc was found but its platform SDK was not: set sdkPath to the Windows SDK directory"
            : null;
    }

    /** 找到的那一份 swiftc: 供能力报告说明用的是哪一个、从哪一层找到的。 */
    public ToolchainInstall? Install()
        => options.Enabled
            ? ToolchainLocator.Locate(new ToolchainQuery("swiftc")
            {
                ExplicitPath = options.SwiftcPath,
                WellKnown = OperatingSystem.IsWindows()
                    ?
                    [
                        "%LOCALAPPDATA%\\Programs\\Swift\\Toolchains\\*\\usr\\bin",
                        "%ProgramFiles%\\Swift\\Toolchains\\*\\usr\\bin",
                    ]
                    : ["/usr/bin", "/usr/local/bin", "/opt/swift/*/usr/bin", "~/.swiftly/bin"],
            })
            : null;

    /**
     * 平台 SDK。
     *
     * Windows 上的 Swift 工具链把标准库放在 `Platforms\<版本>\Windows.platform\Developer\SDKs\*.sdk`,
     * 与 `Toolchains\<版本>` 同级; 不给 -sdk 时 swiftc 连标准库都加载不了。
     * macOS / Linux 由 swiftc 自己找, 返回 null 表示不加 -sdk。
     */
    public string? Sdk()
    {
        if (!string.IsNullOrWhiteSpace(options.SdkPath))
            return Directory.Exists(options.SdkPath) ? Path.GetFullPath(options.SdkPath) : null;
        if (!OperatingSystem.IsWindows())
            return null;
        var swiftc = Install()?.Executable;
        if (swiftc is null)
            return null;
        var root = SwiftRoot(swiftc);
        if (root is null)
            return null;
        var pattern = Path.Combine(root, "Platforms", "*", "Windows.platform", "Developer", "SDKs", "*.sdk");
        return ToolchainPlaces.Expand(pattern).FirstOrDefault();
    }

    public async Task<SwiftNode?> ParseAsync(string path, CancellationToken cancellationToken = default)
    {
        LastError = null;
        var swiftc = Install()?.Executable;
        if (swiftc is null)
        {
            LastError = Unavailable();
            return null;
        }

        var full = Path.GetFullPath(path);
        var files = ModuleFiles(full).ToArray();
        var guard = Guard(files);
        if (_cache.TryGetValue(full, out var cached) && cached.Guard == guard)
            return cached.Root;

        var startInfo = new ProcessStartInfo
        {
            FileName = swiftc,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(full) ?? Environment.CurrentDirectory,
        };
        startInfo.ArgumentList.Add("-dump-ast");
        if (Sdk() is { } sdk)
        {
            startInfo.ArgumentList.Add("-sdk");
            startInfo.ArgumentList.Add(sdk);
        }

        foreach (var file in files)
            startInfo.ArgumentList.Add(file);
        startInfo.Environment["PATH"] = ToolchainFiles.ChildPath(Path.GetDirectoryName(swiftc));

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                LastError = "failed to start swiftc";
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken)
                .WaitAsync(options.Timeout ?? SwiftOptions.DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (output.Length > options.MaxDumpChars)
            {
                LastError = $"the AST dump exceeds {options.MaxDumpChars} characters";
                return null;
            }

            // 有诊断时 swiftc 会把 dump 与错误信息混在 stderr 里, 甚至把不同文件分到两条流;
            // 两边都解析, 按文件名合并, 同名以更完整的那次为准。
            var root = Combine(SwiftDumpParser.Parse(output), SwiftDumpParser.Parse(error));
            if (root is null)
            {
                LastError = ErrorLine(error) ?? "swiftc produced no AST";
                return null;
            }

            // 有错误时 dump 依然可用, 只是被引用的符号会退化; 把原因留在 LastError 里给上层报 partial。
            if (process.ExitCode != 0)
                LastError = ErrorLine(error);
            _cache[full] = (guard, root);
            return root;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LastError = exception.Message;
            return null;
        }
    }

    /** 合并两条流解析出的树: 按文件去重, 同名的取节点更多的那一份。 */
    private static SwiftNode? Combine(SwiftNode? first, SwiftNode? second)
    {
        if (first is null)
            return second;
        if (second is null)
            return first;
        var files = new Dictionary<string, SwiftNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in Files(first).Concat(Files(second)))
        {
            var key = node.Name ?? string.Empty;
            if (!files.TryGetValue(key, out var existing) || Count(node) > Count(existing))
                files[key] = node;
        }

        var children = files.Values.ToArray();
        return children.Length == 1
            ? children[0]
            : new SwiftNode("source_file", null, null, null, null, null, false, default, default, children);
    }

    private static IEnumerable<SwiftNode> Files(SwiftNode root)
        => root.Kind == "source_file" && root.Name is not null ? [root] : root.Children;

    private static int Count(SwiftNode node)
    {
        var count = 1;
        foreach (var child in node.Children)
            count += Count(child);
        return count;
    }

    /** 组成一次 dump 的文件: 目标文件在前, 同目录兄弟文件按名字补齐。 */
    private IEnumerable<string> ModuleFiles(string path)
    {
        yield return path;
        if (!options.IncludeSiblings)
            yield break;
        var directory = Path.GetDirectoryName(path);
        if (directory is null || !Directory.Exists(directory))
            yield break;
        var count = 1;
        foreach (var sibling in Directory.EnumerateFiles(directory, "*.swift").Order(StringComparer.Ordinal))
        {
            if (count >= Math.Max(1, options.MaxModuleFiles))
                yield break;
            if (string.Equals(sibling, path, StringComparison.OrdinalIgnoreCase))
                continue;
            count++;
            yield return sibling;
        }
    }

    /** 缓存判据: 参与 dump 的文件与它们的修改时间; 任何一份变了就重新 dump。 */
    private static string Guard(IEnumerable<string> files)
        => string.Join('|', files.Select(file => $"{file}:{File.GetLastWriteTimeUtc(file).Ticks}"));

    /** `<Swift 根>\Toolchains\<版本>\usr\bin\swiftc.exe` → `<Swift 根>`。 */
    private static string? SwiftRoot(string swiftc)
    {
        var directory = Path.GetDirectoryName(swiftc);
        for (var step = 0; step < 4 && directory is not null; step++)
            directory = Path.GetDirectoryName(directory);
        return directory is not null && Directory.Exists(Path.Combine(directory, "Platforms")) ? directory : null;
    }

    /** 第一条诊断行; dump 本身也在 stderr 里, 只挑带 error: 的行。 */
    private static string? ErrorLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.Contains("error:", StringComparison.Ordinal))
                continue;
            return trimmed.Length > 300 ? trimmed[..300] : trimmed;
        }

        return null;
    }
}
