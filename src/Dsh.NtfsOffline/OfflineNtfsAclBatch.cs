using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace Dsh.NtfsOffline;

[SupportedOSPlatform("windows")]
public sealed record NtfsAclApplyOptions(bool LowIntegrityLabel = true, bool PreserveAcls = false, string? MapOutputPath = null);

[SupportedOSPlatform("windows")]
public sealed record OfflineNtfsAclResult(string MountPoint, ulong RootRecord, int RecordCount, int InlineCount,
    int UsnCount, int TemplateCount, uint TemplateSecurityId);

[SupportedOSPlatform("windows")]
public static class OfflineNtfsAclBatch
{
    private const string MapHeader = "# dsh-ntfs-offline security-id map";

    public static async Task<OfflineNtfsAclResult> ApplyAsync(string rootPath, string templatePath,
        SecurityIdentifier sid, int accessMask, NtfsAclApplyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sid);
        options ??= new NtfsAclApplyOptions();
        var root = Path.GetFullPath(rootPath);
        var template = Path.GetFullPath(templatePath);
        if (!Directory.Exists(root))
            throw new ArgumentException($"root directory does not exist: {root}", nameof(rootPath));
        var mountPoint = Path.GetPathRoot(root)
            ?? throw new ArgumentException("cannot determine the volume of the root.", nameof(rootPath));
        var fileSystem = new DriveInfo(mountPoint).DriveFormat;
        if (!string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException(
                $"volume {mountPoint} uses {fileSystem}; volume-locked security_id rewriting supports NTFS only.");
        if (!string.Equals(mountPoint, Path.GetPathRoot(template), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("root and template must be on the same volume.", nameof(templatePath));
        if (string.Equals(root.TrimEnd('\\'), template.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("template must not be the target root.", nameof(templatePath));
        cancellationToken.ThrowIfCancellationRequested();
        return options.PreserveAcls
            ? await ApplyPreservingAclsAsync(root, template, mountPoint, sid, accessMask,
                options.LowIntegrityLabel, options.MapOutputPath, cancellationToken).ConfigureAwait(false)
            : await ApplySharedAclAsync(root, template, mountPoint, sid, accessMask,
                options.LowIntegrityLabel, options.MapOutputPath, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OfflineNtfsAclResult> ApplySharedAclAsync(string root, string template,
        string mountPoint, SecurityIdentifier sid, int accessMask, bool lowLabel, string? mapPath,
        CancellationToken cancellationToken)
    {
        AclTemplate.Apply(template, sid, accessMask, lowLabel);
        var templateDescriptor = NtfsAclPreserver.ReadSecurityDescriptor(template);
        var rootRecord = AclTemplate.GetRecordNumber(root);
        var templateRecord = AclTemplate.GetRecordNumber(template);
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var mft = new NtfsMft(volume);
        var scan = NtfsMftScan.Scan(mft, cancellationToken);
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
        if (mapPath is not null)
            await WriteMapAsync(Path.GetFullPath(mapPath), mountPoint, changes, cancellationToken).ConfigureAwait(false);
        var changeTime = DateTime.UtcNow.ToFileTimeUtc();
        var writes = new List<INtfsRecordWrite>(changes.Count);
        foreach (var change in changes)
        {
            writes.Add(change.InlineDescriptor is not null
                ? new NtfsRecordWrite(change.Record)
                {
                    InlineSecurityDescriptor = templateDescriptor,
                    ChangeTime = changeTime,
                }
                : new NtfsRecordWrite(change.Record)
                {
                    SecurityId = templateSecurityId,
                    ChangeTime = changeTime,
                });
        }
        var usnCount = OfflineNtfsBatchWriter.WriteCore(volume, mft, scan, writes, appendUsnJournal: true,
            changeTime, flush: true, cancellationToken);
        return new OfflineNtfsAclResult(mountPoint, rootRecord, changes.Count,
            changes.Count(static change => change.InlineDescriptor is not null), usnCount, 1, templateSecurityId);
    }

    private static async Task<OfflineNtfsAclResult> ApplyPreservingAclsAsync(string root, string template,
        string mountPoint, SecurityIdentifier sid, int accessMask, bool lowLabel, string? mapPath,
        CancellationToken cancellationToken)
    {
        var rootRecord = AclTemplate.GetRecordNumber(root);
        Directory.CreateDirectory(template);
        var templateRecord = AclTemplate.GetRecordNumber(template);
        var candidates = new Dictionary<AclCandidateKey, List<(long Record, string? Path)>>();
        using (var volume = RawVolume.LockAndDismount(mountPoint))
        {
            var mft = new NtfsMft(volume);
            var scan = NtfsMftScan.Scan(mft, cancellationToken);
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
                        // Skip samples that cannot be opened online (for example protected system directories).
                    }
                }
                if (samplePath is null)
                    throw new InvalidDataException($"cannot resolve a live sample path for security_id {key.SecurityId}.");
                var sampleDescriptor = NtfsAclPreserver.ReadSecurityDescriptor(samplePath);
                var derived = NtfsAclPreserver.Derive(sampleDescriptor, key.IsDirectory, sid, accessMask, lowLabel);
                var templatePath = NtfsAclPreserver.CreateTemplate(template, key.SecurityId, key.IsDirectory, derived);
                templates.Add((templatePath, key.SecurityId, key.IsDirectory,
                    checked((long)AclTemplate.GetRecordNumber(templatePath))));
            }
            var changes = new List<PreserveChange>();
            using (var volume = RawVolume.LockAndDismount(mountPoint))
            {
                var mft = new NtfsMft(volume);
                var scan = NtfsMftScan.Scan(mft, cancellationToken);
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
                {
                    await WriteMapAsync(Path.GetFullPath(mapPath), mountPoint,
                        changes.Select(change => new MapEntry(change.Record, change.OldSecurityId,
                            change.OldInlineDescriptor)).ToList(), cancellationToken).ConfigureAwait(false);
                }
                var changeTime = DateTime.UtcNow.ToFileTimeUtc();
                var writes = changes.Select(change => change.InlineDescriptor is null
                    ? new NtfsRecordWrite(change.Record)
                    {
                        SecurityId = change.NewSecurityId,
                        ChangeTime = changeTime,
                    }
                    : new NtfsRecordWrite(change.Record)
                    {
                        InlineSecurityDescriptor = change.InlineDescriptor,
                        ChangeTime = changeTime,
                    }).Cast<INtfsRecordWrite>().ToList();
                var usnCount = OfflineNtfsBatchWriter.WriteCore(volume, mft, scan, writes, appendUsnJournal: true,
                    changeTime, flush: true, cancellationToken);
                return new OfflineNtfsAclResult(mountPoint, rootRecord, changes.Count,
                    changes.Count(static change => change.InlineDescriptor is not null), usnCount, templates.Count, 0);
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
                    // Best effort cleanup of generated template objects.
                }
            }
        }
    }

    public static async Task<int> RestoreAsync(string mapPath, CancellationToken cancellationToken = default)
    {
        var (mountPoint, entries) = await ReadMapAsync(Path.GetFullPath(mapPath), cancellationToken).ConfigureAwait(false);
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var mft = new NtfsMft(volume);
        if (entries.Any(entry => entry.Record < 0 || entry.Record >= mft.RecordCount))
            throw new InvalidDataException("map contains a record outside the MFT.");
        var scan = NtfsMftScan.Scan(mft, cancellationToken);
        var changeTime = DateTime.UtcNow.ToFileTimeUtc();
        var writes = entries.Select(entry => entry.InlineDescriptor is null
            ? new NtfsRecordWrite(entry.Record) { SecurityId = entry.OldSecurityId, ChangeTime = changeTime }
            : new NtfsRecordWrite(entry.Record)
            {
                InlineSecurityDescriptor = entry.InlineDescriptor,
                ChangeTime = changeTime,
            }).Cast<INtfsRecordWrite>().ToList();
        OfflineNtfsBatchWriter.WriteCore(volume, mft, scan, writes, appendUsnJournal: true, changeTime,
            flush: true, cancellationToken);
        return entries.Count;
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

    private static async Task WriteMapAsync(string path, string mountPoint, IReadOnlyList<MapEntry> changes,
        CancellationToken cancellationToken)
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
        await File.WriteAllLinesAsync(path, lines, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string MountPoint, List<MapEntry> Entries)> ReadMapAsync(string path,
        CancellationToken cancellationToken)
    {
        var lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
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
                && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var inlineRecord))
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
                || !long.TryParse(parts[0], CultureInfo.InvariantCulture, out var record)
                || !uint.TryParse(parts[1], CultureInfo.InvariantCulture, out var securityId))
                throw new InvalidDataException($"invalid map entry: {line}");
            entries.Add(new MapEntry(record, securityId, null));
        }
        return (mountPoint, entries);
    }

    private readonly record struct AclCandidateKey(uint SecurityId, bool IsDirectory, string? InlineDescriptorKey);
    private sealed record MapEntry(long Record, uint OldSecurityId, byte[]? InlineDescriptor);
    private sealed record PreserveChange(long Record, uint OldSecurityId, uint NewSecurityId,
        byte[]? InlineDescriptor, byte[]? OldInlineDescriptor);
}
