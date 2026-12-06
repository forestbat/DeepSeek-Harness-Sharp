using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Dsh.Runtime;
using Dsh.Software.Platform;

namespace Dsh.Software.Execution;

public sealed record CommandOutput(int ExitCode, string Stdout, string Stderr, bool TimedOut = false);

public sealed record HttpQueryResult(int StatusCode, string Body);

public sealed record HttpDownloadResult(string TempFilePath, long ContentLength);

public interface ISoftwareCommandRunner
{
    int RecommendedConcurrency(int requestedJobs);
    Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken);
    Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout,
        Action<string> onLine, CancellationToken cancellationToken);
    Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken);
    Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken);
}

/** Real subprocess + HTTP runner wired to OutboundProxy, process-tree cancellation, and secret redaction. */
public sealed class ProcessCommandRunner : ISoftwareCommandRunner, IDisposable
{
    public const int MaxCaptureBytes = 1024 * 1024;
    public const int MaxStreamLineChars = 65536;
    private static readonly TimeSpan RetryCap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PipeDrainGracePeriod = TimeSpan.FromMilliseconds(500);
    private static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.Compiled);
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private bool _disposed;

    public ProcessCommandRunner(OutboundProxy? proxy = null, HttpMessageHandler? handlerOverride = null)
    {
        if (handlerOverride is not null)
        {
            _http = new HttpClient(handlerOverride, disposeHandler: false);
            _ownsHttp = false;
        }
        else if (proxy is not null)
        {
            var handler = proxy.CreateHandler(
                allowAutoRedirect: true,
                automaticDecompression: DecompressionMethods.GZip | DecompressionMethods.Deflate,
                useCookies: false);
            _http = new HttpClient(handler, disposeHandler: true);
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient();
            _ownsHttp = true;
        }
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("dsh-software/1.0");
    }

    public int RecommendedConcurrency(int requestedJobs)
    {
        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (memory <= 0)
            return Math.Clamp(requestedJobs, 1, 8);
        var gib = memory / (1024.0 * 1024.0 * 1024.0);
        var cap = gib < 1.0 ? 2 : Math.Max(2, (int)Math.Floor(gib * 2));
        return Math.Clamp(requestedJobs, 1, cap);
    }

    public async Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var workingDir = Directory.Exists(facts.HomeDir) ? facts.HomeDir : Path.GetTempPath();
        if (SoftwareShell.TryParseSimpleCommand(command, facts.Os) is { } simple)
        {
            var resolved = SoftwareShell.Which(simple.Executable, effectivePath, facts.Os);
            if (resolved is null)
                return new CommandOutput(127, "", $"{simple.Executable}: not found");

            var ext = Path.GetExtension(resolved);
            var isCmdBatch = facts.Os == "windows" &&
                (ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase));
            var isPowerShellScript = facts.Os == "windows" && ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase);

            if (!isPowerShellScript && (!isCmdBatch || CanRunViaCmdBatch(resolved, simple.Arguments)))
            {
                var fastStartInfo = CreateBaseStartInfo(facts, effectivePath, workingDir);
                if (isCmdBatch)
                    ConfigureCmdBatchStartInfo(fastStartInfo, resolved, effectivePath, simple.Arguments);
                else
                    ConfigureDirectStartInfo(fastStartInfo, resolved, simple.Arguments);

                try
                {
                    return await RunCaptureStartInfoAsync(fastStartInfo, timeout, cancellationToken).ConfigureAwait(false);
                }
                catch (System.ComponentModel.Win32Exception) when (!isCmdBatch)
                {
                }
            }
        }

        var startInfo = CreateStartInfo(command, facts, effectivePath, workingDir);
        return await RunCaptureStartInfoAsync(startInfo, timeout, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<CommandOutput> RunCaptureStartInfoAsync(
        ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start shell process.");
        process.StandardInput.Close();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        using var drainCts = new CancellationTokenSource();

        StringBuilder stdoutBuffer = new();
        StringBuilder stderrBuffer = new();
        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxCaptureBytes, stdoutBuffer, drainCts.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxCaptureBytes, stderrBuffer, drainCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            KillTree(process);
            if (!timedOut)
            {
                await CancelDrainAsync(process, stdoutTask, stderrTask, drainCts).ConfigureAwait(false);
                throw;
            }
        }

        await DrainWithTimeoutAsync(process, stdoutTask, stderrTask, drainCts).ConfigureAwait(false);

        var stdout = CleanText(ReadBufferSnapshot(stdoutTask, stdoutBuffer));
        var stderr = CleanText(ReadBufferSnapshot(stderrTask, stderrBuffer));
        return new CommandOutput(timedOut ? -1 : process.ExitCode, stdout, stderr, timedOut);
    }

    public async Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath,
        string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(workingDirectory);
        var startInfo = CreateStartInfo(command, facts, effectivePath, workingDirectory);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start shell process.");
        process.StandardInput.Close();

        var secrets = CollectSecrets(startInfo.Environment);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        using var drainCts = new CancellationTokenSource();

        var stdoutTask = PumpStreamAsync(process.StandardOutput, secrets, onLine, drainCts.Token);
        var stderrTask = PumpStreamAsync(process.StandardError, secrets, onLine, drainCts.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            if (!cancellationToken.IsCancellationRequested)
            {
                await DrainWithTimeoutAsync(process, stdoutTask, stderrTask, drainCts).ConfigureAwait(false);
                throw new TimeoutException($"Step timed out after {timeout.TotalSeconds:0}s.");
            }
            await CancelDrainAsync(process, stdoutTask, stderrTask, drainCts).ConfigureAwait(false);
            throw;
        }

        await DrainWithTimeoutAsync(process, stdoutTask, stderrTask, drainCts).ConfigureAwait(false);
        return process.ExitCode;
    }

    public async Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken)
    {
        const int maxAttempts = 2;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = CreateRequest(url);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (ShouldRetryStatus(status) && attempt < maxAttempts)
                {
                    await DelayForRetryAsync(response, attempt, TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return new HttpQueryResult(status, body);
            }
            catch (HttpRequestException) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var tempPath = Path.Combine(targetDirectory, $".dl-{Guid.NewGuid():N}.tmp");
            try
            {
                using var request = CreateRequest(url);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (ShouldRetryStatus(status) && attempt < maxAttempts)
                {
                    await DelayForRetryAsync(response, attempt, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                await using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var local = File.Create(tempPath))
                    await remote.CopyToAsync(local, cancellationToken).ConfigureAwait(false);
                var length = new FileInfo(tempPath).Length;
                return new HttpDownloadResult(tempPath, length);
            }
            catch (Exception error) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or TaskCanceledException)
            {
                TryDeleteFile(tempPath);
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }
    }

    public static string Redact(string text, IReadOnlyList<string> secrets)
    {
        var result = text;
        foreach (var secret in secrets)
            result = result.Replace(secret, "***", StringComparison.Ordinal);
        return result;
    }

    private static HttpRequestMessage CreateRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        }
        return request;
    }

    private static bool ShouldRetryStatus(int statusCode)
        => statusCode == 429 || statusCode >= 500;

    private static async Task DelayForRetryAsync(HttpResponseMessage response, int attempt, TimeSpan baseDelay, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromTicks(baseDelay.Ticks * (1L << Math.Min(attempt - 1, 4)));
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            delay = delta <= RetryCap ? delta : RetryCap;
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private static ProcessStartInfo CreateStartInfo(string command, SoftwareFacts facts, string effectivePath, string workingDirectory)
    {
        var startInfo = CreateBaseStartInfo(facts, effectivePath, workingDirectory);
        SoftwareShell.ConfigureShellCommand(startInfo, command, facts.Os);
        return startInfo;
    }

    private static ProcessStartInfo CreateBaseStartInfo(SoftwareFacts facts, string effectivePath, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.Environment["PATH"] = effectivePath;
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.Environment["DEBIAN_FRONTEND"] = "noninteractive";
        startInfo.Environment["RUSTUP_IO_THREADS"] = "1";
        startInfo.Environment["DSH_SOFTWARE_STATE_DIR"] = facts.StateDir;
        if (!string.IsNullOrWhiteSpace(facts.HomeDir))
            startInfo.Environment["HOME"] = facts.HomeDir;
        return startInfo;
    }

    private static void ConfigureDirectStartInfo(ProcessStartInfo startInfo, string resolvedPath, IReadOnlyList<string> arguments)
    {
        startInfo.FileName = resolvedPath;
        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);
    }

    private static bool CanRunViaCmdBatch(string resolvedPath, IReadOnlyList<string> arguments)
    {
        static bool ContainsUnsafeCmdChar(string value)
            => value.IndexOfAny(['"', '%', '!', '\r', '\n']) >= 0;

        return !ContainsUnsafeCmdChar(resolvedPath) && !arguments.Any(ContainsUnsafeCmdChar);
    }

    private static void ConfigureCmdBatchStartInfo(
        ProcessStartInfo startInfo, string resolvedPath, string effectivePath, IReadOnlyList<string> arguments)
    {
        startInfo.FileName = SoftwareShell.Which("cmd.exe", effectivePath, "windows") ?? "cmd.exe";
        StringBuilder cmdLine = new();
        cmdLine.Append('"').Append(resolvedPath).Append('"');
        foreach (var arg in arguments)
        {
            cmdLine.Append(' ');
            if (arg.Length == 0 || arg.IndexOfAny([' ', '\t', '&', '|', '<', '>', '^', '(', ')', ';', ',', '=']) >= 0)
                cmdLine.Append('"').Append(arg).Append('"');
            else
                cmdLine.Append(arg);
        }
        startInfo.Arguments = $"/d /s /c \"{cmdLine}\"";
    }

    private static IReadOnlyList<string> CollectSecrets(IDictionary<string, string?> environment)
    {
        List<string> values = [];
        foreach (var (key, value) in environment)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 8)
                continue;
            var upper = key.ToUpperInvariant();
            if (upper.Contains("TOKEN", StringComparison.Ordinal) ||
                upper.Contains("SECRET", StringComparison.Ordinal) ||
                upper.Contains("PASSWORD", StringComparison.Ordinal) ||
                upper.Contains("PASSWD", StringComparison.Ordinal) ||
                upper.Contains("API_KEY", StringComparison.Ordinal) ||
                upper.Contains("PRIVATE_KEY", StringComparison.Ordinal))
            {
                values.Add(value);
            }
        }
        return [.. values.Distinct(StringComparer.Ordinal).OrderByDescending(static v => v.Length)];
    }

    private static async Task DrainWithTimeoutAsync(
        Process process, Task stdoutTask, Task stderrTask, CancellationTokenSource drainCts)
    {
        var all = Task.WhenAll(stdoutTask, stderrTask);
        try
        {
            await all.WaitAsync(PipeDrainGracePeriod).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A detached grandchild may still hold stdout/stderr handles open after the root exits or is killed.
            await CancelDrainAsync(process, stdoutTask, stderrTask, drainCts).ConfigureAwait(false);
        }
    }

    private static async Task CancelDrainAsync(
        Process process, Task stdoutTask, Task stderrTask, CancellationTokenSource drainCts)
    {
        await drainCts.CancelAsync().ConfigureAwait(false);
        ClosePipes(process);
        ObserveFaults(stdoutTask);
        ObserveFaults(stderrTask);
    }

    private static void ClosePipes(Process process)
    {
        try { process.StandardOutput.BaseStream.Dispose(); }
        catch (Exception) { }
        try { process.StandardError.BaseStream.Dispose(); }
        catch (Exception) { }
    }

    private static void ObserveFaults(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static string ReadBufferSnapshot(Task<string> task, StringBuilder buffer)
    {
        if (task.IsCompletedSuccessfully)
            return task.Result;
        lock (buffer)
            return buffer.ToString();
    }

    private static async Task<string> ReadBoundedAsync(
        StreamReader reader, int maxBytes, StringBuilder sb, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var remaining = maxBytes;
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (remaining > 0)
                {
                    var take = Math.Min(read, remaining);
                    lock (sb)
                        sb.Append(buffer, 0, take);
                    remaining -= take;
                }
            }
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException)
        {
        }
        lock (sb)
            return sb.ToString();
    }

    private static async Task PumpStreamAsync(
        StreamReader reader, IReadOnlyList<string> secrets, Action<string> onLine, CancellationToken cancellationToken)
    {
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } rawLine)
            {
                var cleaned = CleanText(rawLine);
                if (cleaned.Length > MaxStreamLineChars)
                    cleaned = cleaned[..MaxStreamLineChars];
                if (secrets.Count > 0)
                    cleaned = Redact(cleaned, secrets);
                onLine(cleaned);
            }
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or IOException or InvalidOperationException)
        {
        }
    }

    private static string CleanText(string text)
    {
        var withoutAnsi = AnsiEscapeRegex.Replace(text, "");
        if (!withoutAnsi.Contains('\r', StringComparison.Ordinal))
            return withoutAnsi;
        var lines = withoutAnsi.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var cr = lines[i].LastIndexOf('\r');
            if (cr >= 0 && cr < lines[i].Length - 1)
                lines[i] = lines[i][(cr + 1)..];
            else
                lines[i] = lines[i].TrimEnd('\r');
        }
        return string.Join('\n', lines);
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttp)
            _http.Dispose();
    }
}
