using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Dsh.Runtime;

/** Captures file presence, write timestamp ticks, and byte length for cheap external-change detection. */
public readonly record struct FileStatStamp(bool Exists, long LastWriteUtcTicks, long Length)
{
    public static readonly FileStatStamp Missing = new(false, 0, 0);
}

/**
 * Provides owner-only files and directories, atomic file replacement, cross-process locking, and stamp-verified reads.
 */
public static class OwnerOnlyStorage
{
    private const UnixFileMode OwnerFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerDirectoryMode = OwnerFileMode | UnixFileMode.UserExecute;
    private const int WriteBufferSize = 4096;
    private const int MaxVerifiedReadAttempts = 4;
    private static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(5);
    private const int DefaultLockRetryDelayMs = 10;

    /** Creates the directory, or tightens an existing one, so that only the owner can list or enter it. */
    public static void EnsureDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        Directory.CreateDirectory(path, OwnerDirectoryMode);
        File.SetUnixFileMode(path, OwnerDirectoryMode);
    }

    /** Atomically creates an owner-only file; an existing path is never replaced. */
    public static FileStream Create(string path)
        => OperatingSystem.IsWindows() ? CreateWindows(path) : CreateUnix(path);

    /** Writes a new owner-only file, replacing whatever was at the path. */
    public static void Write(string path, string contents)
        => Write(path, Encoding.UTF8.GetBytes(contents));

    public static void Write(string path, ReadOnlySpan<byte> contents)
    {
        File.Delete(path);
        using var stream = Create(path);
        stream.Write(contents);
    }

    /** Atomically replaces a file via a flushed sibling temporary file, preserving existing Unix permissions or defaulting to owner-only. */
    public static void WriteAtomic(string path, ReadOnlySpan<byte> contents)
        => WriteAtomic(path, contents, unixMode: null, preserveExistingMode: false, ownerOnlyDirectory: true);

    /** Atomically writes UTF-8 text while preserving any existing target Unix file mode unless an explicit mode is given. */
    public static void WriteAtomicText(string path, string contents, UnixFileMode? defaultUnixMode = null)
        => WriteAtomic(path, Encoding.UTF8.GetBytes(contents), defaultUnixMode, preserveExistingMode: true, ownerOnlyDirectory: false);

    public static void WriteAtomic(
        string path,
        ReadOnlySpan<byte> contents,
        UnixFileMode? unixMode,
        bool preserveExistingMode = true,
        bool ownerOnlyDirectory = false)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
        {
            if (ownerOnlyDirectory)
                EnsureDirectory(directory);
            else
                Directory.CreateDirectory(directory);
        }
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = ownerOnlyDirectory && unixMode is null && !preserveExistingMode
                ? Create(temporary)
                : new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents);
                stream.Flush(flushToDisk: true);
            }
            ApplyTargetMode(temporary, path, unixMode, preserveExistingMode);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /** Applies optional Unix permissions to an already-staged temporary file and atomically replaces the target path. */
    public static void CommitTempFile(string tempPath, string targetPath, UnixFileMode? unixMode = null)
    {
        if (Path.GetDirectoryName(targetPath) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
        ApplyTargetMode(tempPath, targetPath, unixMode, preserveExistingMode: true);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static void ApplyTargetMode(string tempPath, string targetPath, UnixFileMode? unixMode, bool preserveExistingMode)
    {
        if (OperatingSystem.IsWindows())
            return;
        var mode = unixMode ?? (preserveExistingMode && File.Exists(targetPath) ? File.GetUnixFileMode(targetPath) : (UnixFileMode?)null);
        if (mode is { } resolved)
            File.SetUnixFileMode(tempPath, resolved);
    }

    public static FileStatStamp ReadStatStamp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return FileStatStamp.Missing;
        var info = new FileInfo(path);
        return info.Exists
            ? new FileStatStamp(true, info.LastWriteTimeUtc.Ticks, info.Length)
            : FileStatStamp.Missing;
    }

    public static FileStream? AcquireLock(string targetPath, bool createDirectory = true, TimeSpan? timeout = null)
        => AcquireLockFile($"{targetPath}.lock", createDirectory, timeout);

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

    public static void WriteJson<T>(string path, T value, JsonTypeInfo<T> typeInfo)
        => WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo));

    public static void AppendJsonLine<T>(string path, T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[json.Length] = (byte)'\n';

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            EnsureDirectory(directory);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerFileMode;
        using var stream = new FileStream(path, options);
        stream.Write(line);
        stream.Flush(flushToDisk: true);
    }

    public static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return;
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

    [UnsupportedOSPlatform("windows")]
    private static FileStream CreateUnix(string path)
        => new(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = OwnerFileMode,
        });

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindows(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var owner = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("cannot resolve the current Windows user");
        security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, WriteBufferSize, FileOptions.None, security);
    }
}
