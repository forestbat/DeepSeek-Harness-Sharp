using System.Reflection;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Runtime;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Storage;
using Dsh.Subprocess;

namespace Dsh.Software;

/** Host-owned pure-C# software management facade; no external binaries required. */
public sealed class SoftwareService : IDisposable
{
    public const string ServiceName = "software";
    private const int MaxPlannedPlans = 16;
    private static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromSeconds(30);

    private readonly HarnessHome _home;
    private readonly SoftwareOptions _options;
    private readonly DshPaths? _paths;
    private readonly string? _homeDirOverride;
    private readonly ISoftwareCommandRunner _runner;
    private readonly bool _ownsRunner;
    private readonly Lock _activeRunsLock = new();
    private readonly Dictionary<string, CancellationTokenSource> _activeRuns = new(StringComparer.Ordinal);
    private readonly Lock _plannedLock = new();
    private readonly Dictionary<string, PlannedExecution> _plannedPlans = new(StringComparer.Ordinal);
    private readonly Queue<string> _plannedOrder = new();
    private readonly Lock _probeCacheLock = new();
    private CachedSnapshotProbe? _probeCache;
    private bool _disposed;

    public SoftwareService(
        HarnessHome home,
        SoftwareOptions options,
        Context? ctx = null,
        OutboundProxy? proxy = null,
        string? homeDirOverride = null,
        ISoftwareCommandRunner? runnerOverride = null)
    {
        _home = home;
        _options = options;
        _paths = ctx is not null ? DshPaths.FromContext(ctx) : null;
        _homeDirOverride = homeDirOverride;
        var effectiveProxy = proxy ?? ctx?.GetProp(OutboundProxy.PropName) as OutboundProxy;
        if (runnerOverride is not null)
        {
            _runner = runnerOverride;
            _ownsRunner = false;
        }
        else
        {
            var subprocess = ctx?.Get<SubprocessService>(SubprocessService.ServiceName, false);
            _runner = subprocess is not null
                ? new ProcessCommandRunner(subprocess, effectiveProxy)
                : new ProcessCommandRunner(effectiveProxy);
            _ownsRunner = true;
        }
    }

    public HarnessHome Home => _home;
    public SoftwareOptions Options => _options;

    public static string EngineVersion
        => typeof(SoftwareService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
           ?? "1.0.0";

    public SoftwareFacts ProbeFacts()
    {
        var resolvedPaths = _paths ?? DshPaths.Default(_home.Root);
        return SoftwareFacts.Probe(resolvedPaths, homeDirOverride: _homeDirOverride);
    }

    public string BuildEffectivePath(CatalogDocument catalog, SoftwareFacts facts)
    {
        List<string> extraDirs = [.. catalog.Env.Path];
        foreach (var (_, tool) in catalog.Tools)
        {
            if (tool.Shell?.Path is { Count: > 0 } p)
                extraDirs.AddRange(p);
        }
        return SoftwareShell.BuildEffectivePath(extraDirs, facts.HomeDir, os: facts.Os);
    }

    public void InvalidateCache()
    {
        lock (_probeCacheLock)
            _probeCache = null;
    }

    public Task<string> EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var facts = ProbeFacts();
        Directory.CreateDirectory(facts.StateDir);
        Directory.CreateDirectory(facts.ConfigDir);
        return Task.FromResult(EngineVersion);
    }

    public async Task<SoftwareSnapshot> QuerySnapshotAsync(bool refreshLatest = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (refreshLatest)
            InvalidateCache();

        var (facts, loadResult, store, state, effectivePath) = PrepareContext();
        var mode = refreshLatest ? LatestFetchMode.Force : LatestFetchMode.CacheOnly;
        var statuses = await GetOrProbeStatusesAsync(
            loadResult, state, facts, effectivePath, store, mode, forceProbe: refreshLatest, cancellationToken).ConfigureAwait(false);

        var bundlesByItem = IndexBundles(loadResult.Document);
        var items = statuses.Select(status => new SoftwareSnapshotItem(
            status,
            DescribeItem(loadResult.Document, status),
            bundlesByItem.GetValueOrDefault(status.Id) ?? [],
            SoftwareCatalogRegistry.IsRecommended(status.Id))).ToList();

        return new SoftwareSnapshot(
            Available: true,
            PlatformSupported: true,
            EngineVersion: EngineVersion,
            Items: items);
    }

    public async Task<SoftwarePlan> PlanAsync(
        string operation,
        IReadOnlyList<string> items,
        bool force = false,
        CancellationToken cancellationToken = default,
        bool issuePlanId = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (facts, loadResult, store, state, effectivePath) = PrepareContext();
        var statuses = await GetOrProbeStatusesAsync(
            loadResult, state, facts, effectivePath, store, LatestFetchMode.CacheOnly, forceProbe: false, cancellationToken).ConfigureAwait(false);

        var plan = BuildPlan(operation, items, force, statuses, loadResult.Document, state, store, facts);
        if (issuePlanId)
        {
            var planId = Guid.NewGuid().ToString("N");
            plan = plan with { PlanId = planId };
            var presentIds = new HashSet<string>(statuses.Where(s => s.Present).Select(s => s.Id), StringComparer.Ordinal);
            StorePlannedExecution(planId, new PlannedExecution(plan, operation, items, facts, loadResult, store, state, effectivePath, presentIds));
        }
        return plan;
    }

    public void DiscardPlan(string? planId)
    {
        if (string.IsNullOrWhiteSpace(planId))
            return;
        lock (_plannedLock)
            _plannedPlans.Remove(planId);
    }

    public async Task<SoftwareRunSummary> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force = false,
        Action<SoftwareRunEvent>? onEvent = null,
        string? planId = null,
        CancellationToken cancellationToken = default,
        ToolRunContext? runContext = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        if (!string.IsNullOrWhiteSpace(planId))
        {
            var planned = TakePlannedExecution(planId)
                ?? throw new InvalidOperationException($"Software plan '{planId}' is missing or expired; re-plan before running.");
            SoftwarePlanner.ValidateApprovedPlan(planned.Plan, planned.LoadResult.Document, planned.Facts, planned.PresentIds);
            return await ExecutePlannedAsync(runId, planned, onEvent, cancellationToken, runContext).ConfigureAwait(false);
        }

        var (facts, loadResult, store, state, effectivePath) = PrepareContext();
        var statuses = await GetOrProbeStatusesAsync(
            loadResult, state, facts, effectivePath, store, LatestFetchMode.CacheOnly, forceProbe: false, cancellationToken).ConfigureAwait(false);
        var presentIds = new HashSet<string>(statuses.Where(s => s.Present).Select(s => s.Id), StringComparer.Ordinal);
        var plan = BuildPlan(operation, items, force, statuses, loadResult.Document, state, store, facts);
        return await ExecutePlannedAsync(runId, new PlannedExecution(plan, operation, items, facts, loadResult, store, state, effectivePath, presentIds), onEvent, cancellationToken, runContext).ConfigureAwait(false);
    }

    public async Task<SoftwareRunSummary> RunPlanAsync(
        string runId,
        SoftwarePlan plan,
        Action<SoftwareRunEvent>? onEvent = null,
        CancellationToken cancellationToken = default,
        ToolRunContext? runContext = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(plan);

        if (plan.PlanId is { } id && TakePlannedExecution(id) is { } cached)
        {
            SoftwarePlanner.ValidateApprovedPlan(cached.Plan, cached.LoadResult.Document, cached.Facts, cached.PresentIds);
            return await ExecutePlannedAsync(runId, cached, onEvent, cancellationToken, runContext).ConfigureAwait(false);
        }

        var (facts, loadResult, store, state, effectivePath) = PrepareContext();
        var statuses = await GetOrProbeStatusesAsync(
            loadResult, state, facts, effectivePath, store, LatestFetchMode.CacheOnly, forceProbe: false, cancellationToken).ConfigureAwait(false);
        var presentIds = new HashSet<string>(statuses.Where(s => s.Present).Select(s => s.Id), StringComparer.Ordinal);
        SoftwarePlanner.ValidateApprovedPlan(plan, loadResult.Document, facts, presentIds);
        return await ExecutePlannedAsync(runId, new PlannedExecution(plan, "install", [], facts, loadResult, store, state, effectivePath, presentIds), onEvent, cancellationToken, runContext).ConfigureAwait(false);
    }

    public bool CancelRun(string runId)
    {
        lock (_activeRunsLock)
        {
            if (_activeRuns.TryGetValue(runId, out var cts))
            {
                cts.Cancel();
                return true;
            }
        }
        return false;
    }

    public async Task<SoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var (facts, loadResult, store, state, effectivePath) = PrepareContext();
        if (!loadResult.Document.Tools.ContainsKey(itemId))
            throw new KeyNotFoundException($"Unknown software item '{itemId}'.");

        var scope = CollectItemScope(loadResult.Document, itemId);
        var cached = TryGetValidCache(loadResult, effectivePath);
        if (cached is not null &&
            cached.StatusesById.TryGetValue(itemId, out var cachedStatus) &&
            cached.ProbesById.TryGetValue(itemId, out var cachedProbe) &&
            scope.All(id => !loadResult.Document.Tools.ContainsKey(id) || cached.StatusesById.ContainsKey(id)))
        {
            List<SoftwareItemStatus> cachedScopeStatuses = [.. scope.Where(cached.StatusesById.ContainsKey).Select(id => cached.StatusesById[id])];
            SoftwareProbeOut? cachedProbeOut = cachedProbe.ProbeCommand is not null
                ? new SoftwareProbeOut(cachedProbe.ProbeCommand, cachedProbe.ProbeExitCode, cachedProbe.ProbeOutput ?? "")
                : null;
            var cachedPlan = SoftwarePlanner.PlanInstall([itemId], cachedScopeStatuses, loadResult.Document, facts, force: true);
            return new SoftwareExplain(cachedStatus, DescribeItem(loadResult.Document, cachedStatus), cachedProbeOut, cachedPlan);
        }

        Dictionary<string, ToolProbeResult> collectedProbes = new(StringComparer.Ordinal);
        var statuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            loadResult.Document,
            state,
            facts,
            effectivePath,
            _runner,
            LatestFetchMode.CacheOnly,
            store,
            _runner.RecommendedConcurrency(_options.Jobs ?? SoftwareOptions.DefaultJobs),
            cancellationToken,
            itemFilter: scope,
            cachedProbes: cached?.ProbesById,
            collectedProbes: collectedProbes).ConfigureAwait(false);

        MergeProbeCache(loadResult, effectivePath, statuses, collectedProbes, isFullSnapshot: false);

        var status = statuses.FirstOrDefault(item => string.Equals(item.Id, itemId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Unknown software item '{itemId}'.");
        var probe = collectedProbes[itemId];
        SoftwareProbeOut? probeOut = probe.ProbeCommand is not null
            ? new SoftwareProbeOut(probe.ProbeCommand, probe.ProbeExitCode, probe.ProbeOutput ?? "")
            : null;

        var plan = SoftwarePlanner.PlanInstall([itemId], statuses, loadResult.Document, facts, force: true);
        return new SoftwareExplain(status, DescribeItem(loadResult.Document, status), probeOut, plan);
    }

    public SoftwareDoctor Doctor()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (facts, loadResult, _, _, effectivePath) = PrepareContext();
        var sep = facts.Os == "windows" ? ';' : ':';
        var pathDirs = effectivePath.Split(sep, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(facts.Os == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Select(dir => new SoftwarePathDir(dir, Directory.Exists(dir)))
            .ToList();
        var validationErrors = CatalogValidator.Validate(loadResult.Document);
        List<string> warnings = [.. loadResult.Warnings, .. validationErrors];
        return new SoftwareDoctor(EngineVersion, facts.ToSnapshot(), pathDirs, warnings, facts.StateDir, facts.ConfigDir);
    }

    private async Task<SoftwareRunSummary> ExecutePlannedAsync(
        string runId,
        PlannedExecution planned,
        Action<SoftwareRunEvent>? onEvent,
        CancellationToken cancellationToken,
        ToolRunContext? runContext)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_activeRunsLock)
        {
            if (!_activeRuns.TryAdd(runId, linked))
                throw new InvalidOperationException($"Software run '{runId}' is already active.");
        }

        try
        {
            if (string.Equals(planned.Operation, "install", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var target in planned.RequestedItems)
                {
                    if (planned.LoadResult.Document.Bundles.ContainsKey(target))
                        planned.State.Bundles.Add(target);
                }
            }

            return await SoftwareExecutor.ExecuteAsync(
                runId,
                planned.Plan,
                planned.LoadResult.Document,
                planned.State,
                planned.Facts,
                planned.EffectivePath,
                _runner,
                planned.Store,
                _options,
                onEvent,
                linked.Token,
                runContext).ConfigureAwait(false);
        }
        finally
        {
            InvalidateCache();
            lock (_activeRunsLock)
                _activeRuns.Remove(runId);
        }
    }

    private async Task<IReadOnlyList<SoftwareItemStatus>> GetOrProbeStatusesAsync(
        CatalogLoadResult loadResult,
        SoftwareState state,
        SoftwareFacts facts,
        string effectivePath,
        SoftwareStateStore store,
        LatestFetchMode latestMode,
        bool forceProbe,
        CancellationToken cancellationToken)
    {
        CachedSnapshotProbe? cached = null;
        if (!forceProbe && latestMode == LatestFetchMode.CacheOnly)
        {
            cached = TryGetValidCache(loadResult, effectivePath);
            if (cached is { IsFullSnapshot: true })
                return [.. cached.StatusesById.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => pair.Value)];
        }

        Dictionary<string, ToolProbeResult> collectedProbes = new(StringComparer.Ordinal);
        var statuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            loadResult.Document,
            state,
            facts,
            effectivePath,
            _runner,
            latestMode,
            store,
            _runner.RecommendedConcurrency(_options.Jobs ?? SoftwareOptions.DefaultJobs),
            cancellationToken,
            cachedProbes: cached?.ProbesById,
            collectedProbes: collectedProbes).ConfigureAwait(false);

        MergeProbeCache(loadResult, effectivePath, statuses, collectedProbes, isFullSnapshot: true);
        return statuses;
    }

    private CachedSnapshotProbe? TryGetValidCache(CatalogLoadResult loadResult, string effectivePath)
    {
        lock (_probeCacheLock)
        {
            if (_probeCache is { } cached &&
                DateTimeOffset.UtcNow - cached.ProbedAt < ProbeCacheTtl &&
                ReferenceEquals(cached.Catalog, loadResult.Document) &&
                string.Equals(cached.OverlayKey, loadResult.OverlayKey, StringComparison.Ordinal) &&
                string.Equals(cached.EffectivePath, effectivePath, StringComparison.Ordinal))
            {
                return cached;
            }
            return null;
        }
    }

    private void MergeProbeCache(
        CatalogLoadResult loadResult,
        string effectivePath,
        IReadOnlyList<SoftwareItemStatus> statuses,
        IReadOnlyDictionary<string, ToolProbeResult> probes,
        bool isFullSnapshot)
    {
        lock (_probeCacheLock)
        {
            var canMerge = _probeCache is { } existing &&
                DateTimeOffset.UtcNow - existing.ProbedAt < ProbeCacheTtl &&
                ReferenceEquals(existing.Catalog, loadResult.Document) &&
                string.Equals(existing.OverlayKey, loadResult.OverlayKey, StringComparison.Ordinal) &&
                string.Equals(existing.EffectivePath, effectivePath, StringComparison.Ordinal);

            Dictionary<string, SoftwareItemStatus> mergedStatuses = canMerge
                ? new Dictionary<string, SoftwareItemStatus>(_probeCache!.StatusesById, StringComparer.Ordinal)
                : new Dictionary<string, SoftwareItemStatus>(StringComparer.Ordinal);
            foreach (var status in statuses)
                mergedStatuses[status.Id] = status;

            Dictionary<string, ToolProbeResult> mergedProbes = canMerge
                ? new Dictionary<string, ToolProbeResult>(_probeCache!.ProbesById, StringComparer.Ordinal)
                : new Dictionary<string, ToolProbeResult>(StringComparer.Ordinal);
            foreach (var (id, probe) in probes)
                mergedProbes[id] = probe;

            var probedAt = canMerge ? _probeCache!.ProbedAt : DateTimeOffset.UtcNow;
            var full = isFullSnapshot || (canMerge && _probeCache!.IsFullSnapshot);
            _probeCache = new CachedSnapshotProbe(mergedStatuses, mergedProbes, loadResult.Document, loadResult.OverlayKey, effectivePath, probedAt, full);
        }
    }

    private void StorePlannedExecution(string planId, PlannedExecution planned)
    {
        lock (_plannedLock)
        {
            while (_plannedPlans.Count >= MaxPlannedPlans && _plannedOrder.TryDequeue(out var oldest))
                _plannedPlans.Remove(oldest);
            _plannedPlans[planId] = planned;
            _plannedOrder.Enqueue(planId);
        }
    }

    private PlannedExecution? TakePlannedExecution(string planId)
    {
        lock (_plannedLock)
            return _plannedPlans.Remove(planId, out var planned) ? planned : null;
    }

    private (SoftwareFacts Facts, CatalogLoadResult Catalog, SoftwareStateStore Store, SoftwareState State, string EffectivePath) PrepareContext()
    {
        var facts = ProbeFacts();
        var loadResult = CatalogLoader.Load(facts.ConfigDir, _options.CatalogOverlayPaths, facts.StateDir);
        var store = CreateStateStore(facts);
        var state = store.LoadState();
        var effectivePath = BuildEffectivePath(loadResult.Document, facts);
        return (facts, loadResult, store, state, effectivePath);
    }

    private SoftwareStateStore CreateStateStore(SoftwareFacts facts)
    {
        var resolvedPaths = _paths ?? DshPaths.Default(_home.Root);
        return new SoftwareStateStore(facts.StateDir, Path.Combine(resolvedPaths.CachePath, "software"));
    }

    private static SoftwarePlan BuildPlan(
        string operation,
        IReadOnlyList<string> items,
        bool force,
        IReadOnlyList<SoftwareItemStatus> statuses,
        CatalogDocument catalog,
        SoftwareState state,
        SoftwareStateStore store,
        SoftwareFacts facts) => operation.ToLowerInvariant() switch
    {
        "install" => SoftwarePlanner.PlanInstall(items, statuses, catalog, facts, force),
        "update" => SoftwarePlanner.PlanUpdate(items, statuses, catalog, facts),
        "retry" => SoftwarePlanner.PlanRetry(store.LoadLastRun(state), statuses, catalog, facts),
        _ => throw new ArgumentException($"Unsupported software operation '{operation}'.", nameof(operation)),
    };

    private static Dictionary<string, IReadOnlyList<string>> IndexBundles(CatalogDocument catalog)
    {
        Dictionary<string, List<string>> map = new(StringComparer.Ordinal);
        foreach (var bundleId in catalog.Bundles.Keys.OrderBy(static id => id, StringComparer.Ordinal))
        {
            foreach (var itemId in catalog.ExpandBundle(bundleId))
            {
                if (!map.TryGetValue(itemId, out var list))
                {
                    list = [];
                    map[itemId] = list;
                }
                list.Add(bundleId);
            }
        }
        return map.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value, StringComparer.Ordinal);
    }

    private static HashSet<string> CollectItemScope(CatalogDocument catalog, string rootId)
    {
        HashSet<string> scope = new(StringComparer.Ordinal);
        Stack<string> pending = [];
        pending.Push(rootId);
        while (pending.Count > 0)
        {
            var id = pending.Pop();
            if (!scope.Add(id))
                continue;
            if (catalog.Tools.TryGetValue(id, out var tool))
            {
                foreach (var dep in tool.Depends)
                    pending.Push(dep);
                foreach (var entry in tool.Install)
                {
                    foreach (var dep in entry.Depends)
                        pending.Push(dep);
                    if (entry.Method is { Length: > 0 } via && catalog.Methods.TryGetValue(via, out var method))
                    {
                        foreach (var expected in method.Expects)
                            pending.Push(expected);
                    }
                }
            }
        }
        return scope;
    }

    private static string? DescribeItem(CatalogDocument catalog, SoftwareItemStatus status)
        => catalog.Tools.TryGetValue(status.Id, out var tool) ? tool.Desc : null;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_activeRunsLock)
        {
            foreach (var (_, cts) in _activeRuns)
            {
                cts.Cancel();
                cts.Dispose();
            }
            _activeRuns.Clear();
        }
        lock (_plannedLock)
        {
            _plannedPlans.Clear();
            _plannedOrder.Clear();
        }
        if (_ownsRunner && _runner is IDisposable disposable)
            disposable.Dispose();
    }

    private sealed record CachedSnapshotProbe(
        IReadOnlyDictionary<string, SoftwareItemStatus> StatusesById,
        IReadOnlyDictionary<string, ToolProbeResult> ProbesById,
        CatalogDocument Catalog,
        string OverlayKey,
        string EffectivePath,
        DateTimeOffset ProbedAt,
        bool IsFullSnapshot);

    private sealed record PlannedExecution(
        SoftwarePlan Plan,
        string Operation,
        IReadOnlyList<string> RequestedItems,
        SoftwareFacts Facts,
        CatalogLoadResult LoadResult,
        SoftwareStateStore Store,
        SoftwareState State,
        string EffectivePath,
        IReadOnlySet<string> PresentIds);
}
