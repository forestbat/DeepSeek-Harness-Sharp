using System.Runtime.Versioning;

namespace Dsh.NtfsOffline;

[SupportedOSPlatform("windows")]
public sealed record RefsAclApplyOptions(bool DryRun = false, string? MapOutputPath = null, bool InPlace = false);

[SupportedOSPlatform("windows")]
public sealed record OfflineRefsBatchResult(string MountPoint, int Directories, int EmbeddedFiles, int BackingFiles,
    int RecordCount, int MutatedRows, int DirtyPageCount, int DirtyCheckpointCount, bool InPlace);

[SupportedOSPlatform("windows")]
public static class OfflineRefsBatchWriter
{
    public static async Task<OfflineRefsBatchResult> ApplyAclAsync(string rootPath, string templatePath,
        RefsAclApplyOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new RefsAclApplyOptions();
        var root = Path.GetFullPath(rootPath);
        var template = Path.GetFullPath(templatePath);
        if (!Directory.Exists(root))
            throw new ArgumentException($"root directory does not exist: {root}", nameof(rootPath));
        if (!Directory.Exists(template))
            throw new ArgumentException($"template directory does not exist: {template}", nameof(templatePath));
        var mountPoint = Path.GetPathRoot(root)
            ?? throw new ArgumentException("cannot determine the volume of the root.", nameof(rootPath));
        if (!string.Equals(mountPoint, Path.GetPathRoot(template), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("root and template must be on the same volume.", nameof(templatePath));
        var relativeRoot = Path.GetRelativePath(mountPoint, root);
        var relativeTemplate = Path.GetRelativePath(mountPoint, template);
        if (string.Equals(relativeRoot, ".", StringComparison.Ordinal)
            || relativeTemplate.StartsWith(relativeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(relativeTemplate, relativeRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("template must be outside the target subtree.", nameof(templatePath));
        ValidateRefs(mountPoint);
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var image = RefsOfflineImage.Open(volume);
        image.Load();
        image.InPlaceMode = options.InPlace;
        image.CollectChanges = options.MapOutputPath is not null;
        image.ResolveTemplateAndRoot(mountPoint, root, template);
        image.PatchTarget(mountPoint, root, write: !options.DryRun);
        if (!options.DryRun && options.MapOutputPath is not null)
        {
            await RefsOfflineImage.WriteMapAsync(Path.GetFullPath(options.MapOutputPath), mountPoint, image.Changes,
                cancellationToken).ConfigureAwait(false);
        }
        if (!options.DryRun)
            image.WriteBack();
        return new OfflineRefsBatchResult(mountPoint, image.PatchedDirectories, image.PatchedEmbeddedFiles,
            image.PatchedBackingFiles, image.PatchedRecords, 0, image.DirtyPageCount, image.DirtyCheckpointCount,
            options.InPlace);
    }

    public static async Task<int> RestoreAclAsync(string mapPath, bool inPlace = false,
        CancellationToken cancellationToken = default)
    {
        var (mountPoint, entries) = await RefsOfflineImage.ReadMapAsync(Path.GetFullPath(mapPath), cancellationToken)
            .ConfigureAwait(false);
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var image = RefsOfflineImage.Open(volume);
        image.Load();
        image.InPlaceMode = inPlace;
        var restored = image.Restore(entries);
        image.WriteBack();
        return restored;
    }

    public static Task<OfflineRefsBatchResult> WriteMetadataAsync(string rootPath, RefsMetadataMutator mutator,
        bool inPlace = false, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        var root = Path.GetFullPath(rootPath);
        if (!Directory.Exists(root))
            throw new ArgumentException($"root directory does not exist: {root}", nameof(rootPath));
        var mountPoint = Path.GetPathRoot(root)
            ?? throw new ArgumentException("cannot determine the volume of the root.", nameof(rootPath));
        ValidateRefs(mountPoint);
        using var volume = RawVolume.LockAndDismount(mountPoint);
        var image = RefsOfflineImage.Open(volume);
        image.Load();
        image.InPlaceMode = inPlace;
        image.ResolveTarget(mountPoint, root);
        var mutated = image.PatchTargetMetadata(mutator, write: !dryRun);
        if (!dryRun)
            image.WriteBack();
        return Task.FromResult(new OfflineRefsBatchResult(mountPoint, image.PatchedDirectories, 0, 0, 0, mutated,
            image.DirtyPageCount, image.DirtyCheckpointCount, inPlace));
    }

    private static void ValidateRefs(string mountPoint)
    {
        var format = new DriveInfo(mountPoint).DriveFormat;
        if (!string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"volume {mountPoint} uses {format}; offline ReFS batch writes require ReFS.");
    }
}
