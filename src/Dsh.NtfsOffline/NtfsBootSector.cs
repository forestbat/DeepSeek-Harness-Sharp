using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

internal sealed record NtfsBootSector(int BytesPerSector, int BytesPerCluster, long MftCluster, int RecordSize, long TotalSectors)
{
    private const int BootSectorBytes = 512;
    private const int OemOffset = 3;
    private const int BytesPerSectorOffset = 0x0B;
    private const int SectorsPerClusterOffset = 0x0D;
    private const int MftClusterOffset = 0x30;
    private const int TotalSectorsOffset = 0x28;
    private const int ClustersPerRecordOffset = 0x40;
    private static readonly byte[] NtfsSignature = Encoding.ASCII.GetBytes("NTFS    ");

    public static NtfsBootSector Parse(ReadOnlySpan<byte> boot)
    {
        if (boot.Length < BootSectorBytes)
            throw new InvalidDataException("The volume boot sector is shorter than 512 bytes.");
        if (BytesPerSectorOffset + 2 > boot.Length || !boot.Slice(OemOffset, NtfsSignature.Length).SequenceEqual(NtfsSignature))
            throw new InvalidDataException("The volume is not an NTFS volume.");
        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot[BytesPerSectorOffset..]);
        var sectorsPerCluster = boot[SectorsPerClusterOffset];
        if (bytesPerSector is not (512 or 4096) || !int.IsPow2(sectorsPerCluster))
            throw new InvalidDataException($"Unsupported NTFS geometry: sector={bytesPerSector}, sectorsPerCluster={sectorsPerCluster}.");
        var bytesPerCluster = bytesPerSector * sectorsPerCluster;
        var mftCluster = (long)BinaryPrimitives.ReadUInt64LittleEndian(boot[MftClusterOffset..]);
        var recordSizeDescriptor = (sbyte)boot[ClustersPerRecordOffset];
        var recordSize = recordSizeDescriptor < 0
            ? 1 << -recordSizeDescriptor
            : recordSizeDescriptor * bytesPerCluster;
        if (recordSize < 512 || !int.IsPow2(recordSize))
            throw new InvalidDataException($"Unsupported NTFS MFT record size {recordSize}.");
        return new NtfsBootSector(bytesPerSector, bytesPerCluster, mftCluster, recordSize,
            (long)BinaryPrimitives.ReadUInt64LittleEndian(boot[TotalSectorsOffset..]));
    }
}
