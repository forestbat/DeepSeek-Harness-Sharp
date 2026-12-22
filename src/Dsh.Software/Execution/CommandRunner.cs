using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Dsh.Agent;
using Dsh.Runtime;
using Dsh.Runtime.Logging;
using Dsh.Software.Platform;
using Dsh.Subprocess;

namespace Dsh.Software.Execution;

public sealed record CommandOutput(int ExitCode, string Stdout, string Stderr, bool TimedOut = false);

public sealed record HttpQueryResult(int StatusCode, string Body);

public sealed record HttpDownloadResult(string TempFilePath, long ContentLength);

public interface ISoftwareCommandRunner
{
    int RecommendedConcurrency(int requestedJobs);
    Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken);
    Task<CommandOutput> CaptureAsync(string command, string? resolvedExecutable, SoftwareFacts facts, string effectivePath,
        TimeSpan timeout, CancellationToken cancellationToken)
        => CaptureAsync(command, facts, effectivePath, timeout, cancellationToken);
    Task<CommandOutput> CaptureArgvAsync(IReadOnlyList<string> argv, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken)
        => CaptureAsync(string.Join(' ', argv.Select(arg => SoftwareShell.Quote(arg, facts.Os))), facts, effectivePath, timeout, cancellationToken);
    Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout,
        Action<string> onLine, CancellationToken cancellationToken, ToolRunContext? runContext = null);
    Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken);
    Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken);
}

/** Subprocess + HTTP runner delegating process execution, scrubbed env, drain, and authorization to SubprocessService. */
public sealed partial class ProcessCommandRunner : ISoftwareCommandRunner, IDisposable
{
    public const int MaxCaptureBytes = 1024 * 1024;
    public const int MaxStreamLineChars = 65536;
    private static readonly TimeSpan RetryCap = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StreamPollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan MetadataHttpTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DownloadHttpTimeout = TimeSpan.FromSeconds(180);

    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
    private static partial Regex AnsiEscapeRegex();

    private readonly SubprocessService _subprocess;
    private readonly bool _ownsSubprocess;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private bool _disposed;

    public ProcessCommandRunner(OutboundProxy? proxy = null, HttpMessageHandler? handlerOverride = null)
        : this(new SubprocessService(new Context()), ownsSubprocess: true, proxy, handlerOverride)
    {
    }

    public ProcessCommandRunner(SubprocessService subprocess, OutboundProxy? proxy = null, HttpMessageHandler? handlerOverride = null)
        : this(subprocess, ownsSubprocess: false, proxy, handlerOverride)
    {
    }

    private ProcessCommandRunner(SubprocessService subprocess, bool ownsSubprocess, OutboundProxy? proxy, HttpMessageHandler? handlerOverride)
    {
        _subprocess = subprocess;
        _ownsSubprocess = ownsSubprocess;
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

    public static IReadOnlyList<string> ResolveExecutionArgv(string command, SoftwareFacts facts, string effectivePath)
    {
        var simple = SoftwareShell.TryParseSimpleCommand(command, facts.Os);
        var resolved = simple is { } parsed ? SoftwareShell.Which(parsed.Executable, effectivePath, facts.Os) : null;
        return ResolveExecutionArgv(simple, resolved, command, facts, effectivePath, out _);
    }

    private static bool IsWindowsScript(string path, string os)
    {
        if (os != "windows")
            return false;
        var ext = Path.GetExtension(path);
        return ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ResolveExecutionArgv(
        SimpleCommand? simple,
        string? resolvedExecutable,
        string command,
        SoftwareFacts facts,
        string effectivePath,
        out bool usedDirectBinary)
    {
        if (simple is { } parsed && resolvedExecutable is not null && !IsWindowsScript(resolvedExecutable, facts.Os))
        {
            usedDirectBinary = true;
            return [resolvedExecutable, .. parsed.Arguments];
        }
        usedDirectBinary = false;
        return SoftwareShell.BuildShellArgv(command, facts.Os, effectivePath);
    }

    public Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath,
        TimeSpan timeout, CancellationToken cancellationToken)
        => CaptureAsync(command, resolvedExecutable: null, facts, effectivePath, timeout, cancellationToken);

    public async Task<CommandOutput> CaptureAsync(string command, string? resolvedExecutable, SoftwareFacts facts, string effectivePath,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var simple = SoftwareShell.TryParseSimpleCommand(command, facts.Os);
        if (simple is { } parsed)
        {
            resolvedExecutable ??= SoftwareShell.Which(parsed.Executable, effectivePath, facts.Os);
            if (resolvedExecutable is null)
                return new CommandOutput(127, "", $"{parsed.Executable}: not found");
        }

        var argv = ResolveExecutionArgv(simple, resolvedExecutable, command, facts, effectivePath, out var usedDirectBinary);
        return await CaptureResolvedArgvAsync(argv, usedDirectBinary ? command : null, facts, effectivePath, timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<CommandOutput> CaptureArgvAsync(IReadOnlyList<string> argv, SoftwareFacts facts, string effectivePath,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (argv.Count == 0)
            return Task.FromResult(new CommandOutput(127, "", "empty command"));
        var shellCommand = string.Join(' ', argv.Select(arg => SoftwareShell.Quote(arg, facts.Os)));
        if (IsWindowsScript(argv[0], facts.Os))
        {
            var shellArgv = SoftwareShell.BuildShellArgv(shellCommand, facts.Os, effectivePath);
            return RunCaptureArgvAsync(shellArgv, facts, effectivePath, WorkingDirectoryFor(facts), timeout, cancellationToken);
        }
        return CaptureResolvedArgvAsync(argv, shellCommand, facts, effectivePath, timeout, cancellationToken);
    }

    private async Task<CommandOutput> CaptureResolvedArgvAsync(
        IReadOnlyList<string> argv,
        string? shellFallbackCommand,
        SoftwareFacts facts,
        string effectivePath,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workingDir = WorkingDirectoryFor(facts);
        try
        {
            return await RunCaptureArgvAsync(argv, facts, effectivePath, workingDir, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception) when (shellFallbackCommand is not null)
        {
            var shellArgv = SoftwareShell.BuildShellArgv(shellFallbackCommand, facts.Os, effectivePath);
            return await RunCaptureArgvAsync(shellArgv, facts, effectivePath, workingDir, timeout, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string WorkingDirectoryFor(SoftwareFacts facts)
        => Directory.Exists(facts.HomeDir) ? facts.HomeDir : Path.GetTempPath();

    public async Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath,
        string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken, ToolRunContext? runContext = null)
    {
        Directory.CreateDirectory(workingDirectory);
        var argv = SoftwareShell.BuildShellArgv(command, facts.Os, effectivePath);
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var spec = CreateSpawnSpec(argv, facts, effectivePath, workingDirectory, linked.Token);
        using var handle = runContext is not null
            ? await _subprocess.SpawnAsync(spec, runContext).ConfigureAwait(false)
            : _subprocess.Spawn(spec);

        var stdoutPump = new LinePump(handle.StdoutReader, onLine);
        var stderrPump = new LinePump(handle.StderrReader, onLine);

        using var timer = new PeriodicTimer(StreamPollInterval);
        while (!handle.Done.IsCompleted)
        {
            stdoutPump.Drain();
            stderrPump.Drain();
            if (handle.Done.IsCompleted)
                break;
            var tick = timer.WaitForNextTickAsync(CancellationToken.None).AsTask();
            await Task.WhenAny(handle.Done, tick).ConfigureAwait(false);
        }

        var outcome = await handle.Done.ConfigureAwait(false);
        while (stdoutPump.Drain() || stderrPump.Drain())
        {
        }
        stdoutPump.Flush();
        stderrPump.Flush();

        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);
        if (timeoutCts.IsCancellationRequested)
            throw new TimeoutException($"Step timed out after {timeout.TotalSeconds:0}s.");

        return outcome.ExitCode ?? -1;
    }

    public Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken)
        => SendWithRetryAsync(
            maxAttempts: 2,
            baseDelay: TimeSpan.FromSeconds(1),
            attemptTimeout: MetadataHttpTimeout,
            url,
            async (response, token) =>
            {
                var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                return new HttpQueryResult((int)response.StatusCode, body);
            },
            onRetryableFailure: null,
            cancellationToken);

    public Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        string? tempPath = null;
        return SendWithRetryAsync(
            maxAttempts: 3,
            baseDelay: TimeSpan.FromSeconds(2),
            attemptTimeout: DownloadHttpTimeout,
            url,
            async (response, token) =>
            {
                response.EnsureSuccessStatusCode();
                tempPath = Path.Combine(targetDirectory, $".dl-{Guid.NewGuid():N}.tmp");
                await using (var remote = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var local = File.Create(tempPath))
                    await remote.CopyToAsync(local, token).ConfigureAwait(false);
                var result = new HttpDownloadResult(tempPath, new FileInfo(tempPath).Length);
                tempPath = null;
                return result;
            },
            onRetryableFailure: () =>
            {
                OwnerOnlyStorage.TryDelete(tempPath);
                tempPath = null;
            },
            cancellationToken);
    }

    private async Task<T> SendWithRetryAsync<T>(
        int maxAttempts,
        TimeSpan baseDelay,
        TimeSpan attemptTimeout,
        string url,
        Func<HttpResponseMessage, CancellationToken, Task<T>> handleResponse,
        Action? onRetryableFailure,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = CreateRequest(url);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(attemptTimeout);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (ShouldRetryStatus(status) && attempt < maxAttempts)
                {
                    await DelayForRetryAsync(response, attempt, baseDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                return await handleResponse(response, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < maxAttempts && !cancellationToken.IsCancellationRequested &&
                error is HttpRequestException or IOException or OperationCanceledException)
            {
                onRetryableFailure?.Invoke();
                await Task.Delay(TimeSpan.FromTicks(baseDelay.Ticks * attempt), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                onRetryableFailure?.Invoke();
                throw;
            }
        }
    }

    private async Task<CommandOutput> RunCaptureArgvAsync(
        IReadOnlyList<string> argv,
        SoftwareFacts facts,
        string effectivePath,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using var handle = _subprocess.Spawn(CreateSpawnSpec(argv, facts, effectivePath, workingDirectory, linked.Token));
        var outcome = await handle.Done.ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);

        var stdout = CleanText(Redaction.Apply(handle.StdoutReader.ReadFrom(0).Text));
        var stderr = CleanText(Redaction.Apply(handle.StderrReader.ReadFrom(0).Text));
        var timedOut = timeoutCts.IsCancellationRequested;
        return new CommandOutput(timedOut ? -1 : outcome.ExitCode ?? -1, stdout, stderr, timedOut);
    }

    private static SubprocessSpawnSpec CreateSpawnSpec(
        IReadOnlyList<string> argv,
        SoftwareFacts facts,
        string effectivePath,
        string workingDirectory,
        CancellationToken signal)
    {
        Dictionary<string, string?> env = new(StringComparer.Ordinal)
        {
            ["PATH"] = effectivePath,
            ["NO_COLOR"] = "1",
            ["DEBIAN_FRONTEND"] = "noninteractive",
            ["RUSTUP_IO_THREADS"] = "1",
        };
        if (!string.IsNullOrWhiteSpace(facts.HomeDir))
            env["HOME"] = facts.HomeDir;

        return new SubprocessSpawnSpec
        {
            Argv = argv,
            Cwd = workingDirectory,
            Env = env,
            Stdout = new SubprocessCollect(MaxCaptureBytes, null),
            Stderr = new SubprocessCollect(MaxCaptureBytes, null),
            Signal = signal,
        };
    }

    private sealed class LinePump(SubprocessOutputReader reader, Action<string> onLine)
    {
        private readonly StringBuilder _pending = new();
        private long _offset;

        public bool Drain()
        {
            var chunk = reader.ReadFrom(_offset);
            if (chunk.NextOffset == _offset)
                return false;
            _offset = chunk.NextOffset;
            if (!string.IsNullOrEmpty(chunk.Text))
                ConsumeChunk(chunk.Text);
            return true;
        }

        public void Flush()
        {
            while (Drain())
            {
            }
            if (_pending.Length == 0)
                return;
            EmitLine(_pending.ToString());
            _pending.Clear();
        }

        private void ConsumeChunk(string text)
        {
            var start = 0;
            while (start < text.Length)
            {
                var nl = text.IndexOf('\n', start);
                if (nl < 0)
                {
                    _pending.Append(text, start, text.Length - start);
                    return;
                }
                if (_pending.Length > 0)
                {
                    _pending.Append(text, start, nl - start);
                    EmitLine(_pending.ToString());
                    _pending.Clear();
                }
                else
                {
                    EmitLine(text[start..nl]);
                }
                start = nl + 1;
            }
        }

        private void EmitLine(string rawLine)
        {
            var cleaned = CleanText(Redaction.Apply(rawLine));
            if (cleaned.Length > MaxStreamLineChars)
                cleaned = cleaned[..MaxStreamLineChars];
            onLine(cleaned);
        }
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

    private static string CleanText(string text)
    {
        var withoutAnsi = AnsiEscapeRegex().Replace(text, "");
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

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_ownsHttp)
            _http.Dispose();
        if (_ownsSubprocess)
            _subprocess.Dispose();
    }
}
