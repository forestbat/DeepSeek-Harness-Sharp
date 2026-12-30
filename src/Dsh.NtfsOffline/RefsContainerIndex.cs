using System.Collections.Concurrent;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Sequential metadata-container scanner that reconstructs ReFS directory B+ trees without random page reads.</summary>
internal static class RefsContainerIndex
{
    internal static string LastError { get; private set; } = string.Empty;
    private sealed class ParsedNode
    {
        public bool IsInner { get; init; }
        public List<string> Children { get; init; } = [];
        public List<DirectoryIndexEntry> Entries { get; init; } = [];
        public long SecurityId { get; init; }
    }

    internal static RefsDirectoryIndex? TryBuild(RefsReadOnlyImage reader, string mountPoint, string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady, CancellationToken cancellationToken)
    {
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var containersById = reader.Containers.ToDictionary(container => container.Id);
            var nodes = new ConcurrentDictionary<string, ParsedNode>(StringComparer.Ordinal);
            var scanned = new HashSet<long>();
            var scannedContainerCount = 0;
            long readTicks = 0, scanTicks = 0;
            var bufferPool = new ConcurrentBag<byte[]>();
            byte[] RentBuffer(int size)
            {
                while (bufferPool.TryTake(out var candidate))
                    if (candidate.Length >= size)
                        return candidate;
                return new byte[size];
            }
            void ScanContainers(HashSet<long> requested)
            {
                var current = requested.Where(containerId => !scanned.Contains(containerId)
                    && containersById.ContainsKey(containerId)).ToList();
                if (current.Count == 0)
                    return;
                foreach (var containerId in current)
                    scanned.Add(containerId);
                var errors = new ConcurrentQueue<Exception>();
                Parallel.ForEach(current, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
                    CancellationToken = cancellationToken,
                }, containerId =>
                {
                    try
                    {
                        if (!containersById.TryGetValue(containerId, out var container)
                            || container.ClusterCount <= 0)
                            return;
                        var totalBytes = checked((int)(container.ClusterCount * reader.ClusterSize));
                        var buffer = RentBuffer(totalBytes);
                        try
                        {
                            using var handle = reader.Volume.OpenReadOnlyHandle();
                            var readWatch = System.Diagnostics.Stopwatch.GetTimestamp();
                            const int readChunkBytes = 1 << 20;
                            for (var offset = 0; offset < totalBytes; offset += readChunkBytes)
                            {
                                var length = Math.Min(readChunkBytes, totalBytes - offset);
                                RawVolume.ReadAt(handle, container.PhysicalStart * reader.ClusterSize + offset,
                                    buffer.AsSpan(offset, length));
                            }
                            Interlocked.Add(ref readTicks, System.Diagnostics.Stopwatch.GetTimestamp() - readWatch);
                            var scanWatch = System.Diagnostics.Stopwatch.GetTimestamp();
                            ScanContainer(reader, buffer, totalBytes, container, nodes);
                            Interlocked.Add(ref scanTicks, System.Diagnostics.Stopwatch.GetTimestamp() - scanWatch);
                            Interlocked.Increment(ref scannedContainerCount);
                        }
                        finally
                        {
                            bufferPool.Add(buffer);
                        }
                    }
                    catch (Exception error)
                    {
                        errors.Enqueue(error);
                    }
                });
                if (!errors.IsEmpty)
                    throw new AggregateException(errors);
            }
            HashSet<long> ContainersForKeys(IEnumerable<string> keys)
            {
                var result = new HashSet<long>();
                foreach (var key in keys)
                {
                    var first = key.Split(',')[0];
                    if (!long.TryParse(first, out var virtualLcn))
                        continue;
                    var physical = reader.Translate(virtualLcn);
                    if (reader.FindContainer(physical) is { } container)
                        result.Add(container.Id);
                }
                return result;
            }
            var rootOid = reader.ResolveDirectory(mountPoint, rootPath);
            var normalizedRoot = Path.GetFullPath(rootPath).TrimEnd('\\');
            var normalizedMount = Path.GetFullPath(mountPoint).TrimEnd('\\');
            var isTopLevel = string.Equals(normalizedRoot, normalizedMount, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetDirectoryName(normalizedRoot)?.TrimEnd('\\'), normalizedMount,
                    StringComparison.OrdinalIgnoreCase);
            if (isTopLevel)
            {
                var initialContainers = new HashSet<long>();
                foreach (var rootLcns in reader.ObjectRoots.Values)
                {
                    if (rootLcns.Length == 0)
                        continue;
                    if (reader.FindContainer(reader.Translate(rootLcns[0])) is { } initialContainer)
                        initialContainers.Add(initialContainer.Id);
                }
                ScanContainers(initialContainers);
            }
            var indexWatch = System.Diagnostics.Stopwatch.GetTimestamp();
            var directories = new Dictionary<string, List<DirectoryIndexEntry>>(StringComparer.OrdinalIgnoreCase);
            var directorySecurity = new Dictionary<long, long>();
            var pendingSecurity = new List<(List<DirectoryIndexEntry> Entries, int Index, long ChildOid)>();
            var frontier = new List<(long Oid, string Relative)> { (rootOid, ".") };
            var seenOids = new HashSet<long>();
            var entryCount = 0;
            void CollectMissing(string key, HashSet<string> missing)
            {
                var stack = new Stack<string>();
                var visited = new HashSet<string>(StringComparer.Ordinal);
                stack.Push(key);
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    if (!visited.Add(current))
                        continue;
                    if (!nodes.TryGetValue(current, out var node))
                    {
                        missing.Add(current);
                        continue;
                    }
                    if (!node.IsInner)
                        continue;
                    foreach (var child in node.Children)
                        stack.Push(child);
                }
            }
            while (frontier.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidates = new List<(long Oid, string Relative)>();
                foreach (var item in frontier)
                {
                    if (directories.ContainsKey(item.Relative) || seenOids.Contains(item.Oid))
                        continue;
                    candidates.Add(item);
                }
                while (true)
                {
                    var missing = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (oid, _) in candidates)
                    {
                        if (!reader.ObjectRoots.TryGetValue(oid, out var rootLcns))
                            throw new InvalidDataException($"directory OID {oid:x} has no root page.");
                        CollectMissing(KeyFromLcns(rootLcns), missing);
                    }
                    if (missing.Count == 0)
                        break;
                    cancellationToken.ThrowIfCancellationRequested();
                    ScanContainers(ContainersForKeys(missing));
                    foreach (var key in missing)
                        if (!nodes.ContainsKey(key) && !TryLoadMissingNode(reader, key, nodes))
                            throw new InvalidDataException($"page {key} was not found in scanned ReFS containers.");
                }
                var next = new List<(long Oid, string Relative)>();
                foreach (var (oid, relative) in candidates)
                {
                    if (!seenOids.Add(oid))
                        continue;
                    var (entries, securityId) = ReadDirectory(oid, nodes, reader);
                    for (var index = 0; index < entries.Count; index++)
                    {
                        var entry = entries[index];
                        entryCount++;
                        if (!entry.IsDirectory || entry.FileId.IsEmpty)
                            continue;
                        var childOid = checked((long)entry.FileId.RefsOid);
                        pendingSecurity.Add((entries, index, childOid));
                        var childRelative = relative == "." ? entry.Name : relative + "\\" + entry.Name;
                        next.Add((childOid, childRelative));
                    }
                    directories[relative] = entries;
                    directoryReady?.Invoke(relative, entries);
                    directorySecurity[oid] = securityId;
                }
                frontier = next;
            }
            foreach (var (entries, index, childOid) in pendingSecurity)
                if (directorySecurity.TryGetValue(childOid, out var securityId))
                    entries[index] = entries[index] with { SecurityId = securityId };
            watch.Stop();
            var frequency = (double)System.Diagnostics.Stopwatch.Frequency;
            var indexMs = (System.Diagnostics.Stopwatch.GetTimestamp() - indexWatch) * 1000 / frequency;
            return new RefsDirectoryIndex(directories, rootOid, entryCount)
            {
                Diagnostics = $"container_scan containers={scannedContainerCount} nodes={nodes.Count} ms={watch.ElapsedMilliseconds} "
                    + $"read_ms={readTicks * 1000 / frequency:F0} scan_ms={scanTicks * 1000 / frequency:F0} "
                    + $"index_ms={indexMs:F0}",
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or OverflowException)
        {
            LastError = $"{error.GetType().Name}: {error.Message}";
            return null;
        }
    }

    private static (List<DirectoryIndexEntry> Entries, long SecurityId) ReadDirectory(long oid,
        ConcurrentDictionary<string, ParsedNode> nodes, RefsReadOnlyImage reader)
    {
        if (!reader.ObjectRoots.TryGetValue(oid, out var rootLcns))
            throw new InvalidDataException($"directory OID {oid:x} has no root page.");
        var rootKey = KeyFromLcns(rootLcns);
        var entries = new List<DirectoryIndexEntry>();
        long securityId = 0;
        var stack = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        stack.Push(rootKey);
        while (stack.Count > 0)
        {
            var key = stack.Pop();
            if (!visited.Add(key))
                continue;
            if (!nodes.TryGetValue(key, out var node))
            {
                if (!TryLoadMissingNode(reader, key, nodes))
                    throw new InvalidDataException($"page {key} was not found in scanned ReFS containers.");
                node = nodes[key];
            }
            if (node.IsInner)
            {
                for (var index = node.Children.Count - 1; index >= 0; index--)
                    stack.Push(node.Children[index]);
                continue;
            }
            entries.AddRange(node.Entries);
            if (node.SecurityId != 0)
                securityId = node.SecurityId;
        }
        for (var index = 0; index < entries.Count; index++)
            if (!entries[index].IsDirectory)
                entries[index] = entries[index] with
                {
                    FileId = FileIdentity.FromRefs(checked((ulong)oid), entries[index].FileId.Low),
                };
        return (entries, securityId);
    }

    private static string KeyFromLcns(long[] lcns)
    {
        var parts = new List<long>(lcns.Length);
        foreach (var lcn in lcns)
            if (lcn is not (0 or -1))
                parts.Add(lcn);
        return string.Join(',', parts);
    }

    private static unsafe bool TryLoadMissingNode(RefsReadOnlyImage reader, string key,
        ConcurrentDictionary<string, ParsedNode> nodes)
    {
        var lcns = key.Split(',').Select(long.Parse).ToArray();
        if (lcns.Length == 0)
            return false;
        var physical = lcns.Select(reader.Translate).ToArray();
        var pageBytes = physical.Length * reader.ClusterSize;
        var buffer = new byte[pageBytes];
        using var handle = reader.Volume.OpenReadOnlyHandle();
        for (var index = 0; index < physical.Length;)
        {
            var runEnd = index + 1;
            while (runEnd < physical.Length && physical[runEnd] == physical[runEnd - 1] + 1)
                runEnd++;
            RawVolume.ReadAt(handle, physical[index] * reader.ClusterSize,
                buffer.AsSpan(index * reader.ClusterSize, (runEnd - index) * reader.ClusterSize));
            index = runEnd;
        }
        fixed (byte* pointer = buffer)
        {
            if (pointer[0] != (byte)'M' || pointer[1] != (byte)'S' || pointer[2] != (byte)'B' || pointer[3] != (byte)'+')
                return false;
            return TryParseNode(reader, pointer, 0, pageBytes, lcns.ToList(), nodes);
        }
    }

    private static unsafe void ScanContainer(RefsReadOnlyImage reader, byte[] buffer, int totalBytes,
        RefsContainer container, ConcurrentDictionary<string, ParsedNode> nodes)
    {
        var clusterSize = reader.ClusterSize;
        var clusterCount = checked((int)(container.ClusterCount));
        fixed (byte* pointer = buffer)
        {
            var cluster = 0;
            while (cluster < clusterCount)
            {
                var pageOffset = cluster * clusterSize;
                if (pageOffset + 0x78 > totalBytes
                    || pointer[pageOffset] != (byte)'M' || pointer[pageOffset + 1] != (byte)'S'
                    || pointer[pageOffset + 2] != (byte)'B' || pointer[pageOffset + 3] != (byte)'+')
                {
                    cluster++;
                    continue;
                }
                var slots = new long[4];
                for (var index = 0; index < slots.Length; index++)
                    slots[index] = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(
                        ref pointer[pageOffset + 0x20 + index * 8]);
                var recorded = new List<long>(4);
                foreach (var slot in slots)
                    if (slot is not (0 or -1))
                        recorded.Add(slot);
                if (recorded.Count == 0 || cluster + recorded.Count > clusterCount)
                {
                    cluster++;
                    continue;
                }
                var valid = true;
                for (var index = 0; index < recorded.Count; index++)
                {
                    long translated;
                    try
                    {
                        translated = reader.Translate(recorded[index]);
                    }
                    catch (InvalidDataException)
                    {
                        valid = false;
                        break;
                    }
                    if (translated != container.PhysicalStart + cluster + index)
                    {
                        valid = false;
                        break;
                    }
                }
                if (!valid)
                {
                    cluster++;
                    continue;
                }
                var pageBytes = recorded.Count * clusterSize;
                var pageEnd = pageOffset + pageBytes;
                if (pageEnd > totalBytes
                    || !TryParseNode(reader, pointer, pageOffset, pageEnd, recorded, nodes))
                {
                    cluster++;
                    continue;
                }
                cluster += recorded.Count;
            }
        }
    }

    private static unsafe bool TryParseNode(RefsReadOnlyImage reader, byte* pointer, int pageOffset, int pageEnd,
        List<long> recorded, ConcurrentDictionary<string, ParsedNode> nodes)
    {
        var nodeHeaderOffset = 0x50 + System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref pointer[pageOffset + 0x50]);
        if (nodeHeaderOffset < 0 || pageOffset + nodeHeaderOffset + 0x28 > pageEnd)
            return false;
        var level = pointer[pageOffset + nodeHeaderOffset + 0x0C];
        var flags = pointer[pageOffset + nodeHeaderOffset + 0x0D];
        var isInner = level != 0 || (flags & 0x1) != 0;
        var indexStart = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref pointer[pageOffset + nodeHeaderOffset + 0x10]);
        var rowCount = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref pointer[pageOffset + nodeHeaderOffset + 0x14]);
        var indexEnd = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref pointer[pageOffset + nodeHeaderOffset + 0x20]);
        if (indexStart < 0 || rowCount < 0 || indexEnd < indexStart || (indexEnd - indexStart) / 4 != rowCount
            || pageOffset + nodeHeaderOffset + indexEnd > pageEnd)
            return false;
        var key = string.Join(',', recorded);
        var children = new List<string>();
        var entries = new List<DirectoryIndexEntry>();
        long securityId = 0;
        for (var index = 0; index < rowCount; index++)
        {
            var indexEntry = pageOffset + nodeHeaderOffset + indexStart + index * 4;
            var rowOffset = pageOffset + nodeHeaderOffset
                + System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[indexEntry]);
            if (rowOffset < pageOffset || rowOffset + 16 > pageEnd)
                return false;
            var keyOffset = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[rowOffset + 4]);
            var keyLength = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[rowOffset + 6]);
            var valueOffset = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[rowOffset + 10]);
            var valueLength = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[rowOffset + 12]);
            var keyStart = rowOffset + keyOffset;
            var valueStart = rowOffset + valueOffset;
            if (keyStart + keyLength > pageEnd || valueStart + valueLength > pageEnd)
                return false;
            if (isInner)
            {
                if (valueLength < 0x28)
                    continue;
                var pageRef = RefsPageRef.Parse(new ReadOnlySpan<byte>(pointer + valueStart, valueLength));
                if (pageRef.Lcns.Length == 0)
                    continue;
                children.Add(string.Join(',', pageRef.Lcns));
                continue;
            }
            if (keyLength < 2)
                continue;
            var attributeType = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[keyStart]);
            if (attributeType == 0x10)
            {
                if (valueLength >= 0x58)
                    securityId = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x50]);
                continue;
            }
            if (attributeType != 0x30 || keyLength < 4)
                continue;
            var keyFlags = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref pointer[keyStart + 2]);
            var name = Encoding.Unicode.GetString(new ReadOnlySpan<byte>(pointer + keyStart + 4, keyLength - 4));
            if (keyFlags == 0x01 && valueLength >= 0x88)
            {
                entries.Add(new DirectoryIndexEntry(
                    name, false,
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref pointer[valueStart + 0x48]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x58]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x28]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x30]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x38]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x40]))
                {
                    FileId = FileIdentity.FromRefs(
                        0,
                        System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref pointer[valueStart + 0x80])),
                    SecurityId = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x50]),
                });
            }
            else if (keyFlags == 0x02 && valueLength >= 0x44)
            {
                var attributes = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref pointer[valueStart + 0x40]);
                var isDirectory = (attributes & 0x10000000) != 0;
                var childOid = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x08]);
                entries.Add(new DirectoryIndexEntry(
                    name, isDirectory,
                    isDirectory ? 0x10u : 0x80u,
                    0,
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x10]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x18]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x20]),
                    System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(ref pointer[valueStart + 0x28]))
                {
                    FileId = FileIdentity.FromRefs(checked((ulong)childOid)),
                });
            }
        }
        if (isInner)
            nodes.TryAdd(key, new ParsedNode { IsInner = true, Children = children });
        else
            nodes.TryAdd(key, new ParsedNode { IsInner = false, Entries = entries, SecurityId = securityId });
        return true;
    }
}
