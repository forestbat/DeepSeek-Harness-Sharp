using System.Buffers.Binary;

namespace Dsh.NtfsOffline;

internal readonly record struct NtfsRecordPatch(long Record, uint? SecurityId, byte[]? InlineSecurityDescriptor, long? LastUsn = null);

/// <summary>Reads and rewrites records of the $MFT stream through the volume boot sector and runlist.</summary>
internal sealed class NtfsMft
{
    private const int BootSectorBytes = 512;
    private const int DataAttributeType = 0x80;
    private const uint EndAttributeType = 0xFFFFFFFF;
    private const int MftRecordIndex = 0;
    internal const int ChunkRecords = 1024;

    private readonly RawVolume _volume;
    private readonly NtfsBootSector _boot;
    private readonly IReadOnlyList<NtfsDataRun> _runs;
    private readonly List<(long StartCluster, long EndCluster, long StreamStartCluster)> _mapping = [];

    public long RecordCount { get; }
    public long DataSize { get; }
    public NtfsBootSector Boot => _boot;
    internal bool SupportsConcurrentRead => _volume.SupportsConcurrentRead;

    public NtfsMft(RawVolume volume)
    {
        _volume = volume;
        var bootSector = new byte[BootSectorBytes];
        volume.Read(0, bootSector);
        if (VolumeHeader.Detect(bootSector) == VolumeFileSystem.Refs)
        {
            var refs = VolumeHeader.ParseRefs(bootSector);
            throw new NotSupportedException(
                $"ReFS volume format {refs.MajorVersion}.{refs.MinorVersion} is not supported for NTFS MFT security_id rewriting; "
                + "use refs-apply for ReFS 3.14 CRC64 volumes.");
        }
        _boot = NtfsBootSector.Parse(bootSector);

        var recordZero = new byte[_boot.RecordSize];
        volume.Read(_boot.MftCluster * _boot.BytesPerCluster, recordZero);
        NtfsFixup.Remove(recordZero, _boot.BytesPerSector);
        var (baseRuns, dataSize) = ReadMftData(recordZero);
        DataSize = dataSize;
        RecordCount = DataSize / _boot.RecordSize;
        _runs = ExpandMftData(recordZero, baseRuns);
        long streamCluster = 0;
        foreach (var run in _runs)
        {
            _mapping.Add((streamCluster, streamCluster + run.ClusterCount, run.StartCluster));
            streamCluster += run.ClusterCount;
        }
    }

    public byte[] ReadPhysicalRecord(long index)
    {
        var buffer = new byte[_boot.RecordSize];
        _volume.Read(RecordDiskOffset(index), buffer);
        return buffer;
    }

    internal void ReadRecordChunk(long firstRecord, Span<byte> buffer)
    {
        var recordSize = _boot.RecordSize;
        if (firstRecord < 0 || buffer.Length % recordSize != 0
            || checked(firstRecord * recordSize + buffer.Length) > DataSize)
            throw new ArgumentOutOfRangeException(nameof(firstRecord));
        ReadStream(firstRecord * recordSize, buffer);
    }

    public NtfsRecord? ReadRecord(long index)
    {
        var physical = ReadPhysicalRecord(index);
        if (!NtfsRecord.ContainsFileSignature(physical))
            return null;
        return NtfsRecord.Parse(physical, _boot.BytesPerSector, checked((int)index));
    }

    public void WriteRecord(long index, ReadOnlySpan<byte> physicalRecord)
    {
        if (physicalRecord.Length != _boot.RecordSize)
            throw new ArgumentException("physical record length does not match the MFT record size.", nameof(physicalRecord));
        WriteStream(index * _boot.RecordSize, physicalRecord);
    }

    public void PatchRecords(IEnumerable<(long Record, uint SecurityId)> updates, long? changeTime = null)
        => PatchRecords(updates.Select(static update => new NtfsRecordPatch(update.Record, update.SecurityId, null)).ToList(), changeTime);

    public void PatchRecords(IReadOnlyList<NtfsRecordPatch> updates, long? changeTime = null)
    {
        var ordered = updates.OrderBy(static update => update.Record).ToList();
        var groupStart = 0;
        while (groupStart < ordered.Count)
        {
            var first = ordered[groupStart].Record;
            var count = 1;
            while (groupStart + count < ordered.Count && count < ChunkRecords
                && ordered[groupStart + count].Record == first + count)
                count++;
            var bytes = new byte[count * _boot.RecordSize];
            var streamOffset = first * _boot.RecordSize;
            ReadStream(streamOffset, bytes);
            for (var index = 0; index < count; index++)
            {
                var patch = ordered[groupStart + index];
                var physicalRecord = bytes.AsSpan(index * _boot.RecordSize, _boot.RecordSize);
                if (patch.InlineSecurityDescriptor is not null)
                    NtfsRecord.PatchInlineSecurityDescriptor(physicalRecord, _boot.BytesPerSector,
                        patch.InlineSecurityDescriptor, changeTime, patch.LastUsn);
                else if (patch.SecurityId is { } securityId)
                    NtfsRecord.PatchSecurityId(physicalRecord, _boot.BytesPerSector,
                        securityId, changeTime, patch.LastUsn);
                else
                    throw new ArgumentException($"record {patch.Record} has no security patch.");
            }
            WriteStream(streamOffset, bytes);
            groupStart += count;
        }
    }

    private void ReadStream(long streamOffset, Span<byte> buffer)
    {
        var remaining = buffer;
        while (!remaining.IsEmpty)
        {
            var (diskOffset, available) = MapStream(streamOffset);
            var length = (int)Math.Min(remaining.Length, available);
            _volume.Read(diskOffset, remaining[..length]);
            remaining = remaining[length..];
            streamOffset += length;
        }
    }

    private void WriteStream(long streamOffset, ReadOnlySpan<byte> buffer)
    {
        var remaining = buffer;
        while (!remaining.IsEmpty)
        {
            var (diskOffset, available) = MapStream(streamOffset);
            var length = (int)Math.Min(remaining.Length, available);
            _volume.Write(diskOffset, remaining[..length]);
            remaining = remaining[length..];
            streamOffset += length;
        }
    }

    private (long DiskOffset, long Available) MapStream(long streamOffset)
    {
        var streamCluster = streamOffset / _boot.BytesPerCluster;
        var offsetInCluster = streamOffset % _boot.BytesPerCluster;
        foreach (var (start, end, diskStart) in _mapping)
        {
            if (streamCluster < start || streamCluster >= end)
                continue;
            var diskCluster = diskStart + (streamCluster - start);
            var available = (end - streamCluster) * _boot.BytesPerCluster - offsetInCluster;
            return (diskCluster * _boot.BytesPerCluster + offsetInCluster, available);
        }
        throw new InvalidDataException($"MFT stream offset {streamOffset} is outside the $MFT data runs.");
    }

    public long RecordDiskOffset(long index)
    {
        if (index < 0 || index >= RecordCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        var streamCluster = index * _boot.RecordSize / _boot.BytesPerCluster;
        var offsetInCluster = index * _boot.RecordSize % _boot.BytesPerCluster;
        foreach (var (start, end, diskStart) in _mapping)
        {
            if (streamCluster < start || streamCluster >= end)
                continue;
            var diskCluster = diskStart + (streamCluster - start);
            return diskCluster * _boot.BytesPerCluster + offsetInCluster;
        }
        throw new InvalidDataException($"The MFT record {index} is outside the $MFT data runs.");
    }

    private (IReadOnlyList<NtfsDataRun> Runs, long DataSize) ReadMftData(byte[] logicalRecord)
    {
        var firstAttribute = (int)BinaryPrimitives.ReadUInt16LittleEndian(logicalRecord.AsSpan(0x14));
        var usedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord.AsSpan(0x18));
        var offset = firstAttribute;
        while (offset + 8 <= usedSize)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord.AsSpan(offset));
            if (type == EndAttributeType)
                break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord.AsSpan(offset + 4));
            if (length < 16 || offset + length > usedSize)
                throw new InvalidDataException("The $MFT $DATA attribute length is invalid.");
            var nonResident = logicalRecord[offset + 8] != 0;
            var nameLength = logicalRecord[offset + 9];
            if (type == DataAttributeType && nonResident && nameLength == 0)
            {
                var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(logicalRecord.AsSpan(offset + 0x20));
                var dataSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(logicalRecord.AsSpan(offset + 0x30));
                if (runOffset >= length)
                    throw new InvalidDataException("The $MFT runlist offset is invalid.");
                var runs = NtfsRunList.Decode(logicalRecord.AsSpan(offset + runOffset, length - runOffset));
                return (runs, dataSize);
            }
            offset += length;
        }
        throw new InvalidDataException("The $MFT data attribute was not found in record zero.");
    }

    private IReadOnlyList<NtfsDataRun> ExpandMftData(byte[] recordZero, IReadOnlyList<NtfsDataRun> baseRuns)
    {
        var attributeList = NtfsAttribute.Parse(recordZero).FirstOrDefault(static attribute =>
            attribute.Type == 0x20 && attribute.Name.Length == 0);
        if (attributeList is null)
            return baseRuns;
        byte[] listData;
        if (attributeList.NonResident)
        {
            if (attributeList.DataSize < 0 || attributeList.DataSize > Array.MaxLength)
                throw new InvalidDataException("The $MFT $ATTRIBUTE_LIST is too large.");
            listData = new byte[attributeList.DataSize];
            new NtfsRunStream(_volume, _boot, attributeList.Runs).Read(0, listData);
        }
        else
            listData = recordZero.AsSpan(attributeList.ValueOffset, attributeList.ValueLength).ToArray();
        var runs = new List<NtfsDataRun>(baseRuns);
        var offset = 0;
        while (offset + 0x1A <= listData.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(listData.AsSpan(offset));
            var length = BinaryPrimitives.ReadUInt16LittleEndian(listData.AsSpan(offset + 4));
            if (length < 0x1A || offset + length > listData.Length)
                break;
            var nameLength = listData[offset + 6];
            var lowestVcn = BinaryPrimitives.ReadUInt64LittleEndian(listData.AsSpan(offset + 8));
            var fileReference = BinaryPrimitives.ReadUInt64LittleEndian(listData.AsSpan(offset + 0x10));
            var recordIndex = checked((long)(fileReference & 0x0000FFFFFFFFFFFFUL));
            if (type == 0x80 && nameLength == 0 && lowestVcn > 0 && recordIndex != 0 && recordIndex < RecordCount)
            {
                var extension = new byte[_boot.RecordSize];
                var (diskOffset, _) = MapWithRuns(runs, recordIndex * _boot.RecordSize);
                _volume.Read(diskOffset, extension);
                NtfsFixup.Remove(extension, _boot.BytesPerSector);
                var data = NtfsAttribute.Parse(extension).FirstOrDefault(attribute =>
                    attribute.Type == 0x80 && attribute.Name.Length == 0 && attribute.NonResident
                    && attribute.LowestVcn == checked((long)lowestVcn));
                if (data is not null)
                    runs.AddRange(data.Runs);
            }
            offset += length;
        }
        return runs;
    }

    private (long DiskOffset, long Available) MapWithRuns(IReadOnlyList<NtfsDataRun> runs, long streamOffset)
    {
        var streamCluster = streamOffset / _boot.BytesPerCluster;
        var offsetInCluster = streamOffset % _boot.BytesPerCluster;
        long start = 0;
        foreach (var run in runs)
        {
            var end = start + run.ClusterCount;
            if (streamCluster >= start && streamCluster < end)
            {
                var diskCluster = run.StartCluster + (streamCluster - start);
                return (diskCluster * _boot.BytesPerCluster + offsetInCluster,
                    (end - streamCluster) * _boot.BytesPerCluster - offsetInCluster);
            }
            start = end;
        }
        throw new InvalidDataException($"MFT stream offset {streamOffset} is outside the $MFT data runs.");
    }
}
