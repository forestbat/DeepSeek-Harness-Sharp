using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Runtime.Composition;

namespace Dsh.Boot;

public sealed class HarnessPluginManager : IDisposable
{
    public const string UiFlushServiceName = "guiWorkbench.flush";
    private const int CollectionRounds = 30;
    private readonly PluginHost _host;
    private readonly Composition _composition;
    private readonly HarnessHome _home;
    private readonly HarnessSettings _settings;
    private readonly string _pluginsDirectory;
    private readonly Func<INativePlugin, IDshPlugin>? _nativeBridge;
    private readonly IReadOnlyList<PluginSkip> _loadFailures;
    private readonly PluginHost? _sandbox;
    private readonly Action? _beforeSnapshotCacheCommit;
    private readonly Dictionary<string, PluginLoadContext> _loadedContexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _sharedDependencies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _installedDirectories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _artifactPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, INativePlugin> _nativePlugins = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WeakReference?> _leaked = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _mutation = new(1, 1);
    private readonly Lock _stateGate = new();

    private KeyValuePair<string, INativePlugin>[] _nativePluginSnapshot = [];
    private IReadOnlyList<(string Name, string? Version)>? _cachedActivePackageIdentities;
    private long _identitiesStateVersion;
    private IReadOnlyList<string>? _cachedPackageNames;
    private IReadOnlyList<InstalledPluginSummary>? _cachedSummaries;
    private (long Sandbox, string Native, int Leaked) _cachedDynamicSignature = (0, "", 0);
    private long _pluginStateVersion;

    private readonly record struct CapturedPluginState(
        long Version,
        DynamicSnapshot Dynamic,
        Dictionary<string, PluginSetting> Settings,
        HashSet<string> InstalledKeys,
        string[] LeakedKeys);

    /** Manages plugin discovery, lifecycle, and a coherent in-memory settings/runtime snapshot reconciled via ReloadAsync or SynchronizeWithDiskAsync. */
    public HarnessPluginManager(
        PluginHost host,
        Composition composition,
        HarnessHome home,
        HarnessSettings settings,
        IReadOnlyList<ManagedPlugin> loadedOnStart,
        IReadOnlyList<INativePlugin> nativeOnStart,
        IReadOnlyList<PluginSkip> loadFailures,
        Func<INativePlugin, IDshPlugin>? nativeBridge,
        string pluginsDirectory,
        PluginHost? sandbox)
        : this(host, composition, home, settings, loadedOnStart, nativeOnStart, loadFailures, nativeBridge, pluginsDirectory, sandbox, beforeSnapshotCacheCommit: null)
    {
    }

    internal HarnessPluginManager(
        PluginHost host,
        Composition composition,
        HarnessHome home,
        HarnessSettings settings,
        IReadOnlyList<ManagedPlugin> loadedOnStart,
        IReadOnlyList<INativePlugin> nativeOnStart,
        IReadOnlyList<PluginSkip> loadFailures,
        Func<INativePlugin, IDshPlugin>? nativeBridge,
        string pluginsDirectory,
        PluginHost? sandbox,
        Action? beforeSnapshotCacheCommit)
    {
        _host = host;
        _composition = composition;
        _home = home;
        _settings = settings;
        _pluginsDirectory = pluginsDirectory;
        _nativeBridge = nativeBridge;
        _loadFailures = loadFailures;
        _sandbox = sandbox;
        _beforeSnapshotCacheCommit = beforeSnapshotCacheCommit;
        _composition.Root.Scheduler.ActivationStateChanged += InvalidatePackageIdentitiesCache;
        _host.Catalog.Changed += InvalidatePackageIdentitiesCache;
        Track(new PluginScanResult(loadedOnStart, nativeOnStart, []));
    }

    public IReadOnlyList<PluginSkip> LoadFailures => _sandbox is null
        ? _loadFailures
        : _loadFailures.Concat(_sandbox.Failures).Distinct().ToArray();

    /** Monotonic version incremented whenever plugin settings, activations, catalog registrations, faults, or leak state change. */
    public long StateVersion
    {
        get
        {
            var dynamic = CaptureDynamicState();
            lock (_stateGate)
            {
                _ = dynamic.SyncLocked(this);
                return _pluginStateVersion;
            }
        }
    }

    /** Returns cached sorted known plugin package names without computing full status descriptions. */
    public IReadOnlyList<string> PackageNames => GetPackageNames();

    /** Returns cached sorted known plugin package names without computing full status descriptions. */
    public IReadOnlyList<string> GetPackageNames(CancellationToken cancellationToken = default)
        => BuildCoherentSnapshot(
            () => _cachedPackageNames,
            static (owner, state) => owner.BuildPackageNames(state.Settings, state.InstalledKeys, state.LeakedKeys),
            (names) => _cachedPackageNames = names,
            cancellationToken);

    private const int MaxOptimisticSnapshotRetries = 16;

    /** Returns cached active plugin package identities (name and optional version) sorted deterministically. */
    public IReadOnlyList<(string Name, string? Version)> ActivePackageIdentities(CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 0)
                Thread.Yield();
            long versionBefore;
            lock (_stateGate)
            {
                if (_cachedActivePackageIdentities is { } cached)
                    return cached;
                versionBefore = _identitiesStateVersion;
            }

            var computed = BuildActivePackageIdentities();
            _beforeSnapshotCacheCommit?.Invoke();

            lock (_stateGate)
            {
                if (_cachedActivePackageIdentities is { } cached)
                    return cached;
                if (_identitiesStateVersion == versionBefore)
                {
                    _cachedActivePackageIdentities = computed;
                    return computed;
                }
            }
            if (attempt >= MaxOptimisticSnapshotRetries)
                return computed;
        }
    }

    private IReadOnlyList<(string Name, string? Version)> BuildActivePackageIdentities()
    {
        var seen = new HashSet<(string Name, string? Version)>();
        var list = new List<(string Name, string? Version)>();
        foreach (var activation in _composition.Activations)
        {
            if (activation.State != ActivationState.Active || string.IsNullOrWhiteSpace(activation.Name))
                continue;
            var version = ResolvePackageVersion(activation.Name);
            if (seen.Add((activation.Name, version)))
                list.Add((activation.Name, version));
        }
        list.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Version ?? "", right.Version ?? "");
        });
        return list.AsReadOnly();
    }

    private void InvalidatePackageIdentitiesCache()
    {
        lock (_stateGate)
        {
            _identitiesStateVersion++;
            _cachedActivePackageIdentities = null;
            BumpPluginStateLocked();
        }
    }

    private void BumpPluginStateLocked()
    {
        _pluginStateVersion++;
        _cachedPackageNames = null;
        _cachedSummaries = null;
    }

    private void MutateState(Action mutate)
    {
        lock (_stateGate)
        {
            mutate();
            BumpPluginStateLocked();
        }
    }

    private void RefreshNativeSnapshotLocked()
        => _nativePluginSnapshot = _nativePlugins.Count == 0 ? [] : [.. _nativePlugins];

    private readonly record struct PackageSnapshot(
        PluginSetting? Setting, string? ArtifactPath, string? InstallDirectory, bool NativeTracked, bool NativeFaulted)
    {
        public bool IsInstalled => ArtifactPath is not null || InstallDirectory is not null || NativeTracked;
    }

    private int CountLeakedAlive()
    {
        if (_leaked.IsEmpty)
            return 0;
        var count = 0;
        foreach (var entry in _leaked)
        {
            if (entry.Value?.IsAlive != false)
                count++;
        }
        return count;
    }

    private readonly record struct DynamicSnapshot(
        (long Sandbox, string Native, int Leaked) Signature,
        KeyValuePair<string, INativePlugin>[] NativeSnapshot,
        HashSet<string>? FaultedNative)
    {
        public bool Matches(HarnessPluginManager owner)
        {
            if ((owner._sandbox?.FaultVersion ?? 0) != Signature.Sandbox || owner.CountLeakedAlive() != Signature.Leaked)
                return false;
            lock (owner._stateGate)
            {
                if (!ReferenceEquals(owner._nativePluginSnapshot, NativeSnapshot))
                    return false;
            }
            foreach (var entry in NativeSnapshot)
            {
                var isFaulted = entry.Value.State == NativePluginState.Faulted;
                var wasFaulted = FaultedNative?.Contains(entry.Key) == true;
                if (isFaulted != wasFaulted)
                    return false;
            }
            return true;
        }

        public bool SyncLocked(HarnessPluginManager owner)
        {
            if (!ReferenceEquals(owner._nativePluginSnapshot, NativeSnapshot) || Signature.Sandbox < owner._cachedDynamicSignature.Sandbox)
                return false;
            if (Signature != owner._cachedDynamicSignature)
            {
                owner._cachedDynamicSignature = Signature;
                owner.BumpPluginStateLocked();
            }
            return true;
        }
    }

    private DynamicSnapshot CaptureDynamicState()
    {
        KeyValuePair<string, INativePlugin>[] nativeSnapshot;
        lock (_stateGate)
            nativeSnapshot = _nativePluginSnapshot;
        HashSet<string>? faultedNative = null;
        string nativeFaults;
        if (nativeSnapshot.Length == 0)
        {
            nativeFaults = "";
        }
        else
        {
            List<string>? faultedList = null;
            foreach (var entry in nativeSnapshot)
            {
                if (entry.Value.State != NativePluginState.Faulted)
                    continue;
                faultedList ??= [];
                faultedList.Add(entry.Key);
                faultedNative ??= new HashSet<string>(StringComparer.Ordinal);
                faultedNative.Add(entry.Key);
            }
            if (faultedList is null)
            {
                nativeFaults = "";
            }
            else
            {
                faultedList.Sort(StringComparer.Ordinal);
                nativeFaults = string.Join('\n', faultedList);
            }
        }
        return new DynamicSnapshot((_sandbox?.FaultVersion ?? 0, nativeFaults, CountLeakedAlive()), nativeSnapshot, faultedNative);
    }

    private PackageSnapshot CapturePackageSnapshot(string package)
    {
        PluginSetting? setting;
        string? artifactPath;
        string? installDirectory;
        INativePlugin? native;
        lock (_stateGate)
        {
            setting = _settings.Plugins.GetValueOrDefault(package);
            artifactPath = _artifactPaths.GetValueOrDefault(package);
            installDirectory = _installedDirectories.GetValueOrDefault(package);
            _nativePlugins.TryGetValue(package, out native);
        }
        return new PackageSnapshot(setting, artifactPath, installDirectory, native is not null, native?.State == NativePluginState.Faulted);
    }

    private string? ResolvePackageVersion(string package)
    {
        if (!_host.Catalog.TryGet(package, out var create))
            return null;
        try
        {
            var assembly = create().GetType().Assembly;
            var raw = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            if (string.IsNullOrWhiteSpace(raw))
                return assembly.GetName().Version?.ToString();
            var plus = raw.IndexOf('+');
            return (plus >= 0 ? raw[..plus] : raw).Trim() is { Length: > 0 } clean ? clean : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /** Describes a plugin's state from the manager's in-memory settings and runtime state without reading disk. */
    public string Describe(string package)
    {
        var descriptor = Descriptor(package);
        var snapshot = CapturePackageSnapshot(package);
        var isInstalled = descriptor is not null || snapshot.IsInstalled;
        var activation = isInstalled ? _composition.Find(package) : null;
        return DescribeState(package, snapshot.Setting, descriptor, activation, snapshot.NativeFaulted, isInstalled);
    }

    /** Returns cached plugin summaries from the manager's coherent in-memory state without scanning disk or manifest files. */
    public IReadOnlyList<InstalledPluginSummary> GetPluginSummaries(CancellationToken cancellationToken = default)
        => BuildCoherentSnapshot(
            () => _cachedSummaries,
            static (owner, state) => owner.BuildSummaries(state),
            summaries => _cachedSummaries = summaries,
            cancellationToken);

    private T BuildCoherentSnapshot<T>(
        Func<T?> readCacheLocked,
        Func<HarnessPluginManager, CapturedPluginState, T> build,
        Action<T> commitCacheLocked,
        CancellationToken cancellationToken) where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 0)
                Thread.Yield();
            var dynamic = CaptureDynamicState();
            T? cachedSnapshot = null;
            CapturedPluginState? captured = null;
            lock (_stateGate)
            {
                if (dynamic.SyncLocked(this))
                {
                    cachedSnapshot = readCacheLocked();
                    if (cachedSnapshot is null)
                        captured = CaptureStateLocked(dynamic);
                }
            }
            if (cachedSnapshot is not null)
                return cachedSnapshot;
            if (captured is not { } state)
                continue;

            var computed = build(this, state);
            _beforeSnapshotCacheCommit?.Invoke();
            if (!dynamic.Matches(this))
            {
                if (attempt >= MaxOptimisticSnapshotRetries)
                    return computed;
                continue;
            }

            lock (_stateGate)
            {
                if (readCacheLocked() is { } cached)
                    return cached;
                if (_pluginStateVersion == state.Version)
                {
                    commitCacheLocked(computed);
                    return computed;
                }
            }
            if (attempt >= MaxOptimisticSnapshotRetries)
                return computed;
        }
    }

    private CapturedPluginState CaptureStateLocked(DynamicSnapshot dynamic)
    {
        var installedKeys = new HashSet<string>(_installedDirectories.Keys, StringComparer.Ordinal);
        installedKeys.UnionWith(_artifactPaths.Keys);
        foreach (var entry in dynamic.NativeSnapshot)
            installedKeys.Add(entry.Key);
        string[] leakedKeys = _leaked.IsEmpty
            ? []
            : [.. _leaked.Where(entry => entry.Value?.IsAlive != false).Select(entry => entry.Key)];
        return new CapturedPluginState(
            _pluginStateVersion,
            dynamic,
            new Dictionary<string, PluginSetting>(_settings.Plugins, StringComparer.Ordinal),
            installedKeys,
            leakedKeys);
    }

    /** Lazily resolves full non-secret metadata including install and manifest paths for a single known package. */
    public InstalledPluginMetadata? TryGetPluginMetadata(string package)
    {
        var descriptor = Descriptor(package);
        var snapshot = CapturePackageSnapshot(package);
        var isInstalled = descriptor is not null || snapshot.IsInstalled;
        if (!isInstalled)
        {
            return snapshot.Setting is { } setting
                ? new InstalledPluginMetadata(
                    package,
                    false,
                    setting.Enabled,
                    DescribeState(package, setting, descriptor: null, activation: null, snapshot.NativeFaulted, isInstalled: false, includeActivationError: false),
                    null, null, null, null, null)
                : null;
        }
        var form = descriptor?.Form ?? _sandbox?.Form(package);
        var status = DescribeState(package, snapshot.Setting, descriptor, _composition.Find(package), snapshot.NativeFaulted, isInstalled: true, includeActivationError: false);
        return new InstalledPluginMetadata(
            Package: package,
            Installed: true,
            Enabled: snapshot.Setting?.Enabled ?? true,
            Status: status,
            Form: FormatPluginForm(form),
            Entry: descriptor?.Entry,
            ArtifactPath: snapshot.ArtifactPath,
            InstallDirectory: snapshot.InstallDirectory,
            ManifestPath: ResolveManifestPath(snapshot.ArtifactPath, snapshot.InstallDirectory));
    }

    private string[] BuildPackageNames(
        IReadOnlyDictionary<string, PluginSetting> settings,
        HashSet<string> installedKeys,
        string[] leakedKeys)
        =>
        [
            .. _host.Catalog.PackageNames
                .Concat(installedKeys)
                .Concat(settings.Keys)
                .Concat(leakedKeys)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal),
        ];

    private IReadOnlyList<InstalledPluginSummary> BuildSummaries(CapturedPluginState state)
    {
        var activations = new Dictionary<string, PluginActivation>(StringComparer.Ordinal);
        foreach (var activation in _composition.Activations)
            activations.TryAdd(activation.Name, activation);

        var packages = BuildPackageNames(state.Settings, state.InstalledKeys, state.LeakedKeys);
        var summaries = new InstalledPluginSummary[packages.Length];
        for (var i = 0; i < packages.Length; i++)
        {
            var package = packages[i];
            var descriptor = Descriptor(package);
            var setting = state.Settings.GetValueOrDefault(package);
            var nativeFaulted = state.Dynamic.FaultedNative?.Contains(package) == true;
            var isInstalled = descriptor is not null || state.InstalledKeys.Contains(package);
            summaries[i] = new InstalledPluginSummary(
                package,
                DescribeState(package, setting, descriptor, activations.GetValueOrDefault(package), nativeFaulted, isInstalled),
                setting?.Enabled ?? true,
                setting?.Permissions,
                setting?.Execution,
                Installed: isInstalled);
        }
        return summaries;
    }

    private string DescribeState(
        string package,
        PluginSetting? setting,
        PluginDescriptor? descriptor,
        PluginActivation? activation,
        bool nativeFaulted,
        bool isInstalled,
        bool includeActivationError = true)
    {
        string line;
        if (_sandbox?.IsFaulted(package) == true)
            line = "faulted [sandbox] (domain stopped; enable explicitly to recover; failed calls are not replayed)";
        else if (nativeFaulted)
            line = "faulted [native-library] (unloaded on fault; quarantined after repeat)";
        else if (!isInstalled)
            line = "not-installed";
        else
        {
            var state = activation?.State switch
            {
                ActivationState.Active => "active",
                ActivationState.Activating => "activating",
                ActivationState.Deactivating => "deactivating (unloading)",
                ActivationState.Failed => includeActivationError ? $"failed: {activation.Error}" : "failed",
                ActivationState.Disposed => "removed",
                ActivationState.Pending => "pending (dependencies missing)",
                null when setting is { Enabled: false } => "disabled",
                _ => "available",
            };
            line = descriptor is null ? state : $"{state} [{FormName(descriptor)}]";
        }
        return HasLeakedPackage(package) ? $"{line}, leaked" : line;
    }

    private static string? FormatPluginForm(PluginForm? form) => form switch
    {
        PluginForm.CompiledIn => "compiled-in",
        PluginForm.ManagedAssembly => "managed-assembly",
        PluginForm.NativeLibrary => "native-library",
        _ => null,
    };

    private static string? ResolveManifestPath(string? artifactPath, string? installDirectory)
    {
        if (artifactPath is not null)
        {
            var depsPath = Path.ChangeExtension(artifactPath, ".deps.json");
            if (File.Exists(depsPath))
                return depsPath;
        }
        if (installDirectory is null || !Directory.Exists(installDirectory))
            return null;
        string[] candidates = ["dsh.plugin.json", "plugin.json", "manifest.json"];
        foreach (var file in candidates)
        {
            var candidate = Path.Combine(installDirectory, file);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    public async Task<string> AddAsync(string packageOrPath,
        SettingsCommit? commit = null,
        CancellationToken cancellationToken = default)
    {
        await _mutation.WaitAsync(cancellationToken);
        try { return await AddCoreAsync(packageOrPath, commit, cancellationToken); }
        finally { _mutation.Release(); }
    }

    private async Task<string> AddCoreAsync(string packageOrPath,
        SettingsCommit? commit,
        CancellationToken cancellationToken)
    {
        var spec = packageOrPath.Trim();
        if (spec.Length == 0)
            return "usage: /plugins add <package|path>";
        if (IsLibraryPath(spec) || File.Exists(spec))
            return await AddFromPathAsync(spec, commit, cancellationToken);
        if (IsKnown(spec))
            return await EnableCoreAsync(spec, commit);
        return $"plugin package not found: {spec}";
    }

    public async Task<string> RemoveAsync(string package, bool force = false,
        SettingsCommit? commit = null)
    {
        await _mutation.WaitAsync();
        try { return await RemoveCoreAsync(package, force, commit); }
        finally { _mutation.Release(); }
    }

    private async Task<string> RemoveCoreAsync(string package, bool force,
        SettingsCommit? commit)
    {
        var trimmed = package.Trim();
        if (trimmed.Length == 0)
            return "usage: /plugins remove <package>";
        if (!IsKnown(trimmed))
            return $"plugin {trimmed} is not active";
        var domain = CaptureDomain(trimmed);
        await PersistAsync(trimmed, _ => new PluginSetting { Enabled = false }, commit);
        var message = _sandbox is null
            ? await DetachAsync(trimmed, force)
            : await RebuildDomainAsync(trimmed, domain, force);
        if (_sandbox is not null)
            message = $"{Removed(trimmed, domain.Any(HasLeakedPackage))}; {message}";
        if (domain.Any(HasLeakedPackage))
            return message;
        MutateState(() => _artifactPaths.Remove(trimmed));
        var uninstall = UninstallInstalled(trimmed);
        return uninstall is null ? message : $"{message}; {uninstall}";
    }

    private async Task<string> DetachAsync(string package, bool force)
    {
        var (weak, leaked) = await UnloadAsync(package, force, reclaim: IsManaged(package), removeRegistration: true);
        if (leaked)
            MarkLeaked(package, null);
        else
            ClearSettledLeak(package);
        if ((weak is not null && !await VerifyCollectionAsync(package, weak))
            || _leaked.GetValueOrDefault(package)?.IsAlive == true)
            return $"plugin {package} deactivated; installation retained because the load context is still referenced";
        return Removed(package, leaked);
    }

    private string? UninstallInstalled(string package)
    {
        string? directory;
        lock (_stateGate)
        {
            if (!_installedDirectories.Remove(package, out directory))
                return null;
            BumpPluginStateLocked();
            // A deployment can contain multiple packages. Removing one must not delete its siblings' files.
            if (_installedDirectories.Values.Contains(directory, StringComparer.Ordinal))
                return "installation directory retained for other packages";
        }
        try
        {
            PluginInstall.Uninstall(directory, _pluginsDirectory);
            return $"已删除安装目录 {directory}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MutateState(() => _installedDirectories[package] = directory);
            return $"删除安装目录失败: {directory}: {error.Message}";
        }
    }

    public async Task<string> DisableAsync(string package,
        SettingsCommit? commit = null)
    {
        await _mutation.WaitAsync();
        try { return await DisableCoreAsync(package, commit); }
        finally { _mutation.Release(); }
    }

    private async Task<string> DisableCoreAsync(string package,
        SettingsCommit? commit)
    {
        var trimmed = package.Trim();
        if (trimmed.Length == 0)
            return "usage: /plugins disable <package>";
        if (!IsKnown(trimmed))
            return $"plugin package not found: {trimmed}";
        var domain = CaptureDomain(trimmed);
        await PersistAsync(trimmed, existing => Toggled(existing, enabled: false), commit);
        if (_sandbox is not null)
        {
            var result = await RebuildDomainAsync(trimmed, domain, force: false);
            return $"plugin {trimmed} disabled; {result}";
        }
        if (_composition.Root.Scheduler.Find(trimmed) is not null)
        {
            var outcome = await UnloadAsync(trimmed, force: false, reclaim: false, removeRegistration: false);
            if (outcome.Leaked)
            {
                MarkLeaked(trimmed, null);
                return $"plugin {trimmed} disabled with timeout; effects may still be running (leaked)";
            }
        }
        return $"plugin {trimmed} disabled (written to settings.yaml)";
    }

    public async Task<string> EnableAsync(string package,
        SettingsCommit? commit = null)
    {
        await _mutation.WaitAsync();
        try { return await EnableCoreAsync(package, commit); }
        finally { _mutation.Release(); }
    }

    public async Task<string> ReloadAsync(string package, string? artifactPath = null,
        SettingsCommit? commit = null,
        CancellationToken cancellationToken = default)
    {
        await _mutation.WaitAsync(cancellationToken);
        try { return await ReloadCoreAsync(package, artifactPath, commit, cancellationToken); }
        finally { _mutation.Release(); }
    }

    /** Releases in-process plugin state before a separate local Host process mutates shared files. */
    public async Task<string?> DetachForExternalMutationAsync(string package, bool reclaimArtifact,
        CancellationToken cancellationToken = default)
    {
        await _mutation.WaitAsync(cancellationToken);
        try
        {
            var trimmed = package.Trim();
            return trimmed.Length == 0 || !IsKnown(trimmed)
                ? null
                : await ReleaseDomainForMutationAsync(trimmed, CaptureDomain(trimmed), reclaimArtifact, cancellationToken);
        }
        finally { _mutation.Release(); }
    }

    /** Reconciles in-process plugin activations with updated settings.yaml and plugins directory artifacts. */
    public async Task SynchronizeWithDiskAsync(CancellationToken cancellationToken = default, bool discoverArtifacts = true)
    {
        await _mutation.WaitAsync(cancellationToken);
        try { await SynchronizeCoreAsync(cancellationToken, discoverArtifacts); }
        finally { _mutation.Release(); }
    }

    private async Task<string> EnableCoreAsync(string package,
        SettingsCommit? commit)
    {
        var trimmed = package.Trim();
        if (trimmed.Length == 0)
            return "usage: /plugins enable <package>";
        if (!IsKnown(trimmed))
            return $"plugin package not found: {trimmed}";
        var domain = CaptureDomain(trimmed);
        var recover = _sandbox?.IsFaulted(trimmed) == true;
        await PersistAsync(trimmed, existing => Toggled(existing, enabled: true), commit);
        if (recover)
            return await RebuildDomainAsync(trimmed, domain, force: false);
        if (_composition.Root.Scheduler.Find(trimmed) is not null)
            return $"plugin {trimmed} enabled (already active)";
        if (_sandbox is not null)
            Track(await _sandbox.ScanAsync());
        return await ActivateAsync(trimmed);
    }

    public async Task<string> SetPermissionAsync(string package, PluginPermission permission, bool allowed,
        CancellationToken cancellationToken = default,
        SettingsCommit? commit = null)
    {
        await _mutation.WaitAsync(cancellationToken);
        try { return await SetPermissionCoreAsync(package, permission, allowed, cancellationToken, commit); }
        finally { _mutation.Release(); }
    }

    private async Task<string> SetPermissionCoreAsync(string package, PluginPermission permission, bool allowed,
        CancellationToken cancellationToken,
        SettingsCommit? commit)
    {
        var trimmed = package.Trim();
        var key = PluginPermissions.KeyOf(permission);
        if (trimmed.Length == 0)
            return $"usage: /plugins {(allowed ? "enable" : "ban")}_{key} <package>";
        if (!IsKnown(trimmed))
            return $"plugin package not found: {trimmed}";
        cancellationToken.ThrowIfCancellationRequested();
        await PersistAsync(trimmed, existing => (existing ?? new PluginSetting()) with
        {
            Permissions = (existing?.Permissions ?? PluginPermissions.AllAllowed).With(permission, allowed),
        }, commit);
        var result = $"plugin {trimmed} {key} permission {(allowed ? "allowed" : "denied")}";
        if (_sandbox is null)
            return $"{result} in its future isolation profile (sandbox is off; no OS access restrictions are enforced)";
        if (IsHostRole(trimmed))
            return $"{result} for broker calls; host-role code retains unrestricted in-process access";
        return $"{result}; the next broker operation uses the current permissions";
    }

    private static bool IsLibraryPath(string spec)
        => spec.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || spec.EndsWith(".so", StringComparison.OrdinalIgnoreCase)
            || spec.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase);

    private async Task<string> AddFromPathAsync(string spec,
        SettingsCommit? commit,
        CancellationToken signal)
    {
        signal.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(spec);
        if (!File.Exists(path))
            return $"plugin file not found: {path}";
        var packages = _sandbox is not null
            ? await _sandbox.InspectPackagesAsync(path, signal)
            : InspectLegacyPackages(path);
        if (packages.Count == 0)
            return $"assembly has no DSH plugin: {path}";
        await PersistAsync(packages, existing => Toggled(existing, enabled: true), commit);
        signal.ThrowIfCancellationRequested();
        string installPath;
        try
        {
            installPath = PluginInstall.Install(path, _pluginsDirectory);
        }
        catch (InvalidOperationException error)
        {
            return $"plugin install failed: {error.Message}";
        }
        var directory = Path.GetDirectoryName(installPath)!;
        MutateState(() =>
        {
            foreach (var package in packages)
                _installedDirectories[package] = directory;
        });
        return await LoadAndActivateArtifactAsync(installPath, signal);
    }

    private async Task<string> LoadAndActivateArtifactAsync(string installPath, CancellationToken signal)
    {
        var parentDirectory = Path.GetDirectoryName(installPath)!;
        var directory = IsInstallationDirectory(parentDirectory) ? parentDirectory : null;
        if (_sandbox is not null)
        {
            var loaded = await _sandbox.LoadAsync(installPath, signal);
            Track(loaded.Loaded);
            if (directory is not null)
            {
                MutateState(() =>
                {
                    foreach (var package in loaded.Packages)
                        _installedDirectories[package] = directory;
                });
            }
            if (loaded.Packages.Count == 0)
            {
                var failures = loaded.Loaded.Skipped.Concat(_sandbox.Failures.Where(skip => skip.File == installPath));
                var reasons = string.Join("; ", failures.Select(skip => skip.Reason).Distinct(StringComparer.Ordinal));
                return reasons.Length == 0 ? "plugin load failed: no packages were registered" : $"plugin load failed: {reasons}";
            }
            return string.Join('\n', await ActivatePackagesAsync(loaded.Packages));
        }
        if (Path.GetExtension(installPath) is ".so" or ".dylib" || !RuntimeFeature.IsDynamicCodeSupported)
            return await ActivateNativeAsync(installPath);
        PluginLoadResult result;
        try
        {
            result = _host.TryLoad(installPath);
        }
        catch (BadImageFormatException)
        {
            return await ActivateNativeAsync(installPath);
        }
        catch (FileLoadException error)
        {
            return $"assembly load failed: {installPath}: {error.Message}";
        }
        if (result.Packages.Count == 0)
        {
            var reasons = string.Join("; ", result.Skipped.Select(skip => skip.Reason));
            return reasons.Length == 0 ? $"assembly has no DSH plugin: {installPath}" : $"plugin load skipped: {reasons}";
        }
        Track(new PluginScanResult(result.Packages.Select(package =>
            new ManagedPlugin(package, result.Context!, result.SharedDependencies, directory, installPath)).ToArray(), [], []));
        var messages = await ActivatePackagesAsync(result.Packages);
        foreach (var notice in _host.SharedPool?.DrainNotices() ?? [])
            messages.Add($"note: {notice}");
        return string.Join('\n', messages);
    }

    private async Task<string> ReloadCoreAsync(string package, string? artifactPath,
        SettingsCommit? commit, CancellationToken signal)
    {
        var trimmed = package.Trim();
        if (trimmed.Length == 0)
            return "usage: /plugins reload <package> [path]";
        var reloadedPlugins = HarnessSettings.Load(_home).Plugins;
        MutateState(() => _settings.Plugins = reloadedPlugins);
        var sourcePath = await ValidateReloadSourceAsync(trimmed, artifactPath, signal);
        if (sourcePath.Error is not null)
            return sourcePath.Error;
        if (sourcePath.Path is null && !IsKnown(trimmed))
            return $"plugin package not found: {trimmed}";
        var snapshot = CapturePackageSnapshot(trimmed);
        var existingArtifact = snapshot.ArtifactPath;
        if (_sandbox is not null && sourcePath.Path is { } source && existingArtifact is not null
            && !string.Equals(existingArtifact, Path.GetFullPath(PluginInstall.ResolveInstallPath(source, _pluginsDirectory)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return $"plugin {trimmed} reload requires the existing artifact file name: {Path.GetFileName(existingArtifact)}";
        if (snapshot.Setting is { Enabled: false } || snapshot.Setting is null && sourcePath.Path is not null)
            await PersistAsync(trimmed, existing => Toggled(existing, enabled: true), commit);
        var domain = CaptureDomain(trimmed);
        var previousDirectory = snapshot.InstallDirectory;
        var unloaded = await ReleaseDomainForMutationAsync(trimmed, domain, reclaimArtifact: true, signal);
        if (unloaded is not null)
            return unloaded;
        signal.ThrowIfCancellationRequested();
        var targetArtifact = sourcePath.Path is not null
            ? InstallReloadArtifact(trimmed, sourcePath.Path, previousDirectory)
            : (Path: existingArtifact, Error: (string?)null);
        if (targetArtifact.Error is not null)
            return targetArtifact.Error;
        if (targetArtifact.Path is { } path)
            return $"plugin {trimmed} reloaded; {await LoadAndActivateArtifactAsync(path, signal)}";
        if (_sandbox is not null)
            Track(await _sandbox.ScanAsync(signal));
        var messages = await ActivatePackagesAsync(domain);
        return messages.Count == 0 ? $"plugin {trimmed} reloaded" : $"plugin {trimmed} reloaded; {string.Join("; ", messages)}";
    }

    private async Task<(string? Path, string? Error)> ValidateReloadSourceAsync(string package, string? artifactPath, CancellationToken signal)
    {
        if (string.IsNullOrWhiteSpace(artifactPath))
            return (null, null);
        var fullPath = Path.GetFullPath(artifactPath.Trim());
        if (!File.Exists(fullPath))
            return (null, $"plugin file not found: {fullPath}");
        var inspected = _sandbox is not null
            ? await _sandbox.InspectPackagesAsync(fullPath, signal)
            : InspectLegacyPackages(fullPath);
        return inspected.Contains(package, StringComparer.Ordinal)
            ? (fullPath, null)
            : (null, $"plugin {package} was not found in {fullPath}");
    }

    private async Task<string?> ReleaseDomainForMutationAsync(string package, IReadOnlyList<string> domain,
        bool reclaimArtifact, CancellationToken signal)
    {
        var retained = $"plugin {package} change aborted: a previous load context is still referenced";
        if (reclaimArtifact && domain.Any(member => _leaked.GetValueOrDefault(member)?.IsAlive == true))
            return retained;
        if (_sandbox is not null && reclaimArtifact)
            await _sandbox.RetireDomainAsync(package, signal);
        foreach (var member in domain)
        {
            if (await StopActivationAsync(member, force: false))
            {
                MarkLeaked(member, null);
                return $"plugin {package} change aborted: previous activation did not settle (marked leaked)";
            }
            ClearSettledLeak(member);
        }
        if (!reclaimArtifact)
            return null;
        await FlushUiAsync(signal).ConfigureAwait(false);
        var collected = true;
        foreach (var member in domain)
        {
            var memberSnapshot = CapturePackageSnapshot(member);
            var reclaim = IsManaged(member) || memberSnapshot.NativeTracked || memberSnapshot.ArtifactPath is not null;
            var weak = ReleaseRegistration(member, reclaim: reclaim, removeRegistration: reclaim);
            if (weak is not null && !await VerifyCollectionAsync(member, weak))
                collected = false;
        }
        return collected ? null : retained;
    }

    private (string? Path, string? Error) InstallReloadArtifact(string package, string sourcePath, string? previousDirectory)
    {
        try
        {
            var installed = PluginInstall.Install(sourcePath, _pluginsDirectory, overwrite: true);
            var directory = Path.GetDirectoryName(installed)!;
            if (previousDirectory is not null && !PathsEqual(previousDirectory, directory))
                UninstallInstalled(package);
            MutateState(() => _installedDirectories[package] = directory);
            return (installed, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (null, $"plugin install failed: {error.Message}");
        }
    }

    private async Task SynchronizeCoreAsync(CancellationToken signal, bool discoverArtifacts)
    {
        var previous = _settings.Plugins;
        var latestPlugins = HarnessSettings.Load(_home).Plugins;
        MutateState(() => _settings.Plugins = latestPlugins);
        await StopUnavailablePackagesAsync(signal);
        if (!discoverArtifacts || _sandbox is null)
            await LoadKnownArtifactsAsync(previous, signal);
        if (discoverArtifacts)
            await LoadUntrackedArtifactsAsync(signal);
        foreach (var package in _host.Catalog.PackageNames.OrderBy(name => name, StringComparer.Ordinal).ToArray())
            if (_settings.Plugins.GetValueOrDefault(package)?.Enabled != false && _composition.Find(package) is null
                && !HasLeakedPackage(package))
                await ActivateAsync(package);
    }

    private async Task StopUnavailablePackagesAsync(CancellationToken signal)
    {
        var packages = _composition.Activations.Select(item => item.Name).Concat(_artifactPaths.Keys)
            .Distinct(StringComparer.Ordinal).ToArray();
        foreach (var package in packages)
        {
            signal.ThrowIfCancellationRequested();
            var disabled = _settings.Plugins.GetValueOrDefault(package) is { Enabled: false };
            var missing = _artifactPaths.TryGetValue(package, out var artifact) && !File.Exists(artifact);
            if (!disabled && !missing)
                continue;
            if (await StopActivationAsync(package, force: false))
            {
                MarkLeaked(package, null);
                continue;
            }
            ClearSettledLeak(package);
            if (!missing || HasLeakedPackage(package))
                continue;
            await FlushUiAsync(signal).ConfigureAwait(false);
            var weak = ReleaseRegistration(package, reclaim: true, removeRegistration: true);
            MutateState(() =>
            {
                _artifactPaths.Remove(package);
                _installedDirectories.Remove(package);
            });
            if (weak is not null)
                await VerifyCollectionAsync(package, weak);
        }
    }

    private async Task LoadKnownArtifactsAsync(IReadOnlyDictionary<string, PluginSetting> previous, CancellationToken signal)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var reload = _artifactPaths.Where(entry => _settings.Plugins.GetValueOrDefault(entry.Key)?.Enabled != false
            && !HasLeakedPackage(entry.Key) && (!_host.Catalog.TryDescribe(entry.Key, out _)
                || _sandbox is not null && previous.GetValueOrDefault(entry.Key) is { Enabled: false }));
        foreach (var file in reload.Select(entry => entry.Value).Distinct(comparer).ToArray())
        {
            signal.ThrowIfCancellationRequested();
            if (_sandbox is null)
            {
                LoadUntrackedFile(file, Path.GetDirectoryName(file)!);
                continue;
            }
            try
            {
                Track((await _sandbox.LoadAsync(file, signal)).Loaded);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _composition.Root.Logger.Error("%s", $"plugin reload failed for {Path.GetFileName(file)}: {error.Message}");
            }
        }
    }

    private async Task LoadUntrackedArtifactsAsync(CancellationToken signal)
    {
        if (_sandbox is not null)
        {
            Track(await _sandbox.ScanAsync(signal));
            return;
        }
        if (!Directory.Exists(_pluginsDirectory))
            return;
        var tracked = new HashSet<string>(_artifactPaths.Values,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var subdirectory in Directory.EnumerateDirectories(_pluginsDirectory).OrderBy(path => path, StringComparer.Ordinal))
        {
            if (Path.GetFileName(subdirectory) == PluginHost.SharedPoolDirectoryName)
                continue;
            foreach (var file in Directory.EnumerateFiles(subdirectory).OrderBy(path => path, StringComparer.Ordinal))
            {
                var fullPath = Path.GetFullPath(file);
                if (IsLibraryPath(fullPath) && !tracked.Contains(fullPath))
                    LoadUntrackedFile(fullPath, subdirectory);
            }
        }
    }

    private void LoadUntrackedFile(string fullPath, string subdirectory)
    {
        if (Path.GetExtension(fullPath).Equals(".dll", StringComparison.OrdinalIgnoreCase) && RuntimeFeature.IsDynamicCodeSupported)
        {
            try
            {
                var result = _host.TryLoad(fullPath);
                if (result.Packages.Count > 0)
                {
                    var directory = IsInstallationDirectory(subdirectory) ? subdirectory : null;
                    Track(new PluginScanResult(result.Packages.Select(package =>
                        new ManagedPlugin(package, result.Context!, result.SharedDependencies, directory, fullPath)).ToArray(), [], []));
                }
                return;
            }
            catch (BadImageFormatException)
            {
            }
            catch (Exception)
            {
                return;
            }
        }
        if (_nativeBridge is null)
            return;
        var native = _host.LoadNativePlugin(fullPath, _nativeBridge);
        if (native.Succeeded)
            Track(new PluginScanResult([], [native.Plugin!], []));
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // With isolation disabled, discovery retains legacy in-process metadata execution, but never publishes it to the live catalog.
    private static IReadOnlyList<string> InspectLegacyPackages(string path)
    {
        if (Path.GetExtension(path) == ".dll" && RuntimeFeature.IsDynamicCodeSupported)
        {
            try
            {
                return PluginHost.InspectManagedPackages(path);
            }
            catch (BadImageFormatException)
            {
                // Windows native libraries also have a .dll extension.
            }
        }
        var native = NativePluginLibrary.TryLoad(path);
        if (!native.Succeeded)
            throw new InvalidOperationException($"native plugin inspection failed: {native.Reason}");
        using var plugin = native.Plugin!;
        return [plugin.Package];
    }

    private async Task<string> ActivateNativeAsync(string installPath)
    {
        if (_nativeBridge is null)
            return "native plugin bridge is not available in this build";
        var load = _host.LoadNativePlugin(installPath, _nativeBridge);
        if (!load.Succeeded)
            return $"native plugin load failed: {load.Reason}";
        var plugin = load.Plugin!;
        var parent = Path.GetDirectoryName(installPath)!;
        var installDirectory = IsInstallationDirectory(parent) ? parent : null;
        MutateState(() =>
        {
            _nativePlugins[plugin.Package] = plugin;
            _artifactPaths[plugin.Package] = installPath;
            if (installDirectory is not null)
                _installedDirectories[plugin.Package] = installDirectory;
            RefreshNativeSnapshotLocked();
        });
        return await ActivateAsync(plugin.Package);
    }

    private async Task<List<string>> ActivatePackagesAsync(IEnumerable<string> packages)
    {
        var messages = new List<string>();
        foreach (var package in packages)
            if (_settings.Plugins.GetValueOrDefault(package)?.Enabled != false)
                messages.Add(await ActivateAsync(package));
        return messages;
    }

    private async Task<string> ActivateAsync(string package)
    {
        if (_composition.Find(package) is { } existing)
            return $"plugin {package} is already active ({existing.State})";
        if (!_host.Catalog.TryCreateDefinition(package, out var definition))
            return $"plugin package not found: {package}";
        var setting = _settings.Plugins.GetValueOrDefault(package);
        var activation = await _composition.AddAsync(definition!, setting is { Parameters.Count: > 0 } ? setting.Parameters : null);
        return activation.State == ActivationState.Active
            ? $"plugin {package} activated"
            : $"plugin {package} failed to activate: {activation.Error}";
    }

    private string[] CaptureDomain(string package)
    {
        var members = new HashSet<string>(_sandbox?.DomainPackages(package) ?? [], StringComparer.Ordinal) { package };
        if (_artifactPaths.TryGetValue(package, out var artifact))
            members.UnionWith(_artifactPaths.Where(entry => PathsEqual(entry.Value, artifact)).Select(entry => entry.Key));
        var contexts = _loadedContexts.Where(entry => members.Contains(entry.Key)).Select(entry => entry.Value).ToHashSet();
        members.UnionWith(_loadedContexts.Where(entry => contexts.Contains(entry.Value)).Select(entry => entry.Key));
        return members.ToArray();
    }

    private async Task<string> RebuildDomainAsync(string package, IReadOnlyList<string> domain, bool force)
    {
        await _sandbox!.RetireDomainAsync(package);
        var leaked = false;
        foreach (var member in domain)
        {
            var failed = await StopActivationAsync(member, force);
            if (failed)
            {
                MarkLeaked(member, null);
                leaked = true;
            }
            else
                ClearSettledLeak(member);
        }
        if (leaked)
            return Removed(package, leaked: true) + "; domain was not restarted because old activations did not settle";
        await FlushUiAsync().ConfigureAwait(false);
        foreach (var member in domain)
        {
            var weak = ReleaseRegistration(member, reclaim: true, removeRegistration: true);
            if (weak is not null)
                await VerifyCollectionAsync(member, weak);
        }
        if (domain.Any(HasLeakedPackage))
            return $"plugin {package} domain was not restarted because a previous load context is still referenced";
        Track(await _sandbox.ScanAsync());
        foreach (var member in domain)
            if (_settings.Plugins.GetValueOrDefault(member) is { Enabled: false } && !IsHostRole(member))
                _host.Catalog.Remove(member);
        var messages = await ActivatePackagesAsync(domain);
        return messages.Count == 0 ? Removed(package, leaked: false) : string.Join(';', messages);
    }

    private void Track(PluginScanResult loaded)
    {
        var managedDirs = loaded.Managed.Select(entry => ValidInstallDirectory(entry.InstallDirectory)).ToArray();
        var nativeEntries = loaded.Native.Select(plugin =>
        {
            var path = (plugin as NativePluginLibrary)?.Context.SourcePath;
            return (Plugin: plugin, Path: path, Dir: ValidInstallDirectory(Path.GetDirectoryName(path)));
        }).ToArray();
        var sandboxEntries = _sandbox is null ? [] : _host.Catalog.PackageNames
            .Select(package => (Package: package, Path: _sandbox.ArtifactPath(package)))
            .Where(item => item.Path is not null)
            .Select(item => (item.Package, Path: item.Path!, Dir: ValidInstallDirectory(Path.GetDirectoryName(item.Path!))))
            .ToArray();

        lock (_stateGate)
        {
            var changed = false;
            var nativeChanged = false;
            for (var i = 0; i < loaded.Managed.Count; i++)
                changed |= TrackPathsLocked(loaded.Managed[i].Package, loaded.Managed[i].ArtifactPath, managedDirs[i], loaded.Managed[i]);
            foreach (var (plugin, path, dir) in nativeEntries)
            {
                if (!_nativePlugins.TryGetValue(plugin.Package, out var existingNative) || !ReferenceEquals(existingNative, plugin))
                {
                    _nativePlugins[plugin.Package] = plugin;
                    nativeChanged = true;
                    changed = true;
                }
                changed |= TrackPathsLocked(plugin.Package, path, dir);
            }
            foreach (var (package, path, dir) in sandboxEntries)
                changed |= TrackPathsLocked(package, path, dir);
            if (nativeChanged)
                RefreshNativeSnapshotLocked();
            if (changed)
                BumpPluginStateLocked();
        }
    }

    private bool TrackPathsLocked(string package, string? path, string? dir, ManagedPlugin? managed = null)
    {
        var changed = false;
        if (managed is not null)
        {
            if (!_loadedContexts.TryGetValue(package, out var existingContext) || !ReferenceEquals(existingContext, managed.Context))
            {
                _loadedContexts[package] = managed.Context;
                changed = true;
            }
            if (managed.SharedDependencies.Count > 0
                && (!_sharedDependencies.TryGetValue(package, out var existingDeps)
                    || !existingDeps.SequenceEqual(managed.SharedDependencies, StringComparer.Ordinal)))
            {
                _sharedDependencies[package] = managed.SharedDependencies;
                changed = true;
            }
        }
        if (path is not null && (!_artifactPaths.TryGetValue(package, out var existingPath) || !string.Equals(existingPath, path, StringComparison.Ordinal)))
        {
            _artifactPaths[package] = path;
            changed = true;
        }
        if (dir is not null && (!_installedDirectories.TryGetValue(package, out var existingDir) || !string.Equals(existingDir, dir, StringComparison.Ordinal)))
        {
            _installedDirectories[package] = dir;
            changed = true;
        }
        return changed;
    }

    private string? ValidInstallDirectory(string? directory)
        => directory is not null && IsInstallationDirectory(directory) ? directory : null;

    private bool IsInstallationDirectory(string directory)
        => string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)), Path.GetFullPath(_pluginsDirectory).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<(WeakReference? Weak, bool Leaked)> UnloadAsync(string package, bool force, bool reclaim, bool removeRegistration)
    {
        var leaked = await StopActivationAsync(package, force);
        if (!leaked)
            await FlushUiAsync().ConfigureAwait(false);
        return (leaked ? null : ReleaseRegistration(package, reclaim, removeRegistration), leaked);
    }

    private Task FlushUiAsync(CancellationToken cancellationToken = default)
        => _composition.Root.Get<Func<CancellationToken, Task>>(UiFlushServiceName, strict: false)?.Invoke(cancellationToken)
            ?? Task.CompletedTask;

    private async Task<bool> StopActivationAsync(string package, bool force)
    {
        var active = _composition.Root.Scheduler.Find(package) is not null;
        var activation = active ? await _composition.Root.Scheduler.UnloadAsync(package, force: force) : null;
        var leaked = active && activation?.State != ActivationState.Disposed;
        Release(ref activation);
        await _composition.Root.Scheduler.SettleAsync();
        return leaked;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? ReleaseRegistration(string package, bool reclaim, bool removeRegistration)
    {
        if (reclaim && _loadedContexts.Remove(package, out var context))
        {
            _host.Catalog.Remove(package);
            _sharedDependencies.Remove(package, out var shared);
            // One assembly can register several packages; unload its ALC and shared lease only after the last registration is gone.
            if (!_loadedContexts.Values.Contains(context))
            {
                if (shared is not null)
                    _host.SharedPool?.Release(shared);
                var weak = PluginUnloader.Unload(context);
                Release(ref context);
                return weak;
            }
        }
        INativePlugin? removedNative = null;
        if (removeRegistration)
        {
            lock (_stateGate)
            {
                if (_nativePlugins.Remove(package, out removedNative))
                {
                    RefreshNativeSnapshotLocked();
                    BumpPluginStateLocked();
                }
            }
        }
        if (removedNative is not null)
        {
            _host.Catalog.Remove(package);
            removedNative.Dispose();
        }
        if (removeRegistration && _sandbox is not null
            && !IsHostRole(package))
            _host.Catalog.Remove(package);
        return null;
    }

    private static void Release<T>(ref T? value) where T : class => value = null;

    private bool IsKnown(string package)
    {
        if (_composition.Root.Scheduler.Find(package) is not null
            || _host.Catalog.PackageNames.Contains(package, StringComparer.Ordinal))
            return true;
        lock (_stateGate)
            return _installedDirectories.ContainsKey(package)
                || _settings.Plugins.ContainsKey(package);
    }

    private bool IsManaged(string package)
        => Descriptor(package)?.Form == PluginForm.ManagedAssembly;

    private PluginDescriptor? Descriptor(string package)
        => _host.Catalog.TryDescribe(package, out var descriptor) ? descriptor : null;

    private PluginForm ExecutionForm(string package)
        => Descriptor(package)?.Form ?? _sandbox?.Form(package) ?? PluginForm.ManagedAssembly;

    private bool IsHostRole(string package)
        => PluginRoleResolver.Resolve(package, CapturePackageSnapshot(package).Setting, ExecutionForm(package)) == PluginExecution.Host;

    private static string FormName(PluginDescriptor descriptor)
    {
        var form = FormatPluginForm(descriptor.Form) ?? "native-library";
        return descriptor.Capabilities.HasFlag(PluginCapabilities.Unload) ? $"{form}, reclaimable" : form;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<bool> VerifyCollectionAsync(string package, WeakReference weak)
    {
        var (collected, report) = await Task.Run(() =>
        {
            var success = PluginUnloader.WaitForCollection(weak, out var detail, maxRounds: CollectionRounds);
            return (success, detail);
        });
        if (collected)
        {
            SetLeaked(package, null, leaked: false);
            return true;
        }
        MarkLeaked(package, weak);
        _composition.Root.Logger.Error("%s", $"plugin {package} load context could not be collected: {report}");
        return false;
    }

    private bool HasLeakedPackage(string package)
        => _leaked.TryGetValue(package, out var context) && context?.IsAlive != false;

    private void MarkLeaked(string package, WeakReference? weak) => SetLeaked(package, weak, leaked: true);

    private void ClearSettledLeak(string package)
    {
        if (_leaked.GetValueOrDefault(package)?.IsAlive != true)
            SetLeaked(package, null, leaked: false);
    }

    private void SetLeaked(string package, WeakReference? weak, bool leaked)
    {
        if (leaked)
            _leaked[package] = weak;
        else if (!_leaked.TryRemove(package, out _))
            return;
        lock (_stateGate)
            BumpPluginStateLocked();
    }

    private Task PersistAsync(string package, Func<PluginSetting?, PluginSetting> update,
        SettingsCommit? commit)
        => PersistAsync([package], update, commit);

    private async Task PersistAsync(IReadOnlyList<string> packages, Func<PluginSetting?, PluginSetting> update,
        SettingsCommit? commit)
    {
        await HarnessSettings.UpdatePluginsAsync(_home, packages, update, commit);
        var updatedPlugins = HarnessSettings.Load(_home).Plugins;
        MutateState(() => _settings.Plugins = updatedPlugins);
    }

    private static PluginSetting Toggled(PluginSetting? existing, bool enabled)
        => (existing ?? new PluginSetting()) with { Enabled = enabled };

    public void Dispose()
    {
        _composition.Root.Scheduler.ActivationStateChanged -= InvalidatePackageIdentitiesCache;
        _host.Catalog.Changed -= InvalidatePackageIdentitiesCache;
        InvalidatePackageIdentitiesCache();
        if (_sandbox is not null)
            foreach (var package in _host.Catalog.PackageNames.ToArray())
                if (!IsHostRole(package))
                    _host.Catalog.Remove(package);
        foreach (var group in _loadedContexts.GroupBy(entry => entry.Value))
        {
            foreach (var entry in group)
                _host.Catalog.Remove(entry.Key);
            if (_sharedDependencies.TryGetValue(group.First().Key, out var shared))
                _host.SharedPool?.Release(shared);
            if (group.Key.IsCollectible)
                group.Key.Unload();
        }
        _loadedContexts.Clear();
        _sharedDependencies.Clear();
        KeyValuePair<string, INativePlugin>[] nativeEntries = [];
        MutateState(() =>
        {
            nativeEntries = [.. _nativePlugins];
            _nativePlugins.Clear();
            _nativePluginSnapshot = [];
            _installedDirectories.Clear();
            _artifactPaths.Clear();
        });
        foreach (var entry in nativeEntries)
        {
            _host.Catalog.Remove(entry.Key);
            entry.Value.Dispose();
        }
        _mutation.Dispose();
    }

    private static string Removed(string package, bool leaked)
        => leaked
            ? $"plugin {package} removed, but settlement timed out (effects may still be running; marked leaked)"
            : $"plugin {package} removed";
}
