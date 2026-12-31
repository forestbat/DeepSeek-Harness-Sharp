using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Dsh.NtfsOffline;

namespace Dsh.Sandbox;

[SupportedOSPlatform("windows")]
internal readonly record struct ProjFsMaterializedEntry(
    bool IsDirectory, WindowsProjFsNative.FileBasicInfo Basic);

[SupportedOSPlatform("windows")]
internal sealed class ProjFsViewManifest
{
    private const int Magic = 0x50524A46;
    private const int CurrentVersion = 1;
    private const string CacheDirectoryName = "dsh-projfs-views";

    public required string RealRoot { get; init; }
    public required ulong VolumeSerial { get; init; }
    public required ulong RootFileId { get; init; }
    public required WindowsProjFsNative.FileBasicInfo RootInfo { get; init; }
    public required bool HasJournalCursor { get; init; }
    public required long JournalId { get; init; }
    public required long NextUsn { get; init; }
    public required long LowestValidUsn { get; init; }
    public required IReadOnlyDictionary<string, ProjFsMaterializedEntry> Entries { get; init; }

    internal static string CacheDirectory => Path.Combine(Path.GetTempPath(), CacheDirectoryName);

    internal static bool TryGetRootIdentity(string realRoot, out ulong volumeSerial, out ulong fileId)
    {
        volumeSerial = 0;
        fileId = 0;
        try
        {
            using var handle = Win32.CreateFileW(realRoot, 0, Win32.FileShareAll, 0, Win32.OpenExisting,
                Win32.FileFlagBackupSemantics, 0);
            if (handle.IsInvalid)
                return false;
            Win32.Check(Win32.GetFileInformationByHandle(handle, out var information), "query the workspace root identity");
            volumeSerial = information.VolumeSerialNumber;
            fileId = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static string GetViewRoot(string realRoot, ulong volumeSerial, ulong fileId)
    {
        var normalized = Path.GetFullPath(realRoot).TrimEnd('\\').ToUpperInvariant();
        var identity = Encoding.UTF8.GetBytes($"{normalized}|{volumeSerial:x}|{fileId:x}");
        var key = Convert.ToHexString(SHA256.HashData(identity))[..24];
        return Path.Combine(CacheDirectory, key, "view");
    }

    internal static string GetManifestPath(string viewRoot)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(viewRoot))!, "manifest.bin");

    internal static string GetLockPath(string viewRoot)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(viewRoot))!, "view.lock");

    internal static bool TryReadRootPath(string manifestPath, out string realRoot)
    {
        realRoot = string.Empty;
        try
        {
            if (!File.Exists(manifestPath))
                return false;
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != CurrentVersion)
                return false;
            realRoot = reader.ReadString();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return false;
        }
    }

    internal static void PruneStaleViews(string activeViewRoot)
    {
        if (!Directory.Exists(CacheDirectory))
            return;
        var activeDirectory = Path.GetDirectoryName(Path.GetFullPath(activeViewRoot));
        foreach (var directory in Directory.EnumerateDirectories(CacheDirectory))
        {
            if (string.Equals(Path.GetFullPath(directory), activeDirectory, StringComparison.OrdinalIgnoreCase))
                continue;
            var viewRoot = Path.Combine(directory, "view");
            var manifestPath = Path.Combine(directory, "manifest.bin");
            var lockPath = Path.Combine(directory, "view.lock");
            FileStream? viewLock = null;
            try
            {
                DeleteRetiredViews(directory);
                try
                {
                    viewLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                var rootKnown = TryReadRootPath(manifestPath, out var realRoot);
                if (rootKnown && Directory.Exists(realRoot))
                    continue;
                ProjFsViewManifest? manifest = null;
                if (rootKnown)
                    manifest = TryLoad(manifestPath, null, 0, 0);
                if (Directory.Exists(viewRoot))
                    DeleteView(viewRoot, manifest?.Entries);
                try { File.Delete(manifestPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
                viewLock.Dispose();
                viewLock = null;
                try { File.Delete(lockPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
                try { Directory.Delete(directory, recursive: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
            finally
            {
                viewLock?.Dispose();
            }
        }
    }

    internal static void DeleteRetiredViews(string keyDirectory)
    {
        if (!Directory.Exists(keyDirectory))
            return;
        foreach (var retired in Directory.EnumerateDirectories(keyDirectory, "retired-*"))
        {
            var manifestPath = retired + ".bin";
            ProjFsViewManifest? manifest = File.Exists(manifestPath)
                ? TryLoad(manifestPath, null, 0, 0)
                : null;
            try
            {
                DeleteView(retired, manifest?.Entries);
                try { File.Delete(manifestPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"ProjFS retired view cleanup failed: {error.Message}");
            }
        }
    }

    internal static void RetireView(string viewRoot, string manifestPath)
    {
        var keyDirectory = Path.GetDirectoryName(Path.GetFullPath(viewRoot))!;
        var retired = Path.Combine(keyDirectory, "retired-" + Guid.NewGuid().ToString("N"));
        Directory.Move(viewRoot, retired);
        var retiredManifest = retired + ".bin";
        if (File.Exists(manifestPath))
            File.Move(manifestPath, retiredManifest, overwrite: true);
    }

    internal static ProjFsViewManifest? TryLoad(string manifestPath, string? realRoot, ulong volumeSerial, ulong fileId)
    {
        try
        {
            if (!File.Exists(manifestPath))
                return null;
            using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != CurrentVersion)
                return null;
            var storedRoot = reader.ReadString();
            if (realRoot is not null
                && !string.Equals(storedRoot, Path.GetFullPath(realRoot), StringComparison.OrdinalIgnoreCase))
                return null;
            var storedSerial = reader.ReadUInt64();
            var storedFileId = reader.ReadUInt64();
            if (realRoot is not null && (storedSerial != volumeSerial || storedFileId != fileId))
                return null;
            var rootInfo = ReadBasicInfo(reader);
            var hasCursor = reader.ReadBoolean();
            var journalId = reader.ReadInt64();
            var nextUsn = reader.ReadInt64();
            var lowestValidUsn = reader.ReadInt64();
            var count = reader.ReadInt32();
            if (count < 0)
                return null;
            var entries = new Dictionary<string, ProjFsMaterializedEntry>(count, StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < count; index++)
            {
                var relative = reader.ReadString();
                var isDirectory = reader.ReadBoolean();
                var basic = ReadBasicInfo(reader);
                entries[relative] = new ProjFsMaterializedEntry(isDirectory, basic);
            }
            return new ProjFsViewManifest
            {
                RealRoot = storedRoot,
                VolumeSerial = storedSerial,
                RootFileId = storedFileId,
                RootInfo = rootInfo,
                HasJournalCursor = hasCursor,
                JournalId = journalId,
                NextUsn = nextUsn,
                LowestValidUsn = lowestValidUsn,
                Entries = entries,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or EndOfStreamException)
        {
            return null;
        }
    }

    internal static bool TrySave(string manifestPath, ProjFsViewManifest manifest)
    {
        var temporary = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (Path.GetDirectoryName(manifestPath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false))
            {
                writer.Write(Magic);
                writer.Write(CurrentVersion);
                writer.Write(manifest.RealRoot);
                writer.Write(manifest.VolumeSerial);
                writer.Write(manifest.RootFileId);
                WriteBasicInfo(writer, manifest.RootInfo);
                writer.Write(manifest.HasJournalCursor);
                writer.Write(manifest.JournalId);
                writer.Write(manifest.NextUsn);
                writer.Write(manifest.LowestValidUsn);
                writer.Write(manifest.Entries.Count);
                foreach (var (relative, entry) in manifest.Entries)
                {
                    writer.Write(relative);
                    writer.Write(entry.IsDirectory);
                    WriteBasicInfo(writer, entry.Basic);
                }
            }
            File.Move(temporary, manifestPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Trace.WriteLine($"ProjFS view manifest save failed: {error.Message}");
            return false;
        }
    }

    internal static bool Validate(string realRoot, ProjFsViewManifest manifest)
    {
        if (!Directory.Exists(realRoot))
            return false;
        if (!TryReadRealBasicInfo(realRoot, out var rootIsDirectory, out var rootBasic) || !rootIsDirectory
            || !Matches(manifest.RootInfo, rootIsDirectory, rootBasic))
            return false;
        if (!manifest.HasJournalCursor)
            return false;
        try
        {
            var mountPoint = Path.GetPathRoot(realRoot)!;
            if (RefsUsnJournal.TryQuery(mountPoint) is not { } cursor
                || cursor.JournalId != manifest.JournalId
                || manifest.NextUsn < cursor.LowestValidUsn
                || manifest.NextUsn > cursor.NextUsn)
                return false;
            if (manifest.NextUsn == cursor.NextUsn)
                return true;
            var changes = RefsUsnJournal.ReadChanges(mountPoint,
                new RefsUsnJournal.Cursor(manifest.JournalId, manifest.NextUsn, cursor.LowestValidUsn),
                cursor.NextUsn);
            return changes is not null && changes.Count == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryReadRealBasicInfo(string path, out bool isDirectory, out WindowsProjFsNative.FileBasicInfo basic)
    {
        isDirectory = false;
        basic = default;
        if (!GetFileAttributesExW(path, 0, out var data))
            return false;
        var attributes = (FileAttributes)data.FileAttributes;
        isDirectory = (attributes & FileAttributes.Directory) != 0;
        basic = new WindowsProjFsNative.FileBasicInfo
        {
            IsDirectory = (byte)(isDirectory ? 1 : 0),
            FileSize = isDirectory ? 0 : ((long)data.FileSizeHigh << 32) | data.FileSizeLow,
            FileAttributes = isDirectory
                ? (uint)((attributes | FileAttributes.Directory) & ~FileAttributes.ReadOnly)
                : (uint)attributes,
            CreationTime = ((long)data.CreationTimeHigh << 32) | data.CreationTimeLow,
            LastAccessTime = ((long)data.LastAccessTimeHigh << 32) | data.LastAccessTimeLow,
            LastWriteTime = ((long)data.LastWriteTimeHigh << 32) | data.LastWriteTimeLow,
            ChangeTime = ((long)data.LastWriteTimeHigh << 32) | data.LastWriteTimeLow,
        };
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileAttributeData
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh, FileSizeLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesExW(string fileName, int infoLevel, out Win32FileAttributeData data);

    private static bool Matches(WindowsProjFsNative.FileBasicInfo stored, bool isDirectory,
        WindowsProjFsNative.FileBasicInfo current)
    {
        if (stored.IsDirectory != current.IsDirectory || isDirectory != (stored.IsDirectory != 0))
            return false;
        if (!isDirectory && stored.FileSize != current.FileSize)
            return false;
        return (stored.CreationTime == 0 || stored.CreationTime == current.CreationTime)
            && (stored.LastAccessTime == 0 || stored.LastAccessTime == current.LastAccessTime)
            && (stored.LastWriteTime == 0 || stored.LastWriteTime == current.LastWriteTime);
    }

    private static void WriteBasicInfo(BinaryWriter writer, WindowsProjFsNative.FileBasicInfo info)
    {
        writer.Write(info.IsDirectory);
        writer.Write(info.FileSize);
        writer.Write(info.CreationTime);
        writer.Write(info.LastAccessTime);
        writer.Write(info.LastWriteTime);
        writer.Write(info.ChangeTime);
        writer.Write(info.FileAttributes);
    }

    private static WindowsProjFsNative.FileBasicInfo ReadBasicInfo(BinaryReader reader) => new()
    {
        IsDirectory = reader.ReadByte(),
        FileSize = reader.ReadInt64(),
        CreationTime = reader.ReadInt64(),
        LastAccessTime = reader.ReadInt64(),
        LastWriteTime = reader.ReadInt64(),
        ChangeTime = reader.ReadInt64(),
        FileAttributes = reader.ReadUInt32(),
    };

    internal static (int Recorded, long DeleteMs, long FallbackMs) DeleteView(
        string root, IReadOnlyDictionary<string, ProjFsMaterializedEntry>? entries)
    {
        var recorded = entries is null
            ? []
            : entries
                .Where(pair => pair.Key != ".")
                .Select(pair => (Path: Path.Combine(root, pair.Key),
                    Depth: pair.Key.Count(character => character == '\\'), pair.Value.IsDirectory))
                .ToList();
        var deleteWatch = Stopwatch.GetTimestamp();
        foreach (var group in recorded.GroupBy(entry => entry.Depth).OrderByDescending(group => group.Key))
        {
            Parallel.ForEach(group, entry =>
            {
                try
                {
                    if (entry.IsDirectory)
                        Directory.Delete(entry.Path, recursive: false);
                    else
                    {
                        ClearReadOnly(entry.Path);
                        File.Delete(entry.Path);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            });
        }
        var fallbackWatch = Stopwatch.GetTimestamp();
        if (Directory.Exists(root))
            DeleteViewTree(root);
        var end = Stopwatch.GetTimestamp();
        return (recorded.Count,
            (fallbackWatch - deleteWatch) * 1000 / Stopwatch.Frequency,
            (end - fallbackWatch) * 1000 / Stopwatch.Frequency);
    }

    private static void DeleteViewTree(string root)
    {
        var directoriesByDepth = new List<(string Path, int Depth)>();
        var files = new List<string>();
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (path, depth) = pending.Pop();
            ClearReadOnly(path);
            directoriesByDepth.Add((path, depth));
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push((child, depth + 1));
                else
                {
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(child, attributes & ~FileAttributes.ReadOnly);
                    files.Add(child);
                }
            }
        }
        Parallel.ForEach(files, File.Delete);
        foreach (var group in directoriesByDepth.GroupBy(entry => entry.Depth).OrderByDescending(group => group.Key))
        {
            if (group.Key == 0)
                Directory.Delete(root, recursive: false);
            else
                Parallel.ForEach(group, entry => Directory.Delete(entry.Path, recursive: false));
        }
    }

    private static void ClearReadOnly(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }
}
