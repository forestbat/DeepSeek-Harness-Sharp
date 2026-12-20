using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Dsh.Runtime.Logging;

/** 逐行落盘的文本日志: 每进程/实例独立按天分文件, 单文件超限后切分 .1/.2…, 启动时清理过期文件; 业务线程只入队, 后台线程批量写入并 flush。 */
public sealed class FileLogProvider : ILoggerProvider
{
    private const string FilePrefix = "dsh-";
    private const string SearchPattern = "dsh-*.log";
    private const int DateLength = 8;
    private const int QueueCapacity = 4096;
    private const int FlushIntervalMs = 200;
    private const int DisposeJoinMilliseconds = 5000;
    private const int BatchSize = 64;
    private static int _nextInstance = -1;

    private readonly string _directory;
    private readonly LoggingOptions _options;
    private readonly int _instance = Interlocked.Increment(ref _nextInstance);
    private readonly Lock _queueSync = new();
    private readonly LinkedList<LogItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Thread _worker;
    private StreamWriter? _writer;
    private DateOnly _date;
    private int _index;
    private bool _disposed;
    private volatile bool _fileDisabled;
    private int _stopRequested;
    private long _droppedInfo;

    public FileLogProvider(string directory, LoggingOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _options = options ?? new LoggingOptions();
        Directory.CreateDirectory(_directory);
        CleanExpired();
        _worker = new Thread(WriteLoop) { IsBackground = true, Name = $"dsh-log-{_instance}" };
        _worker.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public Task FlushAsync()
    {
        if (Volatile.Read(ref _stopRequested) != 0)
            return Task.CompletedTask;
        lock (_queueSync)
        {
            if (_disposed || _fileDisabled)
                return Task.CompletedTask;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.AddLast(new LogItem(completion));
            _signal.Release();
            return completion.Task;
        }
    }

    public void Dispose()
    {
        lock (_queueSync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        Volatile.Write(ref _stopRequested, 1);
        _signal.Release();
        if (Thread.CurrentThread != _worker)
            _worker.Join(DisposeJoinMilliseconds);
        lock (_queueSync)
            CompleteMarkersLocked();
        if (!_worker.IsAlive)
            CloseWriter();
    }

    private void Write(LogLevel level, string categoryName, string text)
    {
        var timestamp = DateTimeOffset.Now;
        var line = $"{timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{LogLevels.ToLabel(level)}] {categoryName}: {Redaction.Apply(text)}";
        lock (_queueSync)
        {
            if (_disposed || _fileDisabled || Volatile.Read(ref _stopRequested) != 0)
                return;
            if (_queue.Count >= QueueCapacity && !DropOldestInfoLocked(level))
                return;
            _queue.AddLast(new LogItem(line, level));
            _signal.Release();
        }
    }

    private bool DropOldestInfoLocked(LogLevel incoming)
    {
        for (var node = _queue.First; node is not null; node = node.Next)
        {
            if (node.Value.Completion is not null || node.Value.Level > LogLevel.Information)
                continue;
            _queue.Remove(node);
            _droppedInfo += 1;
            return true;
        }
        if (incoming > LogLevel.Information)
        {
            for (var node = _queue.First; node is not null; node = node.Next)
            {
                if (node.Value.Completion is null)
                {
                    _queue.Remove(node);
                    _droppedInfo += 1;
                    return true;
                }
            }
        }
        else
        {
            _droppedInfo += 1;
        }
        return false;
    }

    private void WriteLoop()
    {
        var batch = new List<LogItem>(BatchSize);
        try
        {
            while (true)
            {
                var stopping = Volatile.Read(ref _stopRequested) != 0;
                var signaled = _signal.Wait(stopping ? 0 : FlushIntervalMs);
                if (!signaled && !stopping)
                {
                    FlushWriter();
                    continue;
                }
                DrainBatch(batch);
                if (batch.Count == 0)
                {
                    if (stopping)
                        break;
                    FlushWriter();
                    continue;
                }
                var critical = false;
                foreach (var item in batch)
                {
                    if (item.Completion is { } completion)
                    {
                        FlushWriter();
                        completion.TrySetResult();
                        continue;
                    }
                    WriteEntry(item);
                    critical |= item.Level >= LogLevel.Warning;
                }
                WriteDroppedSummary();
                if (critical)
                    FlushWriter();
                batch.Clear();
                if (stopping && QueueEmpty())
                    break;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            DisableFile();
            CompleteMarkers(batch);
        }
        finally
        {
            try
            {
                FlushWriter();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
            }
            CloseWriter();
            lock (_queueSync)
                CompleteMarkersLocked();
        }
    }

    private void DrainBatch(List<LogItem> batch)
    {
        lock (_queueSync)
        {
            while (batch.Count < BatchSize && _queue.First is { } node)
            {
                _queue.RemoveFirst();
                batch.Add(node.Value);
            }
        }
    }

    private bool QueueEmpty()
    {
        lock (_queueSync)
            return _queue.Count == 0;
    }

    private void WriteEntry(LogItem item)
    {
        EnsureWriter(item.Timestamp);
        _writer!.WriteLine(item.Line);
    }

    private void WriteDroppedSummary()
    {
        var dropped = Interlocked.Exchange(ref _droppedInfo, 0);
        if (dropped <= 0)
            return;
        var timestamp = DateTimeOffset.Now;
        var line = $"{timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [WARN] dsh: dropped {dropped} info log line(s) because the file log queue was full";
        EnsureWriter(timestamp);
        _writer!.WriteLine(line);
    }

    private void EnsureWriter(DateTimeOffset timestamp)
    {
        var date = DateOnly.FromDateTime(timestamp.LocalDateTime);
        if (_writer is null || date != _date)
        {
            CloseWriter();
            Open(date, 0);
        }
        else if (_writer.BaseStream.Length >= _options.FileMaxBytes)
        {
            CloseWriter();
            Open(_date, _index + 1);
        }
    }

    private void Open(DateOnly date, int startIndex)
    {
        var index = startIndex;
        while (true)
        {
            var path = PathFor(date, index);
            if (!File.Exists(path) || new FileInfo(path).Length < _options.FileMaxBytes)
                break;
            index++;
        }
        _date = date;
        _index = index;
        var stream = new FileStream(PathFor(date, index), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, Encoding.UTF8);
    }

    private void FlushWriter() => _writer?.Flush();

    private void CloseWriter()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
        }
        _writer = null;
    }

    private void DisableFile()
    {
        _fileDisabled = true;
        lock (_queueSync)
            CompleteMarkersLocked();
    }

    private void CompleteMarkers(List<LogItem> batch)
    {
        foreach (var item in batch)
            item.Completion?.TrySetResult();
    }

    private void CompleteMarkersLocked()
    {
        foreach (var item in _queue)
            item.Completion?.TrySetResult();
        _queue.Clear();
    }

    private string PathFor(DateOnly date, int index)
    {
        var stamp = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var stem = $"{FilePrefix}{stamp}-{Environment.ProcessId}-{_instance}";
        return Path.Combine(_directory, index == 0 ? $"{stem}.log" : $"{stem}.{index}.log");
    }

    private void CleanExpired()
    {
        var cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-_options.KeepDays);
        foreach (var path in Directory.EnumerateFiles(_directory, SearchPattern))
        {
            if (!TryParseDate(Path.GetFileNameWithoutExtension(path), out var date) || date >= cutoff)
                continue;
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    private static bool TryParseDate(string fileName, out DateOnly date)
    {
        date = default;
        if (!fileName.StartsWith(FilePrefix, StringComparison.Ordinal))
            return false;
        var span = fileName.AsSpan(FilePrefix.Length);
        if (span.Length < DateLength)
            return false;
        if (!DateOnly.TryParseExact(span[..DateLength], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return false;
        return IsKnownSuffix(span[DateLength..]);
    }

    /** 允许的后缀: 空、`.序号`、`-进程号`、`-进程号-实例号` 及其 `.序号` 组合。 */
    private static bool IsKnownSuffix(ReadOnlySpan<char> tail)
    {
        if (tail.IsEmpty)
            return true;
        var dot = tail.LastIndexOf('.');
        if (dot >= 0)
        {
            if (dot == 0 || !IsDigits(tail[(dot + 1)..]))
                return false;
            tail = tail[..dot];
        }
        if (tail.IsEmpty)
            return true;
        if (tail[0] != '-')
            return false;
        var rest = tail[1..];
        if (rest.IsEmpty)
            return false;
        var dash = rest.IndexOf('-');
        if (dash < 0)
            return IsDigits(rest);
        return dash > 0 && dash < rest.Length - 1 && IsDigits(rest[..dash]) && IsDigits(rest[(dash + 1)..]);
    }

    private static bool IsDigits(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (!char.IsAsciiDigit(character))
                return false;
        }
        return value.Length > 0;
    }

    private sealed class LogItem
    {
        public LogItem(string line, LogLevel level)
        {
            Line = line;
            Level = level;
            Timestamp = DateTimeOffset.Now;
        }

        public LogItem(TaskCompletionSource completion)
        {
            Line = "";
            Completion = completion;
            Timestamp = DateTimeOffset.Now;
        }

        public string Line { get; }

        public LogLevel Level { get; }

        public DateTimeOffset Timestamp { get; }

        public TaskCompletionSource? Completion { get; }
    }

    private sealed class FileLogger(FileLogProvider provider, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            provider.Write(logLevel, categoryName, formatter(state, exception));
        }
    }
}
