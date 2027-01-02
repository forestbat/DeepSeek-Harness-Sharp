using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

internal readonly record struct UsnTarget(long Record, ushort SequenceNumber, ulong ParentReference,
    uint FileAttributes, string FileName);

/// <summary>Appends USN_REASON_SECURITY_CHANGE records to $UsnJrnl:$J and grows its sparse allocation when needed.</summary>
internal static class NtfsUsn
{
    private const uint SecurityChangeReason = 0x00000800;
    private const uint CloseReason = 0x80000000;
    private const int PageSize = 4096;
    private const int RecordHeaderSize = 60;
    private const int BitmapRecordIndex = 6;
    private const int JournalMetadataBytes = 32;

    public static Dictionary<long, long> Append(RawVolume volume, NtfsMft mft, long usnRecordIndex,
        IReadOnlyList<UsnTarget> targets, long timestamp)
    {
        if (targets.Count == 0)
            return [];
        var boot = mft.Boot;
        var logical = mft.ReadPhysicalRecord(usnRecordIndex);
        NtfsFixup.Remove(logical, boot.BytesPerSector);
        var attributes = NtfsAttribute.Parse(logical);
        var journalAttribute = attributes.Find(candidate => candidate.Type == NtfsAttribute.DataType
            && candidate.NonResident && candidate.Name == "$J")
            ?? throw new InvalidDataException("$UsnJrnl has no non-resident $J stream.");
        var maxAttribute = attributes.Find(candidate => candidate.Type == NtfsAttribute.DataType
            && !candidate.NonResident && candidate.Name == "$Max")
            ?? throw new InvalidDataException("$UsnJrnl has no resident $Max stream.");
        if (maxAttribute.ValueLength < JournalMetadataBytes)
            throw new InvalidDataException("$UsnJrnl:$Max is shorter than 32 bytes.");
        var maxValue = logical.AsSpan(maxAttribute.ValueOffset, JournalMetadataBytes).ToArray();
        var maximumSize = BinaryPrimitives.ReadInt64LittleEndian(maxValue);
        var allocationDelta = BinaryPrimitives.ReadInt64LittleEndian(maxValue.AsSpan(8));

        var oldDataSize = journalAttribute.DataSize;
        var lengths = new int[targets.Count];
        for (var index = 0; index < targets.Count; index++)
        {
            var nameBytes = Encoding.Unicode.GetByteCount(targets[index].FileName);
            if (nameBytes > ushort.MaxValue)
                throw new InvalidDataException($"file name of record {targets[index].Record} is too long for a USN record.");
            lengths[index] = Align8(RecordHeaderSize + nameBytes);
        }
        var entries = new List<(int TargetIndex, long Usn, bool Close)>(targets.Count * 2);
        var lastOffsets = new long[targets.Count];
        var cursor = oldDataSize;
        for (var index = 0; index < targets.Count; index++)
        {
            for (var close = 0; close < 2; close++)
            {
                if (cursor % PageSize + lengths[index] > PageSize)
                    cursor = (cursor + PageSize - 1) / PageSize * PageSize;
                entries.Add((index, cursor, close == 1));
                if (close == 1)
                    lastOffsets[index] = cursor;
                cursor += lengths[index];
            }
        }
        var newDataSize = cursor;
        var addedBytes = checked((int)(newDataSize - oldDataSize));
        if (addedBytes < 0 || addedBytes > Array.MaxLength)
            throw new NotSupportedException("the appended USN journal data is too large for one in-memory patch.");
        var data = new byte[addedBytes];
        foreach (var entry in entries)
        {
            var relative = checked((int)(entry.Usn - oldDataSize));
            WriteRecord(data.AsSpan(relative, lengths[entry.TargetIndex]), targets[entry.TargetIndex],
                entry.Usn, timestamp, entry.Close ? SecurityChangeReason | CloseReason : SecurityChangeReason);
        }

        var allocatedSize = journalAttribute.Runs.Sum(static run => run.ClusterCount) * boot.BytesPerCluster;
        var physicalClusters = journalAttribute.Runs.Where(static run => !run.Sparse).Sum(static run => run.ClusterCount);
        var runs = new List<NtfsDataRun>(journalAttribute.Runs);
        var targetAllocated = allocatedSize;
        var additionalClusters = 0L;
        if (newDataSize > allocatedSize)
        {
            var allocationUnit = allocationDelta > 0 && allocationDelta % boot.BytesPerCluster == 0
                ? allocationDelta
                : boot.BytesPerCluster;
            targetAllocated = (newDataSize + allocationUnit - 1) / allocationUnit * allocationUnit;
            if (targetAllocated < allocatedSize)
                targetAllocated = allocatedSize;
            additionalClusters = (targetAllocated - allocatedSize) / boot.BytesPerCluster;
            if (allocatedSize + additionalClusters * boot.BytesPerCluster != targetAllocated)
                throw new InvalidDataException("the computed $J allocation is not cluster aligned.");
            runs.AddRange(AllocateClusters(volume, mft, boot, additionalClusters));
        }
        var totalAllocatedSize = (physicalClusters + additionalClusters) * boot.BytesPerCluster;
        var stream = new NtfsRunStream(volume, boot, runs);
        stream.Write(oldDataSize, data);

        var updateMaximum = targetAllocated > maximumSize;
        if (updateMaximum)
            BinaryPrimitives.WriteInt64LittleEndian(maxValue, targetAllocated);
        var physical = mft.ReadPhysicalRecord(usnRecordIndex);
        NtfsRecord.PatchNonResidentStream(physical, boot.BytesPerSector, NtfsAttribute.DataType, "$J",
            targetAllocated, newDataSize, newDataSize, totalAllocatedSize, runs);
        if (updateMaximum)
            NtfsRecord.PatchResidentValue(physical, boot.BytesPerSector, NtfsAttribute.DataType, "$Max", maxValue);
        mft.WriteRecord(usnRecordIndex, physical);

        var result = new Dictionary<long, long>(targets.Count);
        for (var index = 0; index < targets.Count; index++)
            result[targets[index].Record] = lastOffsets[index];
        return result;
    }

    private static void WriteRecord(Span<byte> buffer, UsnTarget target, long usn, long timestamp, uint reason)
    {
        var nameBytes = Encoding.Unicode.GetBytes(target.FileName);
        var fileReference = ((ulong)target.SequenceNumber << 48) | (ulong)target.Record;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0..], (uint)buffer.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[4..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[6..], 0);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[8..], fileReference);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[0x10..], target.ParentReference);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[0x18..], usn);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[0x20..], timestamp);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0x28..], reason);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0x2C..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0x30..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[0x34..], target.FileAttributes);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[0x38..], (ushort)nameBytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[0x3A..], RecordHeaderSize);
        nameBytes.CopyTo(buffer[RecordHeaderSize..]);
    }

    private static List<NtfsDataRun> AllocateClusters(RawVolume volume, NtfsMft mft, NtfsBootSector boot, long clusterCount)
    {
        var physical = mft.ReadPhysicalRecord(BitmapRecordIndex);
        NtfsFixup.Remove(physical, boot.BytesPerSector);
        var bitmapAttribute = NtfsAttribute.Parse(physical).Find(candidate => candidate.Type == NtfsAttribute.DataType
            && candidate.Name.Length == 0 && candidate.NonResident)
            ?? throw new InvalidDataException("$Bitmap has no non-resident $DATA stream.");
        if (bitmapAttribute.DataSize > Array.MaxLength)
            throw new NotSupportedException("$Bitmap is too large for one in-memory allocation.");
        var bitmap = new byte[checked((int)bitmapAttribute.DataSize)];
        var bitmapStream = new NtfsRunStream(volume, boot, bitmapAttribute.Runs);
        bitmapStream.Read(0, bitmap);
        var totalClusters = boot.TotalSectors / (boot.BytesPerCluster / boot.BytesPerSector);
        if (totalClusters <= 0)
            totalClusters = (long)bitmap.Length * 8;
        var allocations = new List<NtfsDataRun>();
        var remaining = clusterCount;
        long cursor = 0;
        while (remaining > 0)
        {
            long start = -1;
            while (cursor < totalClusters)
            {
                var byteIndex = (int)(cursor / 8);
                if (byteIndex >= bitmap.Length)
                    break;
                if ((bitmap[byteIndex] & (1 << (int)(cursor % 8))) == 0)
                {
                    start = cursor;
                    break;
                }
                cursor++;
            }
            if (start < 0)
                throw new InvalidDataException("there are not enough free clusters to grow $UsnJrnl:$J.");
            long count = 0;
            while (count < remaining && start + count < totalClusters)
            {
                var cluster = start + count;
                var byteIndex = (int)(cluster / 8);
                if (byteIndex >= bitmap.Length)
                    break;
                if ((bitmap[byteIndex] & (1 << (int)(cluster % 8))) != 0)
                    break;
                count++;
            }
            if (count == 0)
                throw new InvalidDataException("could not allocate a contiguous free cluster run for $UsnJrnl:$J.");
            for (long index = 0; index < count; index++)
            {
                var cluster = start + index;
                bitmap[(int)(cluster / 8)] |= (byte)(1 << (int)(cluster % 8));
            }
            allocations.Add(new NtfsDataRun(start, count));
            remaining -= count;
            cursor = start + count;
        }
        bitmapStream.Write(0, bitmap);
        return allocations;
    }

    private static int Align8(int value) => (value + 7) & ~7;
}
