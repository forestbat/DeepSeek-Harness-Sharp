using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Dsh.Lsp.Toolchain;

/** 让工具自己报版本: 不按目录结构猜, 直接问可执行文件。结果按路径缓存。 */
public static class ToolchainVersions
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    private static readonly ConcurrentDictionary<string, string> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /**
     * 版本是稳定属性, 读失败却是瞬时的: 冷启动、机器繁忙、超时都可能让一次探测落空。
     * 因此只缓存成功的结果, 并在放弃前再探一次 —— 第二次数十毫秒就够, 因为驱动已经被读进页缓存。
     */
    public static string? Read(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
            return null;
        if (Cache.TryGetValue(executable, out var cached))
            return cached;
        var version = Probe(executable) ?? Probe(executable);
        if (version is not null)
            Cache[executable] = version;
        return version;
    }

    private static string? Probe(string executable)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            // 探测不该依赖调用方的当前目录: 那里可能已经不存在(Linux 上进程会因此起不来)。
            if (Path.GetDirectoryName(executable) is { Length: > 0 } directory && Directory.Exists(directory))
                startInfo.WorkingDirectory = directory;
            foreach (var argument in Arguments(executable))
                startInfo.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                return null;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit((int)ProbeTimeout.TotalMilliseconds))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            var text = FirstLine(output.GetAwaiter().GetResult());
            // 退出的工具没报版本: 把它的错误文本当成版本会让能力报告编出一个并不存在的版本。
            return process.ExitCode == 0 ? text ?? FirstLine(error.GetAwaiter().GetResult()) : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /** 版本探针的参数按工具自己的习惯: 以 - 开头的才算选项, 否则是子命令。 */
    private static IReadOnlyList<string> Arguments(string executable)
        => Path.GetFileNameWithoutExtension(executable).ToLowerInvariant() switch
        {
            "go" => ["version"],
            "java" or "javac" => ["-version"],
            "rustc" or "cargo" or "rust-analyzer" or "rustup" => ["--version"],
            "dotnet" => ["--version"],
            _ => ["--version"],
        };

    private static string? FirstLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                return trimmed.Length > 200 ? trimmed[..200] : trimmed;
        }

        return null;
    }
}