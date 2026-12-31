using System.Buffers;
using System.Collections.Concurrent;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Targeted ReFS B+ page loader that reconstructs directory trees from only the pages reachable from the target root.</summary>
internal static class RefsContainerIndex
{
    internal static string LastError { get; private set; } = string.Empty;
    private sealed class ScanCounters
    {
        public long ReadTicks;
        public long ParseTicks;
        public long BytesRead;
        public long Reads;
        public long PagesLoaded;
    }
    private readonly record struct PageRequest(string Key, long[] VirtualLcns, long[] PhysicalLcns, long ByteOffset,
        int ByteLength);
    private sealed class ParsedNode
    {
        public bool IsInner { get; init; }
        public List<string> Children { get; init; } = [];
        public List<DirectoryIndexEntry> Entries { get; init; } = [];
        public long SecurityId { get; init; }
    }

    internal static unsafe RefsDirectoryIndex? TryBuild(RefsReadOnlyImage reader, string mountPoint, string rootPath,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady, CancellationToken cancellationToken)
    {
        try
        {
            LastError = string.Empty;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var nodes = new ConcurrentDictionary<string, ParsedNode>(StringComparer.Ordinal);
            var counters = new ScanCounters();
            var containersTouched = new ConcurrentDictionary<long, byte>();
            void LoadMissingNodes(IReadOnlyCollection<string> keys)
            {
                var requests = new List<PageRequest>(keys.Count);
                var direct = new List<PageRequest>();
                foreach (var key in keys)
                {
                    if (nodes.ContainsKey(key))
                        continue;
                    var virtualLcns = key.Split(',').Select(long.Parse).ToArray();
                    if (virtualLcns.Length == 0)
                        throw new InvalidDataException($"page key '{key}' is empty.");
                    var physicalLcns = virtualLcns.Select(reader.Translate).ToArray();
                    var contiguous = true;
                    for (var index = 1; index < physicalLcns.Length; index++)
                        if (physicalLcns[index] != physicalLcns[index - 1] + 1)
                        {
                            contiguous = false;
                            break;
                        }
                    var request = new PageRequest(key, virtualLcns, physicalLcns,
                        physicalLcns[0] * reader.ClusterSize, physicalLcns.Length * reader.ClusterSize);
                    if (contiguous)
                        requests.Add(request);
                    else
                        direct.Add(request);
                }
                if (requests.Count == 0 && direct.Count == 0)
                    return;
                var byContainer = new Dictionary<long, List<PageRequest>>();
                foreach (var request in requests)
                {
                    if (reader.FindContainer(request.PhysicalLcns[0]) is not { } container)
                    {
                        direct.Add(request);
                        continue;
                    }
                    if (!byContainer.TryGetValue(container.Id, out var list))
                    {
                        list = [];
                        byContainer[container.Id] = list;
                    }
                    list.Add(request);
                }
                foreach (var containerId in byContainer.Keys)
                    containersTouched.TryAdd(containerId, 0);
                if (byContainer.Count > 0)
                {
                    var errors = new ConcurrentQueue<Exception>();
                    Parallel.ForEach(byContainer, new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
                        CancellationToken = cancellationToken,
                    }, group =>
                    {
                        try
                        {
                            using var handle = reader.Volume.OpenReadOnlyHandle();
                            var sorted = group.Value.OrderBy(static request => request.ByteOffset).ToList();
                            var maxPageLength = group.Value.Max(static request => request.ByteLength);
                            var index = 0;
                            while (index < sorted.Count)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var first = sorted[index];
                                var runStart = first.ByteOffset;
                                var runEnd = first.ByteOffset + first.ByteLength;
                                var end = index + 1;
                                while (end < sorted.Count)
                                {
                                    var next = sorted[end];
                                    if (next.ByteOffset > runEnd + maxPageLength)
                                        break;
                                    runEnd = Math.Max(runEnd, next.ByteOffset + next.ByteLength);
                                    end++;
                                }
                                var length = checked((int)(runEnd - runStart));
                                var buffer = ArrayPool<byte>.Shared.Rent(length);
                                try
                                {
                                    var readStart = System.Diagnostics.Stopwatch.GetTimestamp();
                                    RawVolume.ReadAt(handle, runStart, buffer.AsSpan(0, length));
                                    Interlocked.Add(ref counters.ReadTicks,
                                        System.Diagnostics.Stopwatch.GetTimestamp() - readStart);
                                    Interlocked.Add(ref counters.BytesRead, length);
                                    Interlocked.Increment(ref counters.Reads);
                                    fixed (byte* pointer = buffer)
                                    {
                                        for (var item = index; item < end; item++)
                                        {
                                            var request = sorted[item];
                                            var pageOffset = checked((int)(request.ByteOffset - runStart));
                                            var parseStart = System.Diagnostics.Stopwatch.GetTimestamp();
                                            ParseRequestedPage(reader, pointer, pageOffset, request, nodes);
                                            Interlocked.Add(ref counters.ParseTicks,
                                                System.Diagnostics.Stopwatch.GetTimestamp() - parseStart);
                                            Interlocked.Increment(ref counters.PagesLoaded);
                                        }
                                    }
                                }
                                finally
                                {
                                    ArrayPool<byte>.Shared.Return(buffer);
                                }
                                index = end;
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
                if (direct.Count > 0)
                {
                    using var handle = reader.Volume.OpenReadOnlyHandle();
                    foreach (var request in direct)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var buffer = ArrayPool<byte>.Shared.Rent(request.ByteLength);
                        try
                        {
                            var readStart = System.Diagnostics.Stopwatch.GetTimestamp();
                            for (var cluster = 0; cluster < request.PhysicalLcns.Length;)
                            {
                                var runEnd = cluster + 1;
                                while (runEnd < request.PhysicalLcns.Length
                                    && request.PhysicalLcns[runEnd] == request.PhysicalLcns[runEnd - 1] + 1)
                                    runEnd++;
                                var bytes = (runEnd - cluster) * reader.ClusterSize;
                                RawVolume.ReadAt(handle, request.PhysicalLcns[cluster] * reader.ClusterSize,
                                    buffer.AsSpan(cluster * reader.ClusterSize, bytes));
                                cluster = runEnd;
                            }
                            Interlocked.Add(ref counters.ReadTicks,
                                System.Diagnostics.Stopwatch.GetTimestamp() - readStart);
                            Interlocked.Add(ref counters.BytesRead, request.ByteLength);
                            fixed (byte* pointer = buffer)
                            {
                                var parseStart = System.Diagnostics.Stopwatch.GetTimestamp();
                                ParseRequestedPage(reader, pointer, 0, request, nodes);
                                Interlocked.Add(ref counters.ParseTicks,
                                    System.Diagnostics.Stopwatch.GetTimestamp() - parseStart);
                            }
                            Interlocked.Increment(ref counters.PagesLoaded);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
            }
            var rootOid = reader.ResolveDirectory(mountPoint, rootPath);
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
                    LoadMissingNodes(missing);
                    foreach (var key in missing)
                        if (!nodes.ContainsKey(key))
                            throw new InvalidDataException($"page {key} was not found in its ReFS container.");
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
                Diagnostics = $"targeted_scan containers={containersTouched.Count} reads={counters.Reads} "
                    + $"bytes={counters.BytesRead} nodes={nodes.Count} pages={counters.PagesLoaded} "
                    + $"ms={watch.ElapsedMilliseconds} read_ms={counters.ReadTicks * 1000 / frequency:F0} "
                    + $"parse_ms={counters.ParseTicks * 1000 / frequency:F0} index_ms={indexMs:F0}",
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or OverflowException or AggregateException)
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
                throw new InvalidDataException($"page {key} was not loaded for directory OID {oid:x}.");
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

    private static unsafe void ParseRequestedPage(RefsReadOnlyImage reader, byte* pointer, int pageOffset,
        PageRequest request, ConcurrentDictionary<string, ParsedNode> nodes)
    {
        var pageEnd = pageOffset + request.ByteLength;
        if (pointer[pageOffset] != (byte)'M' || pointer[pageOffset + 1] != (byte)'S'
            || pointer[pageOffset + 2] != (byte)'B' || pointer[pageOffset + 3] != (byte)'+')
            throw new InvalidDataException($"page {request.Key} does not start with MSB+.");
        var recorded = new List<long>(4);
        for (var index = 0; index < 4; index++)
        {
            var slot = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<long>(
                ref pointer[pageOffset + 0x20 + index * 8]);
            if (slot is not (0 or -1))
                recorded.Add(slot);
        }
        if (!recorded.SequenceEqual(request.VirtualLcns))
            throw new InvalidDataException($"page {request.Key} self-address does not match its reference.");
        for (var index = 0; index < recorded.Count; index++)
        {
            if (reader.Translate(recorded[index]) != request.PhysicalLcns[index])
                throw new InvalidDataException($"page {request.Key} physical address does not match its container.");
        }
        if (!TryParseNode(reader, pointer, pageOffset, pageEnd, recorded, nodes)
            || !nodes.ContainsKey(request.Key))
            throw new InvalidDataException($"page {request.Key} has an invalid MSB+ node.");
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
