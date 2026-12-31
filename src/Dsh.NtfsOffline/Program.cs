using System.Security.Principal;
using System.Text;
using System.Runtime.Versioning;
using System.Diagnostics;

[assembly: SupportedOSPlatform("windows")]

namespace Dsh.NtfsOffline;

internal static class Program
{
    private const string MapHeader = "# dsh-ntfs-offline security-id map";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                await Console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
                return 2;
            }
            var options = ParseOptions(args.Skip(1).ToArray());
            return args[0] switch
            {
                "apply" => await ApplyAsync(options).ConfigureAwait(false),
                "restore" => await RestoreAsync(options).ConfigureAwait(false),
                "sandbox-exec" => await SandboxExecAsync(options).ConfigureAwait(false),
                "native-grant" => await NativeGrantAsync(options).ConfigureAwait(false),
                "ntfs-inspect" => await NtfsInspect.InspectAsync(options).ConfigureAwait(false),
                "ntfs-index" => await NtfsIndexAsync(options).ConfigureAwait(false),
                "ntfs-top" => await NtfsTopAsync(options).ConfigureAwait(false),
                "refs-inspect" => await RefsInspectAsync(options).ConfigureAwait(false),
                "refs-layout" => await RefsOfflineImage.LayoutAsync(Required(options, "drive")).ConfigureAwait(false),
                "refs-index" => await RefsIndexAsync(options).ConfigureAwait(false),
                "refs-apply" => await RefsApplyAsync(options).ConfigureAwait(false),
                "refs-restore" => await RefsOfflineImage.RestoreAsync(Required(options, "map"), !options.ContainsKey("cow")).ConfigureAwait(false),
                _ => throw new ArgumentException($"unknown command: {args[0]}"),
            };
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(error.ToString()).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> ApplyAsync(IReadOnlyDictionary<string, string> options)
    {
        var total = Stopwatch.StartNew();
        var root = Path.GetFullPath(Required(options, "root"));
        var template = Path.GetFullPath(Required(options, "template"));
        if (!Directory.Exists(root))
            throw new ArgumentException($"root directory does not exist: {root}");
        var mountPoint = Path.GetPathRoot(root)
            ?? throw new ArgumentException($"cannot determine the volume of {root}");
        var fileSystem = new DriveInfo(mountPoint).DriveFormat;
        if (!string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException(
                $"volume {mountPoint} uses {fileSystem}; volume-locked security_id rewriting supports NTFS only.");
        if (!string.Equals(mountPoint, Path.GetPathRoot(template), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("root and template must be on the same volume.");
        if (string.Equals(root.TrimEnd('\\'), template.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("template must not be the target root.");
        var sid = new SecurityIdentifier(Required(options, "sid"));
        var accessMask = options.GetValueOrDefault("access", "modify") switch
        {
            "modify" => AclTemplate.ModifyMask,
            "read" => AclTemplate.ReadExecuteMask,
            var value => throw new ArgumentException($"unknown access {value}"),
        };
        var lowLabel = !options.ContainsKey("no-label");
        if (options.ContainsKey("preserve-acl"))
            return await ApplyPreservingAclsAsync(root, template, mountPoint, sid, accessMask, lowLabel, options, total).ConfigureAwait(false);
        var templateWatch = Stopwatch.StartNew();
        AclTemplate.Apply(template, sid, accessMask, lowLabel);
        var templateDescriptor = NtfsAclPreserver.ReadSecurityDescriptor(template);
        var rootRecord = AclTemplate.GetRecordNumber(root);
        var templateRecord = AclTemplate.GetRecordNumber(template);
        templateWatch.Stop();

        var lockedWatch = Stopwatch.StartNew();
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var mft = new NtfsMft(volume);
        var scanWatch = Stopwatch.StartNew();
        var scan = NtfsMftScan.Scan(mft);
        scanWatch.Stop();
        if (templateRecord >= (ulong)scan.RecordCount || !scan.InUse[(int)templateRecord])
            throw new InvalidDataException($"template record {templateRecord} is missing.");
        var templateSecurityId = scan.SecurityIds[(int)templateRecord];
        if (scan.InlineSecurityDescriptor[(int)templateRecord])
            throw new NotSupportedException("The template record stores an inline $SECURITY_DESCRIPTOR instead of a shared security_id.");
        if (templateSecurityId == 0)
            throw new InvalidDataException("The template record has security_id 0.");
        var targets = CollectSubtree(scan, rootRecord, templateRecord);
        var changes = new List<MapEntry>(targets.Count);
        foreach (var record in targets)
        {
            if (scan.InlineSecurityDescriptor[record])
            {
                var oldDescriptor = scan.InlineSecurityDescriptors[record]
                    ?? throw new InvalidDataException($"MFT record {record} has no inline $SECURITY_DESCRIPTOR value.");
                changes.Add(new MapEntry(record, 0, oldDescriptor));
                continue;
            }
            if (!scan.HasStandardInformation[record])
                throw new NotSupportedException($"MFT record {record} has no resident $STANDARD_INFORMATION.");
            changes.Add(new MapEntry(record, scan.SecurityIds[record], null));
        }
        var mapPath = options.GetValueOrDefault("map-out");
        if (mapPath is not null)
            await WriteMapAsync(Path.GetFullPath(mapPath), mountPoint, changes).ConfigureAwait(false);
        var changeTime = DateTime.UtcNow.ToFileTimeUtc();
        var usnOffsets = AppendUsn(volume, mft, scan, changes.Select(change => change.Record), changeTime);
        var patches = new List<NtfsRecordPatch>(changes.Count);
        foreach (var change in changes)
        {
            var lastUsn = usnOffsets.TryGetValue(change.Record, out var offset) ? offset : (long?)null;
            patches.Add(change.InlineDescriptor is not null
                ? new NtfsRecordPatch(change.Record, null, templateDescriptor, lastUsn)
                : new NtfsRecordPatch(change.Record, templateSecurityId, null, lastUsn));
        }
        var patchWatch = Stopwatch.StartNew();
        mft.PatchRecords(patches, changeTime);
        volume.Flush();
        patchWatch.Stop();
        lockedWatch.Stop();
        total.Stop();
        await Console.Out.WriteLineAsync(
            $"patched {changes.Count} records (root={rootRecord}, template={templateRecord}, security_id={templateSecurityId}, "
            + $"inline={changes.Count(change => change.InlineDescriptor is not null)}, usn={usnOffsets.Count}, volume={mountPoint}); "
            + $"template_ms={templateWatch.ElapsedMilliseconds}, locked_ms={lockedWatch.ElapsedMilliseconds}, scan_ms={scanWatch.ElapsedMilliseconds}, patch_ms={patchWatch.ElapsedMilliseconds}, total_ms={total.ElapsedMilliseconds}")
            .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ApplyPreservingAclsAsync(string root, string template, string mountPoint,
        SecurityIdentifier sid, int accessMask, bool lowLabel, IReadOnlyDictionary<string, string> options, Stopwatch total)
    {
        var rootRecord = AclTemplate.GetRecordNumber(root);
        Directory.CreateDirectory(template);
        var templateRecord = AclTemplate.GetRecordNumber(template);
        var firstWatch = Stopwatch.StartNew();
        var candidates = new Dictionary<AclCandidateKey, List<(long Record, string? Path)>>();
        using (var volume = RawVolume.LockAndDismount(mountPoint))
        {
            var mft = new NtfsMft(volume);
            var scan = NtfsMftScan.Scan(mft);
            if (!scan.InUse[(int)rootRecord])
                throw new InvalidDataException($"root record {rootRecord} is not in use.");
            var targets = CollectSubtree(scan, rootRecord, templateRecord);
            foreach (var record in targets)
            {
                AclCandidateKey key;
                if (scan.InlineSecurityDescriptor[record])
                {
                    var inline = scan.InlineSecurityDescriptors[record]
                        ?? throw new InvalidDataException($"MFT record {record} has no inline $SECURITY_DESCRIPTOR value.");
                    key = new AclCandidateKey(0, scan.IsDirectory[record], Convert.ToBase64String(inline));
                }
                else
                {
                    if (!scan.HasStandardInformation[record])
                        throw new NotSupportedException($"MFT record {record} has no resident $STANDARD_INFORMATION.");
                    key = new AclCandidateKey(scan.SecurityIds[record], scan.IsDirectory[record], null);
                }
                if (!candidates.TryGetValue(key, out var list))
                {
                    list = [];
                    candidates[key] = list;
                }
                if (key.InlineDescriptorKey is not null)
                {
                    if (list.Count == 0)
                        list.Add((record, null));
                    continue;
                }
                if (list.Count >= 16)
                    continue;
                var path = TryBuildPath(scan, record, mountPoint);
                if (path is not null)
                    list.Add((record, path));
            }
        }
        firstWatch.Stop();
        var templateWatch = Stopwatch.StartNew();
        var templates = new List<(string Path, uint OldSecurityId, bool IsDirectory, long Record)>();
        var inlineDescriptors = new Dictionary<AclCandidateKey, byte[]>();
        try
        {
            foreach (var (key, sampleList) in candidates)
            {
                if (key.InlineDescriptorKey is not null)
                {
                    var existing = Convert.FromBase64String(key.InlineDescriptorKey);
                    inlineDescriptors[key] = NtfsAclPreserver.Derive(existing, key.IsDirectory, sid, accessMask, lowLabel);
                    continue;
                }
                string? samplePath = null;
                foreach (var entry in sampleList)
                {
                    if (entry.Path is null)
                        continue;
                    try
                    {
                        if (AclTemplate.GetRecordNumber(entry.Path) == (ulong)entry.Record)
                        {
                            samplePath = entry.Path;
                            break;
                        }
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // skip samples that cannot be opened online (for example protected system directories)
                    }
                }
                if (samplePath is null)
                    throw new InvalidDataException($"cannot resolve a live sample path for security_id {key.SecurityId}.");
                var sampleDescriptor = NtfsAclPreserver.ReadSecurityDescriptor(samplePath);
                var derived = NtfsAclPreserver.Derive(sampleDescriptor, key.IsDirectory, sid, accessMask, lowLabel);
                var templatePath = NtfsAclPreserver.CreateTemplate(template, key.SecurityId, key.IsDirectory, derived);
                templates.Add((templatePath, key.SecurityId, key.IsDirectory, checked((long)AclTemplate.GetRecordNumber(templatePath))));
            }
            templateWatch.Stop();
            var patchWatch = Stopwatch.StartNew();
            var mapPath = options.GetValueOrDefault("map-out");
            var changes = new List<PreserveChange>();
            var lockedWatch = Stopwatch.StartNew();
            using (var volume = RawVolume.LockAndDismount(mountPoint))
            {
                var mft = new NtfsMft(volume);
                var scan = NtfsMftScan.Scan(mft);
                var newSecurityIds = new Dictionary<(uint SecurityId, bool IsDirectory), uint>();
                foreach (var entry in templates)
                {
                    var record = checked((int)entry.Record);
                    if (record >= scan.RecordCount || !scan.InUse[record] || !scan.HasStandardInformation[record]
                        || scan.InlineSecurityDescriptor[record])
                        throw new InvalidDataException($"template record {record} cannot hold a shared security_id.");
                    newSecurityIds[(entry.OldSecurityId, entry.IsDirectory)] = scan.SecurityIds[record];
                }
                var targets = CollectSubtree(scan, rootRecord, templateRecord);
                foreach (var record in targets)
                {
                    if (scan.InlineSecurityDescriptor[record])
                    {
                        var inline = scan.InlineSecurityDescriptors[record]
                            ?? throw new InvalidDataException($"MFT record {record} has no inline $SECURITY_DESCRIPTOR value.");
                        var key = new AclCandidateKey(0, scan.IsDirectory[record], Convert.ToBase64String(inline));
                        if (!inlineDescriptors.TryGetValue(key, out var derived))
                            throw new InvalidDataException($"inline $SECURITY_DESCRIPTOR appeared between the two scans at record {record}.");
                        changes.Add(new PreserveChange(record, 0, 0, derived, inline));
                        continue;
                    }
                    var normalKey = new AclCandidateKey(scan.SecurityIds[record], scan.IsDirectory[record], null);
                    if (!newSecurityIds.TryGetValue((normalKey.SecurityId, normalKey.IsDirectory), out var newSecurityId))
                        throw new InvalidDataException($"security_id {normalKey.SecurityId} appeared between the two scans.");
                    changes.Add(new PreserveChange(record, normalKey.SecurityId, newSecurityId, null, null));
                }
                if (mapPath is not null)
                    await WriteMapAsync(Path.GetFullPath(mapPath), mountPoint,
                        changes.Select(change => new MapEntry(change.Record, change.OldSecurityId, change.OldInlineDescriptor)).ToList())
                        .ConfigureAwait(false);
                var changeTime = DateTime.UtcNow.ToFileTimeUtc();
                var usnOffsets = AppendUsn(volume, mft, scan, changes.Select(change => change.Record), changeTime);
                mft.PatchRecords(changes.Select(change => new NtfsRecordPatch(change.Record,
                    change.InlineDescriptor is null ? change.NewSecurityId : null, change.InlineDescriptor,
                    usnOffsets.TryGetValue(change.Record, out var usn) ? usn : null)).ToList(), changeTime);
                volume.Flush();
                lockedWatch.Stop();
                patchWatch.Stop();
                total.Stop();
                await Console.Out.WriteLineAsync(
                    $"patched {changes.Count} records preserving {templates.Count} distinct ACL(s) "
                    + $"(inline={changes.Count(change => change.InlineDescriptor is not null)}, usn={usnOffsets.Count}) "
                    + $"(root={rootRecord}, volume={mountPoint}); first_scan_ms={firstWatch.ElapsedMilliseconds}, "
                    + $"template_ms={templateWatch.ElapsedMilliseconds}, locked_ms={lockedWatch.ElapsedMilliseconds}, "
                    + $"patch_ms={patchWatch.ElapsedMilliseconds}, total_ms={total.ElapsedMilliseconds}")
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var entry in templates)
            {
                try
                {
                    if (Directory.Exists(entry.Path))
                        Directory.Delete(entry.Path, recursive: true);
                    else if (File.Exists(entry.Path))
                        File.Delete(entry.Path);
                }
                catch
                {
                    // best effort cleanup of generated template objects
                }
            }
        }
        return 0;
    }

    private static string? TryBuildPath(NtfsMftScan scan, long record, string mountPoint)
    {
        if (record == 5)
            return mountPoint;
        var parts = new List<string>();
        var current = (ulong)record;
        for (var depth = 0; depth < 1024; depth++)
        {
            if (current == 5)
            {
                parts.Reverse();
                return Path.Combine([mountPoint, .. parts]);
            }
            if (current >= (ulong)scan.RecordCount || !scan.InUse[(int)current])
                return null;
            var name = scan.FileNames[(int)current];
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
            parts.Add(name);
            var parent = scan.FileNameParents[(int)current];
            if (parent == 0 || parent == current)
                return null;
            current = parent;
        }
        return null;
    }

    private static async Task<int> NativeGrantAsync(IReadOnlyDictionary<string, string> options)
    {
        var directory = Path.GetFullPath(Required(options, "dir"));
        if (!Directory.Exists(directory))
            throw new ArgumentException($"directory does not exist: {directory}");
        var sid = new SecurityIdentifier(Required(options, "sid"));
        var accessMask = options.GetValueOrDefault("access", "modify") switch
        {
            "modify" => AclTemplate.ModifyMask,
            "read" => AclTemplate.ReadExecuteMask,
            var value => throw new ArgumentException($"unknown access {value}"),
        };
        var watch = Stopwatch.StartNew();
        AclTemplate.Apply(directory, sid, accessMask, !options.ContainsKey("no-label"));
        watch.Stop();
        await Console.Out.WriteLineAsync($"native grant on {directory} elapsed_ms={watch.ElapsedMilliseconds}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RefsInspectAsync(IReadOnlyDictionary<string, string> options)
    {
        var mountPoint = Required(options, "drive");
        if (!mountPoint.EndsWith('\\'))
            mountPoint += "\\";
        var scanMegabytes = long.TryParse(options.GetValueOrDefault("scan-mb", "16"),
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 16;
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var header = new byte[512];
        volume.Read(0, header);
        if (VolumeHeader.Detect(header) != VolumeFileSystem.Refs)
            throw new InvalidDataException($"{mountPoint} is not a ReFS volume.");
        var refs = VolumeHeader.ParseRefs(header);
        await Console.Out.WriteLineAsync(
            $"refs volume={mountPoint} format={refs.MajorVersion}.{refs.MinorVersion} sectors={refs.SectorCount} "
            + $"sector_size={refs.SectorSize} sectors_per_cluster={refs.SectorsPerCluster} bytes_per_cluster={refs.BytesPerCluster} "
            + $"serial=0x{refs.VolumeSerial:x} container_size={refs.ContainerSize} volume_bytes={refs.VolumeBytes}")
            .ConfigureAwait(false);
        var signatures = new[] { "SUPB"u8.ToArray(), "CHKP"u8.ToArray(), "MSB+"u8.ToArray() };
        var counts = new int[signatures.Length];
        var firstOffsets = new long[signatures.Length];
        var samples = new List<long>[signatures.Length];
        for (var index = 0; index < samples.Length; index++)
            samples[index] = [];
        Array.Fill(firstOffsets, -1);
        var scanBytes = Math.Min((long)scanMegabytes * 1024 * 1024, refs.VolumeBytes);
        var buffer = new byte[1024 * 1024];
        long bufferStart = 0;
        while (bufferStart < scanBytes)
        {
            var length = (int)Math.Min(buffer.Length, scanBytes - bufferStart);
            volume.Read(bufferStart, buffer.AsSpan(0, length));
            for (var signatureIndex = 0; signatureIndex < signatures.Length; signatureIndex++)
            {
                var signature = signatures[signatureIndex];
                var position = 0;
                while (true)
                {
                    var relative = buffer.AsSpan(position, length - position).IndexOf(signature);
                    if (relative < 0)
                        break;
                    var absolute = bufferStart + position + relative;
                    counts[signatureIndex]++;
                    if (firstOffsets[signatureIndex] < 0)
                        firstOffsets[signatureIndex] = absolute;
                    if (samples[signatureIndex].Count < 4)
                        samples[signatureIndex].Add(absolute);
                    position += relative + 1;
                }
            }
            bufferStart += length;
        }
        for (var index = 0; index < signatures.Length; index++)
            await Console.Out.WriteLineAsync(
                $"signature={Encoding.ASCII.GetString(signatures[index])} count={counts[index]} first_offset={firstOffsets[index]} "
                + $"samples={string.Join(',', samples[index])}")
                .ConfigureAwait(false);
        var tail = new byte[512];
        if (refs.VolumeBytes >= 512)
        {
            volume.Read(refs.VolumeBytes - 512, tail);
            await Console.Out.WriteLineAsync($"tail_header_signature_match={VolumeHeader.Detect(tail) == VolumeFileSystem.Refs}")
                .ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> NtfsIndexAsync(IReadOnlyDictionary<string, string> options)
    {
        var watch = Stopwatch.StartNew();
        var index = NtfsDirectoryIndex.Build(Required(options, "root"));
        watch.Stop();
        var files = index.Directories.Values.Sum(entries => entries.Count(entry => !entry.IsDirectory));
        var dirs = index.Directories.Values.Sum(entries => entries.Count(entry => entry.IsDirectory));
        await Console.Out.WriteLineAsync(
            $"ntfs-index root_record={index.RootRecord} directories={index.Directories.Count} entries={index.EntryCount} "
            + $"files={files} dirs={dirs} ms={watch.ElapsedMilliseconds} {index.Diagnostics}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> NtfsTopAsync(IReadOnlyDictionary<string, string> options)
    {
        var mountPoint = options.TryGetValue("drive", out var requestedDrive)
            ? requestedDrive
            : Path.GetPathRoot(Path.GetFullPath(Required(options, "root")))!;
        if (!mountPoint.EndsWith('\\'))
            mountPoint += "\\";
        using var volume = RawVolume.OpenReadOnly(mountPoint);
        var mft = new NtfsMft(volume);
        var watch = Stopwatch.StartNew();
        var scan = NtfsMftScan.Scan(mft);
        watch.Stop();
        var rootRecord = options.TryGetValue("root", out var rootPath)
            ? AclTemplate.GetRecordNumber(Path.GetFullPath(rootPath))
            : 5UL;
        if (!scan.Children.TryGetValue(rootRecord, out var roots))
        {
            await Console.Out.WriteLineAsync("no root children").ConfigureAwait(false);
            return 1;
        }
        var results = new List<(int Record, string Name, long Files, long Dirs, long Bytes)>();
        foreach (var child in roots)
        {
            var record = checked((int)child);
            if (record < 0 || record >= scan.RecordCount || !scan.InUse[record])
                continue;
            var name = scan.FileNames[record] ?? $"record-{record}";
            long files = 0, dirs = 0, bytes = 0;
            var stack = new Stack<int>();
            var seen = new HashSet<long>();
            stack.Push(record);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (!seen.Add(current))
                    continue;
                if (scan.IsDirectory[current])
                    dirs++;
                else
                {
                    files++;
                    bytes += scan.FileSizes[current];
                }
                if (scan.Children.TryGetValue((ulong)current, out var children))
                    foreach (var grandchild in children)
                        if (grandchild >= 0 && grandchild < scan.RecordCount)
                            stack.Push((int)grandchild);
            }
            results.Add((record, name, files, dirs, bytes));
        }
        await Console.Out.WriteLineAsync($"drive={mountPoint} root_record={rootRecord} records={scan.RecordCount} scan_ms={watch.ElapsedMilliseconds}").ConfigureAwait(false);
        foreach (var item in results.OrderByDescending(item => item.Files).Take(30))
            await Console.Out.WriteLineAsync(
                $"top record={item.Record} name='{item.Name}' files={item.Files} dirs={item.Dirs} entries={item.Files + item.Dirs} bytes={item.Bytes}")
                .ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RefsIndexAsync(IReadOnlyDictionary<string, string> options)
    {
        var watch = Stopwatch.StartNew();
        var index = RefsDirectoryIndex.Build(Required(options, "root"));
        watch.Stop();
        var files = index.Directories.Values.Sum(entries => entries.Count(entry => !entry.IsDirectory));
        var dirs = index.Directories.Values.Sum(entries => entries.Count(entry => entry.IsDirectory));
        await Console.Out.WriteLineAsync(
            $"refs-index root_oid=0x{index.RootOid:x} directories={index.Directories.Count} entries={index.EntryCount} "
            + $"files={files} dirs={dirs} ms={watch.ElapsedMilliseconds} {index.Diagnostics}").ConfigureAwait(false);
        return 0;
    }

    private static Task<int> RefsApplyAsync(IReadOnlyDictionary<string, string> options)
        => RefsOfflineImage.RunAsync(Required(options, "root"), Required(options, "template"),
            options.ContainsKey("dry-run"), options.GetValueOrDefault("map-out"), !options.ContainsKey("cow"));

    private static async Task<int> RestoreAsync(IReadOnlyDictionary<string, string> options)
    {
        var mapPath = Path.GetFullPath(Required(options, "map"));
        var (mountPoint, entries) = await ReadMapAsync(mapPath).ConfigureAwait(false);
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var mft = new NtfsMft(volume);
        if (entries.Any(entry => entry.Record >= mft.RecordCount))
            throw new InvalidDataException("map contains a record outside the MFT.");
        var scan = NtfsMftScan.Scan(mft);
        var usnOffsets = AppendUsn(volume, mft, scan, entries.Select(entry => entry.Record), DateTime.UtcNow.ToFileTimeUtc());
        mft.PatchRecords(entries.Select(entry => entry.InlineDescriptor is not null
                ? new NtfsRecordPatch(entry.Record, null, entry.InlineDescriptor,
                    usnOffsets.TryGetValue(entry.Record, out var inlineUsn) ? inlineUsn : null)
                : new NtfsRecordPatch(entry.Record, entry.OldSecurityId, null,
                    usnOffsets.TryGetValue(entry.Record, out var sharedUsn) ? sharedUsn : null))
            .ToList());
        volume.Flush();
        await Console.Out.WriteLineAsync($"restored {entries.Count} records on {mountPoint} (usn={usnOffsets.Count})").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> SandboxExecAsync(IReadOnlyDictionary<string, string> options)
    {
        var sid = new SecurityIdentifier(Required(options, "sid"));
        var root = Path.GetFullPath(Required(options, "root"));
        var command = options.GetValueOrDefault("command");
        if (command is null)
        {
            var file = Path.GetFullPath(Required(options, "file"));
            var marker = Path.Combine(root, "sandbox-new.txt");
            command = $"type {file} > nul && echo probe>>{file} && echo new>{marker} || exit 9";
        }
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var exitCode = AppContainer.RunAndWait(sid, cmd, $"/D /Q /C {command}", root);
        await Console.Out.WriteLineAsync($"sandbox exit={exitCode}").ConfigureAwait(false);
        return exitCode == 0 ? 0 : 1;
    }

    private static List<long> CollectSubtree(NtfsMftScan scan, ulong rootRecord, ulong excludedRecord)
    {
        var root = checked((long)rootRecord);
        if (root < 0 || root >= scan.RecordCount || !scan.InUse[root])
            throw new InvalidDataException($"root record {root} is not an in-use MFT record.");
        var result = new List<long>();
        var queue = new Queue<long>();
        queue.Enqueue(root);
        var visited = new HashSet<long>();
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
                continue;
            result.Add(current);
            if (!scan.Children.TryGetValue((ulong)current, out var children))
                continue;
            foreach (var child in children)
            {
                if ((ulong)child == excludedRecord)
                    continue;
                if (rootRecord == 5 && (ulong)child != rootRecord
                    && (child < 16 || IsVolumeRootSystemDirectory(scan.FileNames[child])))
                    continue;
                queue.Enqueue(child);
            }
        }
        return result;
    }

    private static bool IsVolumeRootSystemDirectory(string? name)
        => name is "System Volume Information" or "$Recycle.Bin" or "$WinREAgent" or "Recovery";

    private static Dictionary<long, long> AppendUsn(RawVolume volume, NtfsMft mft, NtfsMftScan scan,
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

    private static async Task WriteMapAsync(string path, string mountPoint, IReadOnlyList<MapEntry> changes)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);
        var lines = new List<string>(changes.Count + 2)
        {
            MapHeader,
            $"# volume: {mountPoint}",
        };
        lines.AddRange(changes.Select(static change => change.InlineDescriptor is not null
            ? $"{change.Record},inline,{Convert.ToBase64String(change.InlineDescriptor)}"
            : $"{change.Record},{change.OldSecurityId}"));
        await File.WriteAllLinesAsync(path, lines, new UTF8Encoding(false)).ConfigureAwait(false);
    }

    private static async Task<(string MountPoint, List<MapEntry> Entries)> ReadMapAsync(string path)
    {
        var lines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
        if (lines.Length < 2 || lines[0] != MapHeader || !lines[1].StartsWith("# volume: ", StringComparison.Ordinal))
            throw new InvalidDataException("invalid security-id map header");
        var mountPoint = lines[1]["# volume: ".Length..].Trim();
        var entries = new List<MapEntry>();
        foreach (var line in lines.Skip(2))
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;
            var parts = line.Split(',');
            if (parts.Length == 3 && parts[1] == "inline"
                && long.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var inlineRecord))
            {
                byte[] descriptor;
                try
                {
                    descriptor = Convert.FromBase64String(parts[2]);
                }
                catch (FormatException)
                {
                    throw new InvalidDataException($"invalid inline map entry: {line}");
                }
                entries.Add(new MapEntry(inlineRecord, 0, descriptor));
                continue;
            }
            if (parts.Length != 2
                || !long.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var record)
                || !uint.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var securityId))
                throw new InvalidDataException($"invalid map entry: {line}");
            entries.Add(new MapEntry(record, securityId, null));
        }
        return (mountPoint, entries);
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"unexpected argument: {argument}");
            var name = argument[2..];
            if (name is "no-label" or "dry-run" or "preserve-acl" or "in-place" or "cow")
            {
                options[name] = "";
                continue;
            }
            if (index + 1 >= args.Length)
                throw new ArgumentException($"missing value for {argument}");
            options[name] = args[++index];
        }
        return options;
    }

    private static string Required(IReadOnlyDictionary<string, string> options, string name)
        => options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"missing --{name}");

    private static bool IsWithin(string parent, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedParent = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(normalizedParent, comparison);
    }

    private const string Usage = """
        usage:
          Dsh.NtfsOffline apply --root <dir> --template <dir> --sid <appcontainer-sid> [--access modify|read] [--no-label] [--map-out <file>]
          Dsh.NtfsOffline apply ... --preserve-acl
          Dsh.NtfsOffline restore --map <file>
          Dsh.NtfsOffline sandbox-exec --sid <appcontainer-sid> --root <dir> --file <file> [--command <cmd>]
          Dsh.NtfsOffline native-grant --dir <dir> --sid <appcontainer-sid> [--access modify|read] [--no-label]
          Dsh.NtfsOffline ntfs-inspect --drive <X:\> --record <n> [--dump-stream <name>] [--dump-out <file>]
          Dsh.NtfsOffline ntfs-index --root <dir>
          Dsh.NtfsOffline ntfs-top --drive <X:\>
          Dsh.NtfsOffline refs-inspect --drive <X:\> [--scan-mb <n>]
          Dsh.NtfsOffline refs-layout --drive <X:\>
        Dsh.NtfsOffline refs-index --root <dir>
        Dsh.NtfsOffline refs-apply --root <dir> --template <dir> [--dry-run] [--map-out <file>] [--cow]
        Dsh.NtfsOffline refs-restore --map <file> [--cow]
        """;

    private readonly record struct AclCandidateKey(uint SecurityId, bool IsDirectory, string? InlineDescriptorKey);
    private sealed record MapEntry(long Record, uint OldSecurityId, byte[]? InlineDescriptor);
    private sealed record PreserveChange(long Record, uint OldSecurityId, uint NewSecurityId,
        byte[]? InlineDescriptor, byte[]? OldInlineDescriptor);
}
