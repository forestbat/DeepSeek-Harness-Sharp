using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Dsh.Runtime;
using Microsoft.Win32.SafeHandles;

namespace Dsh.Sandbox;

/// <summary>Leases declared root access for an AppContainer SID and restores changes on disposal.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAclLease : IDisposable
{
    private const int ReadExecute = WindowsAclPlan.ReadExecute;
    private const int Modify = WindowsAclPlan.Modify;
    private const int Delete = WindowsAclPlan.Delete;
    private const int DeleteChild = WindowsAclPlan.DeleteChild;
    private const int WriteAccess = WindowsAclPlan.WriteAccess;
    private static readonly Lock AclGate = new();
    private static readonly Dictionary<string, WritableLabel> WritableLabels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<PersistentEntry> PersistentEntries = [];
    private static readonly Dictionary<GrantKey, PersistentEntry> PersistentGrants = [];
    private static readonly Dictionary<GrantKey, BatchPersistentEntry> PersistentBatchGrants = [];
    private static readonly List<BatchPersistentEntry> PersistentBatches = [];
    private static readonly Dictionary<SharedGrantKey, SharedEntry> SharedGrants = [];
    private static readonly SecurityIdentifier RestrictedPackages = new("S-1-15-2-2");
    private readonly List<Entry> _entries = [];
    private readonly List<WindowsAclBatchResult> _batchEntries = [];
    private readonly List<PersistentEntry> _persistentUsed = [];
    private readonly List<BatchPersistentEntry> _persistentBatchesUsed = [];
    private readonly List<SharedEntry> _sharedUsed = [];
    private readonly SecurityIdentifier _sid;
    private readonly bool _persistent;
    private bool _disposed;

    private WindowsAclLease(SecurityIdentifier sid, bool persistent)
    {
        _sid = sid;
        _persistent = persistent;
    }

    public static WindowsAclLease CreateBootstrap(nint sid, SandboxPolicy policy, CancellationToken cancellationToken)
    {
        var lease = new WindowsAclLease(new SecurityIdentifier(sid), policy.PersistentSandboxIdentity);
        try
        {
            // Bootstrap grants apply only to the executable and working-directory objects before the suspended process exists.
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var workdirGrant = policy.Writable.Concat(policy.Readable).FirstOrDefault(grant => grant.Ephemeral
                && string.Equals(Path.GetFullPath(grant.Source), Path.GetFullPath(policy.WorkingDirectory),
                    StringComparison.OrdinalIgnoreCase));
            var ephemeralWorkdir = workdirGrant is not null;
            GrantObject(policy.Executable, false, false);
            if (!StringComparer.OrdinalIgnoreCase.Equals(policy.Executable, policy.WorkingDirectory))
                GrantObject(policy.WorkingDirectory, ephemeralWorkdir, workdirGrant?.Durable == true);
            return lease;

            void GrantObject(string path, bool ephemeral, bool durable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SandboxPolicy.Contains(windows, path))
                    return;
                lease.Grant(path, ReadExecute, 0, false, false, ephemeral, inheritToChildren: false, cancellationToken, durable);
            }
        }
        catch (Exception creationFailure)
        {
            try { lease.Abort(); }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Creating and cleaning up the AppContainer filesystem grants failed.", creationFailure, cleanupFailure);
            }
            throw;
        }
    }

    public void Apply(SandboxPolicy policy, CancellationToken cancellationToken)
    {
        var plan = WindowsAclPlan.Create(policy);
        foreach (var entry in plan.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Ancestor)
            {
                GrantAncestor(entry, cancellationToken);
                continue;
            }
            if (entry.Directory && !entry.Ephemeral && !entry.Writable
                && Entry.HasRestrictedPackageReadFor(entry.Path, _sid))
                continue;
            if (ShouldBatch(entry))
                GrantBatch(entry, cancellationToken);
            else
                Grant(entry.Path, entry.Access, entry.DeniedAccess, entry.Directory, entry.Writable,
                    entry.Ephemeral, entry.Ephemeral && entry.Directory, cancellationToken, entry.Durable);
        }
    }

    private static bool ShouldBatch(WindowsAclPlanEntry entry)
    {
        if (!entry.Directory || entry.Ephemeral)
            return false;
        if (entry.Writable && (entry.Access != Modify || entry.DeniedAccess != 0))
            return false;
        if (!entry.Writable && (entry.Access & ~entry.DeniedAccess) != ReadExecute)
            return false;
        var path = Path.GetFullPath(entry.Path);
        var root = Path.GetPathRoot(path);
        if (root is null || root.Length != 3)
            return false;
        try
        {
            var format = new DriveInfo(root).DriveFormat;
            return string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase)
                || string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void GrantBatch(WindowsAclPlanEntry entry, CancellationToken cancellationToken)
    {
        if (!_persistent)
        {
            var result = WindowsAclBatchPlanner.ApplyDirectory(entry.Path, _sid,
                entry.Access & ~entry.DeniedAccess, entry.Writable, cancellationToken);
            _batchEntries.Add(result);
            return;
        }
        var accessMask = entry.Access & ~entry.DeniedAccess;
        var key = new GrantKey(entry.Path, entry.Access, entry.DeniedAccess, entry.Directory, entry.Writable);
        lock (AclGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PersistentBatchGrants.TryGetValue(key, out var existing))
            {
                existing.Users++;
                _persistentBatchesUsed.Add(existing);
                if (existing.UsnCursor is { } cursor)
                    WindowsAclBatchPlanner.RepairFromUsn(entry.Path, _sid, accessMask, cursor, cancellationToken);
                return;
            }
            var result = WindowsAclBatchPlanner.ApplyDirectory(entry.Path, _sid, accessMask,
                lowIntegrityLabel: entry.Writable, cancellationToken);
            try
            {
                WindowsAclUsnCursor? cursor = string.Equals(
                    new DriveInfo(Path.GetPathRoot(Path.GetFullPath(entry.Path))!).DriveFormat,
                    "NTFS", StringComparison.OrdinalIgnoreCase)
                    ? WindowsAclUsnJournal.TryQuery(entry.Path)
                    : null;
                var record = new BatchPersistentEntry(key, result, cursor);
                PersistentBatchGrants.Add(key, record);
                PersistentBatches.Add(record);
                _persistentBatchesUsed.Add(record);
            }
            catch
            {
                WindowsAclBatchPlanner.Restore(result);
                throw;
            }
        }
    }

    private void GrantAncestor(WindowsAclPlanEntry entry, CancellationToken cancellationToken)
    {
        var key = new GrantKey(entry.Path, entry.Access, entry.DeniedAccess, entry.Directory, entry.Writable);
        var sharedKey = new SharedGrantKey(key, _sid.Value);
        lock (AclGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SharedGrants.TryGetValue(sharedKey, out var existing))
            {
                existing.Users++;
                _sharedUsed.Add(existing);
                return;
            }
            var aclEntry = new Entry(entry.Path, persistent: false);
            try
            {
                aclEntry.GrantUnderLock(_sid, entry.Access, entry.DeniedAccess, entry.Directory, entry.Writable,
                    inheritToChildren: false, cancellationToken);
            }
            catch (Exception error) when (error is UnauthorizedAccessException
                or System.ComponentModel.Win32Exception { NativeErrorCode: 5 })
            {
                // Non-elevated hosts cannot stamp ancestors such as C:\Users; keep the rest of the sandbox usable.
                return;
            }
            var record = new SharedEntry(sharedKey, aclEntry);
            SharedGrants.Add(sharedKey, record);
            _sharedUsed.Add(record);
        }
    }

    private void Grant(string path, int access, int deniedAccess, bool directory, bool writable,
        bool ephemeral, bool inheritToChildren, CancellationToken cancellationToken, bool durable = false)
    {
        if (_persistent && !ephemeral)
        {
            GrantPersistent(path, access, deniedAccess, directory, writable, inheritToChildren, cancellationToken);
            return;
        }
        var entry = new Entry(path, persistent: false, ephemeral, durable);
        _entries.Add(entry);
        entry.Grant(_sid, access, deniedAccess, directory, writable, inheritToChildren, cancellationToken);
    }

    private void GrantPersistent(string path, int access, int deniedAccess, bool directory, bool writable,
        bool inheritToChildren, CancellationToken cancellationToken)
    {
        var key = new GrantKey(path, access, deniedAccess, directory, writable);
        lock (AclGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PersistentGrants.TryGetValue(key, out var existing))
            {
                existing.Users++;
                _persistentUsed.Add(existing);
                return;
            }
            var entry = new Entry(path, persistent: true);
            try { entry.GrantUnderLock(_sid, access, deniedAccess, directory, writable, inheritToChildren, cancellationToken); }
            catch (Exception grantFailure)
            {
                try { entry.RemoveUnderLock(_sid); }
                catch (Exception rollbackFailure)
                {
                    throw new AggregateException("Applying and rolling back the persistent AppContainer grant failed.", grantFailure, rollbackFailure);
                }
                throw;
            }
            var record = new PersistentEntry(key, entry);
            PersistentGrants.Add(key, record);
            PersistentEntries.Add(record);
            _persistentUsed.Add(record);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        List<Exception>? failures = null;
        RestoreBatchResults(_batchEntries.AsEnumerable().Reverse(), ref failures);
        ReleaseShared(ref failures);
        for (var index = _entries.Count - 1; index >= 0; index--)
        {
            try { _entries[index].Remove(_sid); }
            catch (Exception exception) { (failures ??= []).Add(exception); }
        }
        if (failures is not null)
            throw new AggregateException("Removing the AppContainer filesystem grants failed.", failures);
    }

    /// <summary>Rolls back a launch that failed before running, removing only grants this lease created.</summary>
    public void Abort()
    {
        if (!_persistent)
        {
            Dispose();
            return;
        }
        if (_disposed)
            return;
        _disposed = true;
        List<Exception>? failures = null;
        lock (AclGate)
        {
            List<Exception>? removeFailures = null;
            RestoreBatchResults(_batchEntries.AsEnumerable().Reverse(), ref removeFailures);
            ReleaseShared(ref removeFailures);
            for (var index = _entries.Count - 1; index >= 0; index--)
            {
                try { _entries[index].Remove(_sid); }
                catch (Exception exception) { (removeFailures ??= []).Add(exception); }
            }
            for (var index = _persistentUsed.Count - 1; index >= 0; index--)
            {
                var record = _persistentUsed[index];
                if (--record.Users > 0)
                    continue;
                PersistentGrants.Remove(record.Key);
                PersistentEntries.Remove(record);
                if (!record.Entry.AddedByLease)
                    continue;
                try { record.Entry.RemoveUnderLock(record.Entry.GrantedSid); }
                catch (Exception exception) { (failures ??= []).Add(exception); }
            }
            var persistentBatchResults = new List<WindowsAclBatchResult>();
            for (var index = _persistentBatchesUsed.Count - 1; index >= 0; index--)
            {
                var record = _persistentBatchesUsed[index];
                if (--record.Users > 0)
                    continue;
                PersistentBatchGrants.Remove(record.Key);
                PersistentBatches.Remove(record);
                persistentBatchResults.Add(record.Result);
            }
            RestoreBatchResults(persistentBatchResults, ref failures);
            _persistentBatchesUsed.Clear();
            _persistentUsed.Clear();
            if (removeFailures is not null)
                (failures ??= []).AddRange(removeFailures);
        }
        if (failures is not null)
            throw new AggregateException("Rolling back the AppContainer filesystem grants failed.", failures);
    }

    /// <summary>Removes every persistent grant retained for this host process.</summary>
    public static void RemovePersistentGrants()
    {
        lock (AclGate)
        {
            List<Exception>? failures = null;
            for (var index = PersistentEntries.Count - 1; index >= 0; index--)
            {
                try { PersistentEntries[index].Entry.RemoveUnderLock(PersistentEntries[index].Entry.GrantedSid); }
                catch (Exception exception) { (failures ??= []).Add(exception); }
            }
            RestoreBatchResults(PersistentBatches.AsEnumerable().Reverse().Select(record => record.Result), ref failures);
            PersistentEntries.Clear();
            PersistentGrants.Clear();
            PersistentBatches.Clear();
            PersistentBatchGrants.Clear();
            if (failures is not null)
                throw new AggregateException("Removing the persistent AppContainer filesystem grants failed.", failures);
        }
    }

    private static void RestoreBatchResults(IEnumerable<WindowsAclBatchResult> results, ref List<Exception>? failures)
    {
        var batches = results.ToArray();
        if (batches.Length == 0)
            return;
        try
        {
            WindowsAclBatchPlanner.RestoreMany(batches);
        }
        catch (Exception exception)
        {
            (failures ??= []).Add(exception);
        }
    }

    private readonly record struct GrantKey(string Path, int Access, int DeniedAccess, bool Directory, bool Writable);
    private readonly record struct SharedGrantKey(GrantKey Grant, string Sid);

    private sealed class SharedEntry(SharedGrantKey key, Entry entry)
    {
        public SharedGrantKey Key { get; } = key;
        public Entry Entry { get; } = entry;
        public int Users { get; set; } = 1;
    }

    private sealed class PersistentEntry(GrantKey key, Entry entry)
    {
        public GrantKey Key { get; } = key;
        public Entry Entry { get; } = entry;
        public int Users { get; set; } = 1;
    }

    private sealed class BatchPersistentEntry(GrantKey key, WindowsAclBatchResult result, WindowsAclUsnCursor? usnCursor)
    {
        public GrantKey Key { get; } = key;
        public WindowsAclBatchResult Result { get; } = result;
        public WindowsAclUsnCursor? UsnCursor { get; } = usnCursor;
        public int Users { get; set; } = 1;
    }

    private void ReleaseShared(ref List<Exception>? failures)
    {
        lock (AclGate)
        {
            for (var index = _sharedUsed.Count - 1; index >= 0; index--)
            {
                var record = _sharedUsed[index];
                if (--record.Users > 0)
                    continue;
                SharedGrants.Remove(record.Key);
                try { record.Entry.RemoveUnderLock(record.Entry.GrantedSid); }
                catch (Exception exception) { (failures ??= []).Add(exception); }
            }
            _sharedUsed.Clear();
        }
    }

    private sealed class WritableLabel(byte[]? original)
    {
        public byte[]? Original { get; } = original;
        public int Owners { get; set; } = 1;
    }

    private sealed class Entry(string path, bool persistent, bool ephemeral = false, bool durable = false)
    {
        private readonly bool _persistent = persistent;
        private readonly bool _ephemeral = ephemeral;
        private readonly bool _durable = durable;
        private WritableLabel? _label;
        private bool _sidGranted;
        private bool _preexisting;
        private SecurityIdentifier? _grantedSid;
        private RawAcl? _unprotectedAcl;

        public SecurityIdentifier GrantedSid => _grantedSid!;
        public bool AddedByLease => !_preexisting;

        public void Grant(SecurityIdentifier sid, int access, int deniedAccess, bool directory, bool writable,
            bool inheritToChildren, CancellationToken cancellationToken)
        {
            // Serialize native read/modify/write so concurrent leases retain each other's SID grants.
            lock (AclGate)
                GrantUnderLock(sid, access, deniedAccess, directory, writable, inheritToChildren, cancellationToken);
        }

        public void GrantUnderLock(SecurityIdentifier sid, int access, int deniedAccess, bool directory, bool writable,
            bool inheritToChildren, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var handle = WindowsAclNative.OpenSecurityHandle(path, writable);
            var acl = ReadAcl(handle, out var controlFlags);
            // LPAC excludes ALL APPLICATION PACKAGES; reuse only existing restricted-package read inheritance.
            if (!writable && directory && access == ReadExecute && HasRestrictedPackageReadAccess(acl, sid))
            {
                _grantedSid = sid;
                return;
            }
            var originalAcl = acl;
            var candidate = WindowsAclEditor.Clone(acl);
            acl = WindowsAclEditor.SetSidAccess(candidate, sid, access, deniedAccess,
                inheritToChildren && directory, out var unprotectedAcl);
            if ((_persistent || _durable) && unprotectedAcl is null && WindowsAclEditor.Same(originalAcl, acl))
            {
                _sidGranted = true;
                _preexisting = true;
                _grantedSid = sid;
                if (writable)
                    EnsureWritableLabel(handle, directory);
                return;
            }
            _unprotectedAcl = unprotectedAcl;
            _sidGranted = true;
            _grantedSid = sid;
            // Windows propagates inheritable ACEs; protected descendants can still reject actual process access.
            WindowsAclNative.WriteDacl(handle, acl, controlFlags,
                _unprotectedAcl is not null ? WindowsAclNative.DaclControl.Protect : WindowsAclNative.DaclControl.Preserve,
                "Cannot write the AppContainer filesystem grant DACL.", preserveAutoInherit: !_ephemeral);
            if (!writable)
                return;
            EnsureWritableLabel(handle, directory);
        }

        private void EnsureWritableLabel(SafeFileHandle handle, bool directory)
        {
            if (WritableLabels.TryGetValue(path, out var shared))
            {
                shared.Owners++;
                _label = shared;
                return;
            }
            var originalLabel = WindowsAclNative.ReadLabel(handle, "Cannot read the AppContainer writable label.");
            var label = WindowsAclNative.LowIntegrityLabelSacl(directory);
            if (SameBytes(originalLabel, label))
                return;
            _label = new WritableLabel(originalLabel);
            WritableLabels.Add(path, _label);
            WindowsAclNative.WriteLabelBytes(handle, label, "Cannot apply the AppContainer writable label.");
        }

        private static bool HasRestrictedPackageReadAccess(RawAcl acl, SecurityIdentifier sid)
        {
            const uint genericRead = 0x80000000, genericExecute = 0x20000000;
            const uint allowedReadMask = ReadExecute | genericRead | genericExecute;
            const uint fileGenericRead = 0x120089, fileGenericExecute = 0x1200a0;
            uint self = 0, files = 0, directories = 0;
            for (var index = 0; index < acl.Count; index++)
            {
                if (acl[index] is not CommonAce ace || ace.IsCallback || ace.AceQualifier != AceQualifier.AccessAllowed
                    || ace.SecurityIdentifier == sid)
                    return false;
                if (ace.SecurityIdentifier != RestrictedPackages)
                    continue;
                var mask = unchecked((uint)ace.AccessMask);
                if ((mask & ~allowedReadMask) != 0)
                    return false;
                if ((mask & genericRead) != 0)
                    mask |= fileGenericRead;
                if ((mask & genericExecute) != 0)
                    mask |= fileGenericExecute;
                if ((ace.AceFlags & AceFlags.InheritOnly) == 0)
                    self |= mask;
                if ((ace.AceFlags & AceFlags.NoPropagateInherit) != 0)
                    continue;
                if ((ace.AceFlags & AceFlags.ObjectInherit) != 0)
                    files |= mask;
                if ((ace.AceFlags & AceFlags.ContainerInherit) != 0)
                    directories |= mask;
            }
            return (self & files & directories & ReadExecute) == ReadExecute;
        }

        internal static bool HasRestrictedPackageReadFor(string path, SecurityIdentifier sid)
        {
            using var handle = WindowsAclNative.OpenSecurityHandle(path, false);
            var acl = ReadAcl(handle, out _);
            return HasRestrictedPackageReadAccess(acl, sid);
        }

        private static bool SameBytes(byte[]? first, byte[]? second)
            => first is not null && second is not null && first.AsSpan().SequenceEqual(second);

        public unsafe void Remove(SecurityIdentifier sid)
        {
            lock (AclGate)
                RemoveUnderLock(sid);
        }

        public unsafe void RemoveUnderLock(SecurityIdentifier sid)
        {
            if (_durable)
            {
                if (_label is { } durableLabel)
                {
                    if (--durableLabel.Owners == 0)
                        WritableLabels.Remove(path);
                    _label = null;
                }
                return;
            }
            var restoreLabel = false;
            var originalLabel = _label?.Original;
            if (_label is { } owned)
            {
                restoreLabel = --owned.Owners == 0;
                if (restoreLabel)
                    WritableLabels.Remove(path);
                _label = null;
            }
            if ((!_sidGranted && !restoreLabel) || !File.Exists(path) && !Directory.Exists(path))
                return;
            using var handle = WindowsAclNative.OpenSecurityHandle(path, restoreLabel);
            if (_sidGranted)
            {
                var acl = ReadAcl(handle, out var controlFlags);
                var removedGrant = false;
                for (var index = acl.Count - 1; index >= 0; index--)
                    if (acl[index] is KnownAce ace && ace.SecurityIdentifier == sid)
                    {
                        acl.RemoveAce(index);
                        removedGrant = true;
                    }
                if (removedGrant || _unprotectedAcl is not null)
                {
                    WindowsAclEditor.RestoreInheritedAces(acl, _unprotectedAcl);
                    WindowsAclNative.WriteDacl(handle, acl, controlFlags,
                        _unprotectedAcl is not null ? WindowsAclNative.DaclControl.Inherit : WindowsAclNative.DaclControl.Preserve,
                        "Cannot write the AppContainer filesystem grant DACL.", preserveAutoInherit: !_ephemeral);
                }
            }
            if (restoreLabel)
                WindowsAclNative.WriteLabelBytes(handle, originalLabel, "Cannot apply or remove the AppContainer filesystem grant.");
        }

        private static RawAcl ReadAcl(SafeFileHandle handle, out ushort controlFlags)
            => WindowsAclNative.ReadDacl(handle, out controlFlags, "Cannot read the AppContainer filesystem grant DACL.",
                "An AppContainer filesystem grant requires an explicit ACL.")!;
    }
}
