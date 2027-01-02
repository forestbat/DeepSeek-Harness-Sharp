using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Microsoft.Win32.SafeHandles;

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
    public PooledPageBuffer? PageBuffer { get; set; }
    public int DataOffset { get; init; }
    public int PageLength { get; init; }
    public bool RawLeaf { get; init; }
}

internal sealed class PooledPageBuffer(byte[] buffer, int references)
{
    private int _remaining = references;
    public void Release()
    {
        if (Interlocked.Decrement(ref _remaining) == 0)
            ArrayPool<byte>.Shared.Return(buffer);
    }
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

internal sealed record RefsContainer(long Id, long PhysicalStart, long ClusterCount, uint Flags);

/// <summary>Read-only ReFS metadata reader: checkpoints, container map, object table, B+ tree pages and directory records.</summary>
internal sealed class RefsReadOnlyImage
{
    private static readonly List<RefsRow> EmptyRows = [];
    internal const int SuperblockLcn = 0x1E;
    internal const int RootDirectoryOid = 0x600;
    internal const int ObjectTableRootIndex = 0;
    internal const int ObjectTableCopyRootIndex = 5;
    internal const int ContainerTableRootIndex = 7;
    internal const int ContainerTableCopyRootIndex = 8;

    private readonly RawVolume _volume;
    private readonly bool _reuseVolumeHandle;
    private readonly Dictionary<string, RefsPage> _pages = [];
    private readonly Dictionary<string, PrefetchedPage> _prefetchedPages = [];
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
    private int _clusterSize;
    private int _checksumSelector;
    private long _bytesPerContainer;
    private int _containersPerContainer;
    private int _containerShift;
    private int _containerMask;
    private long _minimumContainerId;
    private long[] _checkpointLcns = [];
    private RefsCheckpoint _activeCheckpoint = null!;
    private readonly bool _trackPageOrder;
    private readonly bool _indexOnly;
    internal long PrefetchBatches { get; private set; }
    internal long PrefetchGroups { get; private set; }
    internal long PrefetchedPageCount { get; private set; }
    internal long PageReads { get; private set; }
    internal long PageBytes { get; private set; }
    internal long PrefetchIOTicks { get; private set; }
    internal int PrefetchContainerCount { get; private set; }
    internal int NonFourClusterPages { get; private set; }
    internal int UnalignedPages { get; private set; }
    private readonly HashSet<long> _prefetchContainers = [];
    internal long PrefetchGroupTicks { get; private set; }
    internal long PrefetchCopyTicks { get; private set; }
    internal long LoadTreeReadTicks { get; private set; }
    internal long LoadTreePrefetchTicks { get; private set; }
    internal long ReadPageDigestTicks { get; private set; }
    internal long ReadPageParseTicks { get; private set; }

    private readonly record struct PrefetchedPage(byte[] Data, int Offset, PooledPageBuffer? Buffer);

    private RefsReadOnlyImage(RawVolume volume, bool trackPageOrder, bool indexOnly)
    {
        _volume = volume;
        _reuseVolumeHandle = !indexOnly;
        _trackPageOrder = trackPageOrder;
        _indexOnly = indexOnly;
    }

    internal RawVolume Volume => _volume;
    internal int ClusterSize => _clusterSize;
    internal int ChecksumSelector => _checksumSelector;
    internal RefsCheckpoint ActiveCheckpoint => _activeCheckpoint;
    internal long[] CheckpointLcns => _checkpointLcns;
    internal int ContainersPerContainer => _containersPerContainer;
    internal int ContainerShift => _containerShift;
    internal IReadOnlyList<RefsPage> PageOrder => _pageOrder;
    internal IReadOnlyList<RefsContainer> Containers => _containerList;
    internal Dictionary<long, RefsTree> DirectoryTrees => _directoryTrees;
    internal Dictionary<int, RefsTree> ObjectTableTrees => _objectTableTrees;
    internal Dictionary<int, Dictionary<long, List<RefsRow>>> ObjectTableRows => _objectTableRows;
    internal Dictionary<long, long[]> ObjectRoots => _objectRoots;
    internal Dictionary<long, byte[]> ObjectRootDigests => _objectRootDigests;

    internal static RefsReadOnlyImage Open(RawVolume volume) => new(volume, trackPageOrder: true, indexOnly: false);
    internal static RefsReadOnlyImage OpenForIndex(RawVolume volume) => new(volume, trackPageOrder: false, indexOnly: true);

    internal void Load()
    {
        var vbr = new byte[512];
        _volume.Read(0, vbr);
        if (VolumeHeader.Detect(vbr) != VolumeFileSystem.Refs)
            throw new InvalidDataException("The volume is not ReFS.");
        var header = VolumeHeader.ParseRefs(vbr);
        if (header.MajorVersion != 3 || header.MinorVersion != 14)
            throw new NotSupportedException($"ReFS metadata parsing supports ReFS 3.14 only; volume is {header.MajorVersion}.{header.MinorVersion}.");
        var checksumSelector = BinaryPrimitives.ReadUInt16LittleEndian(vbr.AsSpan(0x2A));
        if (checksumSelector is not (2 or 4))
            throw new NotSupportedException($"ReFS metadata parsing supports CRC64 and SHA-256 ReFS volumes only; checksum selector is {checksumSelector}.");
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
    }

    internal long ResolveDirectory(string mountPoint, string fullPath)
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

    internal long ReadDirectorySecurityId(long oid)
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

    internal RefsTree GetDirectoryTree(long oid)
    {
        if (_directoryTrees.TryGetValue(oid, out var existing))
            return existing;
        if (!_objectRoots.TryGetValue(oid, out var roots))
            throw new InvalidDataException($"object {oid} has no root page in the ReFS Object Table.");
        var tree = LoadTree(roots, physical: false, _objectRootDigests.GetValueOrDefault(oid));
        _directoryTrees[oid] = tree;
        return tree;
    }

    internal void LoadDirectoryTrees(IReadOnlyList<long> oids)
    {
        var active = new List<long>();
        var roots = new Dictionary<long, long[]>();
        var trees = new Dictionary<long, RefsTree>();
        var frontiers = new Dictionary<long, List<RefsPage>>();
        var seen = new Dictionary<long, HashSet<RefsPage>>();
        foreach (var oid in oids)
        {
            if (_directoryTrees.ContainsKey(oid))
                continue;
            if (!_objectRoots.TryGetValue(oid, out var rootLcns))
                throw new InvalidDataException($"object {oid} has no root page in the ReFS Object Table.");
            active.Add(oid);
            roots[oid] = rootLcns;
        }
        if (active.Count == 0)
            return;
        var phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
        PrefetchVirtualPages(active.Select(oid => roots[oid]));
        LoadTreePrefetchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
        foreach (var oid in active)
        {
            phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var root = ReadPage(roots[oid], physical: false, expectedDigest: _objectRootDigests.GetValueOrDefault(oid),
                rawLeafPage: true);
            LoadTreeReadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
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
                foreach (var page in frontiers[oid])
                {
                    var references = ParseChildReferences(page);
                    parsed[page] = references;
                    allReferences.AddRange(references.Select(entry => entry.Reference));
                }
            if (allReferences.Count == 0)
                break;
            phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
            PrefetchPages(allReferences, physical: false);
            LoadTreePrefetchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
            foreach (var oid in active)
            {
                var nextFrontier = new List<RefsPage>();
                foreach (var page in frontiers[oid])
                    foreach (var (row, pageRef) in parsed[page])
                    {
                        phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        var child = ReadPage(pageRef.Lcns, physical: false, parent: page, parentRefOffset: row.ValueOffset,
                            parentDigestOffset: row.ValueOffset + 0x20 + pageRef.DigestOffset, depth: page.Depth + 1,
                            expectedDigest: pageRef.Digest, rawLeafPage: true);
                        LoadTreeReadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
                        if (!seen[oid].Add(child))
                            continue;
                        AttachRows(child);
                        trees[oid].Pages.Add(child);
                        if (child.IsInner)
                            nextFrontier.Add(child);
                    }
                frontiers[oid] = nextFrontier;
            }
        }
        foreach (var oid in active)
            _directoryTrees[oid] = trees[oid];
    }

    internal void PrefetchAllObjectRoots()
    {
        if (_objectRoots.Count == 0)
            return;
        PrefetchVirtualPages(_objectRoots.Values);
    }

    internal RefsTree LoadTree(long[] rootVirtualLcns, bool physical, byte[]? rootDigest = null)
    {
        var root = ReadPage(rootVirtualLcns, physical, expectedDigest: rootDigest);
        var visited = new HashSet<RefsPage>();
        void Attach(RefsPage page)
        {
            if (!visited.Add(page))
                return;
            AttachRows(page);
            if (!page.IsInner)
                return;
            var references = ParseChildReferences(page);
            PrefetchPages(references.Select(entry => entry.Reference).ToList(), physical);
            foreach (var (row, pageRef) in references)
            {
                var child = ReadPage(pageRef.Lcns, physical, parent: page, parentRefOffset: row.ValueOffset,
                    parentDigestOffset: row.ValueOffset + 0x20 + pageRef.DigestOffset, depth: page.Depth + 1,
                    expectedDigest: pageRef.Digest);
                Attach(child);
            }
        }
        Attach(root);
        return new RefsTree { Root = root, Pages = visited.ToList() };
    }

    internal RefsContainer? FindContainer(long physical)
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

    internal long Translate(long virtualLcn)
    {
        var containerId = virtualLcn >> _containerShift;
        if (_containerMap.TryGetValue(containerId, out var baseLcn))
            return baseLcn + (virtualLcn & _containerMask);
        if (containerId < _minimumContainerId)
            return virtualLcn;
        throw new InvalidDataException($"no container mapping for container {containerId} (VLCN {virtualLcn}).");
    }

    private RefsPage ReadPage(long[] virtualLcns, bool physical, RefsPage? parent = null, int parentRefOffset = 0,
        int parentDigestOffset = 0, int depth = 0, byte[]? expectedDigest = null, bool rawLeafPage = false)
    {
        if (virtualLcns.Length == 0)
            throw new InvalidDataException("page reference has no LCN slots.");
        var physicalLcns = physical ? virtualLcns : virtualLcns.Select(Translate).ToArray();
        var key = PageKey(physicalLcns);
        if (!_pages.TryGetValue(key, out var page))
        {
            byte[] data;
            var dataOffset = 0;
            PooledPageBuffer? pageBuffer = null;
            if (_prefetchedPages.Remove(key, out var prefetched))
            {
                data = prefetched.Data;
                dataOffset = prefetched.Offset;
                pageBuffer = prefetched.Buffer;
            }
            else
            {
                data = new byte[physicalLcns.Length * _clusterSize];
                PageReads++;
                PageBytes += data.Length;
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
            if (!data.AsSpan(dataOffset, 4).SequenceEqual("MSB+"u8))
                throw new InvalidDataException($"page at physical LCNs {key} is not an MSB+ page.");
            var recordedLcns = new long[4];
            for (var index = 0; index < recordedLcns.Length; index++)
                recordedLcns[index] = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(dataOffset + 0x20 + index * 8));
            var recorded = recordedLcns.Where(value => value is not (0 or -1)).ToArray();
            if (!recorded.SequenceEqual(virtualLcns))
                throw new InvalidDataException($"page self-address at {key} does not match the reference.");
            var pageLength = physicalLcns.Length * _clusterSize;
            var parseStart = System.Diagnostics.Stopwatch.GetTimestamp();
            List<RefsRow> rows;
            bool isInner;
            var rawLeaf = _indexOnly && rawLeafPage && IsLeafPage(data, dataOffset, pageLength);
            if (rawLeaf)
            {
                rows = EmptyRows;
                isInner = false;
            }
            else
                rows = ParseRows(data, dataOffset, pageLength, key, out isInner);
            ReadPageParseTicks += System.Diagnostics.Stopwatch.GetTimestamp() - parseStart;
            page = new RefsPage
            {
                PhysicalLcns = physicalLcns,
                VirtualLcns = virtualLcns,
                Data = data,
                IsInner = isInner,
                Rows = rows,
                Depth = depth,
                PageBuffer = pageBuffer,
                DataOffset = dataOffset,
                PageLength = pageLength,
                RawLeaf = rawLeaf,
            };
            _pages[key] = page;
            if (_trackPageOrder)
                _pageOrder.Add(page);
        }
        if (depth > page.Depth)
            page.Depth = depth;
        if (expectedDigest is not null && !_indexOnly)
        {
            var digestStart = System.Diagnostics.Stopwatch.GetTimestamp();
            page.Digest ??= RefsChecksums.PageDigest(page.Data, _checksumSelector);
            ReadPageDigestTicks += System.Diagnostics.Stopwatch.GetTimestamp() - digestStart;
            if (!page.Digest.AsSpan().SequenceEqual(expectedDigest))
                throw new InvalidDataException($"ReFS page digest mismatch at physical LCNs {key}.");
        }
        if (parent is not null && !page.Parents.Any(entry => ReferenceEquals(entry.Parent, parent)
            && entry.DigestOffset == parentDigestOffset && entry.RefOffset == parentRefOffset))
            page.Parents.Add((parent, parentDigestOffset, parentRefOffset));
        return page;
    }

    private static List<RefsRow> ParseRows(byte[] data, int dataOffset, int pageLength, string key, out bool isInner)
    {
        if (pageLength < 0x78 || dataOffset + pageLength > data.Length)
            throw new InvalidDataException("MSB+ page is too short.");
        var nodeHeaderOffset = 0x50 + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + 0x50));
        var pageEnd = dataOffset + pageLength;
        if (nodeHeaderOffset < 0 || dataOffset + nodeHeaderOffset + 0x28 > pageEnd)
            throw new InvalidDataException($"MSB+ node header is out of bounds on page {key}.");
        var level = data[dataOffset + nodeHeaderOffset + 0x0C];
        var flags = data[dataOffset + nodeHeaderOffset + 0x0D];
        isInner = level != 0 || (flags & 0x1) != 0;
        var indexStart = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + nodeHeaderOffset + 0x10));
        var rowCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + nodeHeaderOffset + 0x14));
        var indexEnd = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + nodeHeaderOffset + 0x20));
        if ((indexEnd - indexStart) / 4 != rowCount)
            throw new InvalidDataException($"MSB+ row count invariant is broken on page {key}.");
        var rows = new List<RefsRow>(rowCount);
        for (var index = 0; index < rowCount; index++)
        {
            var indexEntry = dataOffset + nodeHeaderOffset + indexStart + index * 4;
            var rowOffset = dataOffset + nodeHeaderOffset + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(indexEntry));
            if (rowOffset < dataOffset || rowOffset + 16 > pageEnd)
                throw new InvalidDataException($"MSB+ row header is out of bounds on page {key}.");
            var keyOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 4));
            var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 6));
            var rowFlags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 8));
            var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 10));
            var valueLength = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(rowOffset + 12));
            if (rowOffset + keyOffset + keyLength > pageEnd || rowOffset + valueOffset + valueLength > pageEnd)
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

    private static bool IsLeafPage(byte[] data, int dataOffset, int pageLength)
    {
        if (pageLength < 0x78 || dataOffset + pageLength > data.Length)
            return false;
        var nodeHeaderOffset = 0x50 + BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + 0x50));
        if (nodeHeaderOffset < 0 || dataOffset + nodeHeaderOffset + 0x28 > dataOffset + pageLength)
            return false;
        var level = data[dataOffset + nodeHeaderOffset + 0x0C];
        var flags = data[dataOffset + nodeHeaderOffset + 0x0D];
        if (level != 0 || (flags & 0x1) != 0)
            return false;
        var indexStart = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + nodeHeaderOffset + 0x10));
        var rowCount = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + nodeHeaderOffset + 0x14));
        var indexEnd = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(dataOffset + nodeHeaderOffset + 0x20));
        return indexStart >= 0 && rowCount >= 0 && indexEnd >= indexStart
            && (indexEnd - indexStart) / 4 == rowCount && dataOffset + nodeHeaderOffset + indexEnd <= dataOffset + pageLength;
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
        var phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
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
            if (physicalLcns.Length != 4) NonFourClusterPages++;
            if (physicalLcns[0] % 4 != 0) UnalignedPages++;
            _prefetchContainers.Add(physicalLcns[0] / Math.Max(1, _bytesPerContainer / _clusterSize));
        }
        if (candidates.Count == 0)
            return;
        PrefetchContainerCount = _prefetchContainers.Count;
        PrefetchBatches++;
        PrefetchedPageCount += candidates.Count;
        candidates.Sort(static (left, right) => left.PhysicalLcns[0].CompareTo(right.PhysicalLcns[0]));
        var groups = new List<(int Start, int End, long StartCluster, int TotalClusters)>();
        for (var index = 0; index < candidates.Count;)
        {
            var groupStartCluster = candidates[index].PhysicalLcns[0];
            var groupEndCluster = candidates[index].PhysicalLcns[^1] + 1;
            var groupEnd = index + 1;
            while (groupEnd < candidates.Count)
            {
                var gap = candidates[groupEnd].PhysicalLcns[0] - groupEndCluster;
                if (gap != 0)
                    break;
                groupEndCluster = candidates[groupEnd].PhysicalLcns[^1] + 1;
                groupEnd++;
            }
            var totalClusters = checked((int)(groupEndCluster - groupStartCluster));
            groups.Add((index, groupEnd, groupStartCluster, totalClusters));
            PrefetchGroups++;
            index = groupEnd;
        }
        PrefetchGroupTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
        var buffers = new byte[groups.Count][];
        phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_reuseVolumeHandle)
        {
            for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
            {
                var (_, _, groupStartCluster, totalClusters) = groups[groupIndex];
                var totalBytes = totalClusters * _clusterSize;
                var buffer = new byte[totalBytes];
                _volume.Read(groupStartCluster * _clusterSize, buffer);
                buffers[groupIndex] = buffer;
            }
        }
        else
        {
            Parallel.For(0, groups.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount * 4) },
                () => _volume.OpenReadOnlyHandle(),
                (groupIndex, _, handle) =>
                {
                    var (_, _, groupStartCluster, totalClusters) = groups[groupIndex];
                    var totalBytes = totalClusters * _clusterSize;
                    var buffer = _indexOnly ? ArrayPool<byte>.Shared.Rent(totalBytes) : new byte[totalBytes];
                    RawVolume.ReadAt(handle, groupStartCluster * _clusterSize, buffer.AsSpan(0, totalBytes));
                    buffers[groupIndex] = buffer;
                    return handle;
                },
                handle => handle.Dispose());
        }
        PrefetchIOTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
        phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            var (index, groupEnd, groupStartCluster, _) = groups[groupIndex];
            var buffer = buffers[groupIndex];
            var groupLease = _indexOnly && groupEnd - index > 1 ? new PooledPageBuffer(buffer, groupEnd - index) : null;
            for (var item = index; item < groupEnd; item++)
            {
                var (key, physicalLcns) = candidates[item];
                if (groupEnd - index == 1)
                {
                    _prefetchedPages[key] = new PrefetchedPage(buffer, 0,
                        _indexOnly ? new PooledPageBuffer(buffer, 1) : null);
                    break;
                }
                if (_indexOnly)
                {
                    var offset = checked((int)((physicalLcns[0] - groupStartCluster) * _clusterSize));
                    _prefetchedPages[key] = new PrefetchedPage(buffer, offset, groupLease);
                    continue;
                }
                var pageData = new byte[physicalLcns.Length * _clusterSize];
                Buffer.BlockCopy(buffer, checked((int)((physicalLcns[0] - groupStartCluster) * _clusterSize)),
                    pageData, 0, pageData.Length);
                _prefetchedPages[key] = new PrefetchedPage(pageData, 0, null);
            }
        }
        PrefetchCopyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
    }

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
            RefsTree tree;
            try
            {
                tree = LoadTree(reference.Lcns, physical: false, reference.Digest);
            }
            catch when (_indexOnly)
            {
                continue;
            }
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
            if (!_indexOnly)
            {
                _objectTableTrees[copyRootIndex] = tree;
                _objectTableRows[copyRootIndex] = rows;
            }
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
            if (_indexOnly)
                return;
        }
    }

    internal void ReleaseDirectoryTree(long oid)
    {
        if (!_directoryTrees.Remove(oid, out var tree))
            return;
        foreach (var page in tree.Pages)
        {
            _pages.Remove(PageKey(page.PhysicalLcns));
            page.PageBuffer?.Release();
        }
    }

    private static string PageKey(long[] physicalLcns) => string.Join(',', physicalLcns);
}
