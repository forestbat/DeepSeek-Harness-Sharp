using System.Buffers.Binary;
using System.Text;

namespace Dsh.NtfsOffline;

internal enum VolumeFileSystem { Unknown, Ntfs, Refs }

internal sealed record RefsVolumeHeader(
    long SectorCount, int SectorSize, int SectorsPerCluster, int MajorVersion, int MinorVersion,
    long VolumeSerial, long ContainerSize)
{
    public int BytesPerCluster => SectorSize * SectorsPerCluster;
    public long VolumeBytes => SectorCount * SectorSize;
}

internal static class VolumeHeader
{
    private const int HeaderBytes = 512;
    private const int SignatureOffset = 3;
    private const int RecognitionIdentifierOffset = 16;
    private const int SectorCountOffset = 24;
    private const int SectorSizeOffset = 32;
    private const int SectorsPerClusterOffset = 36;
    private const int MajorVersionOffset = 40;
    private const int MinorVersionOffset = 41;
    private const int VolumeSerialOffset = 56;
    private const int ContainerSizeOffset = 64;
    private static readonly byte[] NtfsSignature = Encoding.ASCII.GetBytes("NTFS    ");
    private static readonly byte[] RefsSignature = Encoding.ASCII.GetBytes("ReFS\0\0\0\0");
    private static readonly byte[] RecognitionIdentifier = Encoding.ASCII.GetBytes("FSRS");

    public static VolumeFileSystem Detect(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderBytes)
            return VolumeFileSystem.Unknown;
        var signature = header.Slice(SignatureOffset, RefsSignature.Length);
        if (signature.SequenceEqual(RefsSignature)
            && header.Slice(RecognitionIdentifierOffset, RecognitionIdentifier.Length).SequenceEqual(RecognitionIdentifier))
            return VolumeFileSystem.Refs;
        return header.Slice(3, NtfsSignature.Length).SequenceEqual(NtfsSignature)
            ? VolumeFileSystem.Ntfs
            : VolumeFileSystem.Unknown;
    }

    public static RefsVolumeHeader ParseRefs(ReadOnlySpan<byte> header)
    {
        if (Detect(header) != VolumeFileSystem.Refs)
            throw new InvalidDataException("The volume header does not describe a ReFS volume.");
        return new RefsVolumeHeader(
            (long)BinaryPrimitives.ReadUInt64LittleEndian(header[SectorCountOffset..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(header[SectorSizeOffset..]),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(header[SectorsPerClusterOffset..]),
            header[MajorVersionOffset],
            header[MinorVersionOffset],
            (long)BinaryPrimitives.ReadUInt64LittleEndian(header[VolumeSerialOffset..]),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(header[ContainerSizeOffset..]));
    }
}
