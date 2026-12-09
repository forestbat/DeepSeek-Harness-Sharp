using System.Collections.Concurrent;
using System.Reflection;
using Dsh.Boot;
using Dsh.Runtime;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Storage;

namespace Dsh.Software;

/** Host-owned pure-C# software management facade; no external binaries required. */
public sealed class SoftwareService : IDisposable
{
    public const string ServiceName = "software";

    private readonly HarnessHome _home;
    private readonly SoftwareOptions _options;
    private readonly OutboundProxy? _proxy;
    private readonly string? _homeDirOverride;
    private readonly ISoftwareCommandRunner _runner;
    private readonly bool _ownsRunner;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new(StringComparer.Ordinal);
    private bool _disposed;

    public SoftwareService(
        HarnessHome home,
        SoftwareOptions options,
        OutboundProxy? proxy = null,
        string? homeDirOverride = null,
        ISoftwareCommandRunner? runnerOverride = null)
    {
        _home = home;
        _options = options;
        _proxy = proxy;
        _homeDirOverride = homeDirOverride;
        if (runnerOverride is not null)
        {
            _runner = runnerOverride;
            _ownsRunner = false;
        }
        else
        {
            _runner = new ProcessCommandRunner(proxy);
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
        var stateDir = !string.IsNullOrWhiteSpace(_options.StateDirectory)
            ? Path.GetFullPath(_options.StateDirectory)
            : _home.SubPath("software");
        var configDir = Path.Combine(stateDir, "config");
        var facts = SoftwareFacts.Probe(stateDir, configDir, userMode: _options.UserMode);
        return string.IsNullOrWhiteSpace(_homeDirOverride)
            ? facts
            : facts with { HomeDir = _homeDirOverride };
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
        var (facts, loadResult, store, fs, state, effectivePath) = PrepareContext();
        var mode = refreshLatest ? LatestFetchMode.Force : LatestFetchMode.CacheOnly;
        var statuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            loadResult.Document,
            state,
            facts,
            effectivePath,
            _runner,
            fs,
            mode,
            store,
            _runner.RecommendedConcurrency(_options.Jobs ?? SoftwareOptions.DefaultJobs),
            cancellationToken).ConfigureAwait(false);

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
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (facts, loadResult, store, fs, state, effectivePath) = PrepareContext();
        var statuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            loadResult.Document,
            state,
            facts,
            effectivePath,
            _runner,
            fs,
            LatestFetchMode.CacheOnly,
            store,
            _runner.RecommendedConcurrency(_options.Jobs ?? SoftwareOptions.DefaultJobs),
            cancellationToken).ConfigureAwait(false);

        return BuildPlan(operation, items, force, statuses, loadResult.Document, state, store, facts);
    }

    public async Task<SoftwareRunSummary> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force = false,
        Action<SoftwareRunEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!_activeRuns.TryAdd(runId, linked))
            throw new InvalidOperationException($"Software run '{runId}' is already active.");

        try
        {
            var (facts, loadResult, store, fs, state, effectivePath) = PrepareContext();
            var statuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
                loadResult.Document,
                state,
                facts,
                effectivePath,
                _runner,
                fs,
                LatestFetchMode.CacheOnly,
                store,
                _runner.RecommendedConcurrency(_options.Jobs ?? SoftwareOptions.DefaultJobs),
                linked.Token).ConfigureAwait(false);

            var plan = BuildPlan(operation, items, force, statuses, loadResult.Document, state, store, facts);
            if (string.Equals(operation, "install", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var target in items)
                {
                    if (loadResult.Document.Bundles.ContainsKey(target))
                        state.Bundles.Add(target);
                }
            }

            return await SoftwareExecutor.ExecuteAsync(
                runId,
                plan,
                loadResult.Document,
                state,
                facts,
                effectivePath,
                _runner,
                store,
                fs,
                _options,
                onEvent,
                linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _activeRuns.TryRemove(runId, out _);
        }
    }

    public bool CancelRun(string runId)
    {
        if (_activeRuns.TryGetValue(runId, out var cts))
        {
            cts.Cancel();
            return true;
        }
        return false;
    }

    public async Task<SoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var (facts, loadResult, store, fs, state, effectivePath) = PrepareContext();
        if (!loadResult.Document.Tools.ContainsKey(itemId) && !loadResult.Document.Configs.ContainsKey(itemId))
            throw new KeyNotFoundException($"Unknown software item '{itemId}'.");

        var scope = CollectItemScope(loadResult.Document, itemId);
        var statuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            loadResult.Document,
            state,
            facts,
            effectivePath,
            _runner,
            fs,
            LatestFetchMode.CacheOnly,
            store,
            _runner.RecommendedConcurrency(_options.Jobs ?? SoftwareOptions.DefaultJobs),
            cancellationToken,
            itemFilter: scope).ConfigureAwait(false);

        var status = statuses.FirstOrDefault(item => string.Equals(item.Id, itemId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Unknown software item '{itemId}'.");

        SoftwareProbeOut? probe = null;
        if (loadResult.Document.Tools.TryGetValue(itemId, out var tool))
        {
            var bin = loadResult.Document.PrimaryBin(itemId, tool);
            var resolvedBin = SoftwareStatusProbe.FindFirstBinary(loadResult.Document.EffectiveBins(itemId, tool), effectivePath, facts.Os) ?? bin;
            var vars = TemplateVariables.Identity(facts, SoftwareStatusProbe.ResolveBinDir(loadResult.Document, facts, ScopeSpec.User), itemId, resolvedBin);
            var rawCmd = tool.Detect?.Cmd ?? $"{SoftwareShell.Quote(resolvedBin, facts.Os)} --version";
            var cmd = CatalogTemplate.Expand(rawCmd, vars, ExpandContext.Shell);
            var res = await _runner.CaptureAsync(cmd, facts, effectivePath, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            var outText = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
            probe = new SoftwareProbeOut(cmd, res.ExitCode, outText.Trim());
        }

        var plan = SoftwarePlanner.PlanInstall([itemId], statuses, loadResult.Document, facts, force: true);
        return new SoftwareExplain(status, DescribeItem(loadResult.Document, status), probe, plan);
    }

    public SoftwareDoctor Doctor()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (facts, loadResult, _, _, _, effectivePath) = PrepareContext();
        var sep = facts.Os == "windows" ? ';' : ':';
        var pathDirs = effectivePath.Split(sep, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(facts.Os == "windows" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Select(dir => new SoftwarePathDir(dir, Directory.Exists(dir)))
            .ToList();
        var validationErrors = CatalogValidator.Validate(loadResult.Document);
        List<string> warnings = [.. loadResult.Warnings, .. validationErrors];
        return new SoftwareDoctor(EngineVersion, facts.ToSnapshot(), pathDirs, warnings, facts.StateDir, facts.ConfigDir);
    }

    public SoftwareCatalogSummary GetCatalogSummary()
    {
        var loadResult = LoadValidatedCatalog();
        Dictionary<string, SoftwareCatalogItem> tools = loadResult.Document.Tools.ToDictionary(
            p => p.Key, p => new SoftwareCatalogItem(p.Value.Desc, p.Value.Category), StringComparer.Ordinal);
        Dictionary<string, SoftwareCatalogItem> configs = loadResult.Document.Configs.ToDictionary(
            p => p.Key, p => new SoftwareCatalogItem(p.Value.Desc, p.Value.Category), StringComparer.Ordinal);
        Dictionary<string, SoftwareCatalogBundle> bundles = loadResult.Document.Bundles.ToDictionary(
            p => p.Key, p => new SoftwareCatalogBundle(p.Value.Name, p.Value.Desc, p.Value.Items, p.Value.Bundles), StringComparer.Ordinal);
        return new SoftwareCatalogSummary(tools, configs, bundles);
    }

    private (SoftwareFacts Facts, CatalogLoadResult Catalog, SoftwareStateStore Store, SoftwareFs Fs, SoftwareState State, string EffectivePath) PrepareContext()
    {
        var facts = ProbeFacts();
        var loadResult = CatalogLoader.Load(facts.ConfigDir, _options.CatalogOverlayPaths, facts.StateDir);
        var store = new SoftwareStateStore(facts.StateDir);
        var fs = new SoftwareFs(store.BackupsDir, facts.HomeDir);
        var state = store.LoadState();
        List<string> extraDirs = [.. loadResult.Document.Env.Path];
        foreach (var (_, tool) in loadResult.Document.Tools)
        {
            if (tool.Shell?.Path is { Count: > 0 } p)
                extraDirs.AddRange(p);
        }
        var effectivePath = SoftwareShell.BuildEffectivePath(extraDirs, facts.HomeDir, os: facts.Os);
        return (facts, loadResult, store, fs, state, effectivePath);
    }

    private CatalogLoadResult LoadValidatedCatalog()
    {
        var facts = ProbeFacts();
        return CatalogLoader.Load(facts.ConfigDir, _options.CatalogOverlayPaths, facts.StateDir);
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
        "revert" => SoftwarePlanner.PlanRevert(items, state, catalog, facts),
        "retry" => SoftwarePlanner.PlanRetry(store.LoadLastRun(state), statuses, catalog, state, facts),
        _ => throw new ArgumentException($"Unsupported software operation '{operation}'.", nameof(operation)),
    };

    private static Dictionary<string, IReadOnlyList<string>> IndexBundles(CatalogDocument catalog)
    {
        Dictionary<string, List<string>> map = new(StringComparer.Ordinal);
        foreach (var bundleId in catalog.Bundles.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            foreach (var item in catalog.ExpandBundle(bundleId))
            {
                if (!map.TryGetValue(item, out var list))
                {
                    list = [];
                    map[item] = list;
                }
                if (!list.Contains(bundleId, StringComparer.Ordinal))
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
            else if (catalog.Configs.TryGetValue(id, out var cfg))
            {
                foreach (var dep in cfg.Depends)
                    pending.Push(dep);
            }
        }
        return scope;
    }

    private static string? DescribeItem(CatalogDocument catalog, SoftwareItemStatus status)
        => catalog.Tools.TryGetValue(status.Id, out var tool) ? tool.Desc
         : catalog.Configs.TryGetValue(status.Id, out var cfg) ? cfg.Desc
         : null;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var (_, cts) in _activeRuns)
        {
            cts.Cancel();
            cts.Dispose();
        }
        _activeRuns.Clear();
        if (_ownsRunner && _runner is IDisposable disposable)
            disposable.Dispose();
    }
}
