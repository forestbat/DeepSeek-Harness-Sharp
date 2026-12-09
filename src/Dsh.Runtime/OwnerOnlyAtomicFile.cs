using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Dsh.Runtime;

/** Captures file presence, write timestamp ticks, and byte length for cheap external-change detection. */
public readonly record struct FileStatStamp(bool Exists, long LastWriteUtcTicks, long Length)
{
    public static readonly FileStatStamp Missing = new(false, 0, 0);
}

/** Provides owner-only cross-process file locking and crash-safe atomic JSON persistence. */
public static class OwnerOnlyAtomicFile
{
    private const int MaxVerifiedReadAttempts = 4;

    public static FileStatStamp ReadStatStamp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return FileStatStamp.Missing;
        var info = new FileInfo(path);
        return info.Exists
            ? new FileStatStamp(true, info.LastWriteTimeUtc.Ticks, info.Length)
            : FileStatStamp.Missing;
    }
    private const UnixFileMode OwnerDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    private const int DefaultLockRetryDelayMs = 10;

    public static void EnsureDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }
        Directory.CreateDirectory(directory, OwnerDirectoryMode);
        File.SetUnixFileMode(directory, OwnerDirectoryMode);
    }

    public static FileStream? AcquireLock(string targetPath, bool createDirectory = true, TimeSpan? timeout = null)
        => AcquireLockFile($"{targetPath}.lock", createDirectory, timeout);

    public static ValueTask<FileStream?> AcquireLockAsync(
        string targetPath,
        CancellationToken cancellationToken = default,
        bool createDirectory = true,
        TimeSpan? timeout = null)
        => AcquireLockFileAsync($"{targetPath}.lock", cancellationToken, createDirectory, timeout);

    public static FileStream? AcquireLockFile(string? lockPath, bool createDirectory = true, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(lockPath) || !PrepareLockDirectory(lockPath, createDirectory))
            return null;
        var limit = timeout ?? DefaultLockTimeout;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return OpenLockStream(lockPath);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < limit)
            {
                Thread.Sleep(DefaultLockRetryDelayMs);
            }
        }
    }

    public static async ValueTask<FileStream?> AcquireLockFileAsync(
        string? lockPath,
        CancellationToken cancellationToken = default,
        bool createDirectory = true,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(lockPath))
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!PrepareLockDirectory(lockPath, createDirectory))
            return null;
        var limit = timeout ?? DefaultLockTimeout;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return OpenLockStream(lockPath);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < limit)
            {
                await Task.Delay(DefaultLockRetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static T? ReadJson<T>(string path, JsonTypeInfo<T> typeInfo)
    {
        if (!File.Exists(path))
            return default;
        var bytes = File.ReadAllBytes(path);
        return bytes.Length == 0 ? default : JsonSerializer.Deserialize(bytes, typeInfo);
    }

    /**
     * Reads JSON while checking the file's stamp before and after reading so concurrent replacement
     * between content read and stat capture cannot pin stale bytes as fresh.
     */
    public static (T? Value, FileStatStamp Stamp) ReadJsonWithVerifiedStamp<T>(string path, JsonTypeInfo<T> typeInfo)
    {
        var (bytes, stamp) = ReadBytesWithVerifiedStamp(path);
        if (bytes.Length == 0)
            return (default, stamp);
        return (JsonSerializer.Deserialize(bytes, typeInfo), stamp);
    }

    /**
     * Reads UTF-8 text while checking the file's stamp before and after reading so concurrent replacement
     * cannot pin partial or stale text under a newer stamp.
     */
    public static (string? Text, FileStatStamp Stamp) ReadTextWithVerifiedStamp(string path)
    {
        var (bytes, stamp) = ReadBytesWithVerifiedStamp(path);
        if (bytes.Length == 0)
            return (stamp.Exists ? string.Empty : null, stamp);
        return (Encoding.UTF8.GetString(bytes), stamp);
    }

    private static (byte[] Bytes, FileStatStamp Stamp) ReadBytesWithVerifiedStamp(string path)
    {
        byte[] lastBytes = [];
        for (var attempt = 0; attempt < MaxVerifiedReadAttempts; attempt++)
        {
            var before = ReadStatStamp(path);
            if (!before.Exists)
                return ([], FileStatStamp.Missing);
            try
            {
                lastBytes = File.ReadAllBytes(path);
            }
            catch (FileNotFoundException)
            {
                return ([], FileStatStamp.Missing);
            }
            var after = ReadStatStamp(path);
            if (before == after)
                return (lastBytes, after);
        }
        // Leave stamp unverified when concurrent writers mutate across every retry so the next read re-checks disk.
        return (lastBytes, FileStatStamp.Missing);
    }

    public static void WriteJson<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        var tempPath = PrepareTempPath(path);
        try
        {
            using (var stream = OpenTempStream(tempPath, async: false))
            {
                JsonSerializer.Serialize(stream, value, typeInfo);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static async Task WriteJsonAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var tempPath = PrepareTempPath(path);
        try
        {
            await using (var stream = OpenTempStream(tempPath, async: true))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static void AppendJsonLine<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        var line = BuildJsonLineBytes(value, typeInfo);
        using var stream = OpenAppendStream(path, async: false);
        stream.Write(line);
        stream.Flush(flushToDisk: true);
    }

    public static async Task AppendJsonLineAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        var line = BuildJsonLineBytes(value, typeInfo);
        await using var stream = OpenAppendStream(path, async: true);
        await stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private static byte[] BuildJsonLineBytes<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[json.Length] = (byte)'\n';
        return line;
    }

    private static FileStream OpenAppendStream(string path, bool async)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            EnsureDirectory(directory);

        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            Options = async ? FileOptions.Asynchronous : FileOptions.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerFileMode;
        return new FileStream(path, options);
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string PrepareTempPath(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            EnsureDirectory(directory);
        return $"{path}.{Guid.NewGuid():N}.tmp";
    }

    private static bool PrepareLockDirectory(string lockPath, bool createDirectory)
    {
        var directory = Path.GetDirectoryName(lockPath)
            ?? throw new InvalidOperationException($"invalid lock path \"{lockPath}\"");
        if (createDirectory)
        {
            EnsureDirectory(directory);
            return true;
        }
        return Directory.Exists(directory);
    }

    private static FileStream OpenLockStream(string lockPath)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerFileMode;
        return new FileStream(lockPath, options);
    }

    private static FileStream OpenTempStream(string tempPath, bool async)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = async ? FileOptions.Asynchronous : FileOptions.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerFileMode;
        return new FileStream(tempPath, options);
    }
}
