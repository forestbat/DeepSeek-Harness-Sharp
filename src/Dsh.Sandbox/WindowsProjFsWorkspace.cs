using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Dsh.NtfsOffline;
using Dsh.Transport;

namespace Dsh.Sandbox;

/// <summary>Projects one workspace directory into a disposable ProjFS virtualization root for AppContainer scripts.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsProjFsWorkspace : IDisposable
{
    private const int NewFileCreated = 0x4;
    private const int FileOverwritten = 0x8;
    private const int PreDelete = 0x10;
    private const int PreRename = 0x20;
    private const int PreSetHardlink = 0x40;
    private const int FileRenamed = 0x80;
    private const int ClosedModified = 0x400;
    private const int PreConvertToFull = 0x1000;
    private const uint NotificationMask = NewFileCreated | FileOverwritten | PreDelete | PreRename
        | PreSetHardlink | FileRenamed | ClosedModified | PreConvertToFull;
    private const int UpdateAllowDirtyMetadata = 0x1;
    private const int UpdateAllowDirtyData = 0x2;
    private const int UpdateAllowTombstone = 0x4;
    private const int UpdateAllowReadOnly = 0x20;

    private static readonly WindowsProjFsNative.StartEnumerationFn StartCallback = StartEnumeration;
    private static readonly WindowsProjFsNative.EndEnumerationFn EndCallback = EndEnumeration;
    private static readonly WindowsProjFsNative.GetEnumerationFn GetEnumerationCallback = GetEnumeration;
    private static readonly WindowsProjFsNative.GetPlaceholderInfoFn GetPlaceholderInfoCallback = GetPlaceholderInfo;
    private static readonly WindowsProjFsNative.GetFileDataFn GetFileDataCallback = GetFileData;
    private static readonly WindowsProjFsNative.QueryFileNameFn QueryFileNameCallback = QueryFileName;
    private static readonly WindowsProjFsNative.NotificationFn NotificationCallback = Notification;
    private static readonly WindowsProjFsNative.CancelCommandFn CancelCallback = static _ => { };

    private sealed class EnumerationState
    {
        public required (string Name, WindowsProjFsNative.FileBasicInfo Info)[] Entries { get; init; }
        public int Index { get; set; }
    }

    private readonly string _realRoot;
    private readonly string _viewRoot;
    private readonly bool _readOnly;
    private readonly bool _retainView;
    private readonly bool _existingRoot;
    private readonly string[] _denied;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<DirectoryIndexEntry>> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Name, WindowsProjFsNative.FileBasicInfo Info)[]> _enumerationEntries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WindowsProjFsNative.FileBasicInfo> _basicInfo = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _directoryStamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, BackingState> _knownBacking = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _indexInvalidated = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ProjFsMaterializedEntry> _materialized = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, EnumerationState> _enumerations = [];
    private readonly long _indexStartedUtcTicks;
    private IntPtr _instance;
    private GCHandle _context;
    private IntPtr _notificationMappings;
    private IntPtr _notificationRoot;
    private IntPtr _options;
    private FileSystemWatcher? _watcher;
    private bool _watcherHealthy;
    private bool _disposed;
    private bool _started;
    private string? _manifestPath;
    private FileStream? _viewLock;
    private readonly CancellationTokenSource _disposeSignal = new();
    private long _startEnumerations;
    private long _getEnumerations;
    private long _placeholderInfos;
    private long _fileDataCalls;
    private long _queryFileNames;
    private long _notifications;
    private long _populateTicks;
    private long _startTicks;
    private long _enumerationTicks;
    private long _placeholderTicks;
    private long _publishTicks;
    private long _populateCacheHits;
    private long _populateEnumerations;
    internal string CleanupMetrics { get; private set; } = string.Empty;

    private WindowsProjFsWorkspace(string realRoot, string viewRoot, bool readOnly, bool retainView, string[] denied,
        bool existingRoot = false)
    {
        _realRoot = realRoot;
        _viewRoot = viewRoot;
        _readOnly = readOnly;
        _retainView = retainView;
        _existingRoot = existingRoot;
        _denied = denied;
        _indexStartedUtcTicks = DateTime.UtcNow.Ticks;
        var rootInfo = DirectoryInfoBasic(realRoot);
        _basicInfo["."] = rootInfo;
    }

    internal Task BackgroundIndex { get; private set; } = Task.CompletedTask;

    private readonly record struct BackingState(long LastWriteTicks, long Length, bool IsDirectory, bool Missing = false);

    private async Task BuildBackgroundIndexAsync()
    {
        try
        {
            var root = Path.GetPathRoot(_realRoot)!;
            var directories = new DriveInfo(root).DriveFormat.ToUpperInvariant() switch
            {
                "NTFS" => NtfsDirectoryIndex.StreamAsync(_realRoot, _disposeSignal.Token),
                "REFS" => RefsDirectoryIndex.StreamAsync(_realRoot, _disposeSignal.Token),
                _ => throw new NotSupportedException("workspace filesystem is not NTFS or ReFS."),
            };
            await foreach (var directory in directories.ConfigureAwait(false))
                PublishIndexDirectory(directory.RelativePath, directory.Entries);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS background index failed: {error.Message}");
        }
        finally
        {
            lock (_gate)
                _indexInvalidated.Clear();
        }
    }

    private void PublishIndexDirectory(string relative, IReadOnlyList<DirectoryIndexEntry> sourceEntries)
    {
        var watch = Stopwatch.GetTimestamp();
        try
        {
            var key = NormalizeRelative(relative);
            long stamp = 0;
            if (!_watcherHealthy)
            {
                stamp = DirectoryStamp(key == "." ? _realRoot : Path.Combine(_realRoot, key));
                if (stamp > _indexStartedUtcTicks)
                    return;
            }
            lock (_gate)
            {
                if (_disposed || _directories.ContainsKey(key) || IsIndexInvalidatedLocked(key))
                    return;
                var entries = new List<DirectoryIndexEntry>(sourceEntries.Count);
                foreach (var entry in sourceEntries)
                {
                    if ((entry.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0)
                        continue;
                    entries.Add(entry);
                }
                _enumerationEntries[key] = BuildEnumerationEntries(entries);
                _directories[key] = entries;
                _directoryStamps[key] = stamp;
            }
        }
        finally
        {
            Interlocked.Add(ref _publishTicks, Stopwatch.GetTimestamp() - watch);
        }
    }

    private static long DirectoryStamp(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path).Ticks : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public string ViewRoot => _viewRoot;
    public string RealRoot => _realRoot;
    internal string Metrics =>
        $"start={Interlocked.Read(ref _startEnumerations)} enum={Interlocked.Read(ref _getEnumerations)} "
        + $"placeholder={Interlocked.Read(ref _placeholderInfos)} data={Interlocked.Read(ref _fileDataCalls)} "
        + $"query={Interlocked.Read(ref _queryFileNames)} notify={Interlocked.Read(ref _notifications)} "
        + $"populate_ms={Interlocked.Read(ref _populateTicks) * 1000 / Stopwatch.Frequency} "
        + $"start_ms={Interlocked.Read(ref _startTicks) * 1000 / Stopwatch.Frequency} "
        + $"enum_ms={Interlocked.Read(ref _enumerationTicks) * 1000 / Stopwatch.Frequency} "
        + $"placeholder_ms={Interlocked.Read(ref _placeholderTicks) * 1000 / Stopwatch.Frequency} "
        + $"publish_ms={Interlocked.Read(ref _publishTicks) * 1000 / Stopwatch.Frequency} "
        + $"cache_hits={Interlocked.Read(ref _populateCacheHits)} enumerated={Interlocked.Read(ref _populateEnumerations)} "
        + $"watcher={_watcherHealthy}";

    public static WindowsProjFsWorkspace? TryCreate(SandboxPolicy policy, string? viewRootParent = null,
        string? fixedViewRoot = null, bool retainView = false)
    {
        if (!policy.PersistentSandboxIdentity || policy.GuestOnlyWorkingDirectory)
            return null;
        if (!Directory.Exists(policy.WorkingDirectory))
            return null;
        var working = Path.GetFullPath(policy.WorkingDirectory);
        var temp = Path.GetFullPath(Path.GetTempPath());
        var viewParent = fixedViewRoot is not null
            ? Path.GetDirectoryName(Path.GetFullPath(fixedViewRoot))!
            : Path.GetFullPath(viewRootParent ?? temp);
        if (SandboxPolicy.Contains(viewParent, working))
            return null;
        var writable = policy.Writable.FirstOrDefault(grant => grant.IsDirectory
            && string.Equals(Path.GetFullPath(grant.Source), working, StringComparison.OrdinalIgnoreCase));
        var readable = writable is null
            ? policy.Readable.FirstOrDefault(grant => grant.IsDirectory
                && string.Equals(Path.GetFullPath(grant.Source), working, StringComparison.OrdinalIgnoreCase))
            : null;
        if (writable is null && readable is null)
            return null;
        var readOnly = writable is null;
        FileStream? viewLock = null;
        try
        {
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, "ProjectedFSLib.dll")))
                return null;
            var denied = policy.Denied
                .Where(path => SandboxPolicy.Contains(working, path))
                .Select(path => Path.GetFullPath(path))
                .ToArray();
            if (fixedViewRoot is not null)
            {
                if (!string.Equals(new DriveInfo(Path.GetPathRoot(viewParent)!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                    return null;
                var fixedRoot = Path.GetFullPath(fixedViewRoot);
                var fixedExisting = Directory.Exists(fixedRoot)
                    && Directory.EnumerateFileSystemEntries(fixedRoot).Any();
                OwnerOnlyFiles.EnsureDirectory(fixedRoot);
                return StartWorkspace(working, fixedRoot, readOnly, retainView, denied, fixedExisting);
            }
            if (!string.Equals(new DriveInfo(Path.GetPathRoot(viewParent)!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!ProjFsViewManifest.TryGetRootIdentity(working, out var volumeSerial, out var rootFileId))
                return null;
            var cachedRoot = ProjFsViewManifest.GetViewRoot(working, volumeSerial, rootFileId);
            var manifestPath = ProjFsViewManifest.GetManifestPath(cachedRoot);
            var lockPath = ProjFsViewManifest.GetLockPath(cachedRoot);
            var cacheDirectory = Path.GetDirectoryName(cachedRoot)!;
            OwnerOnlyFiles.EnsureDirectory(cacheDirectory);
            FileStream lockStream;
            try
            {
                lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                // Another live workspace owns this root's cache; use a private disposable view.
                var privateRoot = Path.Combine(viewParent, "dsh-projfs-" + Guid.NewGuid().ToString("N"));
                OwnerOnlyFiles.EnsureDirectory(privateRoot);
                return StartWorkspace(working, privateRoot, readOnly, retainView, denied);
            }
            viewLock = lockStream;
            var manifest = ProjFsViewManifest.TryLoad(manifestPath, working, volumeSerial, rootFileId);
            var reuse = manifest is not null && Directory.Exists(cachedRoot)
                && ProjFsViewManifest.Validate(working, manifest);
            if (!reuse)
            {
                if (Directory.Exists(cachedRoot))
                    ProjFsViewManifest.RetireView(cachedRoot, manifestPath);
                else if (File.Exists(manifestPath))
                    File.Delete(manifestPath);
                manifest = null;
                OwnerOnlyFiles.EnsureDirectory(cachedRoot);
            }
            StartBackgroundCleanup(cachedRoot, cacheDirectory);
            for (var attempt = 0; attempt < (reuse ? 2 : 1); attempt++)
            {
                var usingReuse = reuse && attempt == 0;
                var workspace = new WindowsProjFsWorkspace(working, cachedRoot, readOnly, true, denied, existingRoot: usingReuse);
                try
                {
                    workspace.Start();
                    workspace.EnableReuse(manifestPath, lockStream, usingReuse ? manifest?.Entries : null);
                    viewLock = null;
                    return workspace;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                    or InvalidDataException or System.ComponentModel.Win32Exception)
                {
                    workspace.Dispose();
                    if (!usingReuse)
                    {
                        ProjFsViewManifest.DeleteView(cachedRoot, null);
                        throw;
                    }
                    if (Directory.Exists(cachedRoot))
                        ProjFsViewManifest.RetireView(cachedRoot, manifestPath);
                    else if (File.Exists(manifestPath))
                        File.Delete(manifestPath);
                    manifest = null;
                    OwnerOnlyFiles.EnsureDirectory(cachedRoot);
                    StartBackgroundCleanup(cachedRoot, cacheDirectory);
                }
            }
            return null;
        }
        catch (Exception error) when (error is NotSupportedException or IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException or InvalidDataException)
        {
            viewLock?.Dispose();
            Trace.WriteLine($"ProjFS workspace fallback: {error.Message}");
            return null;
        }
    }

    private static void StartBackgroundCleanup(string activeViewRoot, string cacheDirectory)
    {
        _ = Task.Run(() =>
        {
            try
            {
                ProjFsViewManifest.PruneStaleViews(activeViewRoot);
                ProjFsViewManifest.DeleteRetiredViews(cacheDirectory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"ProjFS background cleanup failed: {error.Message}");
            }
        });
    }

    private static WindowsProjFsWorkspace? StartWorkspace(string working, string viewRoot, bool readOnly,
        bool retainView, string[] denied, bool existingRoot = false)
    {
        var workspace = new WindowsProjFsWorkspace(working, viewRoot, readOnly, retainView, denied, existingRoot);
        try
        {
            workspace.Start();
            return workspace;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private void EnableReuse(string manifestPath, FileStream viewLock,
        IReadOnlyDictionary<string, ProjFsMaterializedEntry>? entries)
    {
        _manifestPath = manifestPath;
        _viewLock = viewLock;
        if (entries is null)
            return;
        foreach (var (relative, entry) in entries)
            _materialized[relative] = entry;
    }

    public SandboxPolicy MapPolicy(SandboxPolicy policy)
    {
        var working = Path.GetFullPath(policy.WorkingDirectory);
        var writable = policy.Writable
            .Where(grant => !string.Equals(Path.GetFullPath(grant.Source), working, StringComparison.OrdinalIgnoreCase))
            .Select(MapNestedGrant)
            .ToList();
        var readable = new List<SandboxPath>();
        foreach (var grant in policy.Readable.Where(candidate =>
                     !string.Equals(Path.GetFullPath(candidate.Source), working, StringComparison.OrdinalIgnoreCase)))
        {
            var mapped = MapNestedGrant(grant);
            readable.Add(mapped);
            // Executables and runtime files inside the projected workspace must remain readable at their real paths too.
            if (!string.Equals(mapped.Source, grant.Source, StringComparison.OrdinalIgnoreCase))
                readable.Add(grant);
        }
        if (_readOnly)
            readable.Add(new SandboxPath(_viewRoot, _viewRoot, true) { RootOnly = false, Ephemeral = true, Durable = true });
        else
        {
            writable.Add(new SandboxPath(_viewRoot, _viewRoot, true) { RootOnly = false, Ephemeral = true, Durable = true });
            writable.Add(new SandboxPath(_realRoot, _realRoot, true) { RootOnly = true });
        }
        var denied = policy.Denied
            .Select(path => SandboxPolicy.Contains(_realRoot, Path.GetFullPath(path))
                ? Path.Combine(_viewRoot, RelativeFromPath(Path.GetFullPath(path), _realRoot))
                : path)
            .ToArray();
        var arguments = policy.Arguments.Select(MapArgument).ToArray();
        return policy with
        {
            Arguments = arguments,
            WorkingDirectory = _viewRoot,
            Writable = [.. writable],
            Readable = [.. readable],
            Denied = denied,
        };
    }

    private string MapArgument(string argument)
    {
        if (!Path.IsPathRooted(argument))
            return argument;
        string full;
        try
        {
            full = Path.GetFullPath(argument);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return argument;
        }
        if (!SandboxPolicy.Contains(_realRoot, full)
            || string.Equals(full, _realRoot, StringComparison.OrdinalIgnoreCase))
            return argument;
        return Path.Combine(_viewRoot, RelativeFromPath(full, _realRoot));
    }

    private SandboxPath MapNestedGrant(SandboxPath grant)
    {
        var source = Path.GetFullPath(grant.Source);
        if (!SandboxPolicy.Contains(_realRoot, source)
            || string.Equals(source, _realRoot, StringComparison.OrdinalIgnoreCase))
            return grant;
        var mapped = Path.Combine(_viewRoot, RelativeFromPath(source, _realRoot));
        var target = Path.GetFullPath(grant.Target);
        if (SandboxPolicy.Contains(_realRoot, target)
            && !string.Equals(target, _realRoot, StringComparison.OrdinalIgnoreCase))
            target = Path.Combine(_viewRoot, RelativeFromPath(target, _realRoot));
        return grant with { Source = mapped, Target = target };
    }

    private void Start()
    {
        if (!_existingRoot && (File.GetAttributes(_viewRoot) & FileAttributes.ReparsePoint) == 0)
        {
            var instanceId = Guid.NewGuid();
            var mark = WindowsProjFsNative.PrjMarkDirectoryAsPlaceholder(_viewRoot, null, IntPtr.Zero, ref instanceId);
            if (mark < 0 && mark != unchecked((int)0x800700B7) && mark != unchecked((int)0x8007112B))
                Marshal.ThrowExceptionForHR(mark);
        }
        var callbacks = new WindowsProjFsNative.Callbacks
        {
            StartDirectoryEnumerationCallback = Marshal.GetFunctionPointerForDelegate(StartCallback),
            EndDirectoryEnumerationCallback = Marshal.GetFunctionPointerForDelegate(EndCallback),
            GetDirectoryEnumerationCallback = Marshal.GetFunctionPointerForDelegate(GetEnumerationCallback),
            GetPlaceholderInfoCallback = Marshal.GetFunctionPointerForDelegate(GetPlaceholderInfoCallback),
            GetFileDataCallback = Marshal.GetFunctionPointerForDelegate(GetFileDataCallback),
            QueryFileNameCallback = Marshal.GetFunctionPointerForDelegate(QueryFileNameCallback),
            NotificationCallback = Marshal.GetFunctionPointerForDelegate(NotificationCallback),
            CancelCommandCallback = Marshal.GetFunctionPointerForDelegate(CancelCallback),
        };
        _notificationRoot = Marshal.StringToHGlobalUni(string.Empty);
        var mapping = new WindowsProjFsNative.NotificationMapping
        {
            NotificationBitMask = NotificationMask,
            NotificationRoot = _notificationRoot,
        };
        _notificationMappings = Marshal.AllocHGlobal(Marshal.SizeOf<WindowsProjFsNative.NotificationMapping>());
        Marshal.StructureToPtr(mapping, _notificationMappings, false);
        var options = new WindowsProjFsNative.StartVirtualizingOptions
        {
            PoolThreadCount = (uint)Math.Max(1, Environment.ProcessorCount),
            ConcurrentThreadCount = (uint)Math.Max(1, Environment.ProcessorCount),
            NotificationMappings = _notificationMappings,
            NotificationMappingsCount = 1,
        };
        _options = Marshal.AllocHGlobal(Marshal.SizeOf<WindowsProjFsNative.StartVirtualizingOptions>());
        Marshal.StructureToPtr(options, _options, false);
        _context = GCHandle.Alloc(this);
        var hr = WindowsProjFsNative.PrjStartVirtualizing(_viewRoot, ref callbacks, GCHandle.ToIntPtr(_context), _options, out _instance);
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);
        _started = true;
        StartWatcher();
        PrepareDeniedPlaceholders();
        BackgroundIndex = BuildBackgroundIndexAsync();
    }

    private void PrepareDeniedPlaceholders()
    {
        foreach (var denied in _denied)
        {
            var full = Path.GetFullPath(denied);
            if (!SandboxPolicy.Contains(_realRoot, full)
                || string.Equals(full, _realRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = RelativeFromPath(full, _realRoot);
            var parts = relative.Split('\\');
            var prefix = string.Empty;
            foreach (var part in parts)
            {
                prefix = prefix.Length == 0 ? part : prefix + "\\" + part;
                var realPath = Path.Combine(_realRoot, prefix);
                if (!TryGetRealBasicInfo(prefix, realPath, out var basic))
                    break;
                var info = new WindowsProjFsNative.PlaceholderInfo { FileBasicInfo = basic };
                var written = WindowsProjFsNative.PrjWritePlaceholderInfo(_instance, prefix, ref info,
                    (uint)Marshal.SizeOf<WindowsProjFsNative.PlaceholderInfo>());
                if (written >= 0)
                    _materialized[prefix] = new ProjFsMaterializedEntry(basic.IsDirectory != 0, basic);
            }
        }
    }

    private void StartWatcher()
    {
        try
        {
            _watcher = new FileSystemWatcher(_realRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            _watcher.Created += OnBackingChanged;
            _watcher.Changed += OnBackingChanged;
            _watcher.Deleted += OnBackingChanged;
            _watcher.Renamed += OnBackingRenamed;
            _watcher.EnableRaisingEvents = true;
            _watcher.Error += OnWatcherError;
            _watcherHealthy = true;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS backing watcher failed: {error.Message}");
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _watcherHealthy = false;
        lock (_gate)
        {
            _directories.Clear();
            _directoryStamps.Clear();
            _enumerationEntries.Clear();
        }
        Trace.WriteLine($"ProjFS backing watcher error: {e.GetException().Message}");
    }

    private void OnBackingRenamed(object sender, RenamedEventArgs e)
    {
        HandleBackingChange(e.OldFullPath, deleted: true);
        HandleBackingChange(e.FullPath, deleted: false);
    }

    private void OnBackingChanged(object sender, FileSystemEventArgs e)
        => HandleBackingChange(e.FullPath, deleted: e.ChangeType == WatcherChangeTypes.Deleted);

    private void HandleBackingChange(string fullPath, bool deleted)
    {
        if (_disposed || _instance == 0)
            return;
        string relative;
        try
        {
            fullPath = Path.GetFullPath(fullPath);
            if (!SandboxPolicy.Contains(_realRoot, fullPath)
                || string.Equals(fullPath, _realRoot, StringComparison.OrdinalIgnoreCase))
                return;
            relative = NormalizeRelative(Path.GetRelativePath(_realRoot, fullPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }
        if (IsKnownBacking(relative))
            return;
        MarkIndexInvalidated(relative);
        var instance = _instance;
        if (instance == 0)
            return;
        ForgetDirectoryCache(ParentRelative(relative));
        if (deleted || !File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            InvalidateRemovedBacking(relative, instance);
            return;
        }
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                ForgetDirectoryCache(relative);
                lock (_gate)
                    _basicInfo.Remove(relative);
                return;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                InvalidateRemovedBacking(relative, instance);
                return;
            }
            if (!TryGetRealBasicInfo(relative, fullPath, out var basic))
                return;
            var info = new WindowsProjFsNative.PlaceholderInfo { FileBasicInfo = basic };
            var flags = UpdateAllowDirtyMetadata | UpdateAllowDirtyData | UpdateAllowTombstone | UpdateAllowReadOnly;
            var update = WindowsProjFsNative.PrjUpdateFileIfNeeded(instance, relative, ref info,
                (uint)Marshal.SizeOf<WindowsProjFsNative.PlaceholderInfo>(), flags, out _);
            if (update >= 0)
            {
                RememberBacking(relative, fullPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void InvalidateRemovedBacking(string relative, IntPtr instance)
    {
        var flags = UpdateAllowDirtyMetadata | UpdateAllowDirtyData | UpdateAllowTombstone | UpdateAllowReadOnly;
        _ = WindowsProjFsNative.PrjDeleteFile(instance, relative, flags, out _);
        lock (_gate)
        {
            _knownBacking.Remove(relative);
            _basicInfo.Remove(relative);
            var prefix = relative + "\\";
            foreach (var key in _basicInfo.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _basicInfo.Remove(key);
            foreach (var key in _directories.Keys.Where(key => key == relative || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _directories.Remove(key);
                _directoryStamps.Remove(key);
            }
            foreach (var key in _enumerationEntries.Keys.Where(key => key == relative || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _enumerationEntries.Remove(key);
            ForgetDirectoryCacheLocked(ParentRelative(relative));
        }
    }

    private bool IsKnownBacking(string relative)
    {
        for (var key = relative; key != "."; key = ParentRelative(key))
        {
            BackingState known;
            lock (_gate)
                if (!_knownBacking.TryGetValue(key, out known))
                    continue;
            if (known.Missing)
            {
                var keyPath = Path.Combine(_realRoot, key);
                if (!File.Exists(keyPath) && !Directory.Exists(keyPath))
                    return true;
                lock (_gate)
                    _knownBacking.Remove(key);
                return false;
            }
            if (key != relative)
                continue;
            try
            {
                var fullPath = Path.Combine(_realRoot, relative);
                var attributes = File.GetAttributes(fullPath);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var length = isDirectory ? 0 : new FileInfo(fullPath).Length;
                return known.IsDirectory == isDirectory && known.Length == length
                    && known.LastWriteTicks == File.GetLastWriteTimeUtc(fullPath).Ticks;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        return false;
    }

    private void RememberBacking(string relative, string fullPath)
    {
        try
        {
            var attributes = File.GetAttributes(fullPath);
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var state = new BackingState(File.GetLastWriteTimeUtc(fullPath).Ticks,
                isDirectory ? 0 : new FileInfo(fullPath).Length, isDirectory);
            lock (_gate)
                _knownBacking[relative] = state;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void ForgetBacking(string relative)
    {
        lock (_gate)
        {
            _knownBacking[relative] = new BackingState(0, 0, false, Missing: true);
            var prefix = relative + "\\";
            foreach (var key in _knownBacking.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _knownBacking[key] = new BackingState(0, 0, false, Missing: true);
        }
    }

    private void ForgetDirectoryCache(string relative)
    {
        lock (_gate)
            ForgetDirectoryCacheLocked(relative);
    }

    private void MarkIndexInvalidated(string relative)
    {
        lock (_gate)
            _indexInvalidated.Add(relative);
    }

    private bool IsIndexInvalidatedLocked(string key)
    {
        foreach (var invalidated in _indexInvalidated)
        {
            if (string.Equals(invalidated, key, StringComparison.OrdinalIgnoreCase))
                return true;
            if (key.StartsWith(invalidated + "\\", StringComparison.OrdinalIgnoreCase)
                || invalidated.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void ForgetDirectoryCacheLocked(string relative)
    {
        _directories.Remove(relative);
        _directoryStamps.Remove(relative);
        _enumerationEntries.Remove(relative);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _disposeSignal.Cancel();
        if (_watcher is { } watcher)
        {
            _watcher = null;
            _watcherHealthy = false;
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        if (_instance != 0)
        {
            WindowsProjFsNative.PrjStopVirtualizing(_instance);
            _instance = 0;
        }
        if (_context.IsAllocated)
            _context.Free();
        if (_notificationRoot != 0)
            Marshal.FreeHGlobal(_notificationRoot);
        if (_notificationMappings != 0)
            Marshal.FreeHGlobal(_notificationMappings);
        if (_options != 0)
            Marshal.FreeHGlobal(_options);
        _notificationRoot = 0;
        _notificationMappings = 0;
        _options = 0;
        try
        {
            if (_manifestPath is not null && _started)
            {
                if (!TryPersistManifest(out var manifestMs))
                    DeleteView(_viewRoot, removeManifest: true);
                else
                    CleanupMetrics = $"recorded={_materialized.Count} retained=1 manifest_ms={manifestMs}";
            }
            else if (!_retainView && Directory.Exists(_viewRoot))
                DeleteView(_viewRoot);
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS view cleanup failed: {error.Message}");
        }
        _viewLock?.Dispose();
        _viewLock = null;
    }

    private bool TryPersistManifest(out long milliseconds)
    {
        var watch = Stopwatch.GetTimestamp();
        try
        {
            if (!ProjFsViewManifest.TryGetRootIdentity(_realRoot, out var volumeSerial, out var rootFileId))
                return false;
            var entries = new Dictionary<string, ProjFsMaterializedEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (relative, entry) in _materialized)
                if (relative != ".")
                    entries[relative] = entry;
            var hasCursor = false;
            long journalId = 0, nextUsn = 0, lowestValidUsn = 0;
            if (RefsUsnJournal.TryQuery(Path.GetPathRoot(_realRoot)!) is { } cursor)
            {
                hasCursor = true;
                journalId = cursor.JournalId;
                nextUsn = cursor.NextUsn;
                lowestValidUsn = cursor.LowestValidUsn;
            }
            var manifest = new ProjFsViewManifest
            {
                RealRoot = Path.GetFullPath(_realRoot),
                VolumeSerial = volumeSerial,
                RootFileId = rootFileId,
                RootInfo = DirectoryInfoBasic(_realRoot),
                HasJournalCursor = hasCursor,
                JournalId = journalId,
                NextUsn = nextUsn,
                LowestValidUsn = lowestValidUsn,
                Entries = entries,
            };
            return ProjFsViewManifest.TrySave(_manifestPath!, manifest);
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS view manifest build failed: {error.Message}");
            return false;
        }
        finally
        {
            milliseconds = (Stopwatch.GetTimestamp() - watch) * 1000 / Stopwatch.Frequency;
        }
    }

    private void DeleteView(string root, bool removeManifest = false)
    {
        var snapshot = new Dictionary<string, ProjFsMaterializedEntry>(_materialized, StringComparer.OrdinalIgnoreCase);
        var (recorded, deleteMs, fallbackMs) = ProjFsViewManifest.DeleteView(root, snapshot);
        if (removeManifest && _manifestPath is not null)
        {
            try { File.Delete(_manifestPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        CleanupMetrics = $"recorded={recorded} delete_ms={deleteMs} fallback_ms={fallbackMs}";
    }

    private static WindowsProjFsWorkspace? FromCallback(IntPtr callbackDataPointer)
    {
        try
        {
            var data = Marshal.PtrToStructure<WindowsProjFsNative.CallbackData>(callbackDataPointer);
            return data.InstanceContext == 0 ? null : GCHandle.FromIntPtr(data.InstanceContext).Target as WindowsProjFsWorkspace;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeRelative(string? path)
    {
        var relative = (path ?? string.Empty).Replace('/', '\\').TrimStart('\\');
        return relative.Length == 0 ? "." : relative;
    }

    private static string RelativeFrom(IntPtr callbackDataPointer)
    {
        var data = Marshal.PtrToStructure<WindowsProjFsNative.CallbackData>(callbackDataPointer);
        return NormalizeRelative(Marshal.PtrToStringUni(data.FilePathName));
    }

    internal static string PurgeCachedView(string viewRoot)
    {
        var manifestPath = ProjFsViewManifest.GetManifestPath(viewRoot);
        var manifest = File.Exists(manifestPath)
            ? ProjFsViewManifest.TryLoad(manifestPath, null, 0, 0)
            : null;
        var (recorded, deleteMs, fallbackMs) = ProjFsViewManifest.DeleteView(viewRoot, manifest?.Entries);
        try { File.Delete(manifestPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        if (Path.GetDirectoryName(Path.GetFullPath(viewRoot)) is { Length: > 0 } cacheDirectory)
        {
            try { File.Delete(Path.Combine(cacheDirectory, "view.lock")); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            try { Directory.Delete(cacheDirectory, recursive: false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return $"recorded={recorded} delete_ms={deleteMs} fallback_ms={fallbackMs}";
    }

    internal bool TryResolve(string relative, out string fullPath)
    {
        fullPath = string.Empty;
        if (relative != ".")
        {
            if (Path.IsPathRooted(relative) || relative.Contains(':', StringComparison.Ordinal))
                return false;
            foreach (var segment in relative.Split('\\'))
                if (segment.Length == 0 || segment is "." or "..")
                    return false;
        }
        var combined = relative == "." ? _realRoot : Path.Combine(_realRoot, relative);
        try
        {
            fullPath = Path.GetFullPath(combined);
        }
        catch
        {
            return false;
        }
        if (!SandboxPolicy.Contains(_realRoot, fullPath))
            return false;
        return true;
    }

    private static string RelativeFromPath(string fullPath, string root)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        return relative == "." ? "." : relative.Replace('/', '\\');
    }

    private string ViewPath(string relative)
        => relative == "." ? _viewRoot : Path.Combine(_viewRoot, relative);

    private bool IsDenied(string fullPath, bool includeAncestor)
    {
        foreach (var path in _denied)
        {
            if (string.Equals(path, fullPath, StringComparison.OrdinalIgnoreCase)
                || SandboxPolicy.Contains(path, fullPath)
                || includeAncestor && SandboxPolicy.Contains(fullPath, path))
                return true;
        }
        return false;
    }

    private static WindowsProjFsNative.FileBasicInfo DirectoryInfoBasic(string path)
    {
        var info = new DirectoryInfo(path);
        return new WindowsProjFsNative.FileBasicInfo
        {
            IsDirectory = 1,
            FileAttributes = (uint)((info.Attributes | FileAttributes.Directory) & ~FileAttributes.ReadOnly),
            CreationTime = info.CreationTimeUtc.ToFileTimeUtc(),
            LastAccessTime = info.LastAccessTimeUtc.ToFileTimeUtc(),
            LastWriteTime = info.LastWriteTimeUtc.ToFileTimeUtc(),
            ChangeTime = info.LastWriteTimeUtc.ToFileTimeUtc(),
        };
    }

    private static WindowsProjFsNative.FileBasicInfo ToBasicInfo(DirectoryIndexEntry entry) => new()
    {
        IsDirectory = (byte)(entry.IsDirectory ? 1 : 0),
        FileSize = entry.IsDirectory ? 0 : entry.FileSize,
        CreationTime = entry.CreationTime,
        LastAccessTime = entry.LastAccessTime,
        LastWriteTime = entry.LastWriteTime,
        ChangeTime = entry.ChangeTime == 0 ? entry.LastWriteTime : entry.ChangeTime,
        FileAttributes = entry.IsDirectory
            ? entry.FileAttributes & ~(uint)FileAttributes.ReadOnly
            : entry.FileAttributes,
    };

    private static (string Name, WindowsProjFsNative.FileBasicInfo Info)[] BuildEnumerationEntries(
        List<DirectoryIndexEntry> entries)
    {
        entries.Sort(static (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name));
        var result = new (string Name, WindowsProjFsNative.FileBasicInfo Info)[entries.Count];
        for (var index = 0; index < entries.Count; index++)
            result[index] = (entries[index].Name, ToBasicInfo(entries[index]));
        return result;
    }

    private bool TryGetCachedBasicInfo(string relative, out WindowsProjFsNative.FileBasicInfo basic)
    {
        lock (_gate)
        {
            if (_basicInfo.TryGetValue(relative, out basic))
                return true;
            if (relative == ".")
                return false;
            var separator = relative.LastIndexOf('\\');
            var parent = separator <= 0 ? "." : relative[..separator];
            var name = separator < 0 ? relative : relative[(separator + 1)..];
            if (!_enumerationEntries.TryGetValue(parent, out var entries))
                return false;
            var low = 0;
            var high = entries.Length - 1;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                var comparison = StringComparer.OrdinalIgnoreCase.Compare(entries[middle].Name, name);
                if (comparison == 0)
                {
                    basic = entries[middle].Info;
                    return true;
                }
                if (comparison < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
        }
        basic = default;
        return false;
    }

    private static WindowsProjFsNative.FileBasicInfo BasicInfo(FileSystemInfo info)
    {
        var isDirectory = (info.Attributes & FileAttributes.Directory) != 0;
        return new WindowsProjFsNative.FileBasicInfo
        {
            IsDirectory = (byte)(isDirectory ? 1 : 0),
            FileSize = isDirectory ? 0 : ((FileInfo)info).Length,
            CreationTime = info.CreationTimeUtc.ToFileTimeUtc(),
            LastAccessTime = info.LastAccessTimeUtc.ToFileTimeUtc(),
            LastWriteTime = info.LastWriteTimeUtc.ToFileTimeUtc(),
            ChangeTime = info.LastWriteTimeUtc.ToFileTimeUtc(),
            FileAttributes = isDirectory
                ? (uint)(info.Attributes & ~FileAttributes.ReadOnly)
                : (uint)info.Attributes,
        };
    }

    private bool TryGetRealBasicInfo(string relative, string fullPath, out WindowsProjFsNative.FileBasicInfo basic)
    {
        basic = default;
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            basic = (attributes & FileAttributes.Directory) != 0
                ? DirectoryInfoBasic(fullPath)
                : BasicInfo(new FileInfo(fullPath));
            lock (_gate)
                _basicInfo[relative] = basic;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lock (_gate)
                _basicInfo.Remove(relative);
            return false;
        }
    }

    private static int StartEnumeration(IntPtr callbackData, IntPtr enumerationId)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is null)
            return WindowsProjFsNative.E_FAIL;
        Interlocked.Increment(ref workspace._startEnumerations);
        var watch = Stopwatch.GetTimestamp();
        try
        {
            var relative = RelativeFrom(callbackData);
            if (!workspace.TryResolve(relative, out var real))
                return WindowsProjFsNative.FILE_NOT_FOUND;
            if (!workspace.PopulateDirectory(relative, real))
                return WindowsProjFsNative.FILE_NOT_FOUND;
            (string Name, WindowsProjFsNative.FileBasicInfo Info)[] entries;
            lock (workspace._gate)
            {
                if (!workspace._enumerationEntries.TryGetValue(relative, out entries!))
                {
                    entries = [];
                    if (workspace._directories.TryGetValue(relative, out var indexEntries))
                    {
                        entries = BuildEnumerationEntries(indexEntries);
                        workspace._enumerationEntries[relative] = entries;
                    }
                }
                workspace._enumerations[Marshal.PtrToStructure<Guid>(enumerationId)] =
                    new EnumerationState { Entries = entries };
            }
            return WindowsProjFsNative.S_OK;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS StartEnumeration failed: {error.Message}");
            return WindowsProjFsNative.E_FAIL;
        }
        finally
        {
            Interlocked.Add(ref workspace._startTicks, Stopwatch.GetTimestamp() - watch);
        }
    }

    private bool PopulateDirectory(string relative, string real)
    {
        var populateStart = Stopwatch.GetTimestamp();
        try
        {
        if (_watcherHealthy)
        {
            lock (_gate)
                if (_directories.ContainsKey(relative))
                {
                    Interlocked.Increment(ref _populateCacheHits);
                    return true;
                }
        }
        long stamp;
        DirectoryInfo directory;
        try
        {
            directory = new DirectoryInfo(real);
            var attributes = directory.Attributes;
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            stamp = directory.LastWriteTimeUtc.Ticks;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        lock (_gate)
            if (_directories.ContainsKey(relative)
                && _directoryStamps.TryGetValue(relative, out var cachedStamp)
                && cachedStamp == stamp)
            {
                Interlocked.Increment(ref _populateCacheHits);
                return true;
            }
        Interlocked.Increment(ref _populateEnumerations);
        var entries = new List<DirectoryIndexEntry>();
        try
        {
            foreach (var info in directory.EnumerateFileSystemInfos())
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;
                var basic = BasicInfo(info);
                var isDirectory = basic.IsDirectory != 0;
                var entry = new DirectoryIndexEntry(info.Name, isDirectory, (uint)info.Attributes,
                    isDirectory ? 0 : ((FileInfo)info).Length,
                    basic.CreationTime, basic.LastAccessTime, basic.LastWriteTime, basic.ChangeTime);
                entries.Add(entry);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        lock (_gate)
        {
            if (_directories.TryGetValue(relative, out var existing)
                && _directoryStamps.TryGetValue(relative, out var existingStamp)
                && existingStamp == stamp)
                return true;
            if (relative == ".")
            {
                foreach (var key in _basicInfo.Keys.Where(key => key != ".").ToList())
                    _basicInfo.Remove(key);
            }
            else
            {
                var prefix = relative + "\\";
                foreach (var key in _basicInfo.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                    _basicInfo.Remove(key);
            }
            _enumerationEntries[relative] = BuildEnumerationEntries(entries);
            _directories[relative] = entries;
            _directoryStamps[relative] = stamp;
        }
        return true;
        }
        finally
        {
            Interlocked.Add(ref _populateTicks, Stopwatch.GetTimestamp() - populateStart);
        }
    }

    private static int EndEnumeration(IntPtr callbackData, IntPtr enumerationId)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is not null)
            lock (workspace._gate)
                workspace._enumerations.Remove(Marshal.PtrToStructure<Guid>(enumerationId));
        return WindowsProjFsNative.S_OK;
    }

    private static int GetEnumeration(IntPtr callbackData, IntPtr enumerationId, IntPtr searchExpression, IntPtr dirEntryBufferHandle)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is null)
            return WindowsProjFsNative.E_FAIL;
        Interlocked.Increment(ref workspace._getEnumerations);
        var watch = Stopwatch.GetTimestamp();
        try
        {
            var id = Marshal.PtrToStructure<Guid>(enumerationId);
            var data = Marshal.PtrToStructure<WindowsProjFsNative.CallbackData>(callbackData);
            var pattern = searchExpression == 0 ? "*" : Marshal.PtrToStringUni(searchExpression) ?? "*";
            EnumerationState? state;
            lock (workspace._gate)
                workspace._enumerations.TryGetValue(id, out state);
            if (state is null)
                return WindowsProjFsNative.E_FAIL;
            if ((data.Flags & WindowsProjFsNative.PRJ_CB_DATA_FLAG_ENUM_RESTART_SCAN) != 0)
                state.Index = 0;
            while (state.Index < state.Entries.Length)
            {
                var (name, info) = state.Entries[state.Index];
                if (pattern.Length != 0 && pattern != "*" && !WindowsProjFsNative.PrjFileNameMatch(name, pattern))
                {
                    state.Index++;
                    continue;
                }
                var fill = WindowsProjFsNative.PrjFillDirEntryBuffer(name, ref info, dirEntryBufferHandle);
                if (fill == WindowsProjFsNative.INSUFFICIENT_BUFFER)
                    break;
                if (fill < 0)
                    return fill;
                state.Index++;
            }
            return WindowsProjFsNative.S_OK;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS GetEnumeration failed: {error.Message}");
            return WindowsProjFsNative.E_FAIL;
        }
        finally
        {
            Interlocked.Add(ref workspace._enumerationTicks, Stopwatch.GetTimestamp() - watch);
        }
    }

    private static int GetPlaceholderInfo(IntPtr callbackData)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is null)
            return WindowsProjFsNative.E_FAIL;
        Interlocked.Increment(ref workspace._placeholderInfos);
        var watch = Stopwatch.GetTimestamp();
        try
        {
            var relative = RelativeFrom(callbackData);
            if (!workspace.TryResolve(relative, out var real))
                return WindowsProjFsNative.FILE_NOT_FOUND;
            var basic = default(WindowsProjFsNative.FileBasicInfo);
            var found = workspace._watcherHealthy && workspace.TryGetCachedBasicInfo(relative, out basic);
            if (!found && !workspace.TryGetRealBasicInfo(relative, real, out basic))
                return WindowsProjFsNative.FILE_NOT_FOUND;
            var info = new WindowsProjFsNative.PlaceholderInfo { FileBasicInfo = basic };
            var path = Marshal.PtrToStringUni(Marshal.PtrToStructure<WindowsProjFsNative.CallbackData>(callbackData).FilePathName) ?? string.Empty;
            var written = WindowsProjFsNative.PrjWritePlaceholderInfo(workspace._instance, path, ref info,
                (uint)Marshal.SizeOf<WindowsProjFsNative.PlaceholderInfo>());
            if (written >= 0 && relative != ".")
                workspace._materialized[relative] = new ProjFsMaterializedEntry(basic.IsDirectory != 0, basic);
            return written;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS GetPlaceholderInfo failed: {error.Message}");
            return WindowsProjFsNative.E_FAIL;
        }
        finally
        {
            Interlocked.Add(ref workspace._placeholderTicks, Stopwatch.GetTimestamp() - watch);
        }
    }

    private static int GetFileData(IntPtr callbackData, ulong byteOffset, uint length)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is null)
            return WindowsProjFsNative.E_FAIL;
        Interlocked.Increment(ref workspace._fileDataCalls);
        try
        {
            var relative = RelativeFrom(callbackData);
            if (!workspace.TryResolve(relative, out var real))
                return WindowsProjFsNative.FILE_NOT_FOUND;
            try
            {
                var attributes = File.GetAttributes(real);
                if ((attributes & FileAttributes.Directory) != 0
                    || (attributes & FileAttributes.ReparsePoint) != 0)
                    return WindowsProjFsNative.FILE_NOT_FOUND;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return WindowsProjFsNative.FILE_NOT_FOUND;
            }
            var data = Marshal.PtrToStructure<WindowsProjFsNative.CallbackData>(callbackData);
            var buffer = WindowsProjFsNative.PrjAllocateAlignedBuffer(workspace._instance, length);
            if (buffer == 0)
                return WindowsProjFsNative.E_FAIL;
            try
            {
                var bytes = new byte[length];
                using (var stream = new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (byteOffset < (ulong)stream.Length)
                    {
                        stream.Position = (long)byteOffset;
                        var total = 0;
                        while (total < bytes.Length)
                        {
                            var read = stream.Read(bytes, total, bytes.Length - total);
                            if (read <= 0)
                                break;
                            total += read;
                        }
                    }
                }
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                var streamId = data.DataStreamId;
                return WindowsProjFsNative.PrjWriteFileData(workspace._instance, ref streamId, buffer, byteOffset, length);
            }
            finally
            {
                WindowsProjFsNative.PrjFreeAlignedBuffer(buffer);
            }
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS GetFileData failed: {error.Message}");
            return WindowsProjFsNative.E_FAIL;
        }
    }

    private static int QueryFileName(IntPtr callbackData)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is null)
            return WindowsProjFsNative.E_FAIL;
        Interlocked.Increment(ref workspace._queryFileNames);
        var relative = RelativeFrom(callbackData);
        if (!workspace.TryResolve(relative, out var real))
            return WindowsProjFsNative.FILE_NOT_FOUND;
        if (relative == ".")
            return WindowsProjFsNative.S_OK;
        return workspace.TryGetRealBasicInfo(relative, real, out _)
            ? WindowsProjFsNative.S_OK
            : WindowsProjFsNative.FILE_NOT_FOUND;
    }

    private static int Notification(IntPtr callbackData, byte isDirectory, int notification,
        IntPtr destinationFileName, IntPtr operationParameters)
    {
        var workspace = FromCallback(callbackData);
        if (workspace is null)
            return WindowsProjFsNative.E_FAIL;
        Interlocked.Increment(ref workspace._notifications);
        try
        {
            var relative = RelativeFrom(callbackData);
            if (!workspace.TryResolve(relative, out var real))
                return WindowsProjFsNative.ACCESS_DENIED;
            if (notification == PreSetHardlink)
                return WindowsProjFsNative.ACCESS_DENIED;
            if (notification == PreConvertToFull)
            {
                if (workspace._readOnly || workspace.IsDenied(real, includeAncestor: false))
                    return WindowsProjFsNative.ACCESS_DENIED;
                return WindowsProjFsNative.S_OK;
            }
            var modifying = notification is NewFileCreated or FileOverwritten or ClosedModified or PreDelete or PreRename;
            if (!modifying)
                return WindowsProjFsNative.S_OK;
            if (workspace._readOnly)
                return WindowsProjFsNative.ACCESS_DENIED;
            if (IsReparsePoint(real))
                return WindowsProjFsNative.ACCESS_DENIED;
            var destructive = notification is PreDelete or PreRename;
            if (workspace.IsDenied(real, destructive))
            {
                if (!destructive && workspace._instance != 0)
                {
                    var flags = UpdateAllowDirtyMetadata | UpdateAllowDirtyData | UpdateAllowTombstone | UpdateAllowReadOnly;
                    _ = WindowsProjFsNative.PrjDeleteFile(workspace._instance, relative, flags, out _);
                }
                return WindowsProjFsNative.ACCESS_DENIED;
            }
            string? destinationReal = null;
            if (notification == PreRename)
            {
                if (destinationFileName == 0
                    || !workspace.TryResolveDestination(Marshal.PtrToStringUni(destinationFileName), out var target))
                    return WindowsProjFsNative.ACCESS_DENIED;
                if (workspace.IsDenied(target, includeAncestor: true))
                    return WindowsProjFsNative.ACCESS_DENIED;
                if (IsReparsePoint(target))
                    return WindowsProjFsNative.ACCESS_DENIED;
                destinationReal = target;
            }
            var viewPath = workspace.ViewPath(relative);
            lock (workspace._gate)
            {
                switch (notification)
                {
                    case NewFileCreated:
                        if (isDirectory != 0)
                        {
                            Directory.CreateDirectory(real);
                            var directoryInfo = DirectoryInfoBasic(real);
                            workspace.UpsertEntryLocked(relative, directoryInfo);
                            workspace._directories[relative] = [];
                            workspace._materialized[relative] = new ProjFsMaterializedEntry(true, directoryInfo);
                            workspace.RememberBacking(relative, real);
                        }
                        else
                        {
                            EnsureParent(real);
                            if (File.Exists(viewPath))
                                CopyFile(viewPath, real);
                            else
                                File.WriteAllBytes(real, []);
                            var fileInfo = BasicInfo(new FileInfo(real));
                            workspace.UpsertEntryLocked(relative, fileInfo);
                            workspace._materialized[relative] = new ProjFsMaterializedEntry(false, fileInfo);
                            workspace.RememberBacking(relative, real);
                        }
                        break;
                    case FileOverwritten:
                    case ClosedModified:
                        if (File.Exists(viewPath) && !Directory.Exists(viewPath))
                        {
                            EnsureParent(real);
                            CopyFile(viewPath, real);
                            var fileInfo = BasicInfo(new FileInfo(real));
                            workspace.UpsertEntryLocked(relative, fileInfo);
                            workspace._materialized[relative] = new ProjFsMaterializedEntry(false, fileInfo);
                            workspace.RememberBacking(relative, real);
                        }
                        break;
                    case PreDelete:
                        if (Directory.Exists(real))
                        {
                            Directory.Delete(real, recursive: true);
                            workspace.ForgetBacking(relative);
                            workspace.RemoveEntryLocked(relative, removeSubtree: true);
                            workspace.RemoveMaterialized(relative, removeSubtree: true);
                        }
                        else if (File.Exists(real))
                        {
                            File.Delete(real);
                            workspace.ForgetBacking(relative);
                            workspace.RemoveEntryLocked(relative, removeSubtree: false);
                            workspace.RemoveMaterialized(relative, removeSubtree: false);
                        }
                        break;
                    case PreRename when destinationReal is not null:
                        workspace.ForgetBacking(relative);
                        EnsureParent(destinationReal);
                        if (Directory.Exists(real))
                            Directory.Move(real, destinationReal);
                        else if (File.Exists(real))
                            File.Move(real, destinationReal, overwrite: true);
                        workspace.RemoveEntryLocked(relative, removeSubtree: true);
                        var destinationRelative = RelativeFromPath(destinationReal, workspace._realRoot);
                        var destinationInfo = Directory.Exists(destinationReal)
                            ? DirectoryInfoBasic(destinationReal)
                            : BasicInfo(new FileInfo(destinationReal));
                        workspace.UpsertEntryLocked(destinationRelative, destinationInfo);
                        var destinationIsDirectory = destinationInfo.IsDirectory != 0;
                        workspace.RenameMaterialized(relative, destinationRelative, destinationIsDirectory);
                        workspace._materialized[destinationRelative] =
                            new ProjFsMaterializedEntry(destinationIsDirectory, destinationInfo);
                        if (destinationInfo.IsDirectory != 0)
                            workspace.UpsertSubtreeLocked(relative, destinationRelative);
                        workspace.RememberBacking(destinationRelative, destinationReal);
                        break;
                }
            }
            return WindowsProjFsNative.S_OK;
        }
        catch (UnauthorizedAccessException)
        {
            return WindowsProjFsNative.ACCESS_DENIED;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"ProjFS notification 0x{notification:x} failed: {error.Message}");
            return WindowsProjFsNative.E_FAIL;
        }
    }

    private static void EnsureParent(string path)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } parent)
            Directory.CreateDirectory(parent);
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path)
                ? (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                : false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void CopyFile(string viewPath, string realPath)
    {
        var viewInfo = new FileInfo(viewPath);
        File.Copy(viewPath, realPath, overwrite: true);
        var attributes = viewInfo.Attributes & ~FileAttributes.ReparsePoint;
        File.SetCreationTimeUtc(realPath, viewInfo.CreationTimeUtc);
        File.SetLastAccessTimeUtc(realPath, viewInfo.LastAccessTimeUtc);
        File.SetLastWriteTimeUtc(realPath, viewInfo.LastWriteTimeUtc);
        File.SetAttributes(realPath, attributes);
    }

    private bool TryResolveDestination(string? destination, out string fullPath)
    {
        var text = destination ?? string.Empty;
        string relative;
        if (Path.IsPathRooted(text))
        {
            var full = Path.GetFullPath(text);
            if (SandboxPolicy.Contains(_viewRoot, full))
                relative = RelativeFromPath(full, _viewRoot);
            else if (SandboxPolicy.Contains(_realRoot, full))
                relative = RelativeFromPath(full, _realRoot);
            else
            {
                fullPath = string.Empty;
                return false;
            }
        }
        else
            relative = NormalizeRelative(text);
        return TryResolve(relative, out fullPath);
    }

    private void UpsertEntryLocked(string relative, WindowsProjFsNative.FileBasicInfo info)
    {
        _basicInfo[relative] = info;
        if (relative == ".")
            return;
        var parent = ParentRelative(relative);
        _enumerationEntries.Remove(parent);
        var name = Path.GetFileName(relative);
        if (!_directories.TryGetValue(parent, out var entries))
        {
            entries = [];
            _directories[parent] = entries;
        }
        var isDirectory = info.IsDirectory != 0;
        var replacement = new DirectoryIndexEntry(name, isDirectory, info.FileAttributes,
            isDirectory ? 0 : info.FileSize, info.CreationTime, info.LastAccessTime, info.LastWriteTime, info.ChangeTime);
        for (var index = 0; index < entries.Count; index++)
        {
            if (!string.Equals(entries[index].Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            entries[index] = replacement;
            return;
        }
        entries.Add(replacement);
    }

    private void RemoveEntryLocked(string relative, bool removeSubtree)
    {
        _basicInfo.Remove(relative);
        if (relative == ".")
            return;
        var parent = ParentRelative(relative);
        _enumerationEntries.Remove(parent);
        var name = Path.GetFileName(relative);
        if (_directories.TryGetValue(parent, out var entries))
            entries.RemoveAll(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));
        if (!removeSubtree)
            return;
        var prefix = relative + "\\";
        foreach (var key in _directories.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _directories.Remove(key);
        foreach (var key in _enumerationEntries.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _enumerationEntries.Remove(key);
        foreach (var key in _basicInfo.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _basicInfo.Remove(key);
    }

    private void RemoveMaterialized(string relative, bool removeSubtree)
    {
        _materialized.TryRemove(relative, out _);
        if (!removeSubtree)
            return;
        var prefix = relative + "\\";
        foreach (var key in _materialized.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _materialized.TryRemove(key, out _);
    }

    private void RenameMaterialized(string oldRelative, string newRelative, bool includeSubtree)
    {
        if (_materialized.TryRemove(oldRelative, out var root))
            _materialized[newRelative] = root;
        if (!includeSubtree)
            return;
        var prefix = oldRelative + "\\";
        foreach (var (key, entry) in _materialized
                     .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            var replacement = newRelative + key[oldRelative.Length..];
            _materialized.TryRemove(key, out _);
            _materialized[replacement] = entry;
        }
    }

    private void UpsertSubtreeLocked(string oldRelative, string newRelative)
    {
        var prefix = oldRelative + "\\";
        foreach (var (key, entries) in _directories
                     .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            var replacementKey = newRelative + key[oldRelative.Length..];
            _directories[replacementKey] = entries;
            _directories.Remove(key);
        }
        foreach (var (key, entries) in _enumerationEntries
                     .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            var replacementKey = newRelative + key[oldRelative.Length..];
            _enumerationEntries[replacementKey] = entries;
            _enumerationEntries.Remove(key);
        }
        foreach (var (key, info) in _basicInfo
                     .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                     .ToList())
        {
            _basicInfo[newRelative + key[oldRelative.Length..]] = info;
            _basicInfo.Remove(key);
        }
    }

    private static string ParentRelative(string relative)
    {
        var separator = relative.LastIndexOf('\\');
        return separator <= 0 ? "." : relative[..separator];
    }
}
