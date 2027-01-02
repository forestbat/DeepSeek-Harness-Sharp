using System.Runtime.Versioning;

namespace Dsh.NtfsOffline;

public delegate void NtfsRecordMutator(Span<byte> logicalRecord, int bytesPerSector);

[SupportedOSPlatform("windows")]
public interface INtfsRecordWrite
{
    long Record { get; }
    void Apply(Span<byte> logicalRecord, int bytesPerSector);
}

[SupportedOSPlatform("windows")]
public sealed record NtfsRecordWrite(long Record) : INtfsRecordWrite
{
    public uint? SecurityId { get; init; }
    public byte[]? InlineSecurityDescriptor { get; init; }
    public long? CreationTime { get; init; }
    public long? LastAccessTime { get; init; }
    public long? LastWriteTime { get; init; }
    public long? ChangeTime { get; init; }
    public uint? FileAttributes { get; init; }
    public long? LastUsn { get; init; }
    public NtfsRecordMutator? Mutate { get; init; }

    public void Apply(Span<byte> logicalRecord, int bytesPerSector)
    {
        if (SecurityId is not null && InlineSecurityDescriptor is not null)
            throw new InvalidOperationException("A record write cannot set both security_id and an inline security descriptor.");
        var changed = false;
        if (SecurityId is { } securityId)
        {
            NtfsRecord.ApplySecurityId(logicalRecord, checked((int)Record), securityId, ChangeTime, LastUsn);
            changed = true;
        }
        if (InlineSecurityDescriptor is not null)
        {
            NtfsRecord.ApplyInlineSecurityDescriptor(logicalRecord, checked((int)Record), InlineSecurityDescriptor,
                ChangeTime, LastUsn);
            changed = true;
        }
        if (CreationTime is not null || LastAccessTime is not null || LastWriteTime is not null || ChangeTime is not null
            || FileAttributes is not null || LastUsn is not null)
        {
            NtfsRecord.ApplyStandardInformation(logicalRecord, checked((int)Record), CreationTime, LastAccessTime,
                LastWriteTime, ChangeTime, FileAttributes, LastUsn);
            changed = true;
        }
        if (Mutate is not null)
        {
            Mutate(logicalRecord, bytesPerSector);
            changed = true;
        }
        if (!changed)
            throw new InvalidOperationException("A record write must specify at least one field or mutation.");
    }
}

public delegate bool RefsMetadataMutator(long directoryOid, ReadOnlySpan<byte> key, Span<byte> value);

[SupportedOSPlatform("windows")]
public sealed record OfflineNtfsBatchResult(string MountPoint, int RecordCount, int UsnRecordCount);

[SupportedOSPlatform("windows")]
public static class OfflineNtfsBatchWriter
{
    public static Task<OfflineNtfsBatchResult> WriteRecordsAsync(string mountPoint, IReadOnlyList<INtfsRecordWrite> writes,
        bool appendUsnJournal = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        mountPoint = NormalizeMountPoint(mountPoint);
        var format = new DriveInfo(mountPoint).DriveFormat;
        if (!string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"volume {mountPoint} uses {format}; offline NTFS batch writes require NTFS.");
        if (writes.Select(static write => write.Record).Distinct().Count() != writes.Count)
            throw new ArgumentException("each record may appear at most once in one batch.", nameof(writes));
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var mft = new NtfsMft(volume);
        var scan = NtfsMftScan.Scan(mft, cancellationToken);
        var usnRecords = WriteCore(volume, mft, scan, writes, appendUsnJournal, DateTime.UtcNow.ToFileTimeUtc(),
            flush: true, cancellationToken);
        return Task.FromResult(new OfflineNtfsBatchResult(mountPoint, writes.Count, usnRecords));
    }

    internal static int WriteCore(RawVolume volume, NtfsMft mft, NtfsMftScan scan, IReadOnlyList<INtfsRecordWrite> writes,
        bool appendUsnJournal, long changeTime, bool flush, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var write in writes)
        {
            if (write.Record < 0 || write.Record >= scan.RecordCount || !scan.InUse[(int)write.Record])
                throw new ArgumentException($"record {write.Record} is not an in-use MFT record.", nameof(writes));
        }
        var usnOffsets = appendUsnJournal
            ? AppendUsn(volume, mft, scan, writes.Select(static write => write.Record).Distinct().ToList(), changeTime)
            : [];
        var patched = new List<INtfsRecordWrite>(writes.Count);
        foreach (var write in writes)
        {
            if (usnOffsets.TryGetValue(write.Record, out var lastUsn))
                patched.Add(new UsnRecordWrite(write, lastUsn));
            else
                patched.Add(write);
        }
        mft.PatchRecords(patched);
        if (flush)
            volume.Flush();
        return usnOffsets.Count;
    }

    internal static string NormalizeMountPoint(string mountPoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mountPoint);
        mountPoint = Path.GetFullPath(mountPoint);
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new ArgumentException("volume must be a drive letter root such as X:\\", nameof(mountPoint));
        return mountPoint;
    }

    internal static Dictionary<long, long> AppendUsn(RawVolume volume, NtfsMft mft, NtfsMftScan scan,
        IEnumerable<long> records, long timestamp)
    {
        long? usnRecord = null;
        for (var index = 0; index < scan.RecordCount; index++)
        {
            if (scan.InUse[index] && string.Equals(scan.FileNames[index], "$UsnJrnl", StringComparison.Ordinal))
            {
                usnRecord = index;
                break;
            }
        }
        if (usnRecord is null)
            return [];
        var targets = records.Select(record => new UsnTarget(record, scan.SequenceNumbers[record],
            scan.FileNameParentReferences[record], scan.FileAttributes[record], scan.FileNames[record] ?? string.Empty))
            .ToList();
        return NtfsUsn.Append(volume, mft, usnRecord.Value, targets, timestamp);
    }

    private sealed record UsnRecordWrite(INtfsRecordWrite Inner, long LastUsn) : INtfsRecordWrite
    {
        public long Record => Inner.Record;

        public void Apply(Span<byte> logicalRecord, int bytesPerSector)
        {
            Inner.Apply(logicalRecord, bytesPerSector);
            NtfsRecord.ApplyStandardInformation(logicalRecord, checked((int)Record), null, null, null, null, null,
                LastUsn);
        }
    }
}
