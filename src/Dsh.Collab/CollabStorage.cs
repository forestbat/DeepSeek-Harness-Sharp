using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dsh.Runtime;

namespace Dsh.Collab;

internal static class CollabStorage
{
    private const int LockRetryDelayMs = 15;
    private static readonly TimeSpan LockAcquireTimeout = TimeSpan.FromSeconds(15);

    public static string? ResolveCollabDirectory(Context ctx, string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return Path.GetFullPath(overrideDirectory);
        if (DshPaths.FromContext(ctx) is { } paths)
            return paths.Path("collab");
        return null;
    }

    public static IDisposable? AcquireLock(string? lockPath)
    {
        if (string.IsNullOrWhiteSpace(lockPath))
            return null;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return OpenLockStream(lockPath);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < LockAcquireTimeout)
            {
                Thread.Sleep(LockRetryDelayMs);
            }
        }
    }

    public static async ValueTask<IDisposable?> AcquireLockAsync(string? lockPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(lockPath))
            return null;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return OpenLockStream(lockPath);
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(started) < LockAcquireTimeout)
            {
                await Task.Delay(LockRetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static FileStream OpenLockStream(string lockPath)
    {
        var directory = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(directory))
            EnsureOwnerDirectory(directory);
        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(lockPath, options);
    }

    public static string SanitizeFileSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }
        return builder.Length > 0 ? builder.ToString() : "default";
    }

    public static T? ReadJson<T>(string path, JsonTypeInfo<T> typeInfo)
    {
        if (!File.Exists(path))
            return default;
        var bytes = File.ReadAllBytes(path);
        return bytes.Length == 0 ? default : JsonSerializer.Deserialize(bytes, typeInfo);
    }

    public static void WriteJsonAtomic<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        WriteBytesAtomic(path, bytes);
    }

    public static async Task WriteJsonAtomicAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        await WriteBytesAtomicAsync(path, bytes, cancellationToken).ConfigureAwait(false);
    }

    private static void WriteBytesAtomic(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            EnsureOwnerDirectory(directory);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = OpenOwnerTempStream(tempPath, async: false))
            {
                stream.Write(bytes);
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

    private static async Task WriteBytesAtomicAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            EnsureOwnerDirectory(directory);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = OpenOwnerTempStream(tempPath, async: true))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void EnsureOwnerDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(directory, mode);
        File.SetUnixFileMode(directory, mode);
    }

    private static FileStream OpenOwnerTempStream(string tempPath, bool async)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = async ? FileOptions.Asynchronous : FileOptions.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(tempPath, options);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure after write error.
        }
    }
}
