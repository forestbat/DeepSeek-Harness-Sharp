namespace Dsh.NtfsOffline;

public readonly record struct DirectoryIndexEntry(
    string Name, bool IsDirectory, uint FileAttributes, long FileSize,
    long CreationTime, long LastAccessTime, long LastWriteTime, long ChangeTime)
{
    public FileIdentity FileId { get; init; }
    public long SecurityId { get; init; }
}

public readonly record struct IndexedDirectory(
    string RelativePath, IReadOnlyList<DirectoryIndexEntry> Entries);

public readonly record struct FileIdentity(ulong Low, ulong High)
{
    public bool IsEmpty => Low == 0 && High == 0;

    public static FileIdentity FromNtfs(ulong recordNumber) => new(recordNumber, 0);

    public static FileIdentity FromRefs(ulong oid, ulong sequence = 0) => new(sequence, oid);

    public ulong RefsOid => High;
}

public interface IDirectoryIndex
{
    IReadOnlyDictionary<string, List<DirectoryIndexEntry>> Directories { get; }
    int EntryCount { get; }
}

/// <summary>Builds a read-only directory tree index for a workspace subtree from the live NTFS MFT.</summary>
public sealed partial class NtfsDirectoryIndex : IDirectoryIndex
{
    private readonly struct Node
    {
        public ulong Parent { get; init; }
        public string? Name { get; init; }
        public bool IsDirectory { get; init; }
        public uint FileAttributes { get; init; }
        public long FileSize { get; init; }
        public long CreationTime { get; init; }
        public long LastAccessTime { get; init; }
        public long LastWriteTime { get; init; }
        public long ChangeTime { get; init; }
    }

    public IReadOnlyDictionary<string, List<DirectoryIndexEntry>> Directories { get; }
    public ulong RootRecord { get; }
    public int EntryCount { get; }
    internal string Diagnostics { get; set; } = string.Empty;

    private NtfsDirectoryIndex(IReadOnlyDictionary<string, List<DirectoryIndexEntry>> directories, ulong rootRecord, int entryCount)
    {
        Directories = directories;
        RootRecord = rootRecord;
        EntryCount = entryCount;
    }

    public static NtfsDirectoryIndex Build(string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady = null,
        CancellationToken cancellationToken = default)
    {
        rootPath = Path.GetFullPath(rootPath);
        var mountPoint = Path.GetPathRoot(rootPath) ?? throw new ArgumentException("root path has no volume root", nameof(rootPath));
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new NotSupportedException("the NTFS MFT index requires a drive-letter volume root.");
        var rootRecord = AclTemplate.GetRecordNumber(rootPath);
        if (TryLoadCache(rootPath, directoryReady, cancellationToken) is { } cached)
            return cached;
        if (TryBuildTargeted(rootPath, checked((long)rootRecord), directoryReady, cancellationToken) is { } targeted)
        {
            if (RefsUsnJournal.TryQuery(mountPoint) is { } targetedCursor)
                DirectoryIndexCache.TrySave(DirectoryIndexCache.GetCachePath(rootPath), rootPath, targetedCursor,
                    targeted.Directories, checked((long)rootRecord), targeted.EntryCount);
            return targeted;
        }
        var index = BuildFromMft(rootPath, directoryReady, cancellationToken);
        if (RefsUsnJournal.TryQuery(mountPoint) is { } saveCursor)
            DirectoryIndexCache.TrySave(DirectoryIndexCache.GetCachePath(rootPath), rootPath, saveCursor,
                index.Directories, checked((long)rootRecord), index.EntryCount);
        return index;
    }

    internal static NtfsDirectoryIndex BuildFromMft(string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady = null,
        CancellationToken cancellationToken = default)
    {
        rootPath = Path.GetFullPath(rootPath);
        var mountPoint = Path.GetPathRoot(rootPath) ?? throw new ArgumentException("root path has no volume root", nameof(rootPath));
        var rootRecord = AclTemplate.GetRecordNumber(rootPath);
        using var volume = RawVolume.OpenReadOnly(mountPoint);
        var mft = new NtfsMft(volume);
        var scan = NtfsMftScan.Scan(mft, cancellationToken);
        var count = scan.RecordCount;
        var nodes = new Node[count];
        for (var index = 0; index < count; index++)
        {
            if (!scan.InUse[index] || scan.FileNames[index] is null)
                continue;
            nodes[index] = new Node
            {
                Parent = scan.FileNameParents[index],
                Name = scan.FileNames[index],
                IsDirectory = scan.IsDirectory[index],
                FileAttributes = scan.FileAttributes[index],
                FileSize = scan.FileSizes[index],
                CreationTime = scan.CreationTimes[index],
                LastAccessTime = scan.LastAccessTimes[index],
                LastWriteTime = scan.LastWriteTimes[index],
                ChangeTime = scan.ChangeTimes[index],
            };
        }

        var directories = new Dictionary<string, List<DirectoryIndexEntry>>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(int Record, string Relative)>();
        queue.Enqueue((checked((int)rootRecord), "."));
        var entryCount = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (record, relative) = queue.Dequeue();
            if (!scan.Children.TryGetValue((ulong)record, out var childRecords))
            {
                directories[relative] = [];
                continue;
            }
            var entries = new List<DirectoryIndexEntry>(childRecords.Count);
            foreach (var child in childRecords)
            {
                var childIndex = checked((int)child);
                if (!scan.InUse[childIndex] || scan.FileNames[childIndex] is null)
                    continue;
                var node = nodes[childIndex];
                var name = node.Name!;
                entries.Add(new DirectoryIndexEntry(name, node.IsDirectory, node.FileAttributes, node.FileSize,
                    node.CreationTime, node.LastAccessTime, node.LastWriteTime, node.ChangeTime)
                {
                    FileId = FileIdentity.FromNtfs(
                        (checked((ulong)scan.SequenceNumbers[childIndex]) << 48) | checked((ulong)child)),
                    SecurityId = scan.SecurityIds[childIndex],
                });
                entryCount++;
                if (node.IsDirectory)
                {
                    var childRelative = relative == "." ? name : relative + "\\" + name;
                    queue.Enqueue((childIndex, childRelative));
                }
            }
            directories[relative] = entries;
            directoryReady?.Invoke(relative, entries);
        }
        return new NtfsDirectoryIndex(directories, rootRecord, entryCount)
        {
            Diagnostics = $"mft_scan targeted_error='{LastTargetedError}'",
        };
    }

    public static IAsyncEnumerable<IndexedDirectory> StreamAsync(string rootPath,
        CancellationToken cancellationToken = default)
        => DirectoryIndexStreaming.Run((directoryReady, token) => Build(rootPath, directoryReady, token),
            cancellationToken);

    internal static IAsyncEnumerable<IndexedDirectory> StreamPlannerAsync(string rootPath,
        CancellationToken cancellationToken = default)
        => DirectoryIndexStreaming.Run((directoryReady, token) =>
                TryLoadCache(rootPath, directoryReady, token) ?? BuildScoped(rootPath, directoryReady, token),
            cancellationToken);

    internal static NtfsDirectoryIndex? TryLoadCache(string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady = null,
        CancellationToken cancellationToken = default)
    {
        rootPath = Path.GetFullPath(rootPath);
        var mountPoint = Path.GetPathRoot(rootPath) ?? throw new ArgumentException("root path has no volume root", nameof(rootPath));
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new NotSupportedException("the NTFS MFT index requires a drive-letter volume root.");
        var rootRecord = AclTemplate.GetRecordNumber(rootPath);
        var cachePath = DirectoryIndexCache.GetCachePath(rootPath);
        var cursor = RefsUsnJournal.TryQuery(mountPoint);
        if (cursor is { } cachedCursor
            && DirectoryIndexCache.TryLoad(cachePath, rootPath, cachedCursor, directoryReady, cancellationToken,
                allowCursorAdvance: true)
                is { } cachedIndex)
        {
            if (cachedIndex.CachedNextUsn == cachedCursor.NextUsn)
                return new NtfsDirectoryIndex(cachedIndex.Directories, checked((ulong)cachedIndex.RootId),
                    cachedIndex.EntryCount) { Diagnostics = "cache_hit" };
            var changes = RefsUsnJournal.ReadChanges(mountPoint,
                new RefsUsnJournal.Cursor(cachedCursor.JournalId, cachedIndex.CachedNextUsn, cachedCursor.LowestValidUsn),
                cachedCursor.NextUsn);
            if (changes is not null && !SubtreeChanged(cachedIndex.Directories, cachedIndex.RootId, changes))
            {
                DirectoryIndexCache.TrySave(cachePath, rootPath, cachedCursor, cachedIndex.Directories,
                    cachedIndex.RootId, cachedIndex.EntryCount);
                return new NtfsDirectoryIndex(cachedIndex.Directories, checked((ulong)cachedIndex.RootId),
                    cachedIndex.EntryCount) { Diagnostics = "cache_hit" };
            }
        }
        return null;
    }

    private static bool SubtreeChanged(IReadOnlyDictionary<string, List<DirectoryIndexEntry>> directories,
        long rootId, List<RefsUsnJournal.Change> changes)
    {
        const ulong recordMask = 0x0000FFFFFFFFFFFFUL;
        var known = new HashSet<ulong> { unchecked((ulong)rootId) & recordMask };
        foreach (var entries in directories.Values)
            foreach (var entry in entries)
                known.Add(entry.FileId.Low & recordMask);
        foreach (var change in changes)
            if (known.Contains(change.FileReferenceNumber & recordMask)
                || known.Contains(change.ParentFileReferenceNumber & recordMask))
                return true;
        return false;
    }

    public static NtfsDirectoryIndex BuildScoped(string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady = null,
        CancellationToken cancellationToken = default)
    {
        rootPath = Path.GetFullPath(rootPath);
        var rootRecord = AclTemplate.GetRecordNumber(rootPath);
        var directories = new Dictionary<string, List<DirectoryIndexEntry>>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Path, string Relative)>();
        queue.Enqueue((rootPath, "."));
        var entryCount = 0;
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, relative) = queue.Dequeue();
            var entries = new List<DirectoryIndexEntry>();
            foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var isDirectory = (child.Attributes & FileAttributes.Directory) != 0;
                var writeTime = child.LastWriteTimeUtc.ToFileTimeUtc();
                entries.Add(new DirectoryIndexEntry(child.Name, isDirectory, (uint)child.Attributes,
                    isDirectory ? 0 : ((FileInfo)child).Length,
                    child.CreationTimeUtc.ToFileTimeUtc(), child.LastAccessTimeUtc.ToFileTimeUtc(), writeTime, writeTime)
                {
                    FileId = FileIdentity.FromNtfs(AclTemplate.GetFileId(child.FullName)),
                });
                entryCount++;
                if (isDirectory && (child.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    var childRelative = relative == "." ? child.Name : relative + "\\" + child.Name;
                    queue.Enqueue((child.FullName, childRelative));
                }
            }
            directories[relative] = entries;
            directoryReady?.Invoke(relative, entries);
        }
        return new NtfsDirectoryIndex(directories, rootRecord, entryCount);
    }
}
