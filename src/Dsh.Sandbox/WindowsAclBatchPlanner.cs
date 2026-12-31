using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using Dsh.NtfsOffline;
using Dsh.Runtime;
using Microsoft.Win32.SafeHandles;

namespace Dsh.Sandbox;

[SupportedOSPlatform("windows")]
internal sealed record WindowsAclBatchChange(FileIdentity FileId, bool IsDirectory, string RelativePath, byte[]? OldDacl,
    ushort OldControlFlags);

[SupportedOSPlatform("windows")]
internal sealed record WindowsAclBatchResult(string RootPath, FileIdentity RootFileId, bool IsRefs,
    IReadOnlyList<WindowsAclBatchChange> Changes, byte[]? OldRootLabel, bool LabelModified);

/// <summary>Online NTFS/ReFS ACL batch planner using directory index file identities and parallel NtSetSecurityObject calls.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsAclBatchPlanner
{
    private static readonly TimeSpan CacheCheckpointInterval = TimeSpan.FromSeconds(1);
    private readonly record struct AclTarget(FileIdentity FileId, bool IsDirectory, string Relative);

    public static WindowsAclBatchResult ApplyDirectory(string rootPath, SecurityIdentifier sid, int accessMask,
        bool lowIntegrityLabel, CancellationToken cancellationToken)
        => ApplyDirectoryAsync(rootPath, sid, accessMask, lowIntegrityLabel, cancellationToken).GetAwaiter().GetResult();

    private static async Task<WindowsAclBatchResult> ApplyDirectoryAsync(string rootPath, SecurityIdentifier sid,
        int accessMask, bool lowIntegrityLabel, CancellationToken cancellationToken)
    {
        rootPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException(rootPath);
        var mountPoint = Path.GetPathRoot(rootPath)
            ?? throw new ArgumentException("root path has no volume root", nameof(rootPath));
        var format = new DriveInfo(mountPoint).DriveFormat;
        var isRefs = string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase);
        if (!isRefs && !string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"online batch ACL planning is not supported on {format}.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IAsyncEnumerable<IndexedDirectory> directories;
        Task<IDirectoryIndex>? indexCompletion = null;
        FileIdentity? knownRootFileId = null;
        if (isRefs)
            (directories, indexCompletion) = RefsDirectoryIndex.StreamWithResultAsync(rootPath, operation.Token);
        else
        {
            directories = NtfsDirectoryIndex.StreamPlannerAsync(rootPath, operation.Token);
            knownRootFileId = FileIdentity.FromNtfs(AclTemplate.GetFileId(rootPath));
        }
        using var hint = OpenVolumeHint(rootPath);
        var changes = new ConcurrentBag<WindowsAclBatchChange>();
        var channel = Channel.CreateUnbounded<IReadOnlyList<AclTarget>>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true,
        });
        var seen = new HashSet<FileIdentity>();
        var producer = ProduceTargetsAsync(directories, isRefs, knownRootFileId, indexCompletion, seen,
            channel.Writer, operation.Token);
        var consumer = Parallel.ForEachAsync(channel.Reader.ReadAllAsync(operation.Token), new ParallelOptions
        {
            CancellationToken = operation.Token,
            MaxDegreeOfParallelism = Environment.ProcessorCount,
        }, (batch, token) =>
        {
            foreach (var target in batch)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var handle = OpenById(hint, target.FileId, target.IsDirectory, isRefs);
                    ApplyToHandle(handle, target.IsDirectory, sid, accessMask, out var oldDacl, out var oldControlFlags,
                        preserveAutoInherit: false);
                    changes.Add(new WindowsAclBatchChange(target.FileId, target.IsDirectory, target.Relative, oldDacl,
                        oldControlFlags));
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException(
                        $"{target.Relative} dir={target.IsDirectory} id=0x{target.FileId.High:x}:0x{target.FileId.Low:x}: {error.Message}",
                        error);
                }
            }
            return ValueTask.CompletedTask;
        });
        using var cancelOnConsumerFailure = consumer.ContinueWith(static (task, state) =>
        {
            if (task.IsFaulted || task.IsCanceled)
                ((CancellationTokenSource)state!).Cancel();
        }, operation, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        CancellationTokenSource? checkpointCancellation = null;
        Task? checkpointTask = null;
        if (isRefs && indexCompletion is not null)
        {
            checkpointCancellation = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            checkpointTask = RunReFsCacheCheckpointAsync(rootPath, indexCompletion, checkpointCancellation.Token);
        }
        try
        {
            await Task.WhenAll(producer, consumer).ConfigureAwait(false);
            await StopCheckpointAsync(checkpointCancellation, checkpointTask).ConfigureAwait(false);
            if (isRefs)
                TryCheckpointReFsCache(rootPath);
        }
        catch
        {
            operation.Cancel();
            try { await Task.WhenAll(producer, consumer).ConfigureAwait(false); }
            catch (Exception)
            {
            }
            await StopCheckpointAsync(checkpointCancellation, checkpointTask).ConfigureAwait(false);
            RestoreChanges(rootPath, changes.ToArray(), isRefs);
            throw;
        }
        var rootFileId = knownRootFileId
            ?? FileIdentity.FromRefs(checked((ulong)((RefsDirectoryIndex)await indexCompletion!.ConfigureAwait(false)).RootOid));
        byte[]? oldRootLabel = null;
        if (lowIntegrityLabel)
        {
            try
            {
                oldRootLabel = ApplyLowLabel(hint, rootFileId, isRefs);
            }
            catch
            {
                RestoreChanges(rootPath, changes.ToArray(), isRefs);
                throw;
            }
        }
        var result = new WindowsAclBatchResult(rootPath, rootFileId, isRefs,
            changes.OrderBy(change => change.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray(), oldRootLabel,
            lowIntegrityLabel);
        return result;
    }

    private static async Task ProduceTargetsAsync(IAsyncEnumerable<IndexedDirectory> directories, bool isRefs,
        FileIdentity? knownRootFileId, Task<IDirectoryIndex>? indexCompletion, HashSet<FileIdentity> seen,
        ChannelWriter<IReadOnlyList<AclTarget>> writer, CancellationToken cancellationToken)
    {
        try
        {
            if (knownRootFileId is { } root)
            {
                seen.Add(root);
                await writer.WriteAsync([new AclTarget(root, true, ".")], cancellationToken).ConfigureAwait(false);
            }
            await foreach (var directory in directories.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                List<AclTarget>? batch = null;
                foreach (var entry in directory.Entries)
                {
                    if (entry.FileId.IsEmpty || (entry.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (!seen.Add(entry.FileId))
                        continue;
                    var path = directory.RelativePath == "." ? entry.Name
                        : directory.RelativePath + "\\" + entry.Name;
                    (batch ??= []).Add(new AclTarget(entry.FileId, entry.IsDirectory, path));
                }
                if (batch is not null)
                    await writer.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
            }
            if (isRefs)
            {
                var index = await indexCompletion!.ConfigureAwait(false);
                var refsRoot = FileIdentity.FromRefs(checked((ulong)((RefsDirectoryIndex)index).RootOid));
                if (seen.Add(refsRoot))
                    await writer.WriteAsync([new AclTarget(refsRoot, true, ".")], cancellationToken).ConfigureAwait(false);
            }
            writer.TryComplete();
        }
        catch (Exception error)
        {
            writer.TryComplete(error);
            throw;
        }
    }

    private static async Task RunReFsCacheCheckpointAsync(string rootPath, Task indexCompletion,
        CancellationToken cancellationToken)
    {
        try
        {
            await indexCompletion.ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }
        using var timer = new PeriodicTimer(CacheCheckpointInterval);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!TryCheckpointReFsCache(rootPath))
                return;
            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task StopCheckpointAsync(CancellationTokenSource? cancellation, Task? task)
    {
        if (cancellation is null)
            return;
        cancellation.Cancel();
        if (task is not null)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception)
            {
            }
        }
        cancellation.Dispose();
    }

    private static bool TryCheckpointReFsCache(string rootPath)
    {
        try
        {
            rootPath = Path.GetFullPath(rootPath);
            var mountPoint = Path.GetPathRoot(rootPath)!;
            var cachePath = DirectoryIndexCache.GetCachePath(rootPath);
            if (!DirectoryIndexCache.TryGetCursor(cachePath, out var journalId, out var nextUsn))
                return false;
            if (RefsUsnJournal.TryQuery(mountPoint) is not { } cursor)
                return false;
            if (journalId != cursor.JournalId || nextUsn > cursor.NextUsn || nextUsn < cursor.LowestValidUsn)
                return false;
            if (nextUsn == cursor.NextUsn)
                return true;
            var changes = RefsUsnJournal.ReadChanges(mountPoint,
                new RefsUsnJournal.Cursor(journalId, nextUsn, cursor.LowestValidUsn), cursor.NextUsn);
            return changes is not null && changes.Count == 0
                && DirectoryIndexCache.TryAdvanceCursor(cachePath, journalId, cursor.NextUsn);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    public static void Restore(WindowsAclBatchResult result)
        => RestoreCoreAsync(result, CancellationToken.None, Environment.ProcessorCount).GetAwaiter().GetResult();

    internal static void RestoreMany(IReadOnlyList<WindowsAclBatchResult> results)
        => RestoreManyAsync(results, CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task RestoreManyAsync(IReadOnlyList<WindowsAclBatchResult> results,
        CancellationToken cancellationToken = default)
    {
        if (results.Count == 0)
            return;
        var groups = PartitionOverlapping(results);
        var degree = Math.Max(1, Environment.ProcessorCount / Math.Max(1, groups.Count));
        var failures = new ConcurrentBag<Exception>();
        await Parallel.ForEachAsync(groups, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(groups.Count, Environment.ProcessorCount)),
        }, async (group, token) =>
        {
            foreach (var result in group)
            {
                try
                {
                    await RestoreCoreAsync(result, token, degree).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    failures.Add(error);
                }
            }
        }).ConfigureAwait(false);
        if (!failures.IsEmpty)
            throw new AggregateException("Restoring AppContainer batch grants failed.", failures);
    }

    private static List<List<WindowsAclBatchResult>> PartitionOverlapping(IReadOnlyList<WindowsAclBatchResult> results)
    {
        var groups = new List<List<WindowsAclBatchResult>>();
        foreach (var result in results)
        {
            var group = groups.FirstOrDefault(existing => existing.Any(other =>
                SandboxPolicy.Contains(other.RootPath, result.RootPath)
                || SandboxPolicy.Contains(result.RootPath, other.RootPath)));
            if (group is null)
                groups.Add([result]);
            else
                group.Add(result);
        }
        return groups;
    }

    private static async Task RestoreCoreAsync(WindowsAclBatchResult result, CancellationToken cancellationToken,
        int maxDegree)
    {
        if (!Directory.Exists(result.RootPath) && !File.Exists(result.RootPath))
            return;
        CancellationTokenSource? checkpointCancellation = null;
        Task? checkpointTask = null;
        if (result.IsRefs)
        {
            checkpointCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            checkpointTask = RunReFsCacheCheckpointAsync(result.RootPath, Task.CompletedTask,
                checkpointCancellation.Token);
        }
        try
        {
            await RestoreChangesAsync(result.RootPath, result.Changes, result.IsRefs, maxDegree, cancellationToken)
                .ConfigureAwait(false);
            if (result.LabelModified)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var hint = OpenVolumeHint(result.RootPath);
                using var handle = OpenById(hint, result.RootFileId, true, result.IsRefs);
                RestoreLowLabel(handle, result.OldRootLabel);
            }
            await StopCheckpointAsync(checkpointCancellation, checkpointTask).ConfigureAwait(false);
            if (result.IsRefs)
                TryCheckpointReFsCache(result.RootPath);
        }
        catch
        {
            await StopCheckpointAsync(checkpointCancellation, checkpointTask).ConfigureAwait(false);
            throw;
        }
    }

    private static void RestoreChanges(string rootPath, IReadOnlyList<WindowsAclBatchChange> changes, bool isRefs)
        => RestoreChangesAsync(rootPath, changes, isRefs, Environment.ProcessorCount, CancellationToken.None)
            .GetAwaiter().GetResult();

    private static async Task RestoreChangesAsync(string rootPath, IReadOnlyList<WindowsAclBatchChange> changes,
        bool isRefs, int maxDegree, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootPath) && !File.Exists(rootPath))
            return;
        using var hint = OpenVolumeHint(rootPath);
        var byDirectory = new Dictionary<string, List<WindowsAclBatchChange>>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            var parent = ParentRelative(change.RelativePath);
            if (!byDirectory.TryGetValue(parent, out var batch))
                byDirectory[parent] = batch = [];
            batch.Add(change);
        }
        await Parallel.ForEachAsync(byDirectory.Values, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = maxDegree,
        }, (batch, token) =>
        {
            token.ThrowIfCancellationRequested();
            foreach (var change in batch)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var handle = OpenById(hint, change.FileId, change.IsDirectory, isRefs);
                    RestoreToHandle(handle, change.OldDacl, change.OldControlFlags);
                }
                catch (IOException)
                {
                    // objects deleted during the sandbox lifetime no longer need restoration
                }
                catch (Win32Exception)
                {
                    // objects deleted during the sandbox lifetime no longer need restoration
                }
            }
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
    }

    private static string ParentRelative(string relative)
    {
        var separator = relative.LastIndexOf('\\');
        return separator <= 0 ? "." : relative[..separator];
    }

    public static int RepairFromUsn(string rootPath, SecurityIdentifier sid, int accessMask,
        WindowsAclUsnCursor cursor, CancellationToken cancellationToken)
        => RepairFromUsnAsync(rootPath, sid, accessMask, cursor, cancellationToken).GetAwaiter().GetResult();

    private static async Task<int> RepairFromUsnAsync(string rootPath, SecurityIdentifier sid, int accessMask,
        WindowsAclUsnCursor cursor, CancellationToken cancellationToken)
    {
        rootPath = Path.GetFullPath(rootPath);
        var changes = WindowsAclUsnJournal.Read(rootPath, cursor);
        var repaired = 0;
        using var hint = OpenVolumeHint(rootPath);
        await Parallel.ForEachAsync(changes, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Environment.ProcessorCount,
        }, (change, token) =>
        {
            token.ThrowIfCancellationRequested();
            var reason = change.Reason & ~0x80000000u;
            if (reason == 0 || (reason & ~0x00000800u) == 0)
                return ValueTask.CompletedTask;
            var record = unchecked((ulong)change.FileReferenceNumber);
            if (record == 0)
                return ValueTask.CompletedTask;
            try
            {
                var isDirectory = (change.FileAttributes & 0x10u) != 0;
                using var handle = OpenById(hint, FileIdentity.FromNtfs(record), isDirectory, isRefs: false);
                var path = FinalPath(handle);
                if (path is null || !SandboxPolicy.Contains(rootPath, path))
                    return ValueTask.CompletedTask;
                ApplyToHandle(handle, isDirectory, sid, accessMask, out _, out _);
                Interlocked.Increment(ref repaired);
            }
            catch (Win32Exception)
            {
                // deleted between the journal read and the open
            }
            catch (IOException)
            {
                // deleted between the journal read and the open
            }
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);
        return repaired;
    }

    private static void ApplyToHandle(SafeFileHandle handle, bool isDirectory, SecurityIdentifier sid, int accessMask,
        out byte[]? oldDaclBytes, out ushort oldControlFlags, bool preserveAutoInherit = true)
    {
        oldDaclBytes = WindowsAclNative.ReadAclBytes(handle, WindowsAclNative.DaclSecurityInformation,
            out oldControlFlags, "read the object DACL for online batch authorization.");
        RawAcl original;
        if (oldDaclBytes is null)
        {
            original = new RawAcl(GenericAcl.AclRevision, 4);
        }
        else
        {
            original = new RawAcl(oldDaclBytes, 0);
        }
        var updated = WindowsAclEditor.SetSidAccess(original, sid, accessMask, isDirectory);
        WindowsAclNative.WriteDacl(handle, updated, oldControlFlags, WindowsAclNative.DaclControl.Preserve,
            "cannot write the object DACL with NtSetSecurityObject.", preserveAutoInherit);
    }

    private static void RestoreToHandle(SafeFileHandle handle, byte[]? oldDaclBytes, ushort oldControlFlags)
    {
        WindowsAclNative.RestoreDacl(handle, oldDaclBytes, oldControlFlags,
            "cannot restore the object DACL with NtSetSecurityObject.");
    }

    private static byte[]? ApplyLowLabel(SafeFileHandle hint, FileIdentity rootFileId, bool isRefs)
    {
        using var handle = OpenById(hint, rootFileId, true, isRefs);
        var oldLabel = WindowsAclNative.ReadLabel(handle, "read the object integrity label.");
        WindowsAclNative.WriteLowIntegrityLabel(handle, directory: true, "write the low integrity label.");
        return oldLabel;
    }

    private static void RestoreLowLabel(SafeFileHandle handle, byte[]? label)
    {
        if (label is null)
            WindowsAclNative.ClearLabel(handle, "remove the object integrity label.");
        else
            WindowsAclNative.WriteLabelBytes(handle, label, "restore the object integrity label.");
    }

    private static SafeFileHandle OpenVolumeHint(string rootPath)
    {
        var handle = WindowsNative.CreateFileW(rootPath, 0x80, 7, 0, 3, 0x02000000 | 0x00200000, 0);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "open a volume hint for OpenFileById.");
        return handle;
    }

    private static SafeFileHandle OpenById(SafeFileHandle hint, FileIdentity fileId, bool isDirectory, bool isRefs)
    {
        var id = new WindowsNative.FileIdDescriptor
        {
            Size = (uint)Marshal.SizeOf<WindowsNative.FileIdDescriptor>(),
            Type = isRefs ? 2 : 0,
            FileId = unchecked((long)fileId.Low),
            HighFileId = unchecked((long)fileId.High),
        };
        var flags = 0x02000000u | 0x00200000u;
        var handle = WindowsNative.OpenFileById(hint, ref id, 0x40000 | 0x20000 | 0x80000 | 0x80, 7, 0, flags);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            throw new Win32Exception(error,
                $"open file ID 0x{fileId.High:x}{fileId.Low:x16} for online ACL update (Win32 error {error}).");
        }
        return handle;
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var builder = new System.Text.StringBuilder(1024);
        var length = WindowsNative.GetFinalPathNameByHandleW(handle, builder, (uint)builder.Capacity, 0);
        if (length >= builder.Capacity)
        {
            builder = new System.Text.StringBuilder((int)length + 1);
            length = WindowsNative.GetFinalPathNameByHandleW(handle, builder, (uint)builder.Capacity, 0);
        }
        if (length == 0 || length >= builder.Capacity)
            return null;
        var path = builder.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            path = path[4..];
        return path;
    }
}
