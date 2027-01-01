namespace Dsh.NtfsOffline;

/// <summary>Reads and writes a non-resident NTFS stream through its decoded data runs.</summary>
internal sealed class NtfsRunStream
{
    private readonly RawVolume _volume;
    private readonly int _clusterSize;
    private readonly IReadOnlyList<NtfsDataRun> _runs;

    public NtfsRunStream(RawVolume volume, NtfsBootSector boot, IReadOnlyList<NtfsDataRun> runs)
    {
        _volume = volume;
        _clusterSize = boot.BytesPerCluster;
        _runs = runs;
    }

    public void Read(long offset, Span<byte> buffer)
    {
        var remaining = buffer;
        while (!remaining.IsEmpty)
        {
            var (diskOffset, available, sparse) = Map(offset);
            var length = Math.Min(remaining.Length, available);
            if (sparse)
                remaining[..length].Clear();
            else
                _volume.Read(diskOffset, remaining[..length]);
            remaining = remaining[length..];
            offset += length;
        }
    }

    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        var remaining = buffer;
        while (!remaining.IsEmpty)
        {
            var (diskOffset, available, sparse) = Map(offset);
            var length = Math.Min(remaining.Length, available);
            if (sparse)
            {
                if (remaining[..length].ContainsAnyExcept((byte)0))
                    throw new NotSupportedException("writing non-zero bytes into a sparse NTFS run is not supported.");
            }
            else
            {
                _volume.Write(diskOffset, remaining[..length]);
            }
            remaining = remaining[length..];
            offset += length;
        }
    }

    private (long DiskOffset, int Available, bool Sparse) Map(long offset)
    {
        var streamCluster = offset / _clusterSize;
        var offsetInCluster = offset % _clusterSize;
        long runStart = 0;
        foreach (var run in _runs)
        {
            var runEnd = runStart + run.ClusterCount;
            if (streamCluster >= runStart && streamCluster < runEnd)
            {
                var available = checked((int)((runEnd - streamCluster) * _clusterSize - offsetInCluster));
                if (run.Sparse)
                    return (0, available, true);
                var diskCluster = run.StartCluster + (streamCluster - runStart);
                return (diskCluster * _clusterSize + offsetInCluster, available, false);
            }
            runStart = runEnd;
        }
        throw new InvalidDataException($"stream offset {offset} is outside the data runs.");
    }
}
