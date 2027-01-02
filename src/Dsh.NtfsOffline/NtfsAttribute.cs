using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>One decoded attribute of a logical MFT record.</summary>
internal sealed class NtfsAttribute
{
    public const uint StandardInformationType = 0x10;
    public const uint FileNameType = 0x30;
    public const uint SecurityDescriptorType = 0x50;
    public const uint DataType = 0x80;
    public const uint IndexRootType = 0x90;
    public const uint IndexAllocationType = 0xA0;
    public const uint BitmapType = 0xB0;
    public const uint EndType = 0xFFFFFFFF;

    private const int NameLengthField = 0x09;
    private const int NameOffsetField = 0x0A;
    private const int ValueLengthField = 0x10;
    private const int LowestVcnField = 0x10;
    private const int ValueOffsetField = 0x14;
    private const int RunlistOffsetField = 0x20;
    private const int AllocatedSizeField = 0x28;
    private const int DataSizeField = 0x30;
    private const int ValidSizeField = 0x38;

    public uint Type { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool NonResident { get; init; }
    public long LowestVcn { get; init; }
    public int Offset { get; init; }
    public int Length { get; init; }
    public int ValueOffset { get; init; }
    public int ValueLength { get; init; }
    public int RunlistOffset { get; init; }
    public long AllocatedSize { get; init; }
    public long DataSize { get; init; }
    public long ValidSize { get; init; }
    public IReadOnlyList<NtfsDataRun> Runs { get; init; } = [];

    public static List<NtfsAttribute> Parse(ReadOnlySpan<byte> logicalRecord, int recordIndex = -1)
    {
        var usedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord[0x18..]);
        if (usedSize > logicalRecord.Length || usedSize < 0x14)
            throw new InvalidDataException($"MFT record {recordIndex} has an invalid used size {usedSize}.");
        var offset = (int)BinaryPrimitives.ReadUInt16LittleEndian(logicalRecord[0x14..]);
        var attributes = new List<NtfsAttribute>();
        while (offset + 8 <= usedSize)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord[offset..]);
            if (type == EndType)
                break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord[(offset + 4)..]);
            if (length < 16 || offset + length > usedSize)
                throw new InvalidDataException($"MFT record {recordIndex} has an invalid attribute length {length} at {offset}.");
            var nonResident = logicalRecord[offset + 8] != 0;
            var nameLength = logicalRecord[offset + NameLengthField];
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(logicalRecord[(offset + NameOffsetField)..]);
            if (nameLength > 0 && (nameOffset + nameLength * 2 > length || nameOffset < 0x10))
                throw new InvalidDataException($"MFT record {recordIndex} has an invalid attribute name at {offset}.");
            var name = nameLength == 0
                ? string.Empty
                : Encoding.Unicode.GetString(logicalRecord.Slice(offset + nameOffset, nameLength * 2));
            if (nonResident)
            {
                if (length < 0x40)
                    throw new InvalidDataException($"MFT record {recordIndex} has a short non-resident attribute at {offset}.");
                var runlistRelative = BinaryPrimitives.ReadUInt16LittleEndian(logicalRecord[(offset + RunlistOffsetField)..]);
                if (runlistRelative < 0x40 || runlistRelative >= length)
                    throw new InvalidDataException($"MFT record {recordIndex} has an invalid runlist offset at {offset}.");
                var runs = NtfsRunList.Decode(logicalRecord.Slice(offset + runlistRelative, length - runlistRelative));
                attributes.Add(new NtfsAttribute
                {
                    Type = type,
                    Name = name,
                    NonResident = true,
                    LowestVcn = BinaryPrimitives.ReadInt64LittleEndian(logicalRecord[(offset + LowestVcnField)..]),
                    Offset = offset,
                    Length = length,
                    RunlistOffset = runlistRelative,
                    AllocatedSize = BinaryPrimitives.ReadInt64LittleEndian(logicalRecord[(offset + AllocatedSizeField)..]),
                    DataSize = BinaryPrimitives.ReadInt64LittleEndian(logicalRecord[(offset + DataSizeField)..]),
                    ValidSize = BinaryPrimitives.ReadInt64LittleEndian(logicalRecord[(offset + ValidSizeField)..]),
                    Runs = runs,
                });
            }
            else
            {
                var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(logicalRecord[(offset + ValueLengthField)..]);
                var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(logicalRecord[(offset + ValueOffsetField)..]);
                if (valueOffset < 0x10 || valueOffset + valueLength > length)
                    throw new InvalidDataException($"MFT record {recordIndex} has an invalid resident value at {offset}.");
                attributes.Add(new NtfsAttribute
                {
                    Type = type,
                    Name = name,
                    NonResident = false,
                    Offset = offset,
                    Length = length,
                    ValueOffset = offset + valueOffset,
                    ValueLength = valueLength,
                });
            }
            offset += length;
        }
        return attributes;
    }
}
