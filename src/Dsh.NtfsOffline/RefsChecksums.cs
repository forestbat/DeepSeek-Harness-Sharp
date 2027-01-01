using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Dsh.NtfsOffline;

internal static class RefsChecksums
{
    private const ulong Crc64ReflectedPolynomial = 0x9A6C9329AC4BC9B5UL;
    private const uint Crc32CReflectedPolynomial = 0x82F63B78U;
    private static readonly ulong[][] Crc64Tables = BuildCrc64Tables();
    private static readonly uint[] Crc32CTable = BuildCrc32CTable();

    public static ulong Crc64(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFFFFFFFFFUL;
        var offset = 0;
        while (data.Length - offset >= 8)
        {
            crc ^= BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
            crc = Crc64Tables[7][(byte)crc]
                ^ Crc64Tables[6][(byte)(crc >> 8)]
                ^ Crc64Tables[5][(byte)(crc >> 16)]
                ^ Crc64Tables[4][(byte)(crc >> 24)]
                ^ Crc64Tables[3][(byte)(crc >> 32)]
                ^ Crc64Tables[2][(byte)(crc >> 40)]
                ^ Crc64Tables[1][(byte)(crc >> 48)]
                ^ Crc64Tables[0][(byte)(crc >> 56)];
            offset += 8;
        }
        for (; offset < data.Length; offset++)
            crc = Crc64Tables[0][(byte)(crc ^ data[offset])] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFFFFFFFFFUL;
    }

    public static uint Crc32C(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFU;
        foreach (var value in data)
            crc = Crc32CTable[(byte)(crc ^ value)] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFU;
    }

    public static byte[] PageDigest(ReadOnlySpan<byte> data, int checksumSelector) => checksumSelector switch
    {
        2 => BitConverter.GetBytes(Crc64(data)),
        4 => SHA256.HashData(data),
        _ => throw new NotSupportedException($"unsupported ReFS checksum selector {checksumSelector}"),
    };

    public static bool VerifySelfChecksum(byte[] raw, int clusterSize)
    {
        if (raw.Length < clusterSize)
            return false;
        var isSuperblock = raw.AsSpan(0, 4).SequenceEqual("SUPB"u8);
        var isCheckpoint = raw.AsSpan(0, 4).SequenceEqual("CHKP"u8);
        if (!isSuperblock && !isCheckpoint)
            return false;
        var pointerOffset = isSuperblock ? 0x78 : 0x58;
        if (raw.Length < pointerOffset + 8)
            return false;
        var descriptorOffset = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pointerOffset));
        var descriptorLength = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(pointerOffset + 4));
        if (descriptorLength < 0x28 || descriptorOffset + descriptorLength > clusterSize)
            return false;
        var dataOffset = raw[descriptorOffset + 0x23];
        var digestLength = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan((int)descriptorOffset + 0x24));
        if (digestLength == 0 || 0x20 + dataOffset + digestLength > descriptorLength)
            return false;
        var checksumType = raw[descriptorOffset + 0x22];
        var digestStart = (int)descriptorOffset + 0x20 + dataOffset;
        var stored = raw.AsSpan(digestStart, (int)digestLength);
        var block = raw.AsSpan(0, clusterSize).ToArray();
        block.AsSpan((int)descriptorOffset, (int)descriptorLength).Clear();
        return checksumType switch
        {
            1 when digestLength == 4 => stored.SequenceEqual(BitConverter.GetBytes(Crc32C(block))),
            2 when digestLength == 8 => stored.SequenceEqual(BitConverter.GetBytes(Crc64(block))),
            4 when digestLength == 32 => stored.SequenceEqual(SHA256.HashData(block)),
            _ => false,
        };
    }

    public static void ResignSelfChecksum(byte[] raw, int clusterSize, int descriptorOffset, int descriptorLength)
    {
        var dataOffset = raw[descriptorOffset + 0x23];
        var digestLength = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(descriptorOffset + 0x24));
        var checksumType = raw[descriptorOffset + 0x22];
        var block = raw.AsSpan(0, clusterSize).ToArray();
        block.AsSpan(descriptorOffset, descriptorLength).Clear();
        var digest = checksumType switch
        {
            1 when digestLength == 4 => BitConverter.GetBytes(Crc32C(block)),
            2 when digestLength == 8 => BitConverter.GetBytes(Crc64(block)),
            4 when digestLength == 32 => SHA256.HashData(block),
            _ => throw new NotSupportedException($"unsupported ReFS self-checksum type {checksumType} length {digestLength}"),
        };
        var digestStart = descriptorOffset + 0x20 + dataOffset;
        digest.CopyTo(raw, digestStart);
    }

    private static ulong[][] BuildCrc64Tables()
    {
        var tables = new ulong[8][];
        for (var tableIndex = 0; tableIndex < tables.Length; tableIndex++)
            tables[tableIndex] = new ulong[256];
        for (var index = 0; index < 256; index++)
        {
            var value = (ulong)index;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) != 0 ? Crc64ReflectedPolynomial : 0);
            tables[0][index] = value;
        }
        for (var tableIndex = 1; tableIndex < tables.Length; tableIndex++)
            for (var index = 0; index < 256; index++)
                tables[tableIndex][index] = (tables[tableIndex - 1][index] >> 8)
                    ^ tables[0][(byte)tables[tableIndex - 1][index]];
        return tables;
    }

    private static uint[] BuildCrc32CTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index;
            for (var bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) != 0 ? Crc32CReflectedPolynomial : 0);
            table[index] = value;
        }
        return table;
    }
}
