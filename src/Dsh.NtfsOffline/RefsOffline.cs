using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Text;

namespace Dsh.NtfsOffline;

internal sealed class RefsPageRef
{
    private RefsPageRef(long[] slots, byte checksumType, byte digestOffset, int digestLength, byte[] digest)
    {
        Slots = slots;
        Lcns = slots.Where(value => value is not (0 or -1)).ToArray();
        ChecksumType = checksumType;
        DigestOffset = digestOffset;
        DigestLength = digestLength;
        Digest = digest;
    }

    public long[] Slots { get; }
    public long[] Lcns { get; }
    public byte ChecksumType { get; }
    public byte DigestOffset { get; }
    public int DigestLength { get; }
    public byte[] Digest { get; }

    public static RefsPageRef Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 0x28)
            throw new InvalidDataException("ReFS page reference is truncated.");
        var slots = new long[4];
        for (var index = 0; index < slots.Length; index++)
            slots[index] = BinaryPrimitives.ReadInt64LittleEndian(data[(index * 8)..]);
        var checksumType = data[0x22];
        var digestOffset = data[0x23];
        var digestLength = BinaryPrimitives.ReadInt32LittleEndian(data[0x24..]);
        if (digestLength < 0 || 0x20 + digestOffset + digestLength > data.Length)
            throw new InvalidDataException("ReFS page reference digest is out of bounds.");
        var digest = data.Slice(0x20 + digestOffset, digestLength).ToArray();
        return new RefsPageRef(slots, checksumType, digestOffset, digestLength, digest);
    }
}

internal sealed class RefsRow
{
    public required RefsPage Page { get; set; }
    public required int RowOffset { get; init; }
    public required int ValueOffset { get; init; }
    public required int ValueLength { get; init; }
    public required ushort Flags { get; init; }
    public required byte[] Key { get; init; }
}

internal sealed class RefsPage
{
    public required long[] PhysicalLcns { get; set; }
    public required long[] VirtualLcns { get; set; }
    public required byte[] Data { get; init; }
    public required bool IsInner { get; init; }
    public required List<RefsRow> Rows { get; init; }
    public List<(RefsPage Parent, int DigestOffset, int RefOffset)> Parents { get; } = [];
    public bool Dirty { get; set; }
    public int Depth { get; set; }
    public byte[]? Digest { get; set; }
}

internal sealed class RefsTree
{
    public required RefsPage Root { get; init; }
    public required List<RefsPage> Pages { get; init; }
}

internal sealed class RefsCheckpoint
{
    public required int Slot { get; init; }
    public required long Lcn { get; init; }
    public required byte[] Raw { get; init; }
    public required long VirtualClock { get; init; }
    public required int SelfDescriptorOffset { get; init; }
    public required int SelfDescriptorLength { get; init; }
    public required List<RefsPageRef> RootReferences { get; init; }
    public required List<int> RootOffsets { get; init; }
    public bool Dirty { get; set; }
}

internal sealed class RefsOfflineImage
{
    private const int SuperblockLcn = 0x1E;
    private const int RootDirectoryOid = 0x600;
    private const int ObjectTableRootIndex = 0;
    private const int ObjectTableCopyRootIndex = 5;
    private const int ContainerTableRootIndex = 7;
    private const int ContainerTableCopyRootIndex = 8;
    private readonly RawVolume _volume;
    private readonly Dictionary<string, RefsPage> _pages = [];
    private readonly Dictionary<string, byte[]> _prefetchedPages = [];
    private readonly List<RefsPage> _pageOrder = [];
    private readonly Dictionary<long, long> _containerMap = [];
    private readonly Dictionary<long, RefsContainer> _containers = [];
    private readonly List<RefsContainer> _containerList = [];
    private readonly List<RefsCheckpoint> _checkpoints = [];
    private readonly Dictionary<long, long[]> _objectRoots = [];
    private readonly Dictionary<long, byte[]> _objectRootDigests = [];
    private readonly Dictionary<int, RefsTree> _objectTableTrees = [];
    private readonly Dictionary<int, Dictionary<long, List<RefsRow>>> _objectTableRows = [];
    private readonly Dictionary<long, RefsTree> _directoryTrees = [];
    private readonly List<RefsAllocatorRow> _allocatorRows = [];
    private readonly List<RefsAllocatorRow> _allocatableRows = [];
    private readonly List<RefsPage> _cowPages = [];
    private readonly List<long> _oldPageClusters = [];
    private readonly HashSet<RefsPage> _movedPages = [];
    private long[]? _reservedPhysicalLcns;
    private long[]? _reservedVirtualLcns;
    private int _reservedOffset;
    private readonly List<(long DirectoryOid, byte[] Key, long OldSecurityId)> _changes = [];
    private int _clusterSize;
    private int _checksumSelector;
    private long _bytesPerContainer;
    private int _containersPerContainer;
    private int _containerShift;
    private int _containerMask;
    private long _minimumContainerId;
    private RefsCheckpoint _activeCheckpoint = null!;
    private RefsTree? _mediumAllocatorTree;
    private long[] _checkpointLcns = [];
    private long _allocatedClusters;
    private long _freedClusters;
    private (long Lcn, byte[] Raw)? _pendingCheckpoint;

    private sealed record RefsContainer(long Id, long PhysicalStart, long ClusterCount, uint Flags);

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
    }

    public long TemplateSecurityId { get; private set; }
    public long TargetOid { get; private set; }
    public long TemplateOid { get; private set; }
    public int PatchedDirectories { get; private set; }
    public int PatchedEmbeddedFiles { get; private set; }
    public int PatchedBackingFiles { get; private set; }
    public int PatchedRecords { get; private set; }
    public int DirtyPageCount => _pageOrder.Count(page => page.Dirty);
    public int DirtyCheckpointCount => _pendingCheckpoint is null ? 0 : 1;
    public IReadOnlyList<(long DirectoryOid, byte[] Key, long OldSecurityId)> Changes => _changes;
    public bool CollectChanges { get; set; } = true;
    public bool InPlaceMode { get; set; }

    public static RefsOfflineImage Open(RawVolume volume) => new(volume);

    public void Load()
    {
        var vbr = new byte[512];
        _volume.Read(0, vbr);
        if (VolumeHeader.Detect(vbr) != VolumeFileSystem.Refs)
            throw new InvalidDataException("The volume is not ReFS.");
        var header = VolumeHeader.ParseRefs(vbr);
        if (header.MajorVersion != 3 || header.MinorVersion != 14)
            throw new NotSupportedException($"volume-locked security_id rewriting currently supports ReFS 3.14 only; volume is {header.MajorVersion}.{header.MinorVersion}.");
        var checksumSelector = BinaryPrimitives.ReadUInt16LittleEndian(vbr.AsSpan(0x2A));
        if (checksumSelector is not (2 or 4))
            throw new NotSupportedException($"volume-locked security_id rewriting supports CRC64 and SHA-256 ReFS volumes only; checksum selector is {checksumSelector}.");
        _checksumSelector = checksumSelector;
        _clusterSize = header.BytesPerCluster;
        _bytesPerContainer = header.ContainerSize > 0 ? header.ContainerSize : 0x4000000;
        _containersPerContainer = checked((int)(_bytesPerContainer / _clusterSize));
        if (_containersPerContainer <= 0 || (_containersPerContainer & (_containersPerContainer - 1)) != 0)
            throw new InvalidDataException("ReFS container size is not a power-of-two number of clusters.");
        _containerShift = BitOperations.Log2((uint)_containersPerContainer) + 1;
        _containerMask = _containersPerContainer - 1;

        LoadCheckpoints();
        LoadContainerTable();
        LoadObjectTables();
        LoadMediumAllocator();
    }

    public void ResolveTemplateAndRoot(string mountPoint, string rootPath, string templatePath)
    {
        TemplateOid = ResolveDirectory(mountPoint, templatePath);
        TargetOid = ResolveDirectory(mountPoint, rootPath);
        TemplateSecurityId = ReadDirectorySecurityId(TemplateOid);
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
        LoadDirectoryTrees(entries.Select(entry => entry.DirectoryOid).Distinct().ToList());
        foreach (var entry in entries)
        {
            if (!trees.TryGetValue(entry.DirectoryOid, out var tree))
            {
                tree = GetDirectoryTree(entry.DirectoryOid);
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
            {
                throw new InvalidDataException("a CoW page was allocated with non-contiguous physical clusters.");
            }
            var buffer = new byte[checked((int)((groupEndCluster - groupStartCluster) * _clusterSize))];
            for (var pageIndex = index; pageIndex < groupEnd; pageIndex++)
            {
                var page = orderedPages[pageIndex];
                var offset = checked((int)((page.PhysicalLcns[0] - groupStartCluster) * _clusterSize));
                page.Data.CopyTo(buffer, offset);
            }
            _volume.Write(groupStartCluster * _clusterSize, buffer);
            index = groupEnd;
        }
        _volume.Flush();
        if (_pendingCheckpoint is { } checkpoint)
        {
            _volume.Write(checkpoint.Lcn * _clusterSize, checkpoint.Raw.AsSpan(0, _clusterSize));
            _volume.Flush();
        }
    }

    private void WriteBackInPlace()
    {
        var orderedPages = _pageOrder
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
            var buffer = new byte[checked((int)((groupEndCluster - groupStartCluster) * _clusterSize))];
            for (var pageIndex = index; pageIndex < groupEnd; pageIndex++)
            {
                var page = orderedPages[pageIndex];
                var offset = checked((int)((page.PhysicalLcns[0] - groupStartCluster) * _clusterSize));
                page.Data.CopyTo(buffer, offset);
            }
            _volume.Write(groupStartCluster * _clusterSize, buffer);
            index = groupEnd;
        }
        _volume.Flush();
        if (_pendingCheckpoint is { } checkpoint)
        {
            _volume.Write(checkpoint.Lcn * _clusterSize, checkpoint.Raw.AsSpan(0, _clusterSize));
            _volume.Flush();
        }
    }

    private void WritePageRuns(RefsPage page)
    {
        var physical = page.PhysicalLcns;
        for (var index = 0; index < physical.Length;)
        {
            var runEnd = index + 1;
            while (runEnd < physical.Length && physical[runEnd] == physical[runEnd - 1] + 1)
                runEnd++;
            _volume.Write(physical[index] * _clusterSize,
                page.Data.AsSpan(index * _clusterSize, (runEnd - index) * _clusterSize));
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

    private long Translate(long virtualLcn)
    {
        var containerId = virtualLcn >> _containerShift;
        if (_containerMap.TryGetValue(containerId, out var baseLcn))
            return baseLcn + (virtualLcn & _containerMask);
        if (containerId < _minimumContainerId)
            return virtualLcn;
        throw new InvalidDataException($"no container mapping for container {containerId} (VLCN {virtualLcn}).");
    }

    private RefsPage ReadPage(long[] virtualLcns, bool physical, RefsPage? parent = null, int parentRefOffset = 0,
        int parentDigestOffset = 0, int depth = 0, byte[]? expectedDigest = null)
    {
        if (virtualLcns.Length == 0)
            throw new InvalidDataException("page reference has no LCN slots.");
        var physicalLcns = physical ? virtualLcns : virtualLcns.Select(Translate).ToArray();
        var key = string.Join(',', physicalLcns);
        if (!_pages.TryGetValue(key, out var page))
        {
            byte[] data;
            if (_prefetchedPages.Remove(key, out var prefetched))
            {
                data = prefetched;
            }
            else
            {
                data = new byte[physicalLcns.Length * _clusterSize];
                for (var index = 0; index < physicalLcns.Length;)
                {
                    var runEnd = index + 1;
                    while (runEnd < physicalLcns.Length && physicalLcns[runEnd] == physicalLcns[runEnd - 1] + 1)
                        runEnd++;
                    var clusters = runEnd - index;
                    _volume.Read(physicalLcns[index] * _clusterSize,
                        data.AsSpan(index * _clusterSize, clusters * _clusterSize));
                    index = runEnd;
                }
            }
            if (!data.AsSpan(0, 4).SequenceEqual("MSB+"u8))
                throw new InvalidDataException($"page at physical LCNs {key} is not an MSB+ page.");
            var recordedLcns = new long[4];
            for (var index = 0; index < recordedLcns.Length; index++)
                recordedLcns[index] = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0x20 + index * 8));
            var recorded = recordedLcns.Where(value => value is not (0 or -1)).ToArray();
            if (!recorded.SequenceEqual(virtualLcns))
                throw new InvalidDataException($"page self-address at {key} does not match the reference.");
            var rows = ParseRows(data, key, out var isInner);
            page = new RefsPage
            {
                PhysicalLcns = physicalLcns,
                VirtualLcns = virtualLcns,
                Data = data,
                IsInner = isInner,
                Rows = rows,
                Depth = depth,
            };
            _pages[key] = page;
            _pageOrder.Add(page);
        }
        if (depth > page.Depth)
            page.Depth = depth;
        if (expectedDigest is not null)
        {
            page.Digest ??= RefsChecksums.PageDigest(page.Data, _checksumSelector);
            if (!page.Digest.AsSpan().SequenceEqual(expectedDigest))
                throw new InvalidDataException($"ReFS page digest mismatch at physical LCNs {key}.");
        }
        if (parent is not null && !page.Parents.Any(entry => ReferenceEquals(entry.Parent, parent)
            && entry.DigestOffset == parentDigestOffset && entry.RefOffset == parentRefOffset))
            page.Parents.Add((parent, parentDigestOffset, parentRefOffset));
        return page;
    }

    private static List<RefsRow> ParseRows(byte[] data, string key, out bool isInner)
    {
        if (data.Length < 0x78)
            throw new InvalidDataException("MSB+ page is too short.");
        var nodeHeaderOffset = 0x50 + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x50));
        if (nodeHeaderOffset < 0 || nodeHeaderOffset + 0x28 > data.Length)
            throw new InvalidDataException($"MSB+ node header is out of bounds on page {key}.");
        var level = data[nodeHeaderOffset + 0x0C];
        var flags = data[nodeHeaderOffset + 0x0D];
        isInner = level != 0 || (flags & 0x1) != 0;
        var indexStart = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(nodeHeaderOffset + 0x10));
        var rowCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(nodeHeaderOffset + 0x14));
        var indexEnd = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(nodeHeaderOffset + 0x20));
        if ((indexEnd - indexStart) / 4 != rowCount)
            throw new InvalidDataException($"MSB+ row count invariant is broken on page {key}.");
        var rows = new List<RefsRow>(rowCount);
        for (var index = 0; index < rowCount; index++)
        {
            var indexEntry = nodeHeaderOffset + indexStart + index * 4;
            var rowOffset = nodeHeaderOffset + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(indexEntry));
            if (rowOffset < 0 || rowOffset + 16 > data.Length)
                throw new InvalidDataException($"MSB+ row header is out of bounds on page {key}.");
            var keyOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 4));
            var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 6));
            var rowFlags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 8));
            var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 10));
            var valueLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 12));
            if (rowOffset + keyOffset + keyLength > data.Length || rowOffset + valueOffset + valueLength > data.Length)
                throw new InvalidDataException($"MSB+ row data is out of bounds on page {key}.");
            var rowKey = data.AsSpan(rowOffset + keyOffset, keyLength).ToArray();
            rows.Add(new RefsRow
            {
                Page = null!,
                RowOffset = rowOffset,
                ValueOffset = rowOffset + valueOffset,
                ValueLength = valueLength,
                Flags = rowFlags,
                Key = rowKey,
            });
        }
        return rows;
    }

    private RefsTree LoadTree(long[] rootVirtualLcns, bool physical, out RefsPage root, byte[]? rootDigest = null)
    {
        root = ReadPage(rootVirtualLcns, physical, expectedDigest: rootDigest);
        // Pages are created before rows know their owning page; attach rows to the page now.
        var visited = new HashSet<RefsPage>();
        void Attach(RefsPage page, bool pageIsPhysical)
        {
            if (!visited.Add(page))
                return;
            AttachRows(page);
            if (!page.IsInner)
                return;
            var references = ParseChildReferences(page);
            PrefetchPages(references.Select(entry => entry.Reference).ToList(), pageIsPhysical);
            foreach (var (row, pageRef) in references)
            {
                var child = ReadPage(pageRef.Lcns, physical: pageIsPhysical, parent: page, parentRefOffset: row.ValueOffset,
                    parentDigestOffset: row.ValueOffset + 0x20 + pageRef.DigestOffset, depth: page.Depth + 1,
                    expectedDigest: pageRef.Digest);
                Attach(child, pageIsPhysical);
            }
        }
        Attach(root, physical);
        return new RefsTree { Root = root, Pages = visited.ToList() };
    }

    private Dictionary<long, RefsTree> LoadDirectoryTrees(IReadOnlyList<long> oids)
    {
        var result = new Dictionary<long, RefsTree>();
        var active = new List<long>();
        var roots = new Dictionary<long, long[]>();
        var trees = new Dictionary<long, RefsTree>();
        var frontiers = new Dictionary<long, List<RefsPage>>();
        var seen = new Dictionary<long, HashSet<RefsPage>>();
        foreach (var oid in oids)
        {
            if (_directoryTrees.TryGetValue(oid, out var existing))
            {
                result[oid] = existing;
                continue;
            }
            if (!_objectRoots.TryGetValue(oid, out var rootLcns))
                throw new InvalidDataException($"object {oid} has no root page in the ReFS Object Table.");
            active.Add(oid);
            roots[oid] = rootLcns;
        }
        if (active.Count == 0)
            return result;
        PrefetchVirtualPages(active.Select(oid => roots[oid]));
        foreach (var oid in active)
        {
            var root = ReadPage(roots[oid], physical: false, expectedDigest: _objectRootDigests.GetValueOrDefault(oid));
            AttachRows(root);
            trees[oid] = new RefsTree { Root = root, Pages = [root] };
            seen[oid] = [root];
            frontiers[oid] = root.IsInner ? [root] : [];
        }
        while (true)
        {
            var parsed = new Dictionary<RefsPage, List<(RefsRow Row, RefsPageRef Reference)>>();
            var allReferences = new List<RefsPageRef>();
            foreach (var oid in active)
            {
                foreach (var page in frontiers[oid])
                {
                    var references = ParseChildReferences(page);
                    parsed[page] = references;
                    allReferences.AddRange(references.Select(entry => entry.Reference));
                }
            }
            if (allReferences.Count == 0)
                break;
            PrefetchPages(allReferences, physical: false);
            foreach (var oid in active)
            {
                var nextFrontier = new List<RefsPage>();
                foreach (var page in frontiers[oid])
                {
                    foreach (var (row, pageRef) in parsed[page])
                    {
                        var child = ReadPage(pageRef.Lcns, physical: false, parent: page, parentRefOffset: row.ValueOffset,
                            parentDigestOffset: row.ValueOffset + 0x20 + pageRef.DigestOffset, depth: page.Depth + 1,
                            expectedDigest: pageRef.Digest);
                        if (!seen[oid].Add(child))
                            continue;
                        AttachRows(child);
                        trees[oid].Pages.Add(child);
                        if (child.IsInner)
                            nextFrontier.Add(child);
                    }
                }
                frontiers[oid] = nextFrontier;
            }
        }
        foreach (var oid in active)
        {
            _directoryTrees[oid] = trees[oid];
            result[oid] = trees[oid];
        }
        return result;
    }

    private static void AttachRows(RefsPage page)
    {
        for (var index = 0; index < page.Rows.Count; index++)
            page.Rows[index].Page = page;
    }

    private List<(RefsRow Row, RefsPageRef Reference)> ParseChildReferences(RefsPage page)
    {
        var references = new List<(RefsRow Row, RefsPageRef Reference)>(page.Rows.Count);
        foreach (var row in page.Rows)
        {
            if (row.ValueLength < 0x28)
                throw new InvalidDataException("ReFS inner node row is too short for a page reference.");
            var pageRef = RefsPageRef.Parse(page.Data.AsSpan(row.ValueOffset, row.ValueLength));
            if (pageRef.ChecksumType != _checksumSelector
                || pageRef.DigestLength != (_checksumSelector == 2 ? 8 : 32))
                throw new NotSupportedException($"inner page reference uses checksum type {pageRef.ChecksumType}/{pageRef.DigestLength} bytes, expected {_checksumSelector}.");
            references.Add((row, pageRef));
        }
        return references;
    }

    private void PrefetchPages(IReadOnlyList<RefsPageRef> references, bool physical)
    {
        var lcnLists = new List<long[]>(references.Count);
        foreach (var reference in references)
            lcnLists.Add(physical ? reference.Lcns : reference.Lcns.Select(Translate).ToArray());
        PrefetchPhysicalPages(lcnLists);
    }

    private void PrefetchVirtualPages(IEnumerable<long[]> virtualLcnLists)
        => PrefetchPhysicalPages(virtualLcnLists.Select(lcns => lcns.Select(Translate).ToArray()));

    private void PrefetchPhysicalPages(IEnumerable<long[]> physicalLcnLists)
    {
        var candidates = new List<(string Key, long[] PhysicalLcns)>();
        var seen = new HashSet<string>();
        foreach (var physicalLcns in physicalLcnLists)
        {
            if (physicalLcns.Length == 0)
                continue;
            var key = string.Join(',', physicalLcns);
            if (_pages.ContainsKey(key) || _prefetchedPages.ContainsKey(key) || !seen.Add(key))
                continue;
            var contiguous = true;
            for (var index = 1; index < physicalLcns.Length; index++)
                if (physicalLcns[index] != physicalLcns[index - 1] + 1)
                {
                    contiguous = false;
                    break;
                }
            if (!contiguous)
                continue;
            candidates.Add((key, physicalLcns));
        }
        if (candidates.Count == 0)
            return;
        candidates.Sort(static (left, right) => left.PhysicalLcns[0].CompareTo(right.PhysicalLcns[0]));
        var groups = new List<(int Start, int End, long StartCluster, int TotalClusters)>();
        for (var index = 0; index < candidates.Count;)
        {
            var groupStartCluster = candidates[index].PhysicalLcns[0];
            var groupEndCluster = candidates[index].PhysicalLcns[^1] + 1;
            var groupEnd = index + 1;
            while (groupEnd < candidates.Count && candidates[groupEnd].PhysicalLcns[0] == groupEndCluster)
            {
                groupEndCluster = candidates[groupEnd].PhysicalLcns[^1] + 1;
                groupEnd++;
            }
            var totalClusters = checked((int)(groupEndCluster - groupStartCluster));
            groups.Add((index, groupEnd, groupStartCluster, totalClusters));
            index = groupEnd;
        }
        var buffers = new byte[groups.Count][];
        Parallel.For(0, groups.Count, groupIndex =>
        {
            var (_, _, groupStartCluster, totalClusters) = groups[groupIndex];
            var buffer = new byte[totalClusters * _clusterSize];
            _volume.Read(groupStartCluster * _clusterSize, buffer);
            buffers[groupIndex] = buffer;
        });
        for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            var (index, groupEnd, groupStartCluster, _) = groups[groupIndex];
            var buffer = buffers[groupIndex];
            for (var item = index; item < groupEnd; item++)
            {
                var (key, physicalLcns) = candidates[item];
                var pageData = new byte[physicalLcns.Length * _clusterSize];
                Buffer.BlockCopy(buffer, checked((int)((physicalLcns[0] - groupStartCluster) * _clusterSize)),
                    pageData, 0, pageData.Length);
                _prefetchedPages[key] = pageData;
            }
        }
    }

    private RefsTree LoadTree(long[] rootVirtualLcns, bool physical, byte[]? rootDigest = null)
        => LoadTree(rootVirtualLcns, physical, out _, rootDigest);

    private void LoadCheckpoints()
    {
        var superblock = new byte[_clusterSize];
        _volume.Read(SuperblockLcn * _clusterSize, superblock);
        if (!superblock.AsSpan(0, 4).SequenceEqual("SUPB"u8))
            throw new InvalidDataException("ReFS superblock is missing at LCN 0x1e.");
        if (!RefsChecksums.VerifySelfChecksum(superblock, _clusterSize))
            throw new InvalidDataException("ReFS superblock self-checksum verification failed.");
        var referenceOffset = BinaryPrimitives.ReadInt32LittleEndian(superblock.AsSpan(0x70));
        var referenceCount = BinaryPrimitives.ReadInt32LittleEndian(superblock.AsSpan(0x74));
        if (referenceCount != 2)
            throw new InvalidDataException($"unexpected ReFS checkpoint reference count {referenceCount}.");
        _checkpointLcns = new long[referenceCount];
        for (var slot = 0; slot < referenceCount; slot++)
        {
            var lcn = BinaryPrimitives.ReadInt64LittleEndian(superblock.AsSpan(referenceOffset + slot * 8));
            _checkpointLcns[slot] = lcn;
            var raw = new byte[_clusterSize];
            _volume.Read(lcn * _clusterSize, raw);
            if (!raw.AsSpan(0, 4).SequenceEqual("CHKP"u8))
                continue;
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0x78));
            var selfDescriptorOffset = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0x58));
            var selfDescriptorLength = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0x5C));
            var virtualClock = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(0x60));
            var rootCount = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0x90));
            var rootOffsets = new List<int>(rootCount);
            if ((flags & 0x200) != 0)
            {
                var tableOffset = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0x94));
                for (var index = 0; index < rootCount; index++)
                    rootOffsets.Add(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(tableOffset + index * 4)));
            }
            else
            {
                for (var index = 0; index < rootCount; index++)
                    rootOffsets.Add(BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0x94 + index * 4)));
            }
            var references = rootOffsets
                .Select(offset => RefsPageRef.Parse(raw.AsSpan(offset, selfDescriptorLength)))
                .ToList();
            var valid = RefsChecksums.VerifySelfChecksum(raw, _clusterSize);
            if (!valid)
                continue;
            _checkpoints.Add(new RefsCheckpoint
            {
                Slot = slot,
                Lcn = lcn,
                Raw = raw,
                VirtualClock = virtualClock,
                SelfDescriptorOffset = selfDescriptorOffset,
                SelfDescriptorLength = selfDescriptorLength,
                RootReferences = references,
                RootOffsets = rootOffsets,
                Dirty = false,
            });
        }
        if (_checkpoints.Count == 0)
            throw new InvalidDataException("no valid ReFS checkpoints were found.");
        _activeCheckpoint = _checkpoints
            .OrderByDescending(checkpoint => checkpoint.VirtualClock)
            .ThenBy(checkpoint => checkpoint.Slot)
            .First();
    }

    private void LoadContainerTable()
    {
        RefsTree? tree = null;
        var failures = new List<string>();
        foreach (var rootIndex in new[] { ContainerTableRootIndex, ContainerTableCopyRootIndex })
        {
            var reference = _activeCheckpoint.RootReferences[rootIndex];
            if (reference.Lcns.Length == 0)
                continue;
            try
            {
                tree = LoadTree(reference.Lcns, physical: true, reference.Digest);
                break;
            }
            catch (Exception error)
            {
                failures.Add($"root {rootIndex}: {error.Message}");
            }
        }
        if (tree is null)
            throw new InvalidDataException("neither copy of the ReFS Container Table can be read: " + string.Join("; ", failures));
        foreach (var page in tree.Pages)
        {
            if (page.IsInner)
                continue;
            foreach (var row in page.Rows)
            {
                if (row.Key.Length < 8 || row.ValueLength < 0x50)
                    continue;
                var value = page.Data.AsSpan(row.ValueOffset, row.ValueLength);
                var containerId = BinaryPrimitives.ReadInt64LittleEndian(row.Key);
                var rangeCount = BinaryPrimitives.ReadInt32LittleEndian(value[0x4C..]);
                var units = (value.Length - 0x50) / 16;
                var k = units - rangeCount;
                if ((value.Length - 0x50) % 16 != 0 || k < 0 || rangeCount != 1)
                    continue;
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(value[0x14..]);
                if ((flags & (0x2 | 0x8 | 0x800)) != 0)
                    continue;
                var baseLcn = BinaryPrimitives.ReadInt64LittleEndian(value[(0x50 + 16 * k)..]);
                var rangeLength = BinaryPrimitives.ReadInt64LittleEndian(value[(0x50 + 16 * k + 8)..]);
                _containerMap[containerId] = baseLcn;
                if (rangeLength > 0)
                {
                    var container = new RefsContainer(containerId, baseLcn, rangeLength, flags);
                    _containers[containerId] = container;
                    _containerList.Add(container);
                }
            }
        }
        if (_containerMap.Count == 0)
            throw new InvalidDataException("the ReFS Container Table has no usable mapping ranges.");
        _minimumContainerId = _containerMap.Keys.Min();
        _containerList.Sort(static (left, right) => left.PhysicalStart.CompareTo(right.PhysicalStart));
    }

    private void LoadObjectTables()
    {
        foreach (var copyRootIndex in new[] { ObjectTableRootIndex, ObjectTableCopyRootIndex })
        {
            var reference = _activeCheckpoint.RootReferences[copyRootIndex];
            var tree = LoadTree(reference.Lcns, physical: false, reference.Digest);
            var rows = new Dictionary<long, List<RefsRow>>();
            foreach (var page in tree.Pages)
            {
                if (page.IsInner)
                    continue;
                foreach (var row in page.Rows)
                {
                    if (row.Key.Length < 16)
                        continue;
                    var oid = BinaryPrimitives.ReadInt64LittleEndian(row.Key.AsSpan(8));
                    if (!rows.TryGetValue(oid, out var list))
                    {
                        list = [];
                        rows[oid] = list;
                    }
                    list.Add(row);
                }
            }
            _objectTableTrees[copyRootIndex] = tree;
            _objectTableRows[copyRootIndex] = rows;
            foreach (var (oid, oidRows) in rows)
            {
                if (_objectRoots.ContainsKey(oid))
                    continue;
                foreach (var row in oidRows)
                {
                    if (row.ValueLength < 0x20 + 0x28)
                        continue;
                    var pageRef = RefsPageRef.Parse(row.Page.Data.AsSpan(row.ValueOffset + 0x20, row.ValueLength - 0x20));
                    if (pageRef.Lcns.Length > 0)
                    {
                        _objectRoots[oid] = pageRef.Lcns;
                        _objectRootDigests[oid] = pageRef.Digest;
                        break;
                    }
                }
            }
        }
    }

    private RefsTree GetDirectoryTree(long oid)
    {
        if (_directoryTrees.TryGetValue(oid, out var existing))
            return existing;
        if (!_objectRoots.TryGetValue(oid, out var roots))
            throw new InvalidDataException($"object {oid} has no root page in the ReFS Object Table.");
        var tree = LoadTree(roots, physical: false, _objectRootDigests.GetValueOrDefault(oid));
        _directoryTrees[oid] = tree;
        return tree;
    }

    private void LoadMediumAllocator()
    {
        var reference = _activeCheckpoint.RootReferences[1];
        if (reference.Lcns.Length == 0)
            throw new InvalidDataException("the active checkpoint has no Medium Allocator root.");
        _mediumAllocatorTree = LoadTree(reference.Lcns, physical: false, reference.Digest);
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
        {
            if (row.HasBitmap && HasAllocatableRange(row.Start, row.Length))
                _allocatableRows.Add(row);
        }
    }

    private bool HasAllocatableRange(long start, long length)
    {
        var end = start + length;
        foreach (var container in _containerList)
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

    private long ResolveDirectory(string mountPoint, string fullPath)
    {
        var volumeRoot = Path.GetPathRoot(fullPath)
            ?? throw new ArgumentException($"cannot determine the volume of {fullPath}");
        if (!string.Equals(volumeRoot, mountPoint, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("root and template must be on the same volume.");
        var relative = Path.GetRelativePath(mountPoint, fullPath);
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var oid = (long)RootDirectoryOid;
        foreach (var part in parts)
        {
            var tree = GetDirectoryTree(oid);
            var found = 0L;
            foreach (var page in tree.Pages)
            {
                if (page.IsInner)
                    continue;
                foreach (var row in page.Rows)
                {
                    if (row.Key.Length < 4 || BinaryPrimitives.ReadUInt16LittleEndian(row.Key) != 0x30)
                        continue;
                    var value = page.Data.AsSpan(row.ValueOffset, row.ValueLength);
                    if (value.Length < 0x44 || (BinaryPrimitives.ReadUInt32LittleEndian(value[0x40..]) & 0x10000000) == 0)
                        continue;
                    var name = Encoding.Unicode.GetString(row.Key, 4, row.Key.Length - 4);
                    if (!string.Equals(name, part, StringComparison.OrdinalIgnoreCase))
                        continue;
                    found = BinaryPrimitives.ReadInt64LittleEndian(value[0x08..]);
                    break;
                }
                if (found != 0)
                    break;
            }
            if (found == 0)
                throw new DirectoryNotFoundException($"path component '{part}' was not found under OID {oid:x}.");
            oid = found;
        }
        return oid;
    }

    private long ReadDirectorySecurityId(long oid)
    {
        var tree = GetDirectoryTree(oid);
        foreach (var page in tree.Pages)
        {
            if (page.IsInner)
                continue;
            foreach (var row in page.Rows)
            {
                if (row.Key.Length >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(row.Key) == 0x10 && row.ValueLength >= 0x58)
                    return BinaryPrimitives.ReadInt64LittleEndian(page.Data.AsSpan(row.ValueOffset + 0x50));
            }
        }
        throw new InvalidDataException($"directory OID {oid:x} has no type-0x10 record with a security_id.");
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
            LoadDirectoryTrees(level);
            foreach (var oid in level)
            {
                PatchedDirectories++;
                var tree = GetDirectoryTree(oid);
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
        if (!InPlaceMode && totalDirectorySlots > 0)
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
        foreach (var copyRootIndex in new[] { ObjectTableRootIndex, ObjectTableCopyRootIndex })
        {
            var tree = _objectTableTrees[copyRootIndex];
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
        foreach (var copyRootIndex in new[] { ObjectTableRootIndex, ObjectTableCopyRootIndex })
        {
            var tree = _objectTableTrees[copyRootIndex];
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
            var digest = RefsChecksums.PageDigest(page.Data, _checksumSelector);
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
        return rootDigest ?? RefsChecksums.PageDigest(tree.Root.Data, _checksumSelector);
    }

    private void UpdateObjectTableRows(Dictionary<long, RefsTree> directoryTrees)
    {
        foreach (var (oid, tree) in directoryTrees)
        {
            if (!_objectRoots.TryGetValue(oid, out var oldLcns))
                throw new InvalidDataException($"directory OID {oid:x} has no Object Table row.");
            var newLcns = tree.Root.VirtualLcns;
            var digest = tree.Root.Digest ?? RefsChecksums.PageDigest(tree.Root.Data, _checksumSelector);
            var updatedRows = 0;
            foreach (var copyRootIndex in new[] { ObjectTableRootIndex, ObjectTableCopyRootIndex })
            {
                if (!_objectTableRows[copyRootIndex].TryGetValue(oid, out var rows))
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
            _objectRoots[oid] = newLcns;
            _objectRootDigests[oid] = digest;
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
        var container = FindContainer(physicalStart);
        if (container is null || (container.Flags & ~0x1u) != 0)
            return false;
        if (physicalStart + clusters > container.PhysicalStart + container.ClusterCount)
            return false;
        var offset = physicalStart - container.PhysicalStart;
        if (offset < 0 || offset + clusters > _containersPerContainer)
            return false;
        virtualLcns = new long[clusters];
        var baseVlcn = container.Id << _containerShift;
        for (var index = 0; index < clusters; index++)
            virtualLcns[index] = baseVlcn | (offset + index);
        return true;
    }

    private RefsContainer? FindContainer(long physical)
    {
        var low = 0;
        var high = _containerList.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var container = _containerList[middle];
            if (physical < container.PhysicalStart)
                high = middle - 1;
            else if (physical >= container.PhysicalStart + container.ClusterCount)
                low = middle + 1;
            else
                return container;
        }
        return null;
    }

    private void BuildCheckpoint()
    {
        var targetSlot = _activeCheckpoint.Slot == 0 ? 1 : 0;
        if (targetSlot >= _checkpointLcns.Length || _checkpointLcns[targetSlot] <= 0)
            throw new InvalidDataException("the alternate ReFS checkpoint slot has no valid LCN.");
        var targetLcn = _checkpointLcns[targetSlot];
        if (targetLcn == _activeCheckpoint.Lcn)
            throw new InvalidDataException("the alternate ReFS checkpoint slot shares the active checkpoint LCN.");
        var raw = _activeCheckpoint.Raw.ToArray();
        var newClock = _activeCheckpoint.VirtualClock + 1;
        var oldAllocatorClock = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(0x68));
        var newAllocatorClock = Math.Min(newClock, oldAllocatorClock + 1);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x10), newClock);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x18), 0);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x20), targetLcn);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x60), newClock);
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(0x68), newAllocatorClock);
        var selfOffset = _activeCheckpoint.SelfDescriptorOffset;
        if (selfOffset + 8 > raw.Length)
            throw new InvalidDataException("the ReFS checkpoint self-descriptor is out of bounds.");
        BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(selfOffset), targetLcn);
        WriteCheckpointRoot(raw, ObjectTableRootIndex, _objectTableTrees[ObjectTableRootIndex].Root);
        WriteCheckpointRoot(raw, ObjectTableCopyRootIndex, _objectTableTrees[ObjectTableCopyRootIndex].Root);
        WriteCheckpointRoot(raw, 1, _mediumAllocatorTree!.Root);
        RefsChecksums.ResignSelfChecksum(raw, _clusterSize, _activeCheckpoint.SelfDescriptorOffset,
            _activeCheckpoint.SelfDescriptorLength);
        if (!RefsChecksums.VerifySelfChecksum(raw, _clusterSize))
            throw new InvalidDataException("the new ReFS checkpoint failed its self-checksum after signing.");
        _pendingCheckpoint = (targetLcn, raw);
    }

    private void WriteCheckpointRoot(byte[] raw, int rootIndex, RefsPage root)
    {
        var reference = _activeCheckpoint.RootReferences[rootIndex];
        var refOffset = _activeCheckpoint.RootOffsets[rootIndex];
        WritePageRefSlots(raw, refOffset, root.VirtualLcns);
        var digest = root.Digest ?? RefsChecksums.PageDigest(root.Data, _checksumSelector);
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
        var containerGroups = image._containerList
            .GroupBy(container => container.Flags)
            .OrderBy(group => group.Key)
            .Select(group => $"0x{group.Key:x}:{group.Count()}");
        await Console.Out.WriteLineAsync(
            $"containers={image._containerList.Count} flags={{ {string.Join(", ", containerGroups)} }} "
            + $"medium_rows={image._allocatorRows.Count} medium_pages={image._mediumAllocatorTree?.Pages.Count ?? 0}")
            .ConfigureAwait(false);
        foreach (var row in image._allocatorRows)
        {
            var free = image.AllocatorRowFreeClusters(row);
            var container = image.FindContainer(row.Start);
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
