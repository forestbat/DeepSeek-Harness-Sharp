using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dsh.Software.Catalog;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Storage;

namespace Dsh.Software.Engine;

public enum LatestFetchMode
{
    CacheOnly,
    IfStale,
    Force,
}

public sealed record LatestOutcome(string? Version = null, string? Error = null);

/** Probes installed tools/configs, runs deduplicated installed/latest queries, and computes snapshot statuses. */
public static class SoftwareStatusProbe
{
    private static readonly TimeSpan DetectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LatestSuccessTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan LatestErrorTtl = TimeSpan.FromMinutes(30);
    private static readonly Regex DefaultVersionRegex = new(@"(\d+\.\d+(?:\.\d+)*(?:[-+][0-9A-Za-z.-]+)?)", RegexOptions.Compiled);

    public static readonly IReadOnlySet<string> PackageMethods = new HashSet<string>(StringComparer.Ordinal)
    {
        "apt",
        "dnf",
        "pacman",
        "zypper",
    };

    public static async Task<IReadOnlyList<SoftwareItemStatus>> ProbeSnapshotAsync(
        CatalogDocument catalog,
        SoftwareState state,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        SoftwareFs fs,
        LatestFetchMode latestMode,
        SoftwareStateStore? stateStore,
        int concurrency,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? itemFilter = null)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var toolDetectTasks = catalog.Tools
            .Where(pair => itemFilter is null || itemFilter.Contains(pair.Key))
            .ToDictionary(
                pair => pair.Key,
                pair => DetectToolAsync(pair.Key, pair.Value, catalog, facts, effectivePath, runner, gate, cancellationToken),
                StringComparer.Ordinal);
        var configCheckTasks = catalog.Configs
            .Where(pair => itemFilter is null || itemFilter.Contains(pair.Key))
            .ToDictionary(
                pair => pair.Key,
                pair => CheckConfigAsync(pair.Key, pair.Value, catalog, facts, effectivePath, runner, fs, gate, cancellationToken),
                StringComparer.Ordinal);

        await Task.WhenAll(toolDetectTasks.Values.Cast<Task>().Concat(configCheckTasks.Values)).ConfigureAwait(false);

        HashSet<string> presentIds = new(StringComparer.Ordinal);
        foreach (var (id, task) in toolDetectTasks)
        {
            if (task.Result.Present)
                presentIds.Add(id);
        }

        var installedQueryResults = await RunInstalledQueriesAsync(catalog, facts, effectivePath, runner, presentIds, gate, cancellationToken).ConfigureAwait(false);
        var latestResults = await ResolveLatestVersionsAsync(
            catalog, facts, effectivePath, runner, presentIds, latestMode, stateStore, gate, cancellationToken, itemFilter).ConfigureAwait(false);

        List<SoftwareItemStatus> statuses = [];
        foreach (var (id, _) in toolDetectTasks.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var tool = catalog.Tools[id];
            var detect = await toolDetectTasks[id].ConfigureAwait(false);
            var route = SoftwarePlanner.ChooseToolRoute(id, tool, catalog, facts, preferSystem: !facts.UserMode, presentIds);
            string? methodVersion = null;
            if (route.Chosen is { InstalledQuery: { } iq } &&
                installedQueryResults.TryGetValue(iq.Cmd!, out var queryStdout))
            {
                methodVersion = ExtractVersion(queryStdout, iq.Regex);
            }

            var effectiveVersion = methodVersion ?? detect.Version;
            var latest = latestResults.GetValueOrDefault(id);
            var (ownership, ownershipRoute) = ClassifyOwnership(id, tool, state, detect.Present, detect.Path, methodVersion is not null, route.Chosen, facts);
            var isOutdated = detect.Present && IsVersionOutdated(effectiveVersion, latest?.Version, route.Chosen?.Via, route.Chosen?.HasLatestOverride == true);
            var label = ClassifyToolLabel(id, tool, state, facts, detect.Present, isOutdated, route);

            statuses.Add(new SoftwareItemStatus(
                Id: id,
                Kind: "tool",
                Category: tool.Category ?? "",
                Label: label,
                Present: detect.Present,
                Version: detect.Version,
                MethodVersion: methodVersion,
                Ownership: ownership,
                Path: detect.Path,
                Desired: state.Include.Contains(id),
                Seen: state.Seen.Contains(id),
                Via: route.Chosen?.Via,
                Scope: route.Chosen?.Scope,
                Route: ownershipRoute,
                Latest: latest?.Version,
                LatestError: latest?.Error,
                Reason: route.Reason,
                LastError: state.LastError.GetValueOrDefault(id)));
        }

        foreach (var (id, _) in configCheckTasks.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var cfg = catalog.Configs[id];
            var present = await configCheckTasks[id].ConfigureAwait(false);
            var applies = CatalogTemplate.EvaluatePredicates(cfg.When, facts);
            var recordedApplied = state.Configs.TryGetValue(id, out var rec) && rec.Applied;
            var label = !applies ? "n/a"
                : state.LastError.ContainsKey(id) ? "failed"
                : present ? "applied"
                : recordedApplied ? "drifted"
                : !state.Seen.Contains(id) ? "new"
                : "missing";

            statuses.Add(new SoftwareItemStatus(
                Id: id,
                Kind: "config",
                Category: cfg.Category ?? "",
                Label: label,
                Present: present,
                Ownership: recordedApplied ? "managed" : (present ? "external" : null),
                Desired: state.Include.Contains(id),
                Seen: state.Seen.Contains(id),
                Scope: (cfg.Scope ?? ScopeSpec.User).ToString().ToLowerInvariant(),
                Reason: applies ? null : "not applicable on this host",
                LastError: state.LastError.GetValueOrDefault(id)));
        }

        return statuses;
    }

    public static string? ExtractVersion(string output, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        var regex = string.IsNullOrWhiteSpace(pattern)
            ? DefaultVersionRegex
            : new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        var match = regex.Match(output);
        if (!match.Success)
            return null;
        return match.Groups.Count > 1 && match.Groups[1].Success
            ? match.Groups[1].Value.Trim()
            : match.Groups[0].Value.Trim();
    }

    public static string? ExtractJsonPath(string json, string dottedPath)
    {
        var segments = dottedPath.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return null;

        var bytes = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(bytes);
        return WalkJsonPath(ref reader, segments, 0);
    }

    private static string? WalkJsonPath(ref Utf8JsonReader reader, string[] segments, int depth)
    {
        if (!reader.Read())
            return null;

        if (depth >= segments.Length)
        {
            return reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString(),
                JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
                JsonTokenType.True => "true",
                JsonTokenType.False => "false",
                _ => null,
            };
        }

        var target = segments[depth];
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var prop = reader.GetString();
                if (string.Equals(prop, target, StringComparison.Ordinal))
                    return WalkJsonPath(ref reader, segments, depth + 1);
                if (!reader.Read())
                    return null;
                reader.Skip();
            }
            return null;
        }

        if (reader.TokenType == JsonTokenType.StartArray && int.TryParse(target, out var index) && index >= 0)
        {
            var current = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (current == index)
                {
                    if (depth + 1 >= segments.Length)
                    {
                        return reader.TokenType switch
                        {
                            JsonTokenType.String => reader.GetString(),
                            JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
                            JsonTokenType.True => "true",
                            JsonTokenType.False => "false",
                            _ => null,
                        };
                    }
                    // Step directly into child value at next depth.
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        var childTarget = segments[depth + 1];
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            var prop = reader.GetString();
                            if (string.Equals(prop, childTarget, StringComparison.Ordinal))
                                return WalkJsonPath(ref reader, segments, depth + 2);
                            if (!reader.Read())
                                return null;
                            reader.Skip();
                        }
                        return null;
                    }
                    return null;
                }
                reader.Skip();
                current++;
            }
        }

        return null;
    }

    private static async Task<(bool Present, string? Version, string? Path)> DetectToolAsync(
        string id,
        ToolSpec tool,
        CatalogDocument catalog,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        if (!CatalogTemplate.EvaluatePredicates(tool.When, facts))
            return (false, null, null);

        var primaryBin = catalog.PrimaryBin(id, tool);
        var resolvedPath = FindFirstBinary(catalog.EffectiveBins(id, tool), effectivePath, facts.Os);
        var binDir = ResolveBinDir(catalog, facts, ScopeSpec.User);
        var vars = TemplateVariables.Identity(facts, binDir, id, primaryBin);

        if (tool.Detect?.Cmd is { } rawCmd)
        {
            var cmd = CatalogTemplate.Expand(rawCmd, vars, ExpandContext.Shell);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var res = await runner.CaptureAsync(cmd, facts, effectivePath, DetectTimeout, cancellationToken).ConfigureAwait(false);
                if (res.ExitCode == 0)
                {
                    var combined = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
                    var version = ExtractVersion(combined, tool.Detect.Version);
                    return (true, version, resolvedPath);
                }
                return (false, null, resolvedPath);
            }
            finally
            {
                gate.Release();
            }
        }

        if (resolvedPath is null)
            return (false, null, null);

        var defaultCmd = $"{SoftwareShell.Quote(resolvedPath, facts.Os)} --version";
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var res = await runner.CaptureAsync(defaultCmd, facts, effectivePath, DetectTimeout, cancellationToken).ConfigureAwait(false);
            var combined = string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout;
            var version = res.ExitCode == 0 ? ExtractVersion(combined, tool.Detect?.Version) : null;
            return (true, version, resolvedPath);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<bool> CheckConfigAsync(
        string id,
        ConfigSpec config,
        CatalogDocument catalog,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        SoftwareFs fs,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        if (!CatalogTemplate.EvaluatePredicates(config.When, facts))
            return false;

        var steps = SoftwarePlanner.ExpandConfigSteps(id, config, catalog, facts);
        if (steps.Count == 0)
            return false;

        foreach (var step in steps)
        {
            if (step.NativeCheck is { } nativeCheck)
            {
                if (!fs.CheckNativeStep(nativeCheck))
                    return false;
                continue;
            }
            if (step.CheckCmd is not { } checkCmd)
                return false;

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var res = await runner.CaptureAsync(checkCmd, facts, effectivePath, DetectTimeout, cancellationToken).ConfigureAwait(false);
                if (res.ExitCode != 0)
                    return false;
            }
            finally
            {
                gate.Release();
            }
        }
        return true;
    }

    private static async Task<Dictionary<string, string>> RunInstalledQueriesAsync(
        CatalogDocument catalog,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        IReadOnlySet<string> presentIds,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        HashSet<string> commands = new(StringComparer.Ordinal);
        foreach (var id in presentIds)
        {
            if (!catalog.Tools.TryGetValue(id, out var tool))
                continue;
            var route = SoftwarePlanner.ChooseToolRoute(id, tool, catalog, facts, preferSystem: !facts.UserMode, presentIds);
            if (route.Chosen?.InstalledQuery?.Cmd is not { } cmd || string.IsNullOrWhiteSpace(cmd))
                continue;
            if (catalog.Methods.TryGetValue(route.Chosen.Via, out var method) &&
                method.Expects.Any(expectedId => catalog.Tools.ContainsKey(expectedId) && !presentIds.Contains(expectedId)))
            {
                continue;
            }
            commands.Add(cmd);
        }

        if (commands.Count == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        Dictionary<string, string> results = new(StringComparer.Ordinal);
        await Task.WhenAll(commands.Select(async cmd =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var res = await runner.CaptureAsync(cmd, facts, effectivePath, QueryTimeout, cancellationToken).ConfigureAwait(false);
                if (!res.TimedOut && !string.IsNullOrWhiteSpace(res.Stdout))
                {
                    lock (results)
                        results[cmd] = res.Stdout;
                }
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        return results;
    }

    private static async Task<Dictionary<string, LatestOutcome>> ResolveLatestVersionsAsync(
        CatalogDocument catalog,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        IReadOnlySet<string> presentIds,
        LatestFetchMode mode,
        SoftwareStateStore? stateStore,
        SemaphoreSlim gate,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? itemFilter = null)
    {
        var cache = stateStore?.LoadLatestCache() ?? [];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Dictionary<string, LatestOutcome> result = new(StringComparer.Ordinal);
        Dictionary<string, (string QueryKey, QuerySpec Query)> toFetch = new(StringComparer.Ordinal);

        foreach (var (id, tool) in catalog.Tools)
        {
            if (itemFilter is not null && !itemFilter.Contains(id))
                continue;
            var route = SoftwarePlanner.ChooseToolRoute(id, tool, catalog, facts, preferSystem: !facts.UserMode, presentIds);
            if (route.Chosen?.LatestQuery is not { } query)
                continue;
            var key = $"{query.Cmd}|{query.Http}|{query.Json}|{query.Regex}";
            var cached = cache.GetValueOrDefault(id);
            var isFresh = cached is not null && string.Equals(cached.QueryKey, key, StringComparison.Ordinal) &&
                (cached.Error is null
                    ? now - cached.CheckedAt < (long)LatestSuccessTtl.TotalSeconds
                    : now - cached.CheckedAt < (long)LatestErrorTtl.TotalSeconds);

            if (mode == LatestFetchMode.CacheOnly || (mode == LatestFetchMode.IfStale && isFresh))
            {
                if (cached is not null && string.Equals(cached.QueryKey, key, StringComparison.Ordinal))
                    result[id] = new LatestOutcome(cached.Version, cached.Error);
            }
            else
            {
                toFetch[id] = (key, query);
            }
        }

        if (toFetch.Count == 0)
            return result;

        var uniqueQueries = toFetch.Values.DistinctBy(x => x.QueryKey).ToDictionary(x => x.QueryKey, x => x.Query, StringComparer.Ordinal);
        Dictionary<string, LatestOutcome> fetchedByKey = new(StringComparer.Ordinal);
        await Task.WhenAll(uniqueQueries.Select(async pair =>
        {
            var outcome = await ExecuteLatestQueryAsync(pair.Value, facts, effectivePath, runner, gate, cancellationToken).ConfigureAwait(false);
            lock (fetchedByKey)
                fetchedByKey[pair.Key] = outcome;
        })).ConfigureAwait(false);

        foreach (var (id, (queryKey, _)) in toFetch)
        {
            var outcome = fetchedByKey[queryKey];
            result[id] = outcome;
            cache[id] = new LatestCacheEntry(queryKey, now, outcome.Version, outcome.Error);
        }

        stateStore?.SaveLatestCache(cache);
        return result;
    }

    private static async Task<LatestOutcome> ExecuteLatestQueryAsync(
        QuerySpec query,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        try
        {
            string? rawText;
            if (!string.IsNullOrWhiteSpace(query.Http))
            {
                var res = await runner.HttpGetAsync(query.Http, cancellationToken).ConfigureAwait(false);
                if (res.StatusCode is < 200 or >= 300)
                    return new LatestOutcome(Error: $"HTTP {res.StatusCode}");
                rawText = !string.IsNullOrWhiteSpace(query.Json)
                    ? ExtractJsonPath(res.Body, query.Json)
                    : res.Body;
            }
            else if (!string.IsNullOrWhiteSpace(query.Cmd))
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var res = await runner.CaptureAsync(query.Cmd, facts, effectivePath, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
                    if (res.ExitCode != 0)
                        return new LatestOutcome(Error: $"exit {res.ExitCode}");
                    rawText = res.Stdout;
                }
                finally
                {
                    gate.Release();
                }
            }
            else
            {
                return new LatestOutcome(Error: "empty latest query");
            }

            if (string.IsNullOrWhiteSpace(rawText))
                return new LatestOutcome(Error: "no version matched");
            var version = ExtractVersion(rawText, query.Regex);
            return version is not null
                ? new LatestOutcome(Version: version)
                : new LatestOutcome(Error: "unparseable version output");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            return new LatestOutcome(Error: error.Message);
        }
    }

    internal static string? FindFirstBinary(IReadOnlyList<string> bins, string effectivePath, string os)
    {
        foreach (var bin in bins)
        {
            if (SoftwareShell.Which(bin, effectivePath, os) is { } found)
                return found;
        }
        return null;
    }

    internal static string ResolveBinDir(CatalogDocument catalog, SoftwareFacts facts, ScopeSpec scope)
    {
        var raw = scope == ScopeSpec.System && !facts.UserMode
            ? catalog.Env.BinDir.System
            : facts.Os == "windows"
                ? catalog.Env.BinDir.WindowsUser
                : catalog.Env.BinDir.User;
        return SoftwareShell.ExpandHome(raw, facts.HomeDir);
    }

    private static (string? Ownership, SoftwareRoute? Route) ClassifyOwnership(
        string id,
        ToolSpec tool,
        SoftwareState state,
        bool present,
        string? binPath,
        bool matchedByMethodQuery,
        ChosenToolRoute? chosen,
        SoftwareFacts facts)
    {
        if (!present)
            return (null, chosen is not null ? new SoftwareRoute(chosen.EntryIndex, chosen.Via, chosen.Scope, chosen.EntryKey) : null);

        if (state.Tools.TryGetValue(id, out var rec) && rec.InstalledAt is not null)
        {
            return ("managed", new SoftwareRoute(chosen?.EntryIndex ?? 0, rec.Via ?? chosen?.Via ?? "manual", rec.Scope ?? chosen?.Scope ?? "user", rec.EntryKey ?? chosen?.EntryKey ?? ""));
        }

        var inUserHome = binPath is not null &&
            Path.GetFullPath(binPath).StartsWith(Path.GetFullPath(facts.HomeDir), facts.Os == "windows" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        if (chosen is not null && (matchedByMethodQuery || inUserHome))
        {
            return ("adoptable", new SoftwareRoute(chosen.EntryIndex, chosen.Via, chosen.Scope, chosen.EntryKey));
        }
        return ("external", null);
    }

    private static bool IsVersionOutdated(string? installed, string? latest, string? via, bool hasLatestOverride)
    {
        if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(latest))
            return false;
        if (!hasLatestOverride && via is not null && PackageMethods.Contains(via))
            return VersionComparer.IsNewerPackage(installed, latest, VersionComparer.SchemeForMethod(via));
        return VersionComparer.IsNewer(installed, latest);
    }

    private static string ClassifyToolLabel(
        string id,
        ToolSpec tool,
        SoftwareState state,
        SoftwareFacts facts,
        bool present,
        bool isOutdated,
        RouteSelectionResult selection)
    {
        if (!CatalogTemplate.EvaluatePredicates(tool.When, facts))
            return "n/a";
        if (present)
            return isOutdated ? "outdated" : "installed";
        if (state.LastError.ContainsKey(id))
            return "failed";
        if (selection.Chosen is null)
            return "n/a";
        return !state.Seen.Contains(id) ? "new" : "missing";
    }
}
