using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Offline ReFS security-id writer: composes the read-only ReFS page/tree reader with allocator, checkpoint and in-place/CoW writeback.</summary>
internal sealed class RefsOfflineImage
{
    private readonly RawVolume _volume;
    private readonly RefsReadOnlyImage _reader;
    private readonly List<RefsAllocatorRow> _allocatorRows = [];
    private readonly List<RefsAllocatorRow> _allocatableRows = [];
    private readonly List<RefsPage> _cowPages = [];
    private readonly List<long> _oldPageClusters = [];
    private readonly HashSet<RefsPage> _movedPages = [];
    private long[]? _reservedPhysicalLcns;
    private long[]? _reservedVirtualLcns;
    private int _reservedOffset;
    private readonly List<(long DirectoryOid, byte[] Key, long OldSecurityId)> _changes = [];
    private RefsTree? _mediumAllocatorTree;
    private long _allocatedClusters;
    private long _freedClusters;
    private (long Lcn, byte[] Raw)? _pendingCheckpoint;

    private sealed class RefsAllocatorRow
    {
        public required RefsPage Page { get; init; }
        public required RefsRow Row { get; init; }
        public required long Start { get; init; }
        public required long Length { get; init; }
        public required ushort FreeCount { get; set; }
        public required ushort Flags { get; init; }
        public required byte BitmapOffset { get; init; }
        public required byte Format { get; init; }
        public required ushort AllocHint { get; set; }
        public long NextBit { get; set; }
        public bool HasBitmap => (Flags & 1) != 0;
    }

    private RefsOfflineImage(RawVolume volume)
    {
        _volume = volume;
        _reader = RefsReadOnlyImage.Open(volume);
    }

    public long TemplateSecurityId { get; private set; }
    public long TargetOid { get; private set; }
    public long TemplateOid { get; private set; }
    public int PatchedDirectories { get; private set; }
    public int PatchedEmbeddedFiles { get; private set; }
    public int PatchedBackingFiles { get; private set; }
    public int PatchedRecords { get; private set; }
    public int DirtyPageCount => _reader.PageOrder.Count(page => page.Dirty);
    public int DirtyCheckpointCount => _pendingCheckpoint is null ? 0 : 1;
    public IReadOnlyList<(long DirectoryOid, byte[] Key, long OldSecurityId)> Changes => _changes;
    public bool CollectChanges { get; set; } = true;
    public bool InPlaceMode { get; set; }

    public static RefsOfflineImage Open(RawVolume volume) => new(volume);

    public void Load()
    {
        _reader.Load();
        LoadMediumAllocator();
    }

    public void ResolveTemplateAndRoot(string mountPoint, string rootPath, string templatePath)
    {
        TemplateOid = _reader.ResolveDirectory(mountPoint, templatePath);
        TargetOid = _reader.ResolveDirectory(mountPoint, rootPath);
        TemplateSecurityId = _reader.ReadDirectorySecurityId(TemplateOid);
        if (TemplateSecurityId == 0)
            throw new InvalidDataException("The template directory has security_id 0.");
    }

    public void PatchTarget(string mountPoint, string rootPath, bool write)
    {
        var changedTrees = PatchDirectoryTree(TargetOid);
        if (!write)
            return;
        PrepareCoW(changedTrees);
    }

    public int Restore(IReadOnlyList<(long DirectoryOid, byte[] Key, long OldSecurityId)> entries)
    {
        var trees = new Dictionary<long, RefsTree>();
        var rowLookups = new Dictionary<long, Dictionary<string, RefsRow>>();
        var restored = 0;
        _reader.LoadDirectoryTrees(entries.Select(entry => entry.DirectoryOid).Distinct().ToList());
        foreach (var entry in entries)
        {
            if (!trees.TryGetValue(entry.DirectoryOid, out var tree))
            {
                tree = _reader.GetDirectoryTree(entry.DirectoryOid);
                trees[entry.DirectoryOid] = tree;
                var lookup = new Dictionary<string, RefsRow>(StringComparer.Ordinal);
                foreach (var page in tree.Pages)
                {
                    if (page.IsInner)
                        continue;
                    foreach (var row in page.Rows)
                    {
                        if (row.ValueLength >= 0x58)
                            lookup.TryAdd(Convert.ToHexString(row.Key), row);
                    }
                }
                rowLookups[entry.DirectoryOid] = lookup;
            }
            if (!rowLookups[entry.DirectoryOid].TryGetValue(Convert.ToHexString(entry.Key), out var matchedRow))
                throw new InvalidDataException($"map row in directory OID 0x{entry.DirectoryOid:x} was not found.");
            BinaryPrimitives.WriteInt64LittleEndian(matchedRow.Page.Data.AsSpan(matchedRow.ValueOffset + 0x50), entry.OldSecurityId);
            matchedRow.Page.Dirty = true;
            restored++;
        }
        var changedTrees = trees
            .Where(pair => pair.Value.Pages.Any(page => page.Dirty))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        PrepareCoW(changedTrees);
        return restored;
    }

    public void WriteBack()
    {
        if (InPlaceMode)
        {
            WriteBackInPlace();
            return;
        }
        if (_cowPages.Count == 0)
            return;
        var clusterSize = _reader.ClusterSize;
        var orderedPages = _cowPages.OrderBy(page => page.PhysicalLcns[0]).ToList();
        for (var index = 0; index < orderedPages.Count;)
        {
            var firstPage = orderedPages[index];
            var groupStartCluster = firstPage.PhysicalLcns[0];
            var groupEndCluster = firstPage.PhysicalLcns[^1] + 1;
            var groupEnd = index + 1;
            var groupContiguous = IsContiguousLcns(firstPage.PhysicalLcns);
            if (groupContiguous)
            {
                while (groupEnd < orderedPages.Count)
                {
                    var candidate = orderedPages[groupEnd];
                    if (!IsContiguousLcns(candidate.PhysicalLcns) || candidate.PhysicalLcns[0] != groupEndCluster)
                        break;
                    groupEndCluster = candidate.PhysicalLcns[^1] + 1;
                    groupEnd++;
                }
            }
            if (!groupContiguous)
                throw new InvalidDataException("a CoW page was allocated with non-contiguous physical clusters.");
            var buffer = new byte[checked((int)((groupEndCluster - groupStartCluster) * clusterSize))];
            for (var pageIndex = index; pageIndex < groupEnd; pageIndex++)
            {
                var page = orderedPages[pageIndex];
                var offset = checked((int)((page.PhysicalLcns[0] - groupStartCluster) * clusterSize));
                page.Data.CopyTo(buffer, offset);
            }
            _volume.Write(groupStartCluster * clusterSize, buffer);
            index = groupEnd;
        }
        _volume.Flush();
        if (_pendingCheckpoint is { } checkpoint)
        {
            _volume.Write(checkpoint.Lcn * clusterSize, checkpoint.Raw.AsSpan(0, clusterSize));
            _volume.Flush();
        }
    }

    private void WriteBackInPlace()
    {
        var clusterSize = _reader.ClusterSize;
        var orderedPages = _reader.PageOrder
            .Where(page => page.Dirty)
            .OrderBy(page => page.PhysicalLcns[0])
            .ToList();
        for (var index = 0; index < orderedPages.Count;)
        {
            var firstPage = orderedPages[index];
            if (!IsContiguousLcns(firstPage.PhysicalLcns))
            {
                WritePageRuns(firstPage);
                index++;
                continue;
            }
            var groupStartCluster = firstPage.PhysicalLcns[0];
            var groupEndCluster = firstPage.PhysicalLcns[^1] + 1;
            var groupEnd = index + 1;
            while (groupEnd < orderedPages.Count
                && IsContiguousLcns(orderedPages[groupEnd].PhysicalLcns)
                && orderedPages[groupEnd].PhysicalLcns[0] == groupEndCluster)
            {
                groupEndCluster = orderedPages[groupEnd].PhysicalLcns[^1] + 1;
                groupEnd++;
            }
            var buffer = new byte[checked((int)((groupEndCluster - groupStartCluster) * clusterSize))];
            for (var pageIndex = index; pageIndex < groupEnd; pageIndex++)
            {
                var page = orderedPages[pageIndex];
                var offset = checked((int)((page.PhysicalLcns[0] - groupStartCluster) * clusterSize));
                page.Data.CopyTo(buffer, offset);
            }
            _volume.Write(groupStartCluster * clusterSize, buffer);
            index = groupEnd;
        }
        _volume.Flush();
        if (_pendingCheckpoint is { } checkpoint)
        {
            _volume.Write(checkpoint.Lcn * clusterSize, checkpoint.Raw.AsSpan(0, clusterSize));
            _volume.Flush();
        }
    }

    private void WritePageRuns(RefsPage page)
    {
        var physical = page.PhysicalLcns;
        var clusterSize = _reader.ClusterSize;
        for (var index = 0; index < physical.Length;)
        {
            var runEnd = index + 1;
            while (runEnd < physical.Length && physical[runEnd] == physical[runEnd - 1] + 1)
                runEnd++;
            _volume.Write(physical[index] * clusterSize,
                page.Data.AsSpan(index * clusterSize, (runEnd - index) * clusterSize));
            index = runEnd;
        }
    }

    private static bool IsContiguousLcns(long[] lcns)
    {
        for (var index = 1; index < lcns.Length; index++)
            if (lcns[index] != lcns[index - 1] + 1)
                return false;
        return true;
    }

    private void LoadMediumAllocator()
    {
        var reference = _reader.ActiveCheckpoint.RootReferences[1];
        if (reference.Lcns.Length == 0)
            throw new InvalidDataException("the active checkpoint has no Medium Allocator root.");
        _mediumAllocatorTree = _reader.LoadTree(reference.Lcns, physical: false, reference.Digest);
        _allocatorRows.Clear();
        _allocatableRows.Clear();
        foreach (var page in _mediumAllocatorTree.Pages)
        {
            if (page.IsInner)
                continue;
            foreach (var row in page.Rows)
            {
                var value = page.Data.AsSpan(row.ValueOffset, row.ValueLength);
                if (value.Length < 0x18)
                    continue;
                var start = BinaryPrimitives.ReadInt64LittleEndian(value);
                var length = BinaryPrimitives.ReadInt64LittleEndian(value[8..]);
                var freeCount = BinaryPrimitives.ReadUInt16LittleEndian(value[0x10..]);
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(value[0x12..]);
                var bitmapOffset = value[0x14];
                var format = value[0x15];
                var allocHint = BinaryPrimitives.ReadUInt16LittleEndian(value[0x16..]);
                if (start < 0 || length <= 0)
                    continue;
                if ((flags & 1) != 0)
                {
                    var needed = (int)((length + 7) / 8 + 7) & ~7;
                    if (bitmapOffset == 0 || bitmapOffset + needed > value.Length)
                        continue;
                }
                _allocatorRows.Add(new RefsAllocatorRow
                {
                    Page = page,
                    Row = row,
                    Start = start,
                    Length = length,
                    FreeCount = freeCount,
                    Flags = flags,
                    BitmapOffset = bitmapOffset,
                    Format = format,
                    AllocHint = allocHint,
                });
            }
        }
        foreach (var row in _allocatorRows)
            if (row.HasBitmap && HasAllocatableRange(row.Start, row.Length))
                _allocatableRows.Add(row);
    }

    private bool HasAllocatableRange(long start, long length)
    {
        var end = start + length;
        foreach (var container in _reader.Containers)
        {
            if ((container.Flags & ~0x1u) != 0)
                continue;
            if (container.PhysicalStart >= end)
                break;
            var containerEnd = container.PhysicalStart + container.ClusterCount;
            if (containerEnd <= start)
                continue;
            if (Math.Min(end, containerEnd) > Math.Max(start, container.PhysicalStart))
                return true;
        }
        return false;
    }

    private Dictionary<long, RefsTree> PatchDirectoryTree(long rootOid)
    {
        var visited = new HashSet<long>();
        var modifiedTrees = new Dictionary<long, RefsTree>();
        var pending = new Queue<long>();
        pending.Enqueue(rootOid);
        while (pending.Count > 0)
        {
            var level = new List<long>();
            while (pending.Count > 0)
            {
                var oid = pending.Dequeue();
                if (visited.Add(oid))
                    level.Add(oid);
            }
            _reader.LoadDirectoryTrees(level);
            foreach (var oid in level)
            {
                PatchedDirectories++;
                var tree = _reader.GetDirectoryTree(oid);
                foreach (var page in tree.Pages)
                {
                    if (page.IsInner)
                        continue;
                    foreach (var row in page.Rows)
                    {
                        if (row.Key.Length < 2)
                            continue;
                        var attributeType = BinaryPrimitives.ReadUInt16LittleEndian(row.Key);
                        if (attributeType == 0x10)
                        {
                            if (row.ValueLength >= 0x58)
                            {
                                RecordOldSecurityId(oid, page, row);
                                WriteSecurityId(page, row, TemplateSecurityId);
                                PatchedRecords++;
                            }
                        }
                        else if (attributeType == 0x30 && row.Key.Length >= 4)
                        {
                            var keyFlags = BinaryPrimitives.ReadUInt16LittleEndian(row.Key.AsSpan(2));
                            if (keyFlags == 0x01)
                            {
                                if (row.ValueLength >= 0x58)
                                {
                                    RecordOldSecurityId(oid, page, row);
                                    WriteSecurityId(page, row, TemplateSecurityId);
                                    PatchedEmbeddedFiles++;
                                    PatchedRecords++;
                                }
                            }
                            else if (keyFlags == 0x02 && row.ValueLength >= 0x44)
                            {
                                var value = page.Data.AsSpan(row.ValueOffset, row.ValueLength);
                                if ((BinaryPrimitives.ReadUInt32LittleEndian(value[0x40..]) & 0x10000000) != 0)
                                {
                                    var childOid = BinaryPrimitives.ReadInt64LittleEndian(value[0x08..]);
                                    if (childOid != 0)
                                        pending.Enqueue(childOid);
                                }
                            }
                        }
                        else if (attributeType == 0x40 && row.ValueLength >= 0x58)
                        {
                            RecordOldSecurityId(oid, page, row);
                            WriteSecurityId(page, row, TemplateSecurityId);
                            PatchedBackingFiles++;
                            PatchedRecords++;
                        }
                    }
                }
                modifiedTrees[oid] = tree;
            }
        }
        var changedTrees = new Dictionary<long, RefsTree>();
        foreach (var (oid, tree) in modifiedTrees)
            if (tree.Pages.Any(page => page.Dirty))
                changedTrees[oid] = tree;
        return changedTrees;
    }

    private static void WriteSecurityId(RefsPage page, RefsRow row, long securityId)
    {
        BinaryPrimitives.WriteInt64LittleEndian(page.Data.AsSpan(row.ValueOffset + 0x50), securityId);
        page.Dirty = true;
    }

    private void RecordOldSecurityId(long directoryOid, RefsPage page, RefsRow row)
    {
        if (!CollectChanges)
            return;
        var oldSecurityId = BinaryPrimitives.ReadInt64LittleEndian(page.Data.AsSpan(row.ValueOffset + 0x50));
        if (oldSecurityId != TemplateSecurityId)
            _changes.Add((directoryOid, row.Key.ToArray(), oldSecurityId));
    }

    private void PrepareCoW(Dictionary<long, RefsTree> changedDirectoryTrees)
    {
        if (InPlaceMode)
        {
            PrepareInPlace(changedDirectoryTrees);
            return;
        }
        if (!changedDirectoryTrees.Values.Any(tree => tree.Pages.Any(page => page.Dirty)))
            return;
        foreach (var tree in changedDirectoryTrees.Values)
            MarkAncestorsDirty(tree);
        var totalDirectorySlots = 0;
        foreach (var tree in changedDirectoryTrees.Values)
            foreach (var page in tree.Pages)
                if (page.Dirty)
                    totalDirectorySlots = checked(totalDirectorySlots + page.VirtualLcns.Length);
        if (totalDirectorySlots > 0)
        {
            var freeClusters = _allocatableRows.Sum(row => AllocatorRowFreeClusters(row));
            if (totalDirectorySlots > freeClusters)
                throw new NotSupportedException(
                    $"ReFS CoW needs at least {totalDirectorySlots} free clusters in Medium allocator bitmap rows, "
                    + $"but only {freeClusters} are free; rerun with --in-place for this volume/tree size.");
        }
        if (TryReserveContiguousRun(totalDirectorySlots, out var reservedPhysical, out var reservedVirtual))
        {
            _reservedPhysicalLcns = reservedPhysical;
            _reservedVirtualLcns = reservedVirtual;
            _reservedOffset = 0;
        }
        foreach (var page in changedDirectoryTrees.Values
                     .SelectMany(tree => tree.Pages)
                     .Where(page => page.Dirty)
                     .OrderByDescending(page => page.Depth))
            MovePage(page);
        foreach (var tree in changedDirectoryTrees.Values)
            ComputeTreeDigests(tree);
        if (_reservedPhysicalLcns is not null)
        {
            if (_reservedOffset != _reservedPhysicalLcns.Length)
                throw new InvalidDataException("the reserved ReFS CoW cluster extent was not fully consumed.");
            _reservedPhysicalLcns = null;
            _reservedVirtualLcns = null;
        }
        UpdateObjectTableRows(changedDirectoryTrees);
        foreach (var copyRootIndex in new[] { RefsReadOnlyImage.ObjectTableRootIndex, RefsReadOnlyImage.ObjectTableCopyRootIndex })
        {
            var tree = _reader.ObjectTableTrees[copyRootIndex];
            MarkAncestorsDirty(tree);
            if (!tree.Pages.Any(page => page.Dirty))
                continue;
            MoveDirtyPages(tree);
            ComputeTreeDigests(tree);
        }
        if (_mediumAllocatorTree is null)
            throw new InvalidDataException("the Medium Allocator tree is not loaded.");
        while (true)
        {
            MarkAncestorsDirty(_mediumAllocatorTree);
            var pending = _mediumAllocatorTree.Pages
                .Where(page => page.Dirty && !_movedPages.Contains(page))
                .ToList();
            if (pending.Count == 0)
                break;
            foreach (var page in pending)
                MovePage(page);
        }
        var freeIndex = 0;
        while (true)
        {
            while (freeIndex < _oldPageClusters.Count)
            {
                FreeCluster(_oldPageClusters[freeIndex]);
                freeIndex++;
            }
            MarkAncestorsDirty(_mediumAllocatorTree);
            var pending = _mediumAllocatorTree.Pages
                .Where(page => page.Dirty && !_movedPages.Contains(page))
                .ToList();
            if (pending.Count == 0)
                break;
            foreach (var page in pending)
                MovePage(page);
        }
        var allocatorRoot = _mediumAllocatorTree.Root;
        if (!_movedPages.Contains(allocatorRoot))
            throw new InvalidDataException("the Medium Allocator root was not relocated for copy-on-write.");
        var summaryOffset = 0x50 + BinaryPrimitives.ReadUInt16LittleEndian(allocatorRoot.Data.AsSpan(0x54));
        if (summaryOffset + 0x30 > allocatorRoot.Data.Length)
            throw new InvalidDataException("the Medium Allocator root summary is out of bounds.");
        var notAllocated = BinaryPrimitives.ReadInt64LittleEndian(allocatorRoot.Data.AsSpan(summaryOffset + 16));
        if (_allocatedClusters > notAllocated + _freedClusters)
            throw new InvalidDataException("the Medium Allocator has fewer free clusters than this transaction allocated.");
        BinaryPrimitives.WriteInt64LittleEndian(allocatorRoot.Data.AsSpan(summaryOffset + 16),
            notAllocated - _allocatedClusters + _freedClusters);
        allocatorRoot.Dirty = true;
        ComputeTreeDigests(_mediumAllocatorTree);
        BuildCheckpoint();
    }

    private void PrepareInPlace(Dictionary<long, RefsTree> changedDirectoryTrees)
    {
        if (!changedDirectoryTrees.Values.Any(tree => tree.Pages.Any(page => page.Dirty)))
            return;
        foreach (var tree in changedDirectoryTrees.Values)
            MarkAncestorsDirty(tree);
        foreach (var tree in changedDirectoryTrees.Values)
            ComputeTreeDigests(tree);
        UpdateObjectTableRows(changedDirectoryTrees);
        foreach (var copyRootIndex in new[] { RefsReadOnlyImage.ObjectTableRootIndex, RefsReadOnlyImage.ObjectTableCopyRootIndex })
        {
            var tree = _reader.ObjectTableTrees[copyRootIndex];
            MarkAncestorsDirty(tree);
            if (!tree.Pages.Any(page => page.Dirty))
                continue;
            ComputeTreeDigests(tree);
        }
        BuildCheckpoint();
    }

    private void MarkAncestorsDirty(RefsTree tree)
    {
        foreach (var page in tree.Pages.OrderByDescending(page => page.Depth))
        {
            if (!page.Dirty)
                continue;
            foreach (var (parent, _, _) in page.Parents)
                parent.Dirty = true;
        }
    }

    private void MoveDirtyPages(RefsTree tree)
    {
        foreach (var page in tree.Pages.Where(page => page.Dirty).OrderByDescending(page => page.Depth))
            MovePage(page);
    }

    private void MovePage(RefsPage page)
    {
        if (!_movedPages.Add(page))
            return;
        foreach (var oldCluster in page.PhysicalLcns)
            _oldPageClusters.Add(oldCluster);
        var (physicalLcns, virtualLcns) = AllocatePageClusters(page.VirtualLcns.Length);
        page.PhysicalLcns = physicalLcns;
        page.VirtualLcns = virtualLcns;
        WritePageRefSlots(page.Data, 0x20, virtualLcns);
        foreach (var (parent, _, refOffset) in page.Parents)
        {
            WritePageRefSlots(parent.Data, refOffset, virtualLcns);
            parent.Dirty = true;
        }
        page.Digest = null;
        page.Dirty = true;
        _cowPages.Add(page);
    }

    private static void WritePageRefSlots(Span<byte> data, int refOffset, IReadOnlyList<long> lcns)
    {
        if (refOffset < 0 || refOffset + 0x20 > data.Length)
            throw new InvalidDataException("the ReFS page reference slots are out of bounds.");
        for (var index = 0; index < 4; index++)
        {
            if (index < lcns.Count)
                BinaryPrimitives.WriteInt64LittleEndian(data[(refOffset + index * 8)..], lcns[index]);
        }
    }

    private byte[] ComputeTreeDigests(RefsTree tree)
    {
        byte[]? rootDigest = null;
        foreach (var page in tree.Pages.OrderByDescending(page => page.Depth))
        {
            if (!page.Dirty)
                continue;
            var digest = RefsChecksums.PageDigest(page.Data, _reader.ChecksumSelector);
            page.Digest = digest;
            if (ReferenceEquals(page, tree.Root))
                rootDigest = digest;
            foreach (var (parent, digestOffset, _) in page.Parents)
            {
                if (digestOffset < 0 || digestOffset + digest.Length > parent.Data.Length)
                    throw new InvalidDataException("the parent ReFS page digest range is out of bounds.");
                digest.CopyTo(parent.Data, digestOffset);
                parent.Dirty = true;
            }
        }
        return rootDigest ?? RefsChecksums.PageDigest(tree.Root.Data, _reader.ChecksumSelector);
    }

    private void UpdateObjectTableRows(Dictionary<long, RefsTree> directoryTrees)
    {
        foreach (var (oid, tree) in directoryTrees)
        {
            if (!_reader.ObjectRoots.TryGetValue(oid, out var oldLcns))
                throw new InvalidDataException($"directory OID {oid:x} has no Object Table row.");
            var newLcns = tree.Root.VirtualLcns;
            var digest = tree.Root.Digest ?? RefsChecksums.PageDigest(tree.Root.Data, _reader.ChecksumSelector);
            var updatedRows = 0;
            foreach (var copyRootIndex in new[] { RefsReadOnlyImage.ObjectTableRootIndex, RefsReadOnlyImage.ObjectTableCopyRootIndex })
            {
                if (!_reader.ObjectTableRows[copyRootIndex].TryGetValue(oid, out var rows))
                    continue;
                foreach (var row in rows)
                {
                    if (row.ValueLength < 0x20 + 0x28)
                        continue;
                    var pageRef = RefsPageRef.Parse(row.Page.Data.AsSpan(row.ValueOffset + 0x20, row.ValueLength - 0x20));
                    if (!pageRef.Lcns.SequenceEqual(oldLcns))
                        continue;
                    WritePageRefSlots(row.Page.Data, row.ValueOffset + 0x20, newLcns);
                    if (digest.Length != pageRef.DigestLength)
                        throw new InvalidDataException("the ReFS root digest length does not match the object table page reference.");
                    var digestOffset = row.ValueOffset + 0x40 + pageRef.DigestOffset;
                    if (digestOffset + digest.Length > row.Page.Data.Length)
                        throw new InvalidDataException("the ReFS root digest range is out of bounds.");
                    digest.CopyTo(row.Page.Data, digestOffset);
                    row.Page.Dirty = true;
                    updatedRows++;
                }
            }
            if (updatedRows == 0)
                throw new InvalidDataException($"directory OID {oid:x} was not found in either Object Table copy.");
            _reader.ObjectRoots[oid] = newLcns;
            _reader.ObjectRootDigests[oid] = digest;
        }
    }

    private (long[] PhysicalLcns, long[] VirtualLcns) AllocatePageClusters(int slots)
    {
        if (slots <= 0)
            throw new ArgumentOutOfRangeException(nameof(slots));
        if (_reservedPhysicalLcns is not null && _reservedVirtualLcns is not null)
        {
            if (_reservedOffset + slots > _reservedPhysicalLcns.Length)
                throw new InvalidDataException("the reserved ReFS CoW cluster extent is smaller than the pages it must hold.");
            var reservedPhysical = _reservedPhysicalLcns.AsSpan(_reservedOffset, slots).ToArray();
            var reservedVirtual = _reservedVirtualLcns.AsSpan(_reservedOffset, slots).ToArray();
            _reservedOffset += slots;
            if (_reservedOffset == _reservedPhysicalLcns.Length)
            {
                _reservedPhysicalLcns = null;
                _reservedVirtualLcns = null;
            }
            return (reservedPhysical, reservedVirtual);
        }
        foreach (var row in _allocatableRows)
        {
            var bitmapOffset = row.Row.ValueOffset + row.BitmapOffset;
            var bitmap = row.Page.Data.AsSpan(bitmapOffset);
            var neededBytes = (int)((row.Length + 7) / 8 + 7) & ~7;
            if (bitmap.Length < neededBytes)
                continue;
            var startCursor = row.NextBit;
            for (var pass = 0; pass < 2; pass++)
            {
                var query = pass == 0 ? startCursor : 0L;
                var end = pass == 0 ? row.Length : Math.Min(startCursor, row.Length);
                while (query + slots <= end)
                {
                    while (query + slots <= end && IsAllocatorBitSet(bitmap, query))
                        query++;
                    if (query + slots > end)
                        break;
                    var count = 0;
                    while (count < slots && !IsAllocatorBitSet(bitmap, query + count))
                        count++;
                    if (count < slots)
                    {
                        query += count + 1;
                        continue;
                    }
                    var physicalStart = row.Start + query;
                    if (!TryMapContainerRun(physicalStart, slots, out var virtualLcns))
                    {
                        query++;
                        continue;
                    }
                    for (var index = 0; index < slots; index++)
                    {
                        var bit = query + index;
                        bitmap[(int)(bit / 8)] |= (byte)(1 << (int)(bit % 8));
                    }
                    if (row.FreeCount < slots)
                        throw new InvalidDataException("the ReFS Medium allocator row free count underflowed.");
                    row.FreeCount = checked((ushort)(row.FreeCount - slots));
                    UpdateAllocatorRowUsage(row);
                    _allocatedClusters += slots;
                    row.NextBit = query + slots;
                    var physicalLcns = new long[slots];
                    for (var index = 0; index < slots; index++)
                        physicalLcns[index] = physicalStart + index;
                    return (physicalLcns, virtualLcns);
                }
            }
            row.NextBit = row.Length;
        }
        throw new NotSupportedException("no free ReFS Medium allocator bitmap run maps to an allocatable container for a CoW page; rerun with --in-place for this volume/tree size.");
    }

    private bool TryReserveContiguousRun(int slots, out long[] physicalLcns, out long[] virtualLcns)
    {
        physicalLcns = [];
        virtualLcns = [];
        if (slots <= 0)
            return false;
        foreach (var row in _allocatableRows)
        {
            var bitmapOffset = row.Row.ValueOffset + row.BitmapOffset;
            var bitmap = row.Page.Data.AsSpan(bitmapOffset);
            var neededBytes = (int)((row.Length + 7) / 8 + 7) & ~7;
            if (bitmap.Length < neededBytes)
                continue;
            var startCursor = Math.Min(row.NextBit, row.Length);
            for (var pass = 0; pass < 2; pass++)
            {
                var query = pass == 0 ? startCursor : 0L;
                var end = pass == 0 ? row.Length : startCursor;
                while (query + slots <= end)
                {
                    while (query + slots <= end && IsAllocatorBitSet(bitmap, query))
                        query++;
                    if (query + slots > end)
                        break;
                    var count = 0;
                    while (count < slots && query + count < end && !IsAllocatorBitSet(bitmap, query + count))
                        count++;
                    if (count < slots)
                    {
                        query += count + 1;
                        continue;
                    }
                    var physicalStart = row.Start + query;
                    if (!TryMapContainerRun(physicalStart, slots, out var reservedVirtual))
                    {
                        query++;
                        continue;
                    }
                    for (var index = 0; index < slots; index++)
                    {
                        var bit = query + index;
                        bitmap[(int)(bit / 8)] |= (byte)(1 << (int)(bit % 8));
                    }
                    if (row.FreeCount < slots)
                        throw new InvalidDataException("the ReFS Medium allocator row free count underflowed.");
                    row.FreeCount = checked((ushort)(row.FreeCount - slots));
                    UpdateAllocatorRowUsage(row);
                    _allocatedClusters += slots;
                    row.NextBit = query + slots;
                    physicalLcns = new long[slots];
                    for (var index = 0; index < slots; index++)
                        physicalLcns[index] = physicalStart + index;
                    virtualLcns = reservedVirtual;
                    return true;
                }
            }
        }
        return false;
    }

    private static void UpdateAllocatorRowUsage(RefsAllocatorRow row)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(row.Page.Data.AsSpan(row.Row.ValueOffset + 0x10), row.FreeCount);
        var allocated = row.Length - row.FreeCount;
        var hint = allocated >= row.Length ? (ushort)0xFFFF : (ushort)Math.Min(allocated, 0xFFFF);
        row.AllocHint = hint;
        BinaryPrimitives.WriteUInt16LittleEndian(row.Page.Data.AsSpan(row.Row.ValueOffset + 0x16), hint);
        row.Page.Dirty = true;
    }

    private static bool IsAllocatorBitSet(ReadOnlySpan<byte> bitmap, long bit)
        => (bitmap[(int)(bit / 8)] & (1 << (int)(bit % 8))) != 0;

    private void FreeCluster(long physicalCluster)
    {
        foreach (var row in _allocatorRows)
        {
            if (!row.HasBitmap || physicalCluster < row.Start || physicalCluster >= row.Start + row.Length)
                continue;
            var bitIndex = physicalCluster - row.Start;
            var byteIndex = row.Row.ValueOffset + row.BitmapOffset + (int)(bitIndex / 8);
            var mask = (byte)(1 << (int)(bitIndex % 8));
            if ((row.Page.Data[byteIndex] & mask) == 0)
                return;
            row.Page.Data[byteIndex] &= (byte)~mask;
            if (row.FreeCount < ushort.MaxValue)
                row.FreeCount++;
            UpdateAllocatorRowUsage(row);
            _freedClusters++;
            return;
        }
    }

    private bool TryMapContainerRun(long physicalStart, int clusters, out long[] virtualLcns)
    {
        virtualLcns = [];
        var container = _reader.FindContainer(physicalStart);
        if (container is null || (container.Flags & ~0x1u) != 0)
            return false;
        if (physicalStart + clusters > container.PhysicalStart + container.ClusterCount)
            return false;
        var offset = physicalStart - container.PhysicalStart;
        if (offset < 0 || offset + clusters > _reader.ContainersPerContainer)
            return false;
        virtualLcns = new long[clusters];
        var baseVlcn = container.Id << _reader.ContainerShift;
        for (var index = 0; index < clusters; index++)
            virtualLcns[index] = baseVlcn | (offset + index);
        return true;
    }

    private void BuildCheckpoint()
    {
        var activeCheckpoint = _reader.ActiveCheckpoint;
        var targetSlot = activeCheckpoint.Slot == 0 ? 1 : 0;
        if (targetSlot >= _reader.CheckpointLcns.Length || _reader.CheckpointLcns[targetSlot] <= 0)
            throw new InvalidDataException("the alternate ReFS checkpoint slot has no valid LCN.");
        var targetLcn = _reader.CheckpointLcns[targetSlot];
        if (targetLcn == activeCheckpoint.Lcn)
            throw new InvalidDataException("the alternate ReFS checkpoint slot shares the active checkpoint LCN.");
        var raw = activeCheckpoint.Raw.ToArray();
        var newClock = activeCheckpoint.VirtualClock + 1;
        var oldAllocatorClock = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(0x68));
        var newAllocatorClock = Math.Min(newClock, oldAllocatorClock + 1);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x10), newClock);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x18), 0);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x20), targetLcn);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x60), newClock);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x68), newAllocatorClock);
        var selfOffset = activeCheckpoint.SelfDescriptorOffset;
        if (selfOffset + 8 > raw.Length)
            throw new InvalidDataException("the ReFS checkpoint self-descriptor is out of bounds.");
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(selfOffset), targetLcn);
        WriteCheckpointRoot(raw, RefsReadOnlyImage.ObjectTableRootIndex,
            _reader.ObjectTableTrees[RefsReadOnlyImage.ObjectTableRootIndex].Root);
        WriteCheckpointRoot(raw, RefsReadOnlyImage.ObjectTableCopyRootIndex,
            _reader.ObjectTableTrees[RefsReadOnlyImage.ObjectTableCopyRootIndex].Root);
        WriteCheckpointRoot(raw, 1, _mediumAllocatorTree!.Root);
        RefsChecksums.ResignSelfChecksum(raw, _reader.ClusterSize, activeCheckpoint.SelfDescriptorOffset,
            activeCheckpoint.SelfDescriptorLength);
        if (!RefsChecksums.VerifySelfChecksum(raw, _reader.ClusterSize))
            throw new InvalidDataException("the new ReFS checkpoint failed its self-checksum after signing.");
        _pendingCheckpoint = (targetLcn, raw);
    }

    private void WriteCheckpointRoot(byte[] raw, int rootIndex, RefsPage root)
    {
        var activeCheckpoint = _reader.ActiveCheckpoint;
        var reference = activeCheckpoint.RootReferences[rootIndex];
        var refOffset = activeCheckpoint.RootOffsets[rootIndex];
        WritePageRefSlots(raw, refOffset, root.VirtualLcns);
        var digest = root.Digest ?? RefsChecksums.PageDigest(root.Data, _reader.ChecksumSelector);
        if (digest.Length != reference.DigestLength)
            throw new InvalidDataException("the ReFS checkpoint root digest length does not match the reference.");
        var digestOffset = refOffset + 0x20 + reference.DigestOffset;
        if (digestOffset + digest.Length > raw.Length)
            throw new InvalidDataException("the ReFS checkpoint root digest range is out of bounds.");
        digest.CopyTo(raw, digestOffset);
    }

    public static async Task<int> RunAsync(string rootPath, string templatePath, bool dryRun, string? mapPath = null,
        bool inPlace = false)
    {
        var totalWatch = Stopwatch.StartNew();
        var root = Path.GetFullPath(rootPath);
        var template = Path.GetFullPath(templatePath);
        if (!Directory.Exists(root))
            throw new ArgumentException($"root directory does not exist: {root}");
        if (!Directory.Exists(template))
            throw new ArgumentException($"template directory does not exist: {template}");
        var mountPoint = Path.GetPathRoot(root)
            ?? throw new ArgumentException($"cannot determine the volume of {root}");
        if (!string.Equals(mountPoint, Path.GetPathRoot(template), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("root and template must be on the same volume.");
        var relativeRoot = Path.GetRelativePath(mountPoint, root);
        var relativeTemplate = Path.GetRelativePath(mountPoint, template);
        if (string.Equals(relativeRoot, ".", StringComparison.Ordinal)
            || relativeTemplate.StartsWith(relativeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(relativeTemplate, relativeRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("template must be outside the target subtree.");
        var fileSystem = new DriveInfo(mountPoint).DriveFormat;
        if (!string.Equals(fileSystem, "ReFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"volume {mountPoint} uses {fileSystem}; refs-apply requires ReFS.");
        var loadWatch = Stopwatch.StartNew();
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var image = Open(volume);
        image.Load();
        image.InPlaceMode = inPlace;
        image.CollectChanges = mapPath is not null;
        image.ResolveTemplateAndRoot(mountPoint, root, template);
        loadWatch.Stop();
        var patchWatch = Stopwatch.StartNew();
        image.PatchTarget(mountPoint, root, write: !dryRun);
        if (!dryRun && mapPath is not null)
            await WriteMapAsync(Path.GetFullPath(mapPath), mountPoint, image.Changes).ConfigureAwait(false);
        if (!dryRun)
            image.WriteBack();
        patchWatch.Stop();
        totalWatch.Stop();
        await Console.Out.WriteLineAsync(
            $"refs {(dryRun ? "dry-run " : string.Empty)}patched directories={image.PatchedDirectories} files_embedded={image.PatchedEmbeddedFiles} files_backing={image.PatchedBackingFiles} "
            + $"records={image.PatchedRecords} (root_oid=0x{image.TargetOid:x}, template_oid=0x{image.TemplateOid:x}, security_id=0x{image.TemplateSecurityId:x}, volume={mountPoint}); "
            + $"dirty_pages={image.DirtyPageCount}, dirty_checkpoints={image.DirtyCheckpointCount}, "
            + $"in_place={inPlace}, load_ms={loadWatch.ElapsedMilliseconds}, patch_ms={patchWatch.ElapsedMilliseconds}, total_ms={totalWatch.ElapsedMilliseconds}")
            .ConfigureAwait(false);
        return 0;
    }

    public static async Task<int> RestoreAsync(string mapPath, bool inPlace = false)
    {
        var (mountPoint, entries) = await ReadMapAsync(Path.GetFullPath(mapPath)).ConfigureAwait(false);
        var totalWatch = Stopwatch.StartNew();
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var image = Open(volume);
        image.Load();
        image.InPlaceMode = inPlace;
        var restored = image.Restore(entries);
        image.WriteBack();
        totalWatch.Stop();
        await Console.Out.WriteLineAsync(
            $"refs restored {restored} records on {mountPoint}; dirty_pages={image.DirtyPageCount}, "
            + $"dirty_checkpoints={image.DirtyCheckpointCount}, in_place={inPlace}, total_ms={totalWatch.ElapsedMilliseconds}")
            .ConfigureAwait(false);
        return 0;
    }

    public static async Task<int> LayoutAsync(string mountPoint)
    {
        if (!mountPoint.EndsWith('\\'))
            mountPoint += "\\";
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var image = Open(volume);
        image.Load();
        var containerGroups = image._reader.Containers
            .GroupBy(container => container.Flags)
            .OrderBy(group => group.Key)
            .Select(group => $"0x{group.Key:x}:{group.Count()}");
        await Console.Out.WriteLineAsync(
            $"containers={image._reader.Containers.Count} flags={{ {string.Join(", ", containerGroups)} }} "
            + $"medium_rows={image._allocatorRows.Count} medium_pages={image._mediumAllocatorTree?.Pages.Count ?? 0}")
            .ConfigureAwait(false);
        foreach (var row in image._allocatorRows)
        {
            var free = image.AllocatorRowFreeClusters(row);
            var container = image._reader.FindContainer(row.Start);
            await Console.Out.WriteLineAsync(
                $"row start={row.Start} length={row.Length} flags=0x{row.Flags:x} free={free} "
                + $"container={(container is null ? "none" : $"id={container.Id} flags=0x{container.Flags:x} range={container.PhysicalStart}+{container.ClusterCount}")} "
                + $"tableId=0x{BinaryPrimitives.ReadUInt64LittleEndian(row.Page.Data.AsSpan(0x48)):x}")
                .ConfigureAwait(false);
        }
        return 0;
    }

    private long AllocatorRowFreeClusters(RefsAllocatorRow row)
    {
        if (!row.HasBitmap)
            return row.FreeCount == 0 ? 0 : row.Length;
        var bitmap = row.Page.Data.AsSpan(row.Row.ValueOffset + row.BitmapOffset);
        long allocated = 0;
        for (long bit = 0; bit < row.Length; bit++)
            if ((bitmap[(int)(bit / 8)] & (1 << (int)(bit % 8))) != 0)
                allocated++;
        return row.Length - allocated;
    }

    private static async Task WriteMapAsync(string path, string mountPoint,
        IReadOnlyList<(long DirectoryOid, byte[] Key, long OldSecurityId)> changes)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var lines = new List<string>(changes.Count + 2)
        {
            "# dsh-refs-offline security-id map",
            $"# volume: {mountPoint}",
        };
        lines.AddRange(changes.Select(entry =>
            $"{entry.DirectoryOid:x},{Convert.ToHexString(entry.Key)},{entry.OldSecurityId:x}"));
        await File.WriteAllLinesAsync(path, lines, new UTF8Encoding(false)).ConfigureAwait(false);
    }

    private static async Task<(string MountPoint, List<(long DirectoryOid, byte[] Key, long OldSecurityId)> Entries)> ReadMapAsync(string path)
    {
        var lines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
        if (lines.Length < 2 || lines[0] != "# dsh-refs-offline security-id map"
            || !lines[1].StartsWith("# volume: ", StringComparison.Ordinal))
            throw new InvalidDataException("invalid ReFS security-id map header");
        var mountPoint = lines[1]["# volume: ".Length..].Trim();
        var entries = new List<(long DirectoryOid, byte[] Key, long OldSecurityId)>();
        foreach (var line in lines.Skip(2))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;
            var parts = line.Split(',');
            if (parts.Length != 3
                || !long.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out var directoryOid)
                || !long.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out var oldSecurityId))
                throw new InvalidDataException($"invalid ReFS map entry: {line}");
            entries.Add((directoryOid, Convert.FromHexString(parts[1]), oldSecurityId));
        }
        return (mountPoint, entries);
    }
}
