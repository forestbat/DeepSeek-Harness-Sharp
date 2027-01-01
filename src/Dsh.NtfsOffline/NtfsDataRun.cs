using System.Buffers.Binary;

namespace Dsh.NtfsOffline;

internal readonly record struct NtfsDataRun(long StartCluster, long ClusterCount, bool Sparse = false);

internal static class NtfsRunList
{
    public static IReadOnlyList<NtfsDataRun> Decode(ReadOnlySpan<byte> mappingPairs)
    {
        var runs = new List<NtfsDataRun>();
        var offset = 0;
        long cluster = 0;
        while (offset < mappingPairs.Length)
        {
            var header = mappingPairs[offset++];
            if (header == 0)
                break;
            var lengthSize = header & 0x0F;
            var clusterSize = header >> 4;
            if (lengthSize is 0 or > 8 || clusterSize > 8 || offset + lengthSize + clusterSize > mappingPairs.Length)
                throw new InvalidDataException("The NTFS runlist header is invalid.");
            var count = ReadSigned(mappingPairs.Slice(offset, lengthSize));
            offset += lengthSize;
            if (count <= 0)
                throw new InvalidDataException("The NTFS runlist contains an invalid run length.");
            if (clusterSize == 0)
            {
                runs.Add(new NtfsDataRun(-1, count, true));
                continue;
            }
            var delta = ReadSigned(mappingPairs.Slice(offset, clusterSize));
            offset += clusterSize;
            cluster += delta;
            runs.Add(cluster == 0 ? new NtfsDataRun(-1, count, true) : new NtfsDataRun(cluster, count));
        }
        return runs;
    }

    public static byte[] Encode(IReadOnlyList<NtfsDataRun> runs)
    {
        var encoded = new List<byte>();
        long previousStart = 0;
        foreach (var run in runs)
        {
            if (run.ClusterCount <= 0)
                throw new InvalidDataException("The NTFS runlist contains an empty run.");
            var lengthSize = SignedSize(run.ClusterCount);
            if (run.Sparse)
            {
                encoded.Add((byte)lengthSize);
                for (var index = 0; index < lengthSize; index++)
                    encoded.Add((byte)((ulong)run.ClusterCount >> (index * 8)));
                continue;
            }
            var delta = run.StartCluster - previousStart;
            var deltaSize = SignedSize(delta);
            encoded.Add((byte)(lengthSize | (deltaSize << 4)));
            for (var index = 0; index < lengthSize; index++)
                encoded.Add((byte)((ulong)run.ClusterCount >> (index * 8)));
            var deltaBits = (ulong)delta;
            for (var index = 0; index < deltaSize; index++)
                encoded.Add((byte)(deltaBits >> (index * 8)));
            previousStart = run.StartCluster;
        }
        encoded.Add(0);
        return encoded.ToArray();
    }

    private static int SignedSize(long value)
    {
        for (var size = 1; size < 8; size++)
        {
            var limit = 1L << (size * 8 - 1);
            if (value >= -limit && value < limit)
                return size;
        }
        return 8;
    }

    private static long ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (var index = 0; index < bytes.Length; index++)
            value |= (long)bytes[index] << (index * 8);
        return value;
    }

    private static long ReadSigned(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            return 0;
        var value = ReadUnsigned(bytes);
        if ((bytes[^1] & 0x80) != 0)
            value |= -1L << (bytes.Length * 8);
        return value;
    }
}
