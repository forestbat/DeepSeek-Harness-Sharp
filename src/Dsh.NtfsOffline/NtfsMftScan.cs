using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Read-only snapshot of the primary NTFS MFT records shared by offline ACL tools and directory indexes.</summary>
internal sealed class NtfsMftScan(int recordCount)
{
    private const int FlagsOffset = 0x16;
    private const int UsedSizeOffset = 0x18;
    private const int BaseRecordOffset = 0x20;
    private const int SequenceNumberOffset = 0x10;
    private const int StandardInformationFileAttributesOffset = 0x20;
    private const int StandardInformationSecurityIdOffset = 0x34;
    private const int StandardInformationCreationTimeOffset = 0x00;
    private const int StandardInformationLastWriteTimeOffset = 0x08;
    private const int StandardInformationChangeTimeOffset = 0x10;
    private const int StandardInformationLastAccessTimeOffset = 0x18;
    private const int FileNameParentOffset = 0x00;
    private const int FileNameLengthOffset = 0x40;
    private const int FileNameNamespaceOffset = 0x41;
    private const int FileNameTextOffset = 0x42;
    private const uint StandardInformationType = 0x10;
    private const uint FileNameType = 0x30;
    private const uint SecurityDescriptorType = 0x50;
    private const uint DataType = 0x80;
    private const uint EndType = 0xFFFFFFFF;
    private const int InUseFlag = 0x1;
    private const int DirectoryFlag = 0x2;
    private const int DosNamespace = 2;

    public int RecordCount { get; } = recordCount;
    public bool[] InUse { get; } = new bool[recordCount];
    public uint[] SecurityIds { get; } = new uint[recordCount];
    public bool[] HasStandardInformation { get; } = new bool[recordCount];
    public bool[] InlineSecurityDescriptor { get; } = new bool[recordCount];
    public byte[]?[] InlineSecurityDescriptors { get; } = new byte[]?[recordCount];
    public bool[] IsDirectory { get; } = new bool[recordCount];
    public ushort[] SequenceNumbers { get; } = new ushort[recordCount];
    public ulong[] FileNameParentReferences { get; } = new ulong[recordCount];
    public uint[] FileAttributes { get; } = new uint[recordCount];
    public string?[] FileNames { get; } = new string?[recordCount];
    public ulong[] FileNameParents { get; } = new ulong[recordCount];
    public long[] FileSizes { get; } = new long[recordCount];
    public long[] CreationTimes { get; } = new long[recordCount];
    public long[] LastAccessTimes { get; } = new long[recordCount];
    public long[] LastWriteTimes { get; } = new long[recordCount];
    public long[] ChangeTimes { get; } = new long[recordCount];
    public Dictionary<ulong, List<long>> Children { get; } = [];

    public static NtfsMftScan Scan(NtfsMft mft, CancellationToken cancellationToken = default, bool? concurrent = null)
    {
        var count = checked((int)mft.RecordCount);
        var scan = new NtfsMftScan(count);
        var recordSize = mft.Boot.RecordSize;
        var chunkRecords = Math.Max(1, Math.Min(NtfsMft.ChunkRecords, count));
        var chunkCount = checked((count + chunkRecords - 1) / chunkRecords);
        if ((concurrent ?? mft.SupportsConcurrentRead) && chunkCount > 1)
        {
            Parallel.For(0, chunkCount, new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Environment.ProcessorCount,
            }, chunkIndex => ScanChunk(scan, mft, chunkIndex, chunkRecords, recordSize, cancellationToken));
        }
        else
        {
            for (var chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
                ScanChunk(scan, mft, chunkIndex, chunkRecords, recordSize, cancellationToken);
        }
        foreach (var children in scan.Children.Values)
            children.Sort();
        return scan;
    }

    private static void ScanChunk(NtfsMftScan scan, NtfsMft mft, int chunkIndex, int chunkRecords,
        int recordSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = chunkIndex * chunkRecords;
        var recordsInChunk = Math.Min(chunkRecords, scan.RecordCount - start);
        var byteLength = checked(recordsInChunk * recordSize);
        var buffer = ArrayPool<byte>.Shared.Rent(byteLength);
        var parents = new List<ulong>(4);
        var links = new List<(ulong Parent, long Index)>(recordsInChunk);
        try
        {
            mft.ReadRecordChunk(start, buffer.AsSpan(0, byteLength));
            var bytesPerSector = mft.Boot.BytesPerSector;
            for (var offset = 0; offset < recordsInChunk; offset++)
            {
                var physical = buffer.AsSpan(offset * recordSize, recordSize);
                if (!ContainsFileSignature(physical))
                    continue;
                parents.Clear();
                if (!TryParse(physical, bytesPerSector, start + offset, parents, out var record))
                    continue;
                var index = start + offset;
                scan.InUse[index] = true;
                scan.SecurityIds[index] = record.SecurityId;
                scan.HasStandardInformation[index] = record.HasStandardInformation;
                scan.InlineSecurityDescriptor[index] = record.HasInlineSecurityDescriptor;
                scan.InlineSecurityDescriptors[index] = record.InlineSecurityDescriptor;
                scan.SequenceNumbers[index] = record.SequenceNumber;
                scan.FileNameParentReferences[index] = record.FileNameParentReference;
                scan.FileAttributes[index] = record.FileAttributes | (record.IsDirectory ? 0x10u : 0u);
                scan.IsDirectory[index] = record.IsDirectory;
                scan.FileNames[index] = record.FileName;
                scan.FileNameParents[index] = record.FileNameParentRecord;
                scan.FileSizes[index] = record.IsDirectory ? 0 : record.FileSize;
                scan.CreationTimes[index] = record.CreationTime;
                scan.LastAccessTimes[index] = record.LastAccessTime;
                scan.LastWriteTimes[index] = record.LastWriteTime;
                scan.ChangeTimes[index] = record.ChangeTime;
                foreach (var parent in parents)
                {
                    if (parent != 0)
                        links.Add((parent, index));
                }
            }
            lock (scan.Children)
            {
                foreach (var (parent, index) in links)
                {
                    if (!scan.Children.TryGetValue(parent, out var list))
                    {
                        list = [];
                        scan.Children[parent] = list;
                    }
                    list.Add(index);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool ContainsFileSignature(ReadOnlySpan<byte> record)
        => record.Length >= 4 && record[0] == (byte)'F' && record[1] == (byte)'I'
            && record[2] == (byte)'L' && record[3] == (byte)'E';

    private static bool TryParse(Span<byte> record, int bytesPerSector, int recordIndex, List<ulong> parents,
        out ParsedRecord parsed)
    {
        parsed = default;
        NtfsFixup.Remove(record, bytesPerSector);
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record[FlagsOffset..]);
        parsed.InUse = (flags & InUseFlag) != 0;
        parsed.IsDirectory = (flags & DirectoryFlag) != 0;
        parsed.BaseRecord = BinaryPrimitives.ReadUInt64LittleEndian(record[BaseRecordOffset..]);
        if (!parsed.InUse || parsed.BaseRecord != 0)
            return false;
        parsed.SequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(record[SequenceNumberOffset..]);
        var usedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[UsedSizeOffset..]);
        if (usedSize > record.Length || usedSize < 0x14)
            throw new InvalidDataException($"MFT record {recordIndex} has an invalid used size {usedSize}.");
        var offset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record[0x14..]);
        var bestNameLength = -1;
        while (offset + 8 <= usedSize)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record[offset..]);
            if (type == EndType)
                break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 4)..]);
            if (length < 16 || offset + length > usedSize)
                throw new InvalidDataException($"MFT record {recordIndex} has an invalid attribute length {length} at {offset}.");
            var nonResident = record[offset + 8] != 0;
            var nameLength = record[offset + 9];
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[(offset + 0x0A)..]);
            if (nameLength > 0 && (nameOffset + nameLength * 2 > length || nameOffset < 0x10))
                throw new InvalidDataException($"MFT record {recordIndex} has an invalid attribute name at {offset}.");
            if (nonResident)
            {
                if (length < 0x40)
                    throw new InvalidDataException($"MFT record {recordIndex} has a short non-resident attribute at {offset}.");
                var runlistRelative = BinaryPrimitives.ReadUInt16LittleEndian(record[(offset + 0x20)..]);
                if (runlistRelative < 0x40 || runlistRelative >= length)
                    throw new InvalidDataException($"MFT record {recordIndex} has an invalid runlist offset at {offset}.");
                if (type == DataType && nameLength == 0)
                    parsed.FileSize = BinaryPrimitives.ReadInt64LittleEndian(record[(offset + 0x30)..]);
            }
            else
            {
                var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(record[(offset + 0x10)..]);
                var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[(offset + 0x14)..]);
                if (valueOffset < 0x10 || valueOffset + valueLength > length)
                    throw new InvalidDataException($"MFT record {recordIndex} has an invalid resident value at {offset}.");
                var body = offset + valueOffset;
                if (type == StandardInformationType)
                {
                    if (valueLength < 0x30)
                        throw new InvalidDataException(
                            $"MFT record {recordIndex} has an invalid $STANDARD_INFORMATION value (attr={offset}, attrLen={length}, valueOffset={body}, valueLength={valueLength}).");
                    parsed.CreationTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationCreationTimeOffset)..]);
                    parsed.LastWriteTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationLastWriteTimeOffset)..]);
                    parsed.ChangeTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationChangeTimeOffset)..]);
                    parsed.LastAccessTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationLastAccessTimeOffset)..]);
                    parsed.FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(record[(body + StandardInformationFileAttributesOffset)..]);
                    if (valueLength >= StandardInformationSecurityIdOffset + sizeof(uint))
                    {
                        parsed.HasStandardInformation = true;
                        parsed.SecurityId = BinaryPrimitives.ReadUInt32LittleEndian(record[(body + StandardInformationSecurityIdOffset)..]);
                    }
                }
                else if (type == FileNameType)
                {
                    if (valueLength < 0x42)
                        throw new InvalidDataException($"MFT record {recordIndex} has an invalid $FILE_NAME value.");
                    var fileNameLength = record[body + FileNameLengthOffset];
                    var nameSpace = record[body + FileNameNamespaceOffset];
                    if (FileNameTextOffset + fileNameLength * 2 > valueLength)
                        goto NextAttribute;
                    var parentReference = BinaryPrimitives.ReadUInt64LittleEndian(record[(body + FileNameParentOffset)..]);
                    var parentRecord = parentReference & 0x0000FFFFFFFFFFFFUL;
                    if (!parents.Contains(parentRecord))
                        parents.Add(parentRecord);
                    if (nameSpace != DosNamespace && fileNameLength >= bestNameLength)
                    {
                        parsed.FileName = Encoding.Unicode.GetString(record.Slice(body + FileNameTextOffset, fileNameLength * 2));
                        parsed.FileNameParentRecord = parentRecord;
                        parsed.FileNameParentReference = parentReference;
                        bestNameLength = fileNameLength;
                    }
                }
                else if (type == DataType && nameLength == 0)
                    parsed.FileSize = valueLength;
                else if (type == SecurityDescriptorType)
                {
                    parsed.HasInlineSecurityDescriptor = true;
                    parsed.InlineSecurityDescriptor = record.Slice(body, valueLength).ToArray();
                }
            }
        NextAttribute:
            offset += length;
        }
        return true;
    }

    private struct ParsedRecord
    {
        public bool InUse;
        public bool IsDirectory;
        public bool HasStandardInformation;
        public bool HasInlineSecurityDescriptor;
        public ulong BaseRecord;
        public ushort SequenceNumber;
        public uint FileAttributes;
        public uint SecurityId;
        public ulong FileNameParentReference;
        public ulong FileNameParentRecord;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public long FileSize;
        public string? FileName;
        public byte[]? InlineSecurityDescriptor;
    }
}
