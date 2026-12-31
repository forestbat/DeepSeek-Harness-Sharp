using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Builds a read-only ReFS directory index from the live volume's checkpoint, object table and B+ directory trees.</summary>
public sealed class RefsDirectoryIndex : IDirectoryIndex
{
    public IReadOnlyDictionary<string, List<DirectoryIndexEntry>> Directories { get; }
    public long RootOid { get; }
    public int EntryCount { get; }
    internal string Diagnostics { get; set; } = string.Empty;

    internal RefsDirectoryIndex(IReadOnlyDictionary<string, List<DirectoryIndexEntry>> directories, long rootOid, int entryCount)
    {
        Directories = directories;
        RootOid = rootOid;
        EntryCount = entryCount;
    }

    public static RefsDirectoryIndex Build(string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady = null,
        CancellationToken cancellationToken = default)
    {
        rootPath = Path.GetFullPath(rootPath);
        var mountPoint = Path.GetPathRoot(rootPath)
            ?? throw new ArgumentException("root path has no volume root", nameof(rootPath));
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new NotSupportedException("the ReFS directory index requires a drive-letter volume root.");
        if (!string.Equals(new DriveInfo(mountPoint).DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"volume {mountPoint} is not ReFS.");
        var cachePath = DirectoryIndexCache.GetCachePath(rootPath);
        var cursor = RefsUsnJournal.TryQuery(mountPoint);
        if (cursor is { } cachedCursor
            && DirectoryIndexCache.TryLoad(cachePath, rootPath, cachedCursor, null, cancellationToken,
                allowCursorAdvance: true)
                is { } cachedIndex)
        {
            var reusable = cachedIndex.CachedNextUsn <= cachedCursor.NextUsn;
            if (reusable && cachedIndex.CachedNextUsn != cachedCursor.NextUsn)
            {
                var changes = RefsUsnJournal.ReadChanges(mountPoint,
                    new RefsUsnJournal.Cursor(cachedCursor.JournalId, cachedIndex.CachedNextUsn,
                        cachedCursor.LowestValidUsn),
                    cachedCursor.NextUsn);
                reusable = changes is not null && changes.Count == 0;
            }
            if (reusable)
            {
                if (cachedIndex.CachedNextUsn != cachedCursor.NextUsn)
                    DirectoryIndexCache.TrySave(cachePath, rootPath, cachedCursor, cachedIndex.Directories,
                        cachedIndex.RootId, cachedIndex.EntryCount);
                if (directoryReady is not null)
                    foreach (var (relative, entries) in cachedIndex.Directories)
                        directoryReady(relative, entries);
                return new RefsDirectoryIndex(cachedIndex.Directories, cachedIndex.RootId, cachedIndex.EntryCount)
                {
                    Diagnostics = "cache_hit",
                };
            }
        }
        using var volume = RawVolume.OpenReadOnly(mountPoint);
        var reader = RefsReadOnlyImage.OpenForIndex(volume);
        var phaseWatch = System.Diagnostics.Stopwatch.StartNew();
        var gcPauseStart = GC.GetTotalPauseDuration();
        reader.Load();
        if (RefsContainerIndex.TryBuild(reader, mountPoint, rootPath, directoryReady, cancellationToken) is { } containerIndex)
        {
            if (cursor is { } containerCursor)
                DirectoryIndexCache.TrySave(cachePath, rootPath, containerCursor, containerIndex.Directories,
                    containerIndex.RootOid, containerIndex.EntryCount);
            return containerIndex;
        }
        reader.PrefetchAllObjectRoots();
        var loadMs = phaseWatch.ElapsedMilliseconds;
        phaseWatch.Restart();
        long prefetchMs = 0, processMs = 0;
        var rootOid = reader.ResolveDirectory(mountPoint, rootPath);
        var directories = new Dictionary<string, List<DirectoryIndexEntry>>(StringComparer.OrdinalIgnoreCase);
        var directorySecurity = new Dictionary<long, long>();
        var pendingSecurity = new List<(List<DirectoryIndexEntry> Entries, int Index, long ChildOid)>();
        var frontier = new List<(long Oid, string Relative)> { (rootOid, ".") };
        var seenOids = new HashSet<long>();
        var entryCount = 0;
        while (frontier.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var level = new List<(long Oid, string Relative)>();
            var levelOids = new HashSet<long>();
            foreach (var item in frontier)
            {
                if (directories.ContainsKey(item.Relative) || !seenOids.Add(item.Oid))
                    continue;
                level.Add(item);
                levelOids.Add(item.Oid);
            }
            if (level.Count == 0)
                break;
            phaseWatch.Restart();
            reader.LoadDirectoryTrees(levelOids.ToList());
            prefetchMs += phaseWatch.ElapsedMilliseconds;
            phaseWatch.Restart();
            var next = new List<(long Oid, string Relative)>();
            foreach (var (oid, relative) in level)
            {
                if (directories.ContainsKey(relative))
                {
                    reader.ReleaseDirectoryTree(oid);
                    continue;
                }
                var tree = reader.GetDirectoryTree(oid);
                var entries = new List<DirectoryIndexEntry>();
                long securityId = 0;
                foreach (var page in tree.Pages)
                {
                    if (page.IsInner)
                        continue;
                    if (page.RawLeaf)
                    {
                        ParseLeafPage(oid, page, relative, entries, pendingSecurity, next, ref securityId, ref entryCount);
                        continue;
                    }
                    foreach (var row in page.Rows)
                    {
                        if (row.Key.Length < 2)
                            continue;
                        var attributeType = BinaryPrimitives.ReadUInt16LittleEndian(row.Key);
                        if (attributeType == 0x10)
                        {
                            if (row.ValueLength >= 0x58)
                                securityId = BinaryPrimitives.ReadInt64LittleEndian(page.Data.AsSpan(row.ValueOffset + 0x50));
                            continue;
                        }
                        if (attributeType != 0x30 || row.Key.Length < 4)
                            continue;
                        var keyFlags = BinaryPrimitives.ReadUInt16LittleEndian(row.Key.AsSpan(2));
                        var name = Encoding.Unicode.GetString(row.Key, 4, row.Key.Length - 4);
                        var value = page.Data.AsSpan(row.ValueOffset, row.ValueLength);
                        if (keyFlags == 0x01)
                        {
                            if (value.Length < 0x88)
                                continue;
                            entries.Add(new DirectoryIndexEntry(
                                name, false,
                                BinaryPrimitives.ReadUInt32LittleEndian(value[0x48..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x58..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x28..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x30..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x38..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x40..]))
                            {
                                FileId = FileIdentity.FromRefs(checked((ulong)oid),
                                    BinaryPrimitives.ReadUInt64LittleEndian(value[0x80..])),
                                SecurityId = BinaryPrimitives.ReadInt64LittleEndian(value[0x50..]),
                            });
                            entryCount++;
                        }
                        else if (keyFlags == 0x02 && value.Length >= 0x44)
                        {
                            var attributes = BinaryPrimitives.ReadUInt32LittleEndian(value[0x40..]);
                            var isDirectory = (attributes & 0x10000000) != 0;
                            var childOid = BinaryPrimitives.ReadInt64LittleEndian(value[0x08..]);
                            var entryIndex = entries.Count;
                            entries.Add(new DirectoryIndexEntry(
                                name, isDirectory,
                                isDirectory ? 0x10u : 0x80u,
                                isDirectory ? 0 : 0,
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x10..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x18..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x20..]),
                                BinaryPrimitives.ReadInt64LittleEndian(value[0x28..]))
                            {
                                FileId = FileIdentity.FromRefs(checked((ulong)childOid)),
                                SecurityId = 0,
                            });
                            entryCount++;
                            if (isDirectory && childOid != 0)
                            {
                                pendingSecurity.Add((entries, entryIndex, childOid));
                                var childRelative = relative == "." ? name : relative + "\\" + name;
                                next.Add((childOid, childRelative));
                            }
                        }
                    }
                }
                directories[relative] = entries;
                directoryReady?.Invoke(relative, entries);
                directorySecurity[oid] = securityId;
                reader.ReleaseDirectoryTree(oid);
            }
            frontier = next;
            processMs += phaseWatch.ElapsedMilliseconds;
        }
        foreach (var (entries, index, childOid) in pendingSecurity)
        {
            if (directorySecurity.TryGetValue(childOid, out var securityId))
                entries[index] = entries[index] with { SecurityId = securityId };
        }
        var gcPauseMs = (GC.GetTotalPauseDuration() - gcPauseStart).TotalMilliseconds;
        var frequency = (double)System.Diagnostics.Stopwatch.Frequency;
        var containerError = RefsContainerIndex.LastError;
        var result = new RefsDirectoryIndex(directories, rootOid, entryCount)
        {
            Diagnostics = $"load_ms={loadMs} prefetch_ms={prefetchMs} process_ms={processMs} dirs_loaded={directorySecurity.Count} "
                + $"prefetch_batches={reader.PrefetchBatches} prefetch_groups={reader.PrefetchGroups} prefetch_pages={reader.PrefetchedPageCount} "
                + $"page_reads={reader.PageReads} page_bytes={reader.PageBytes} "
                + $"io_ms={reader.PrefetchIOTicks * 1000 / frequency:F0} "
                + $"group_ms={reader.PrefetchGroupTicks * 1000 / frequency:F0} "
                + $"copy_ms={reader.PrefetchCopyTicks * 1000 / frequency:F0} "
                + $"read_ms={reader.LoadTreeReadTicks * 1000 / frequency:F0} "
                + $"prefetch_call_ms={reader.LoadTreePrefetchTicks * 1000 / frequency:F0} "
                + $"digest_ms={reader.ReadPageDigestTicks * 1000 / frequency:F0} "
                + $"parse_ms={reader.ReadPageParseTicks * 1000 / frequency:F0} gc_pause_ms={gcPauseMs:F0} "
                + $"containers={reader.PrefetchContainerCount} "
                + $"non4={reader.NonFourClusterPages} unaligned={reader.UnalignedPages} "
                + $"container_error='{containerError}'",
        };
        if (cursor is { } saveCursor)
            DirectoryIndexCache.TrySave(cachePath, rootPath, saveCursor, directories, rootOid, entryCount);
        return result;
    }

    public static IAsyncEnumerable<IndexedDirectory> StreamAsync(string rootPath,
        CancellationToken cancellationToken = default)
        => DirectoryIndexStreaming.Run((directoryReady, token) => Build(rootPath, directoryReady, token),
            cancellationToken);

    internal static (IAsyncEnumerable<IndexedDirectory> Directories, Task<IDirectoryIndex> Completion) StreamWithResultAsync(
        string rootPath, CancellationToken cancellationToken = default)
        => DirectoryIndexStreaming.RunWithResult((directoryReady, token) => Build(rootPath, directoryReady, token),
            cancellationToken);

    private static unsafe void ParseLeafPage(long oid, RefsPage page, string relative, List<DirectoryIndexEntry> entries,
        List<(List<DirectoryIndexEntry> Entries, int Index, long ChildOid)> pendingSecurity,
        List<(long Oid, string Relative)> next, ref long securityId, ref int entryCount)
    {
        fixed (byte* dataPointer = page.Data)
        {
            var pageBase = dataPointer + page.DataOffset;
            var pageLength = page.PageLength;
            var nodeHeaderOffset = 0x50 + ReadI32(pageBase, 0x50);
            var indexStart = ReadI32(pageBase, nodeHeaderOffset + 0x10);
            var rowCount = ReadI32(pageBase, nodeHeaderOffset + 0x14);
            var indexEnd = ReadI32(pageBase, nodeHeaderOffset + 0x20);
            if (indexStart < 0 || rowCount < 0 || indexEnd < indexStart || (indexEnd - indexStart) / 4 != rowCount
                || nodeHeaderOffset + indexEnd > pageLength)
                throw new InvalidDataException("MSB+ leaf page row index is invalid.");
            for (var index = 0; index < rowCount; index++)
            {
                var indexEntry = nodeHeaderOffset + indexStart + index * 4;
                var rowOffset = nodeHeaderOffset + ReadU16(pageBase, indexEntry);
                if (rowOffset < 0 || rowOffset + 16 > pageLength)
                    throw new InvalidDataException("MSB+ leaf row header is out of bounds.");
                var keyOffset = ReadU16(pageBase, rowOffset + 4);
                var keyLength = ReadU16(pageBase, rowOffset + 6);
                var valueOffset = ReadU16(pageBase, rowOffset + 10);
                var valueLength = ReadU16(pageBase, rowOffset + 12);
                var keyStart = rowOffset + keyOffset;
                var valueStart = rowOffset + valueOffset;
                if (keyStart + keyLength > pageLength || valueStart + valueLength > pageLength)
                    throw new InvalidDataException("MSB+ leaf row data is out of bounds.");
                if (keyLength < 2)
                    continue;
                var attributeType = ReadU16(pageBase, keyStart);
                if (attributeType == 0x10)
                {
                    if (valueLength >= 0x58)
                        securityId = ReadI64(pageBase, valueStart + 0x50);
                    continue;
                }
                if (attributeType != 0x30 || keyLength < 4)
                    continue;
                var keyFlags = ReadU16(pageBase, keyStart + 2);
                var name = Encoding.Unicode.GetString(page.Data, page.DataOffset + keyStart + 4, keyLength - 4);
                if (keyFlags == 0x01 && valueLength >= 0x88)
                {
                    entries.Add(new DirectoryIndexEntry(
                        name, false,
                        ReadU32(pageBase, valueStart + 0x48),
                        ReadI64(pageBase, valueStart + 0x58),
                        ReadI64(pageBase, valueStart + 0x28),
                        ReadI64(pageBase, valueStart + 0x30),
                        ReadI64(pageBase, valueStart + 0x38),
                        ReadI64(pageBase, valueStart + 0x40))
                    {
                        FileId = FileIdentity.FromRefs(checked((ulong)oid),
                            ReadU64(pageBase, valueStart + 0x80)),
                        SecurityId = ReadI64(pageBase, valueStart + 0x50),
                    });
                    entryCount++;
                }
                else if (keyFlags == 0x02 && valueLength >= 0x44)
                {
                    var attributes = ReadU32(pageBase, valueStart + 0x40);
                    var isDirectory = (attributes & 0x10000000) != 0;
                    var childOid = ReadI64(pageBase, valueStart + 0x08);
                    var entryIndex = entries.Count;
                    entries.Add(new DirectoryIndexEntry(
                        name, isDirectory,
                        isDirectory ? 0x10u : 0x80u,
                        isDirectory ? 0 : 0,
                        ReadI64(pageBase, valueStart + 0x10),
                        ReadI64(pageBase, valueStart + 0x18),
                        ReadI64(pageBase, valueStart + 0x20),
                        ReadI64(pageBase, valueStart + 0x28))
                    {
                        FileId = FileIdentity.FromRefs(checked((ulong)childOid)),
                        SecurityId = 0,
                    });
                    entryCount++;
                    if (isDirectory && childOid != 0)
                    {
                        pendingSecurity.Add((entries, entryIndex, childOid));
                        var childRelative = relative == "." ? name : relative + "\\" + name;
                        next.Add((childOid, childRelative));
                    }
                }
            }
        }
    }

    private static unsafe ushort ReadU16(byte* page, int offset)
        => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref page[offset]);
    private static unsafe uint ReadU32(byte* page, int offset)
        => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref page[offset]);
    private static unsafe int ReadI32(byte* page, int offset)
        => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref page[offset]);
    private static unsafe ulong ReadU64(byte* page, int offset)
        => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref page[offset]);
    private static unsafe long ReadI64(byte* page, int offset)
        => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref page[offset]);
}
