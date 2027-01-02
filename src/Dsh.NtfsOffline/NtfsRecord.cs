using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

internal static class NtfsFixup
{
    private const int FileSignatureOffset = 0;
    private const int UsaOffsetField = 4;
    private const int UsaCountField = 6;
    private const int UsaEntryBytes = 2;
    private static readonly byte[] FileSignature = Encoding.ASCII.GetBytes("FILE");
    private static readonly byte[] IndexSignature = Encoding.ASCII.GetBytes("INDX");

    public static void Remove(Span<byte> record, int bytesPerSector)
        => Remove(record, bytesPerSector, FileSignature);

    public static void RemoveIndex(Span<byte> record, int bytesPerSector)
        => Remove(record, bytesPerSector, IndexSignature);

    private static void Remove(Span<byte> record, int bytesPerSector, ReadOnlySpan<byte> signature)
    {
        if (!record.Slice(FileSignatureOffset, signature.Length).SequenceEqual(signature))
            throw new InvalidDataException($"The NTFS record does not start with {Encoding.ASCII.GetString(signature)}.");
        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[UsaOffsetField..]);
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[UsaCountField..]);
        if (usaCount < 2 || usaOffset + usaCount * UsaEntryBytes > record.Length)
            throw new InvalidDataException($"The MFT update sequence array is invalid (offset={usaOffset}, count={usaCount}).");
        if (record.Length % (usaCount - 1) != 0)
            throw new InvalidDataException($"The MFT update sequence array count {usaCount} does not divide record size {record.Length}.");
        var stride = record.Length / (usaCount - 1);
        if (stride < 512 || !int.IsPow2(stride))
            throw new InvalidDataException($"The MFT update sequence stride {stride} is invalid.");
        var sequence = BinaryPrimitives.ReadUInt16LittleEndian(record[usaOffset..]);
        for (var sector = 0; sector < usaCount - 1; sector++)
        {
            var trailer = (sector + 1) * stride - 2;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record[trailer..]) != sequence)
                throw new InvalidDataException($"The MFT record fixup trailer does not match at sector {sector}.");
            var original = record.Slice(usaOffset + UsaEntryBytes * (sector + 1), UsaEntryBytes);
            original.CopyTo(record.Slice(trailer, UsaEntryBytes));
        }
    }

    public static void Apply(Span<byte> record, int bytesPerSector)
    {
        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record[UsaOffsetField..]);
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record[UsaCountField..]);
        if (usaCount < 2 || record.Length % (usaCount - 1) != 0)
            throw new InvalidDataException("The MFT update sequence array is invalid.");
        var stride = record.Length / (usaCount - 1);
        var sequence = record.Slice(usaOffset, UsaEntryBytes).ToArray();
        for (var sector = 0; sector < usaCount - 1; sector++)
        {
            var trailer = (sector + 1) * stride - 2;
            record.Slice(trailer, UsaEntryBytes).CopyTo(record.Slice(usaOffset + UsaEntryBytes * (sector + 1), UsaEntryBytes));
            sequence.CopyTo(record.Slice(trailer, UsaEntryBytes));
        }
    }
}

internal sealed class NtfsRecord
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
    private const int StandardInformationLastUsnOffset = 0x40;
    private const int ResidentValueOffsetField = 0x14;
    private const int FileNameParentOffset = 0x00;
    private const int FileNameLengthOffset = 0x40;
    private const int FileNameNamespaceOffset = 0x41;
    private const int FileNameTextOffset = 0x42;
    private const int InUseFlag = 0x1;
    private const int DirectoryFlag = 0x2;
    private const int DosNamespace = 2;

    public int RecordIndex { get; }
    public bool InUse { get; private set; }
    public bool IsDirectory { get; private set; }
    public ulong BaseRecord { get; private set; }
    public ushort SequenceNumber { get; private set; }
    public uint FileAttributes { get; private set; }
    public long CreationTime { get; private set; }
    public long LastAccessTime { get; private set; }
    public long LastWriteTime { get; private set; }
    public long ChangeTime { get; private set; }
    public long FileSize { get; private set; }
    public bool HasStandardInformation { get; private set; }
    public uint SecurityId { get; private set; }
    public int StandardInformationOffset { get; private set; }
    public int SecurityIdOffset { get; private set; }
    public int ChangeTimeOffset { get; private set; }
    public int LastUsnOffset { get; private set; }
    public bool HasInlineSecurityDescriptor { get; private set; }
    public byte[]? InlineSecurityDescriptor { get; private set; }
    public List<ulong> ParentRecords { get; } = [];
    public string? FileName { get; private set; }
    public ulong FileNameParentRecord { get; private set; }
    public ulong FileNameParentReference { get; private set; }

    private NtfsRecord(int recordIndex) => RecordIndex = recordIndex;

    public static NtfsRecord Parse(byte[] record, int bytesPerSector, int recordIndex)
    {
        NtfsFixup.Remove(record, bytesPerSector);
        return ParseLogical(record, recordIndex);
    }

    internal static NtfsRecord ParseLogical(ReadOnlySpan<byte> record, int recordIndex)
    {
        var parsed = new NtfsRecord(recordIndex);
        parsed.ParseAttributes(record);
        return parsed;
    }

    public static bool ContainsFileSignature(byte[] record) => record.Length >= 4 && record[0] == (byte)'F' && record[1] == (byte)'I' && record[2] == (byte)'L' && record[3] == (byte)'E';

    public static int PatchSecurityId(Span<byte> physicalRecord, int bytesPerSector, uint securityId,
        long? changeTime = null, long? lastUsn = null)
    {
        NtfsFixup.Remove(physicalRecord, bytesPerSector);
        var offset = ApplySecurityId(physicalRecord, -1, securityId, changeTime, lastUsn);
        NtfsFixup.Apply(physicalRecord, bytesPerSector);
        return offset;
    }

    internal static int ApplySecurityId(Span<byte> logicalRecord, int recordIndex, uint securityId,
        long? changeTime = null, long? lastUsn = null)
    {
        var record = ParseLogical(logicalRecord, recordIndex);
        if (!record.HasStandardInformation)
            throw new InvalidDataException($"MFT record {record.RecordIndex} has no resident $STANDARD_INFORMATION.");
        var offset = record.SecurityIdOffset;
        BinaryPrimitives.WriteUInt32LittleEndian(logicalRecord[offset..], securityId);
        if (changeTime is { } time)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[record.ChangeTimeOffset..], time);
        if (lastUsn is { } usn && record.LastUsnOffset != 0)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[record.LastUsnOffset..], usn);
        return offset;
    }

    internal static void ApplyStandardInformation(Span<byte> logicalRecord, int recordIndex,
        long? creationTime, long? lastAccessTime, long? lastWriteTime, long? changeTime,
        uint? fileAttributes, long? lastUsn)
    {
        var record = ParseLogical(logicalRecord, recordIndex);
        if (!record.HasStandardInformation)
            throw new InvalidDataException($"MFT record {record.RecordIndex} has no resident $STANDARD_INFORMATION.");
        var body = record.StandardInformationOffset;
        if (creationTime is { } creation)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[(body + StandardInformationCreationTimeOffset)..], creation);
        if (lastAccessTime is { } access)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[(body + StandardInformationLastAccessTimeOffset)..], access);
        if (lastWriteTime is { } write)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[(body + StandardInformationLastWriteTimeOffset)..], write);
        if (changeTime is { } change)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[record.ChangeTimeOffset..], change);
        if (fileAttributes is { } attributes)
            BinaryPrimitives.WriteUInt32LittleEndian(logicalRecord[(body + StandardInformationFileAttributesOffset)..], attributes);
        if (lastUsn is { } usn && record.LastUsnOffset != 0)
            BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[record.LastUsnOffset..], usn);
    }

    public static void PatchInlineSecurityDescriptor(Span<byte> physicalRecord, int bytesPerSector,
        ReadOnlySpan<byte> descriptor, long? changeTime = null, long? lastUsn = null)
    {
        NtfsFixup.Remove(physicalRecord, bytesPerSector);
        ApplyInlineSecurityDescriptor(physicalRecord, -1, descriptor, changeTime, lastUsn);
        NtfsFixup.Apply(physicalRecord, bytesPerSector);
    }

    internal static void ApplyInlineSecurityDescriptor(Span<byte> logicalRecord, int recordIndex,
        ReadOnlySpan<byte> descriptor, long? changeTime = null, long? lastUsn = null)
    {
        var attributes = NtfsAttribute.Parse(logicalRecord);
        var attribute = attributes.Find(candidate => candidate.Type == NtfsAttribute.SecurityDescriptorType && !candidate.NonResident);
        if (attribute is null)
            throw new InvalidDataException("The MFT record has no resident inline $SECURITY_DESCRIPTOR.");
        var valueOffset = attribute.ValueOffset - attribute.Offset;
        var newLength = Align8(valueOffset + descriptor.Length);
        var newAttribute = logicalRecord.Slice(attribute.Offset, valueOffset).ToArray();
        Array.Resize(ref newAttribute, newLength);
        newAttribute.AsSpan(valueOffset).Clear();
        descriptor.CopyTo(newAttribute.AsSpan(valueOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(newAttribute.AsSpan(4), (uint)newLength);
        BinaryPrimitives.WriteUInt32LittleEndian(newAttribute.AsSpan(0x10), (uint)descriptor.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(newAttribute.AsSpan(ResidentValueOffsetField), (ushort)valueOffset);
        ReplaceAttribute(logicalRecord, attribute, newAttribute);
        if (changeTime is not null || lastUsn is not null)
        {
            var refreshed = ParseLogical(logicalRecord, recordIndex);
            if (changeTime is { } time)
                BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[refreshed.ChangeTimeOffset..], time);
            if (lastUsn is { } usn && refreshed.LastUsnOffset != 0)
                BinaryPrimitives.WriteInt64LittleEndian(logicalRecord[refreshed.LastUsnOffset..], usn);
        }
    }

    public static void PatchResidentValue(Span<byte> physicalRecord, int bytesPerSector, uint type, string name,
        ReadOnlySpan<byte> value)
    {
        NtfsFixup.Remove(physicalRecord, bytesPerSector);
        var attribute = NtfsAttribute.Parse(physicalRecord).Find(candidate => candidate.Type == type
            && !candidate.NonResident && string.Equals(candidate.Name, name, StringComparison.Ordinal));
        if (attribute is null)
            throw new InvalidDataException($"The MFT record has no resident attribute 0x{type:x} named '{name}'.");
        if (attribute.ValueLength != value.Length)
            throw new InvalidDataException($"The resident attribute '{name}' has length {attribute.ValueLength}, expected {value.Length}.");
        value.CopyTo(physicalRecord[attribute.ValueOffset..]);
        NtfsFixup.Apply(physicalRecord, bytesPerSector);
    }

    public static void PatchNonResidentStream(Span<byte> physicalRecord, int bytesPerSector, uint type, string name,
        long allocatedSize, long dataSize, long validSize, long totalAllocatedSize, IReadOnlyList<NtfsDataRun> runs)
    {
        NtfsFixup.Remove(physicalRecord, bytesPerSector);
        var attribute = NtfsAttribute.Parse(physicalRecord).Find(candidate => candidate.Type == type
            && candidate.NonResident && string.Equals(candidate.Name, name, StringComparison.Ordinal));
        if (attribute is null)
            throw new InvalidDataException($"The MFT record has no non-resident attribute 0x{type:x} named '{name}'.");
        var runlist = NtfsRunList.Encode(runs);
        var header = physicalRecord.Slice(attribute.Offset, attribute.RunlistOffset).ToArray();
        var totalClusters = runs.Sum(static run => run.ClusterCount);
        if (totalClusters <= 0)
            throw new InvalidDataException("A non-resident stream must have at least one run.");
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x18), totalClusters - 1);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x28), allocatedSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x30), dataSize);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x38), validSize);
        if (header.Length >= 0x48)
            BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(0x40), totalAllocatedSize);
        var newLength = Align8(attribute.RunlistOffset + runlist.Length);
        var newAttribute = new byte[newLength];
        header.CopyTo(newAttribute, 0);
        runlist.CopyTo(newAttribute, attribute.RunlistOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(newAttribute.AsSpan(4), (uint)newLength);
        ReplaceAttribute(physicalRecord, attribute, newAttribute);
        NtfsFixup.Apply(physicalRecord, bytesPerSector);
    }

    private static void ReplaceAttribute(Span<byte> physicalRecord, NtfsAttribute attribute, ReadOnlySpan<byte> newAttribute)
    {
        var oldUsedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(physicalRecord[UsedSizeOffset..]);
        var oldAttributeEnd = attribute.Offset + attribute.Length;
        var newUsedSize = oldUsedSize + newAttribute.Length - attribute.Length;
        if (newUsedSize > physicalRecord.Length || attribute.Offset + newAttribute.Length > physicalRecord.Length)
            throw new NotSupportedException("MFT record has no free space to grow the attribute.");
        var tail = physicalRecord[oldAttributeEnd..oldUsedSize].ToArray();
        physicalRecord.Slice(attribute.Offset, Math.Max(oldUsedSize, newUsedSize) - attribute.Offset).Clear();
        newAttribute.CopyTo(physicalRecord[attribute.Offset..]);
        tail.CopyTo(physicalRecord[(attribute.Offset + newAttribute.Length)..]);
        BinaryPrimitives.WriteUInt32LittleEndian(physicalRecord[UsedSizeOffset..], (uint)newUsedSize);
    }

    private static NtfsRecord ParseAttributesOnly(ReadOnlySpan<byte> record)
    {
        var parsed = new NtfsRecord(-1);
        parsed.ParseAttributes(record);
        return parsed;
    }

    private void ParseAttributes(ReadOnlySpan<byte> record)
    {
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record[FlagsOffset..]);
        InUse = (flags & InUseFlag) != 0;
        IsDirectory = (flags & DirectoryFlag) != 0;
        BaseRecord = BinaryPrimitives.ReadUInt64LittleEndian(record[BaseRecordOffset..]);
        SequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(record[SequenceNumberOffset..]);
        var bestNameLength = -1;
        foreach (var attribute in NtfsAttribute.Parse(record, RecordIndex))
        {
            if (attribute.Type == NtfsAttribute.StandardInformationType)
                ParseStandardInformation(record, attribute);
            else if (attribute.Type == NtfsAttribute.FileNameType && !attribute.NonResident)
                ParseFileName(record, attribute, ref bestNameLength);
            else if (attribute.Type == NtfsAttribute.DataType && attribute.Name.Length == 0)
                FileSize = attribute.NonResident ? attribute.DataSize : attribute.ValueLength;
            else if (attribute.Type == NtfsAttribute.SecurityDescriptorType && !attribute.NonResident)
            {
                HasInlineSecurityDescriptor = true;
                InlineSecurityDescriptor = record.Slice(attribute.ValueOffset, attribute.ValueLength).ToArray();
            }
        }
    }

    private void ParseStandardInformation(ReadOnlySpan<byte> record, NtfsAttribute attribute)
    {
        if (attribute.NonResident)
            return;
        var valueLength = attribute.ValueLength;
        var body = attribute.ValueOffset;
        if (valueLength < 0x30)
            throw new InvalidDataException($"MFT record {RecordIndex} has an invalid $STANDARD_INFORMATION value (attr={attribute.Offset}, attrLen={attribute.Length}, valueOffset={attribute.ValueOffset}, valueLength={valueLength}).");
        StandardInformationOffset = body;
        CreationTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationCreationTimeOffset)..]);
        LastWriteTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationLastWriteTimeOffset)..]);
        ChangeTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationChangeTimeOffset)..]);
        LastAccessTime = BinaryPrimitives.ReadInt64LittleEndian(record[(body + StandardInformationLastAccessTimeOffset)..]);
        FileAttributes = BinaryPrimitives.ReadUInt32LittleEndian(record[(body + StandardInformationFileAttributesOffset)..]);
        ChangeTimeOffset = body + StandardInformationChangeTimeOffset;
        if (valueLength >= StandardInformationLastUsnOffset + sizeof(long))
            LastUsnOffset = body + StandardInformationLastUsnOffset;
        // NTFS 3.0 records (for example the volume root) carry the older 48-byte form without owner/security_id.
        if (valueLength < StandardInformationSecurityIdOffset + sizeof(uint))
            return;
        HasStandardInformation = true;
        SecurityId = BinaryPrimitives.ReadUInt32LittleEndian(record[(body + StandardInformationSecurityIdOffset)..]);
        SecurityIdOffset = body + StandardInformationSecurityIdOffset;
    }

    private void ParseFileName(ReadOnlySpan<byte> record, NtfsAttribute attribute, ref int bestNameLength)
    {
        var valueLength = attribute.ValueLength;
        var body = attribute.ValueOffset;
        if (valueLength < FileNameTextOffset)
            throw new InvalidDataException($"MFT record {RecordIndex} has an invalid $FILE_NAME value.");
        var nameLength = record[body + FileNameLengthOffset];
        var nameSpace = record[body + FileNameNamespaceOffset];
        if (FileNameTextOffset + nameLength * 2 > valueLength)
            return;
        var name = Encoding.Unicode.GetString(record.Slice(body + FileNameTextOffset, nameLength * 2));
        var parentReference = BinaryPrimitives.ReadUInt64LittleEndian(record[(body + FileNameParentOffset)..]);
        var parentRecord = parentReference & 0x0000FFFFFFFFFFFFUL;
        if (!ParentRecords.Contains(parentRecord))
            ParentRecords.Add(parentRecord);
        if (nameSpace == DosNamespace || name.Length < bestNameLength)
            return;
        FileName = name;
        FileNameParentRecord = parentRecord;
        FileNameParentReference = parentReference;
        bestNameLength = name.Length;
    }

    private static int Align8(int value) => (value + 7) & ~7;
}
