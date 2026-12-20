using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Analysis;

/** 外部语言分析器的启动方式: 可执行文件 + 参数 + 环境变量覆盖。 */
public sealed record SidecarLaunch(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string>? Environment = null,
    TimeSpan? Timeout = null)
{
    public static SidecarLaunch Process(string fileName, params string[] arguments)
        => new(fileName, arguments);
}

/**
 * 一次请求一个进程的外部语言分析器。
 *
 * 协议是单行 JSON 进出: 请求带 kind, 响应是 {"ok":bool,"error":string?,"result":...}。
 * 分析器崩了只让这一次请求失败, 不会污染长期存活的本进程。
 */
public sealed class AnalyzerSidecar(SidecarLaunch launch, string name)
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private const int MaxErrorLines = 2;

    public string Name { get; } = name;

    public string? LastError { get; private set; }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(launch.FileName) && Resolve(launch.FileName) is not null;

    public async Task<JsonElement?> InvokeAsync(
        JsonObject request,
        string? workingDirectory,
        CancellationToken cancellationToken = default)
    {
        LastError = null;
        var executable = Resolve(launch.FileName);
        if (executable is null)
        {
            LastError = $"'{launch.FileName}' is not on PATH";
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in launch.Arguments)
            startInfo.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            startInfo.WorkingDirectory = workingDirectory;
        startInfo.Environment["PATH"] = ToolchainFiles.ChildPath(Path.GetDirectoryName(executable));
        if (launch.Environment is not null)
        {
            foreach (var (key, value) in launch.Environment)
                startInfo.Environment[key] = value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                LastError = $"failed to start {Name}";
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.StandardInput.WriteAsync(request.ToJsonString().AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            process.StandardInput.Close();
            var timeout = launch.Timeout ?? DefaultTimeout;
            await process.WaitForExitAsync(cancellationToken).WaitAsync(timeout, cancellationToken)
                .ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
            {
                LastError = error.Length > 0 ? Condense(error) : $"{Name} returned no output";
                return null;
            }

            using var json = JsonDocument.Parse(output);
            var root = json.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                LastError = root.TryGetProperty("error", out var message)
                    ? Condense(message.GetString() ?? $"{Name} failed")
                    : $"{Name} failed";
                return null;
            }

            return root.TryGetProperty("result", out var result) ? result.Clone() : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LastError = exception.Message;
            TryKill(process);
            return null;
        }
    }

    /**
     * 分析器崩溃时会打印整份运行时或 JS 堆栈: 错误行只留结论, 不把几十 KB 的转储塞进 metadata.missing。
     */
    internal static string Condense(string text)
        => string.Join('\n', text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("at ", StringComparison.Ordinal)
                && !line.StartsWith("goroutine ", StringComparison.Ordinal)
                && !line.Contains(" +0x", StringComparison.Ordinal))
            .Take(MaxErrorLines));

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    /** 绝对路径直接用; 裸名字按 PATH 查。 */
    public static string? Resolve(string fileName) => ToolchainFiles.Resolve(fileName);
}
