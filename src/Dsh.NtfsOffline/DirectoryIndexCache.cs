using System.Security.Cryptography;
using System.Text;

namespace Dsh.NtfsOffline;

internal sealed record CachedDirectoryIndex(
    IReadOnlyDictionary<string, List<DirectoryIndexEntry>> Directories, long RootId, int EntryCount, long CachedNextUsn);

internal static class DirectoryIndexCache
{
    private const int Magic = 0x5246534B;
    private const int Version = 1;

    internal static string GetCachePath(string rootPath)
    {
        var normalized = Path.GetFullPath(rootPath).TrimEnd('\\').ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..24];
        return Path.Combine(Path.GetTempPath(), "dsh-directory-index-cache", hash + ".idx");
    }

    internal static CachedDirectoryIndex? TryLoad(string cachePath, string rootPath, RefsUsnJournal.Cursor cursor,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady, CancellationToken cancellationToken,
        bool allowCursorAdvance = false)
    {
        try
        {
            if (!File.Exists(cachePath))
                return null;
            using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
                return null;
            if (!string.Equals(reader.ReadString(), Path.GetFullPath(rootPath), StringComparison.OrdinalIgnoreCase))
                return null;
            if (reader.ReadInt64() != cursor.JournalId)
                return null;
            var cachedNextUsn = reader.ReadInt64();
            if (!allowCursorAdvance && cachedNextUsn != cursor.NextUsn)
                return null;
            if (allowCursorAdvance && cachedNextUsn < cursor.LowestValidUsn)
                return null;
            var rootId = reader.ReadInt64();
            var entryCount = reader.ReadInt32();
            var directoryCount = reader.ReadInt32();
            var directories = new Dictionary<string, List<DirectoryIndexEntry>>(directoryCount, StringComparer.OrdinalIgnoreCase);
            for (var directoryIndex = 0; directoryIndex < directoryCount; directoryIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = reader.ReadString();
                var count = reader.ReadInt32();
                var entries = new List<DirectoryIndexEntry>(count);
                for (var entryIndex = 0; entryIndex < count; entryIndex++)
                {
                    var name = reader.ReadString();
                    var isDirectory = reader.ReadBoolean();
                    var attributes = reader.ReadUInt32();
                    var size = reader.ReadInt64();
                    var creation = reader.ReadInt64();
                    var access = reader.ReadInt64();
                    var write = reader.ReadInt64();
                    var change = reader.ReadInt64();
                    var fileIdLow = reader.ReadUInt64();
                    var fileIdHigh = reader.ReadUInt64();
                    var security = reader.ReadInt64();
                    entries.Add(new DirectoryIndexEntry(name, isDirectory, attributes, size, creation, access, write, change)
                    {
                        FileId = new FileIdentity(fileIdLow, fileIdHigh),
                        SecurityId = security,
                    });
                }
                directories[relative] = entries;
                directoryReady?.Invoke(relative, entries);
            }
            return new CachedDirectoryIndex(directories, rootId, entryCount, cachedNextUsn);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }

    internal static void TrySave(string cachePath, string rootPath, RefsUsnJournal.Cursor cursor,
        IReadOnlyDictionary<string, List<DirectoryIndexEntry>> directories, long rootId, int entryCount)
    {
        var temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (Path.GetDirectoryName(cachePath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(Path.GetFullPath(rootPath));
                writer.Write(cursor.JournalId);
                writer.Write(cursor.NextUsn);
                writer.Write(rootId);
                writer.Write(entryCount);
                writer.Write(directories.Count);
                foreach (var (relative, entries) in directories)
                {
                    writer.Write(relative);
                    writer.Write(entries.Count);
                    foreach (var entry in entries)
                    {
                        writer.Write(entry.Name);
                        writer.Write(entry.IsDirectory);
                        writer.Write(entry.FileAttributes);
                        writer.Write(entry.FileSize);
                        writer.Write(entry.CreationTime);
                        writer.Write(entry.LastAccessTime);
                        writer.Write(entry.LastWriteTime);
                        writer.Write(entry.ChangeTime);
                        writer.Write(entry.FileId.Low);
                        writer.Write(entry.FileId.High);
                        writer.Write(entry.SecurityId);
                    }
                }
            }
            File.Move(temporary, cachePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
