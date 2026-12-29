using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Dsh.NtfsOffline;

/// <summary>Prints the attributes and named streams of one MFT record for diagnostics.</summary>
internal static class NtfsInspect
{
    private const uint EndAttributeType = 0xFFFFFFFF;

    public static async Task<int> InspectAsync(IReadOnlyDictionary<string, string> options)
    {
        var mountPoint = options["drive"];
        if (mountPoint.Length == 2 && mountPoint[1] == ':')
            mountPoint += "\\";
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new ArgumentException("drive must be a drive letter root such as G:\\");
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var mft = new NtfsMft(volume);
        if (options.TryGetValue("find-name", out var findName))
        {
            for (var index = 0; index < mft.RecordCount; index++)
            {
                var candidate = mft.ReadRecord(index);
                if (candidate is not null && string.Equals(candidate.FileName, findName, StringComparison.OrdinalIgnoreCase))
                    await Console.Out.WriteLineAsync(
                        $"record={index} name={candidate.FileName} parent={candidate.FileNameParentRecord} "
                        + $"directory={candidate.IsDirectory} inline={candidate.HasInlineSecurityDescriptor} "
                        + $"hasSI={candidate.HasStandardInformation} securityId={candidate.SecurityId}")
                        .ConfigureAwait(false);
            }
            return 0;
        }
        if (!long.TryParse(options["record"], NumberStyles.None, CultureInfo.InvariantCulture, out var recordIndex) || recordIndex < 0)
            throw new ArgumentException("record must be a non-negative integer");
        var parsedRecord = mft.ReadRecord(recordIndex);
        var physical = mft.ReadPhysicalRecord(recordIndex);
        NtfsFixup.Remove(physical, mft.Boot.BytesPerSector);
        var usedSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(physical.AsSpan(0x18));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(physical.AsSpan(0x16));
        await Console.Out.WriteLineAsync(
            $"record={recordIndex} flags=0x{flags:x} used={usedSize} recordSize={physical.Length} "
            + $"bytesPerSector={mft.Boot.BytesPerSector} bytesPerCluster={mft.Boot.BytesPerCluster} "
            + $"name={parsedRecord?.FileName} parent={parsedRecord?.FileNameParentRecord}")
            .ConfigureAwait(false);
        var offset = (int)BinaryPrimitives.ReadUInt16LittleEndian(physical.AsSpan(0x14));
        while (offset + 8 <= usedSize)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(physical.AsSpan(offset));
            if (type == EndAttributeType)
                break;
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(physical.AsSpan(offset + 4));
            var nonResident = physical[offset + 8] != 0;
            var nameLength = physical[offset + 9];
            var nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(physical.AsSpan(offset + 10));
            var name = nameLength == 0 ? string.Empty : Encoding.Unicode.GetString(physical.AsSpan(offset + nameOffset, nameLength * 2));
            if (nonResident)
            {
                var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(physical.AsSpan(offset + 0x20));
                var allocated = BinaryPrimitives.ReadInt64LittleEndian(physical.AsSpan(offset + 0x28));
                var dataSize = BinaryPrimitives.ReadInt64LittleEndian(physical.AsSpan(offset + 0x30));
                var validSize = BinaryPrimitives.ReadInt64LittleEndian(physical.AsSpan(offset + 0x38));
                var runs = NtfsRunList.Decode(physical.AsSpan(offset + runOffset, length - runOffset));
                var runText = string.Join(';', runs.Select(run => run.Sparse
                    ? $"sparse+{run.ClusterCount}"
                    : $"{run.StartCluster:x}+{run.ClusterCount}"));
                var runlistHex = Convert.ToHexString(physical.AsSpan(offset + runOffset, Math.Min(length - runOffset, 32)));
                await Console.Out.WriteLineAsync(
                    $"attr=0x{type:x} name={name} nonresident=1 offset=0x{offset:x} length=0x{length:x} "
                    + $"runOffset=0x{runOffset:x} head={Convert.ToHexString(physical.AsSpan(offset, Math.Min(length, 0x50)))} "
                    + $"allocated={allocated} dataSize={dataSize} validSize={validSize} runlist={runlistHex} runs={runText}")
                    .ConfigureAwait(false);
                var dumpName = options.GetValueOrDefault("dump-stream");
                var dumpOut = options.GetValueOrDefault("dump-out");
                if (dumpName is not null && dumpOut is not null
                    && (!options.TryGetValue("dump-attr", out var dumpAttr)
                        || string.Equals(dumpAttr, $"0x{type:x}", StringComparison.OrdinalIgnoreCase))
                    && string.Equals(name, dumpName, StringComparison.OrdinalIgnoreCase))
                {
                    await DumpNonResidentAsync(volume, mft.Boot, runs, dataSize, validSize, Path.GetFullPath(dumpOut)).ConfigureAwait(false);
                    await Console.Out.WriteLineAsync($"dumped stream {name} to {dumpOut}").ConfigureAwait(false);
                }
            }
            else
            {
                var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(physical.AsSpan(offset + 0x10));
                var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(physical.AsSpan(offset + 0x14));
                var value = physical.AsSpan(offset + valueOffset, valueLength);
                var hex = Convert.ToHexString(value[..Math.Min(value.Length, 64)]);
                await Console.Out.WriteLineAsync(
                    $"attr=0x{type:x} name={name} nonresident=0 offset=0x{offset:x} length=0x{length:x} "
                    + $"valueOffset=0x{valueOffset:x} valueLength={valueLength} head={hex}")
                    .ConfigureAwait(false);
                var dumpName = options.GetValueOrDefault("dump-stream");
                var dumpOut = options.GetValueOrDefault("dump-out");
                if (dumpName is not null && dumpOut is not null
                    && (!options.TryGetValue("dump-attr", out var dumpAttr)
                        || string.Equals(dumpAttr, $"0x{type:x}", StringComparison.OrdinalIgnoreCase))
                    && string.Equals(name, dumpName, StringComparison.OrdinalIgnoreCase))
                {
                    await File.WriteAllBytesAsync(Path.GetFullPath(dumpOut), value.ToArray()).ConfigureAwait(false);
                    await Console.Out.WriteLineAsync($"dumped stream {name} to {dumpOut}").ConfigureAwait(false);
                }
            }
            offset += length;
        }
        return 0;
    }

    private static async Task DumpNonResidentAsync(RawVolume volume, NtfsBootSector boot,
        IReadOnlyList<NtfsDataRun> runs, long dataSize, long validSize, string path)
    {
        var length = (int)Math.Min(validSize > 0 ? validSize : dataSize, int.MaxValue);
        var data = new byte[length];
        new NtfsRunStream(volume, boot, runs).Read(0, data);
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(path, data).ConfigureAwait(false);
    }
}
