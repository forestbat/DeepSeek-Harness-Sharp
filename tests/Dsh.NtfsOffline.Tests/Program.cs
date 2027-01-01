using System.Buffers.Binary;
using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Dsh.NtfsOffline;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

var failures = 0;
void Check(bool condition, string name)
{
    if (condition)
    {
        Console.WriteLine($"PASS {name}");
        return;
    }
    failures++;
    Console.Error.WriteLine($"FAIL {name}");
}

Check(RefsChecksums.Crc64("123456789"u8) == 0xAE8B14860A799888UL, "CRC64/NVME check value");
Check(RefsChecksums.Crc32C("123456789"u8) == 0xE3069283U, "CRC32C check value");

var bootBlock = new byte[4096];
Encoding.ASCII.GetBytes("CHKP").CopyTo(bootBlock, 0);
BinaryPrimitives.WriteUInt32LittleEndian(bootBlock.AsSpan(0x58), 0xE0);
BinaryPrimitives.WriteUInt32LittleEndian(bootBlock.AsSpan(0x5C), 0x30);
bootBlock[0xE0 + 0x22] = 1;
bootBlock[0xE0 + 0x23] = 8;
BinaryPrimitives.WriteUInt32LittleEndian(bootBlock.AsSpan(0xE0 + 0x24), 4);
RefsChecksums.ResignSelfChecksum(bootBlock, 4096, 0xE0, 0x30);
Check(RefsChecksums.VerifySelfChecksum(bootBlock, 4096), "ReFS CHKP self-checksum roundtrip");
bootBlock[0x200] ^= 0x80;
Check(!RefsChecksums.VerifySelfChecksum(bootBlock, 4096), "ReFS CHKP detects corruption");

var shaBlock = new byte[4096];
Encoding.ASCII.GetBytes("CHKP").CopyTo(shaBlock, 0);
BinaryPrimitives.WriteUInt32LittleEndian(shaBlock.AsSpan(0x58), 0xE0);
BinaryPrimitives.WriteUInt32LittleEndian(shaBlock.AsSpan(0x5C), 0x48);
shaBlock[0xE0 + 0x22] = 4;
shaBlock[0xE0 + 0x23] = 8;
BinaryPrimitives.WriteUInt32LittleEndian(shaBlock.AsSpan(0xE0 + 0x24), 32);
RefsChecksums.ResignSelfChecksum(shaBlock, 4096, 0xE0, 0x48);
Check(RefsChecksums.VerifySelfChecksum(shaBlock, 4096), "ReFS SHA-256 self-checksum roundtrip");
shaBlock[0x200] ^= 0x80;
Check(!RefsChecksums.VerifySelfChecksum(shaBlock, 4096), "ReFS SHA-256 detects corruption");

var oldSd = new RawSecurityDescriptor("O:BAG:SYD:(A;;0x1200a9;;;BU)(A;ID;0x1f01ff;;;SY)S:(AU;SA;0x1;;;WD)");
var appSid = new SecurityIdentifier("S-1-15-2-1-2-3-4-5-6-7");
var oldBytes = new byte[oldSd.BinaryLength];
oldSd.GetBinaryForm(oldBytes, 0);
foreach (var isDirectory in new[] { false, true })
{
    var derived = NtfsAclPreserver.Derive(oldBytes, isDirectory, appSid, 0x1301bf, true);
    var parsed = new RawSecurityDescriptor(derived, 0);
    Check(parsed.Owner == oldSd.Owner && parsed.Group == oldSd.Group, $"derive preserves owner/group (dir={isDirectory})");
    var dacl = parsed.DiscretionaryAcl ?? throw new InvalidOperationException("no DACL");
    Check(dacl.Count == 3, $"derive DACL has old + new ACEs (dir={isDirectory})");
    Check(dacl.Cast<GenericAce>().Any(ace => ace is KnownAce known && known.SecurityIdentifier == new SecurityIdentifier("S-1-5-32-545")
        && known.AccessMask == 0x1200a9), $"derive keeps old explicit ACE (dir={isDirectory})");
    var newAce = dacl.OfType<KnownAce>().Single(ace => ace.SecurityIdentifier == appSid);
    Check(newAce.AccessMask == 0x1301bf, $"derive SID ACE mask (dir={isDirectory})");
    Check(newAce.AceFlags == (isDirectory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None),
        $"derive SID ACE inheritance (dir={isDirectory})");
    var sacl = parsed.SystemAcl ?? throw new InvalidOperationException("no SACL");
    Check(sacl.Cast<GenericAce>().Any(ace => (byte)ace.AceType == 0x11), $"derive adds mandatory label (dir={isDirectory})");
    Check(sacl.Cast<GenericAce>().Any(ace => (byte)ace.AceType == 0x02), $"derive keeps old audit ACE (dir={isDirectory})");
    var twice = NtfsAclPreserver.Derive(derived, isDirectory, appSid, 0x1301bf, true);
    var twiceDacl = new RawSecurityDescriptor(twice, 0).DiscretionaryAcl ?? throw new InvalidOperationException("no DACL");
    Check(twiceDacl.OfType<KnownAce>().Count(ace => ace.SecurityIdentifier == appSid) == 1,
        $"derive replaces duplicate SID ACE (dir={isDirectory})");
}

var runs = NtfsRunList.Decode(new byte[] { 0x11, 0x03, 0x20, 0x21, 0x02, 0x10, 0x00 });
Check(runs.Count == 2 && runs[0] == new NtfsDataRun(0x20, 3) && runs[1] == new NtfsDataRun(0x30, 2),
    "NTFS runlist decode");
var sparseRuns = new[] { new NtfsDataRun(-1, 128, true), new NtfsDataRun(0x6f, 8) };
var sparseDecoded = NtfsRunList.Decode(NtfsRunList.Encode(sparseRuns));
Check(sparseDecoded.Count == 2 && sparseDecoded[0].Sparse && sparseDecoded[0].ClusterCount == 128
    && sparseDecoded[1] == new NtfsDataRun(0x6f, 8), "NTFS sparse runlist encode/decode");

var boot = new byte[512];
Encoding.ASCII.GetBytes("NTFS    ").CopyTo(boot, 3);
BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(0x0B), 4096);
boot[0x0D] = 16;
BinaryPrimitives.WriteUInt64LittleEndian(boot.AsSpan(0x28), 1_048_063UL);
BinaryPrimitives.WriteUInt64LittleEndian(boot.AsSpan(0x30), 0x4000UL);
boot[0x40] = unchecked((byte)-10);
var parsedBoot = NtfsBootSector.Parse(boot);
Check(parsedBoot.BytesPerSector == 4096 && parsedBoot.BytesPerCluster == 65536
    && parsedBoot.RecordSize == 1024 && parsedBoot.TotalSectors == 1_048_063L, "NTFS 4Kn boot geometry");

var record = new byte[1024];
Encoding.ASCII.GetBytes("FILE").CopyTo(record, 0);
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), 0x30);
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), 3);
const ushort sequence = 0x5A5A;
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x30), sequence);
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x32), 0x1111);
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x34), 0x2222);
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x1FE), sequence);
BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(0x3FE), sequence);
NtfsFixup.Remove(record, 512);
Check(BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x1FE)) == 0x1111
    && BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x3FE)) == 0x2222, "NTFS fixup remove");
NtfsFixup.Apply(record, 512);
Check(BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x1FE)) == sequence
    && BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x3FE)) == sequence, "NTFS fixup apply");

var crossed = new byte[1024];
Encoding.ASCII.GetBytes("FILE").CopyTo(crossed, 0);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(4), 0x30);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(6), 3);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(0x30), 0x1234);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(0x1FE), 0x1234);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(0x3FE), 0x1234);
NtfsFixup.Remove(crossed, 4096);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(0x1FE), 0xBEEF);
BinaryPrimitives.WriteUInt16LittleEndian(crossed.AsSpan(0x3FE), 0xCAFE);
NtfsFixup.Apply(crossed, 4096);
NtfsFixup.Remove(crossed, 4096);
Check(BinaryPrimitives.ReadUInt16LittleEndian(crossed.AsSpan(0x1FE)) == 0xBEEF
    && BinaryPrimitives.ReadUInt16LittleEndian(crossed.AsSpan(0x3FE)) == 0xCAFE,
    "NTFS fixup preserves changed bytes crossing update sequence trailers");

var inlineRecord = new byte[1024];
Encoding.ASCII.GetBytes("FILE").CopyTo(inlineRecord, 0);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(4), 0x30);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(6), 3);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(0x16), 1);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(0x14), 0x38);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(0x30), 0x2468);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(0x1FE), 0x2468);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(0x3FE), 0x2468);
var siOffset = 0x38;
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(siOffset), 0x10);
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(siOffset + 4), 0x48);
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(siOffset + 0x10), 48);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(siOffset + 0x14), 0x18);
var sdOffset = 0x80;
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(sdOffset), 0x50);
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(sdOffset + 4), 0x80);
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(sdOffset + 0x10), 100);
BinaryPrimitives.WriteUInt16LittleEndian(inlineRecord.AsSpan(sdOffset + 0x14), 0x18);
for (var index = 0; index < 100; index++)
    inlineRecord[sdOffset + 0x18 + index] = (byte)(index + 1);
var endOffset = sdOffset + 0x80;
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(endOffset), 0xFFFFFFFF);
BinaryPrimitives.WriteUInt32LittleEndian(inlineRecord.AsSpan(0x18), (uint)(endOffset + 4));
var bigDescriptor = Enumerable.Range(0, 400).Select(index => (byte)(index * 7 + 3)).ToArray();
NtfsRecord.PatchInlineSecurityDescriptor(inlineRecord, 4096, bigDescriptor, 0x1122334455667788L);
var reparsed = NtfsRecord.Parse(inlineRecord.ToArray(), 4096, 7);
Check(reparsed.HasInlineSecurityDescriptor && reparsed.InlineSecurityDescriptor!.SequenceEqual(bigDescriptor),
    "NTFS inline security descriptor grows across update sequence trailers");
Check(reparsed.ChangeTimeOffset != 0
    && BinaryPrimitives.ReadInt64LittleEndian(inlineRecord.AsSpan(reparsed.ChangeTimeOffset)) == 0x1122334455667788L,
    "NTFS inline security descriptor updates change time");

var pageRefBytes = new byte[0x30];
for (var index = 0; index < 4; index++)
    BinaryPrimitives.WriteInt64LittleEndian(pageRefBytes.AsSpan(index * 8), 0x100 + index);
pageRefBytes[0x22] = 2;
pageRefBytes[0x23] = 8;
BinaryPrimitives.WriteInt32LittleEndian(pageRefBytes.AsSpan(0x24), 8);
BinaryPrimitives.WriteUInt64LittleEndian(pageRefBytes.AsSpan(0x28), 0x123456789ABCDEF0UL);
var pageRef = RefsPageRef.Parse(pageRefBytes);
Check(pageRef.Lcns.SequenceEqual([0x100L, 0x101L, 0x102L, 0x103L])
    && pageRef.ChecksumType == 2 && pageRef.Digest.SequenceEqual(BitConverter.GetBytes(0x123456789ABCDEF0UL)),
    "ReFS page reference parse");

if (OperatingSystem.IsWindows() && Directory.Exists(@"I:\"))
{
    using var held = Win32.CreateFileW(@"\\.\I:", Win32.GenericRead, Win32.FileShareAll, 0, Win32.OpenExisting, 0, 0);
    Check(!held.IsInvalid, "open volume handle for lock diagnostic");
    string? lockFailure = null;
    try
    {
        using var volume = RawVolume.LockAndDismount(@"I:\");
    }
    catch (Win32Exception error)
    {
        lockFailure = error.Message;
    }
    var diagnosticsOk = lockFailure is not null
        && lockFailure.Contains($"pid={Environment.ProcessId}", StringComparison.Ordinal)
        && lockFailure.Contains("HarddiskVolume", StringComparison.Ordinal);
    if (!diagnosticsOk)
        Console.Error.WriteLine($"lockFailure={lockFailure}");
    Check(diagnosticsOk, "volume lock failure diagnostics reports occupying handle");
}

if (OperatingSystem.IsWindows() && Directory.Exists(@"D:\"))
{
    try
    {
        using var volume = RawVolume.OpenReadOnly(@"D:\");
        var mft = new NtfsMft(volume);
        var serial = NtfsMftScan.Scan(mft, default, concurrent: false);
        var parallel = NtfsMftScan.Scan(mft, default, concurrent: true);
        var sameNames = true;
        for (var index = 0; index < serial.RecordCount && sameNames; index++)
            sameNames = serial.FileNames[index] == parallel.FileNames[index];
        var sameChildren = serial.Children.Count == parallel.Children.Count
            && serial.Children.All(pair => parallel.Children.TryGetValue(pair.Key, out var other)
                && pair.Value.SequenceEqual(other));
        Check(serial.InUse.SequenceEqual(parallel.InUse)
            && serial.SecurityIds.SequenceEqual(parallel.SecurityIds)
            && serial.IsDirectory.SequenceEqual(parallel.IsDirectory)
            && serial.FileAttributes.SequenceEqual(parallel.FileAttributes)
            && serial.FileSizes.SequenceEqual(parallel.FileSizes)
            && sameNames && sameChildren
            && serial.InUse.Length > 5 && serial.InUse[5] && serial.IsDirectory[5]
            && serial.Children.TryGetValue(5, out var rootChildren) && rootChildren.Count > 0,
            "NTFS MFT parallel scan matches serial on real D: volume");
        const string ntfsRoot = @"D:\riderprojects\DeepSeek-Harness-Sharp";
        if (Directory.Exists(ntfsRoot))
        {
            var targeted = NtfsDirectoryIndex.TryBuildTargeted(ntfsRoot,
                checked((long)AclTemplate.GetRecordNumber(ntfsRoot)), null, default);
            var mftIndex = NtfsDirectoryIndex.BuildFromMft(ntfsRoot, null, default);
            var same = targeted is not null
                && targeted.Directories.Count == mftIndex.Directories.Count
                && targeted.EntryCount == mftIndex.EntryCount
                && targeted.Directories.All(pair => mftIndex.Directories.TryGetValue(pair.Key, out var expected)
                    && pair.Value.Count == expected.Count
                    && pair.Value.Zip(expected).All(item => item.First.Name == item.Second.Name
                        && item.First.IsDirectory == item.Second.IsDirectory
                        && item.First.FileAttributes == item.Second.FileAttributes
                        && item.First.FileSize == item.Second.FileSize
                        && item.First.CreationTime == item.Second.CreationTime
                        && item.First.LastAccessTime == item.Second.LastAccessTime
                        && item.First.LastWriteTime == item.Second.LastWriteTime
                        && item.First.ChangeTime == item.Second.ChangeTime
                        && item.First.FileId == item.Second.FileId
                        && item.First.SecurityId == item.Second.SecurityId));
            if (!same)
            {
                if (targeted is not null)
                {
                    foreach (var pair in targeted.Directories)
                    {
                        if (!mftIndex.Directories.TryGetValue(pair.Key, out var expected))
                        {
                            Console.Error.WriteLine($"missing dir {pair.Key}");
                            break;
                        }
                        var extra = pair.Value.Where(entry => !expected.Any(other => other.Name == entry.Name)).Take(3).ToList();
                        var missing = expected.Where(entry => !pair.Value.Any(other => other.Name == entry.Name)).Take(3).ToList();
                        if (extra.Count > 0 || missing.Count > 0)
                        {
                            Console.Error.WriteLine($"diff dir={pair.Key} extra={string.Join(',', extra.Select(e => e.Name))} "
                                + $"missing={string.Join(',', missing.Select(e => e.Name))}");
                            break;
                        }
                    }
                }
                Console.Error.WriteLine($"targeted={targeted?.Directories.Count}/{(targeted is null ? "null" : targeted.EntryCount.ToString())} "
                    + $"mft={mftIndex.Directories.Count}/{mftIndex.EntryCount} diagnostics={targeted?.Diagnostics} "
                    + $"targeted_error={NtfsDirectoryIndex.LastTargetedError}");
            }
            Check(same, "NTFS targeted directory index matches MFT index on real D: subtree");
        }
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
    {
        Console.WriteLine($"SKIP NTFS MFT parallel scan: {error.Message}");
    }
}

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;
