using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dsh.Lsp.Analysis;

namespace Dsh.Lsp.Clang;

/**
 * C / C++ 的语义来源: clang 的 -ast-dump=json。
 *
 * 类型、去糖后的类型、访问级别与引用绑定都是编译器给的; 一次 dump 覆盖一门语言的四个 provider,
 * 所以按 (路径, 修改时间) 缓存解析结果, 同一文件只 dump 一次。
 */
public sealed class ClangAnalyzer(ClangOptions options)
{
    private readonly ConcurrentDictionary<string, (DateTime WriteTime, ClangNode Root)> _cache = new(StringComparer.Ordinal);

    public string Name => "clang-ast";

    public string? LastError { get; private set; }

    public bool IsAvailable => Unavailable() is null;

    public string? Unavailable()
    {
        if (!options.Enabled)
            return "the clang analyzer is disabled in configuration";
        return Clang() is null ? "clang was not found: set ClangPath or install LLVM" : null;
    }

    /** 第一个可用的 clang: 显式指定 > PATH > 各平台的常见安装位置。 */
    public string? Clang()
    {
        // 显式指定就是唯一答案: 指错了应当报不可用, 而不是悄悄换成另一个 clang。
        if (!string.IsNullOrWhiteSpace(options.ClangPath))
            return AnalyzerSidecar.Resolve(options.ClangPath);
        foreach (var candidate in Candidates())
        {
            if (AnalyzerSidecar.Resolve(candidate) is { } resolved)
                return resolved;
        }

        return null;
    }

    private IEnumerable<string> Candidates()
    {
        yield return "clang";
        if (OperatingSystem.IsWindows())
        {
            // LLVM 的 Windows 安装包默认不进 PATH, 需要主动找。
            foreach (var root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     })
            {
                yield return Path.Combine(root, "LLVM", "bin", "clang.exe");
            }

            yield break;
        }

        yield return "/usr/bin/clang";
        yield return "/usr/local/bin/clang";
        yield return "/opt/homebrew/opt/llvm/bin/clang";
        foreach (var directory in Directory.Exists("/usr/lib") ? Directory.EnumerateDirectories("/usr/lib", "llvm-*") : [])
            yield return Path.Combine(directory, "bin", "clang");
    }

    public async Task<ClangNode?> ParseAsync(string path, CancellationToken cancellationToken = default)
    {
        LastError = null;
        if (Unavailable() is { } reason)
        {
            LastError = reason;
            return null;
        }

        var full = Path.GetFullPath(path);
        var writeTime = File.GetLastWriteTimeUtc(full);
        if (_cache.TryGetValue(full, out var cached) && cached.WriteTime == writeTime)
            return cached.Root;

        var executable = Clang()!;
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(full)!,
        };
        foreach (var argument in Arguments(full))
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                LastError = "failed to start clang";
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken)
                .WaitAsync(options.Timeout ?? ClangOptions.DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
            {
                LastError = error.Length > 0 ? error.Trim() : "clang produced no AST";
                return null;
            }

            if (output.Length > options.MaxDumpChars)
            {
                LastError = $"the AST dump exceeds {options.MaxDumpChars} characters";
                return null;
            }

            using var json = JsonDocument.Parse(output);
            var root = ClangNode.Parse(json.RootElement);
            if (error.Length > 0)
                LastError = error.Trim();
            _cache[full] = (writeTime, root);
            return root;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LastError = exception.Message;
            return null;
        }
    }

    private IEnumerable<string> Arguments(string path)
    {
        yield return "-fsyntax-only";
        yield return "-Xclang";
        yield return "-ast-dump=json";
        yield return $"-std={options.Standard}";
        if (!string.IsNullOrWhiteSpace(options.Target))
            yield return $"--target={options.Target}";
        foreach (var directory in options.IncludePaths ?? [])
        {
            yield return "-I";
            yield return directory;
        }

        yield return path;
    }
}
