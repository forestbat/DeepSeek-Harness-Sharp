using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace Dsh.NtfsOffline;

public sealed partial class NtfsDirectoryIndex
{
    private sealed class IndexCounters
    {
        public long IndexBlocks;
        public long RecordRuns;
        public long Records;
        public long RecordBytes;
    }

    private readonly record struct IndexEntry(ulong FileReference, string Name);

    private readonly record struct ChildMetadata(ushort Sequence, bool IsDirectory, uint FileAttributes,
        long FileSize, long CreationTime, long LastAccessTime, long LastWriteTime, long ChangeTime, uint SecurityId);

    internal static string LastTargetedError { get; private set; } = string.Empty;

    internal static NtfsDirectoryIndex? TryBuildTargeted(string rootPath, long rootRecord,
        Action<string, IReadOnlyList<DirectoryIndexEntry>>? directoryReady, CancellationToken cancellationToken)
    {
        rootPath = Path.GetFullPath(rootPath);
        var mountPoint = Path.GetPathRoot(rootPath)
            ?? throw new ArgumentException("root path has no volume root", nameof(rootPath));
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new NotSupportedException("the NTFS directory index requires a drive-letter volume root.");
        LastTargetedError = string.Empty;
        try
        {
            using var volume = RawVolume.OpenReadOnly(mountPoint);
            var mft = new NtfsMft(volume);
            if (rootRecord < 0 || rootRecord >= mft.RecordCount)
                return null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var counters = new IndexCounters();
            var directories = new Dictionary<string, List<DirectoryIndexEntry>>(StringComparer.OrdinalIgnoreCase);
            var seenDirectories = new HashSet<long> { rootRecord };
            var frontier = new List<(long Record, string Relative)> { (rootRecord, ".") };
            var entryCount = 0;
            var boot = mft.Boot;
            var bytesPerSector = boot.BytesPerSector;
            var recordSize = boot.RecordSize;
            while (frontier.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = frontier.Where(item => !directories.ContainsKey(item.Relative)).ToList();
                if (current.Count == 0)
                    break;
                var indexEntries = new ConcurrentDictionary<long, List<IndexEntry>>();
                var directoryRecords = current.Select(item => item.Record).Distinct().ToList();
                ForEachRecord(mft, directoryRecords, (record, raw) =>
                {
                    indexEntries[record] = ParseDirectoryIndex(mft, volume, boot, record, raw, counters);
                }, counters, cancellationToken);
                var childRecords = new HashSet<long>();
                foreach (var entries in indexEntries.Values)
                    foreach (var entry in entries)
                    {
                        var childRecord = checked((long)(entry.FileReference & 0x0000FFFFFFFFFFFFUL));
                        if (childRecord > 0 && childRecord < mft.RecordCount)
                            childRecords.Add(childRecord);
                    }
                var metadata = new ConcurrentDictionary<long, ChildMetadata>();
                if (childRecords.Count > 0)
                {
                    ForEachRecord(mft, childRecords.ToList(), (record, raw) =>
                    {
                        if (!NtfsRecord.ContainsFileSignature(raw))
                            return;
                        var parsed = NtfsRecord.Parse(raw, bytesPerSector, checked((int)record));
                        if (!parsed.InUse || parsed.BaseRecord != 0 || parsed.FileName is null)
                            return;
                        var isDirectory = parsed.IsDirectory;
                        metadata[record] = new ChildMetadata(
                            parsed.SequenceNumber,
                            isDirectory,
                            parsed.FileAttributes | (isDirectory ? 0x10u : 0u),
                            isDirectory ? 0 : parsed.FileSize,
                            parsed.CreationTime,
                            parsed.LastAccessTime,
                            parsed.LastWriteTime,
                            parsed.ChangeTime,
                            parsed.SecurityId);
                    }, counters, cancellationToken);
                }
                var next = new List<(long Record, string Relative)>();
                foreach (var (record, relative) in current)
                {
                    if (!indexEntries.TryGetValue(record, out var rawEntries))
                        throw new InvalidDataException($"directory record {record} has no $I30 index.");
                    var entries = new List<DirectoryIndexEntry>(rawEntries.Count);
                    foreach (var raw in rawEntries
                        .Select(entry => (Record: checked((long)(entry.FileReference & 0x0000FFFFFFFFFFFFUL)), entry.Name))
                        .OrderBy(static item => item.Record)
                        .ThenBy(static item => item.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        if (!metadata.TryGetValue(raw.Record, out var child))
                            continue;
                        entries.Add(new DirectoryIndexEntry(
                            raw.Name,
                            child.IsDirectory,
                            child.FileAttributes,
                            child.FileSize,
                            child.CreationTime,
                            child.LastAccessTime,
                            child.LastWriteTime,
                            child.ChangeTime)
                        {
                            FileId = FileIdentity.FromNtfs(
                                (checked((ulong)child.Sequence) << 48) | checked((ulong)raw.Record)),
                            SecurityId = child.SecurityId,
                        });
                        entryCount++;
                        if (!child.IsDirectory)
                            continue;
                        if (!seenDirectories.Add(raw.Record))
                            continue;
                        var childRelative = relative == "." ? raw.Name : relative + "\\" + raw.Name;
                        next.Add((raw.Record, childRelative));
                    }
                    directories[relative] = entries;
                    directoryReady?.Invoke(relative, entries);
                }
                frontier = next;
            }
            watch.Stop();
            return new NtfsDirectoryIndex(directories, checked((ulong)rootRecord), entryCount)
            {
                Diagnostics = $"targeted_scan index_blocks={counters.IndexBlocks} record_runs={counters.RecordRuns} "
                    + $"records={counters.Records} record_bytes={counters.RecordBytes} ms={watch.ElapsedMilliseconds}",
            };
        }
        catch (InvalidDataException error)
        {
            LastTargetedError = $"{error.GetType().Name}: {error.Message}";
            return null;
        }
        catch (NotSupportedException error)
        {
            LastTargetedError = $"{error.GetType().Name}: {error.Message}";
            return null;
        }
        catch (AggregateException error) when (error.InnerExceptions.All(inner =>
            inner is InvalidDataException or NotSupportedException))
        {
            LastTargetedError = $"{error.GetType().Name}: {error.InnerExceptions[0].Message}";
            return null;
        }
    }

    private static void ForEachRecord(NtfsMft mft, IReadOnlyList<long> records,
        Action<long, byte[]> action, IndexCounters counters, CancellationToken cancellationToken)
    {
        var recordSize = mft.Boot.RecordSize;
        var sorted = records
            .Where(record => record >= 0 && record < mft.RecordCount)
            .Distinct()
            .OrderBy(static record => record)
            .ToArray();
        var recordsPerCluster = Math.Max(1, mft.Boot.BytesPerCluster / recordSize);
        var runs = new List<(long Start, int Count, int From, int To)>();
        for (var recordIndex = 0; recordIndex < sorted.Length; recordIndex++)
        {
            var record = sorted[recordIndex];
            if (runs.Count > 0)
            {
                var last = runs[^1];
                var gap = record - (last.Start + last.Count);
                if (gap >= 0 && gap <= recordsPerCluster)
                {
                    runs[^1] = (last.Start, checked((int)(record - last.Start + 1)), last.From, recordIndex + 1);
                    continue;
                }
            }
            runs.Add((record, 1, recordIndex, recordIndex + 1));
        }
        void ProcessRun((long Start, int Count, int From, int To) run)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = ArrayPool<byte>.Shared.Rent(checked(run.Count * recordSize));
            try
            {
                mft.ReadRecordChunk(run.Start, buffer.AsSpan(0, checked(run.Count * recordSize)));
                Interlocked.Increment(ref counters.RecordRuns);
                Interlocked.Add(ref counters.RecordBytes, checked(run.Count * recordSize));
                var single = new byte[recordSize];
                for (var index = run.From; index < run.To; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var record = sorted[index];
                    Buffer.BlockCopy(buffer, checked((int)(record - run.Start) * recordSize), single, 0, recordSize);
                    action(record, single);
                    Interlocked.Increment(ref counters.Records);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        if (mft.SupportsConcurrentRead && runs.Count > 1)
        {
            var errors = new ConcurrentQueue<Exception>();
            Parallel.ForEach(runs, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
                CancellationToken = cancellationToken,
            }, run =>
            {
                try
                {
                    ProcessRun(run);
                }
                catch (Exception error)
                {
                    errors.Enqueue(error);
                }
            });
            if (!errors.IsEmpty)
                throw new AggregateException(errors);
        }
        else
        {
            foreach (var run in runs)
                ProcessRun(run);
        }
    }

    private static List<IndexEntry> ParseDirectoryIndex(NtfsMft mft, RawVolume volume, NtfsBootSector boot,
        long recordIndex, byte[] physical, IndexCounters counters)
    {
        var logical = physical.AsSpan(0, boot.RecordSize);
        NtfsFixup.Remove(logical, boot.BytesPerSector);
        var baseLogical = logical.ToArray();
        var attributes = ReadDirectoryAttributes(mft, volume, boot, recordIndex, baseLogical);
        var rootSource = attributes.Find(static source => source.Attribute.Type == NtfsAttribute.IndexRootType
            && !source.Attribute.NonResident && string.Equals(source.Attribute.Name, "$I30", StringComparison.Ordinal));
        if (rootSource.Attribute is null)
            throw new NotSupportedException($"directory record {recordIndex} has no resident $INDEX_ROOT $I30.");
        var root = rootSource.Attribute;
        var rootValue = rootSource.Record.AsSpan(root.ValueOffset, root.ValueLength);
        if (rootValue.Length < 0x20)
            throw new InvalidDataException($"directory record {recordIndex} has a short $INDEX_ROOT.");
        var blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(rootValue[0x08..]);
        if (blockSize <= 0)
            throw new InvalidDataException($"directory record {recordIndex} has an invalid index block size.");
        var entries = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
        ParseIndexEntries(rootValue, 0x10, entries);
        var allocationSources = attributes.Where(static source => source.Attribute.Type == NtfsAttribute.IndexAllocationType
            && source.Attribute.NonResident && string.Equals(source.Attribute.Name, "$I30", StringComparison.Ordinal))
            .OrderBy(static source => source.Attribute.LowestVcn).ToList();
        if (allocationSources.Count > 0)
        {
            var allocation = allocationSources[0].Attribute;
            if (allocation.LowestVcn != 0)
                throw new NotSupportedException($"directory record {recordIndex} has a split $INDEX_ALLOCATION.");
            var allocationRuns = new List<NtfsDataRun>();
            foreach (var source in allocationSources)
                allocationRuns.AddRange(source.Attribute.Runs);
            var bitmapSources = attributes.Where(static source => source.Attribute.Type == NtfsAttribute.BitmapType
                && string.Equals(source.Attribute.Name, "$I30", StringComparison.Ordinal)).ToList();
            if (bitmapSources.Count == 0)
                throw new NotSupportedException($"directory record {recordIndex} has no $I30 bitmap.");
            byte[] bitmap;
            var bitmapSource = bitmapSources[0];
            if (bitmapSource.Attribute.NonResident)
            {
                var bitmapAttribute = bitmapSources
                    .OrderBy(static source => source.Attribute.LowestVcn)
                    .First().Attribute;
                if (bitmapAttribute.DataSize <= 0 || bitmapAttribute.DataSize > Array.MaxLength)
                    throw new InvalidDataException($"directory record {recordIndex} has an invalid $I30 bitmap size.");
                bitmap = new byte[checked((int)bitmapAttribute.DataSize)];
                var bitmapRuns = new List<NtfsDataRun>();
                foreach (var source in bitmapSources)
                    bitmapRuns.AddRange(source.Attribute.Runs);
                new NtfsRunStream(volume, boot, bitmapRuns).Read(0, bitmap);
            }
            else
            {
                var bitmapAttribute = bitmapSource.Attribute;
                bitmap = bitmapSource.Record.AsSpan(bitmapAttribute.ValueOffset, bitmapAttribute.ValueLength).ToArray();
            }
            var stream = new NtfsRunStream(volume, boot, allocationRuns);
            var blockCount = Math.Min(checked((long)bitmap.Length * 8),
                (allocation.DataSize + blockSize - 1) / blockSize);
            for (long blockIndex = 0; blockIndex < blockCount; blockIndex++)
            {
                if ((bitmap[blockIndex >> 3] & (1 << (int)(blockIndex & 7))) == 0)
                    continue;
                var offset = blockIndex * blockSize;
                if (offset + blockSize > allocation.DataSize)
                    break;
                var block = ArrayPool<byte>.Shared.Rent(blockSize);
                try
                {
                    stream.Read(offset, block.AsSpan(0, blockSize));
                    var span = block.AsSpan(0, blockSize);
                    NtfsFixup.RemoveIndex(span, boot.BytesPerSector);
                    if (!span[..4].SequenceEqual("INDX"u8))
                        throw new InvalidDataException($"directory record {recordIndex} has an invalid INDX block at {blockIndex}.");
                    ParseIndexEntries(span, 0x18, entries);
                    Interlocked.Increment(ref counters.IndexBlocks);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(block);
                }
            }
        }
        return entries.Values.ToList();
    }

    private static List<(NtfsAttribute Attribute, byte[] Record)> ReadDirectoryAttributes(NtfsMft mft,
        RawVolume volume, NtfsBootSector boot, long recordIndex, byte[] logical)
    {
        var attributes = NtfsAttribute.Parse(logical, checked((int)recordIndex));
        var result = new List<(NtfsAttribute Attribute, byte[] Record)>();
        foreach (var attribute in attributes)
            result.Add((attribute, logical));
        var listAttribute = attributes.Find(static attribute => attribute.Type == 0x20 && attribute.Name.Length == 0);
        if (listAttribute is null)
            return result;
        byte[] listData;
        if (listAttribute.NonResident)
        {
            if (listAttribute.DataSize <= 0 || listAttribute.DataSize > Array.MaxLength)
                throw new InvalidDataException($"directory record {recordIndex} has an invalid attribute list size.");
            listData = new byte[checked((int)listAttribute.DataSize)];
            new NtfsRunStream(volume, boot, listAttribute.Runs).Read(0, listData);
        }
        else
            listData = logical.AsSpan(listAttribute.ValueOffset, listAttribute.ValueLength).ToArray();
        var extensionRecords = new HashSet<long>();
        var offset = 0;
        while (offset + 0x1A <= listData.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(listData.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(listData.AsSpan(offset + 4));
            if (length < 0x1A || offset + length > listData.Length)
                throw new InvalidDataException($"directory record {recordIndex} has an invalid attribute list entry.");
            if (type is NtfsAttribute.IndexRootType or NtfsAttribute.IndexAllocationType or NtfsAttribute.BitmapType)
            {
                var fileReference = BinaryPrimitives.ReadUInt64LittleEndian(listData.AsSpan(offset + 0x10));
                var extensionRecord = checked((long)(fileReference & 0x0000FFFFFFFFFFFFUL));
                if (extensionRecord != recordIndex && extensionRecord >= 0 && extensionRecord < mft.RecordCount)
                    extensionRecords.Add(extensionRecord);
            }
            offset += length;
        }
        foreach (var extensionRecord in extensionRecords)
        {
            var extension = mft.ReadPhysicalRecord(extensionRecord);
            NtfsFixup.Remove(extension, boot.BytesPerSector);
            foreach (var attribute in NtfsAttribute.Parse(extension, checked((int)extensionRecord)))
            {
                if (attribute.Type is not (NtfsAttribute.IndexRootType or NtfsAttribute.IndexAllocationType
                    or NtfsAttribute.BitmapType)
                    || !string.Equals(attribute.Name, "$I30", StringComparison.Ordinal))
                    continue;
                result.Add((attribute, extension));
            }
        }
        return result;
    }

    private static void ParseIndexEntries(ReadOnlySpan<byte> buffer, int headerStart,
        Dictionary<string, IndexEntry> entries)
    {
        if (headerStart < 0 || headerStart + 0x10 > buffer.Length)
            throw new InvalidDataException("NTFS index header is out of bounds.");
        var firstEntry = BinaryPrimitives.ReadUInt32LittleEndian(buffer[headerStart..]);
        var firstFree = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(headerStart + 4)..]);
        if (firstEntry < 0x10 || firstFree < firstEntry || headerStart + (long)firstFree > buffer.Length)
            throw new InvalidDataException("NTFS index header bounds are invalid.");
        var offset = headerStart + checked((int)firstEntry);
        var end = headerStart + checked((int)firstFree);
        while (offset + 0x10 <= end)
        {
            var fileReference = BinaryPrimitives.ReadUInt64LittleEndian(buffer[offset..]);
            var length = BinaryPrimitives.ReadUInt16LittleEndian(buffer[(offset + 0x08)..]);
            var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer[(offset + 0x0A)..]);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(buffer[(offset + 0x0C)..]);
            if (length < 0x10 || offset + length > end)
                throw new InvalidDataException("NTFS index entry length is invalid.");
            if ((flags & 0x02) != 0)
                break;
            if (keyLength >= 0x42 && 0x10 + keyLength <= length)
            {
                var key = buffer.Slice(offset + 0x10, keyLength);
                var nameLength = key[0x40];
                var nameSpace = key[0x41];
                if (nameSpace != 2 && 0x42 + nameLength * 2 <= keyLength)
                {
                    var name = Encoding.Unicode.GetString(key.Slice(0x42, nameLength * 2));
                    if (name.Length > 0 && fileReference != 0)
                        entries.TryAdd(name, new IndexEntry(fileReference, name));
                }
            }
            offset += length;
        }
    }
}
