using System.Text;

namespace Dsh.Software.Storage;

/** Atomic file writer preserving existing Unix permissions on non-owner-only targets. */
public static class SoftwareFileWriter
{
    public static void AtomicWriteText(string path, string content, UnixFileMode? defaultUnixMode = null)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);

        var tempPath = Path.Combine(parent ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(content));
                stream.Flush(flushToDisk: true);
            }
            ApplyTargetMode(tempPath, path, defaultUnixMode);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static void CommitTempFile(string tempPath, string targetPath, UnixFileMode? defaultUnixMode = null)
    {
        if (Path.GetDirectoryName(targetPath) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
        ApplyTargetMode(tempPath, targetPath, defaultUnixMode);
        File.Move(tempPath, targetPath, overwrite: true);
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
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void ApplyTargetMode(string tempPath, string targetPath, UnixFileMode? defaultUnixMode)
    {
        if (OperatingSystem.IsWindows())
            return;
        var mode = defaultUnixMode ?? (File.Exists(targetPath) ? File.GetUnixFileMode(targetPath) : (UnixFileMode?)null);
        if (mode is { } resolved)
            File.SetUnixFileMode(tempPath, resolved);
    }
}
