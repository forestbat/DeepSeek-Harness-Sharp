using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dsh.Runtime;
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

public sealed record ToolProbeResult(
    bool Present,
    string? Version,
    string? Path,
    string? ProbeCommand = null,
    int ProbeExitCode = 0,
    string? ProbeOutput = null);

/** Probes installed tools cleanly, caches compiled regex patterns, and resolves latest versions. */
public static partial class SoftwareStatusProbe
{
    private const int MaxCompiledRegexCache = 256;
    private static readonly TimeSpan DetectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LatestSuccessTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan LatestErrorTtl = TimeSpan.FromMinutes(30);
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    [GeneratedRegex(@"(\d+\.\d+(?:\.\d+)*(?:[-+][0-9A-Za-z.-]+)?)")]
    private static partial Regex DefaultVersionRegex();

    public static async Task<IReadOnlyList<SoftwareItemStatus>> ProbeSnapshotAsync(
        CatalogDocument catalog,
        SoftwareState state,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        LatestFetchMode latestMode,
        SoftwareStateStore? stateStore,
        int concurrency,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? itemFilter = null,
        IReadOnlyDictionary<string, ToolProbeResult>? cachedProbes = null,
        IDictionary<string, ToolProbeResult>? collectedProbes = null)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
        var toolDetectTasks = catalog.Tools
            .Where(pair => itemFilter is null || itemFilter.Contains(pair.Key))
            .ToDictionary(
                pair => pair.Key,
                pair => cachedProbes is not null && cachedProbes.TryGetValue(pair.Key, out var hit)
                    ? Task.FromResult(hit)
                    : ProbeToolAsync(pair.Key, pair.Value, catalog, facts, effectivePath, runner, gate, cancellationToken),
                StringComparer.Ordinal);

        await Task.WhenAll(toolDetectTasks.Values).ConfigureAwait(false);

        HashSet<string> presentIds = new(StringComparer.Ordinal);
        foreach (var (id, task) in toolDetectTasks)
        {
            var probeResult = task.Result;
            if (collectedProbes is not null)
                collectedProbes[id] = probeResult;
            if (probeResult.Present)
                presentIds.Add(id);
        }

        var routesById = new Dictionary<string, RouteSelectionResult>(toolDetectTasks.Count, StringComparer.Ordinal);
        foreach (var id in toolDetectTasks.Keys)
            routesById[id] = SoftwarePlanner.ChooseToolRoute(id, catalog.Tools[id], catalog, facts, presentIds);

        var installedQueryResults = await RunInstalledQueriesAsync(catalog, facts, effectivePath, runner, presentIds, routesById, gate, cancellationToken).ConfigureAwait(false);
        var latestResults = await ResolveLatestVersionsAsync(
            catalog, facts, effectivePath, runner, presentIds, routesById, latestMode, stateStore, gate, cancellationToken, itemFilter).ConfigureAwait(false);

        List<SoftwareItemStatus> statuses = new(toolDetectTasks.Count);
        foreach (var (id, task) in toolDetectTasks.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var tool = catalog.Tools[id];
            var detect = task.Result;
            var route = routesById[id];
            string? methodVersion = null;
            if (route.Chosen is { InstalledQuery: { } iq } &&
                installedQueryResults.TryGetValue(iq.Cmd!, out var queryStdout))
            {
                methodVersion = ExtractVersion(queryStdout, iq.Regex);
            }

            var effectiveVersion = methodVersion ?? detect.Version;
            var latest = latestResults.GetValueOrDefault(id);
            var (ownership, ownershipRoute) = ClassifyOwnership(id, state, detect.Present, detect.Path, methodVersion is not null, route.Chosen, facts);
            var isOutdated = detect.Present && IsVersionOutdated(effectiveVersion, latest?.Version);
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
                Seen: state.Seen.Contains(id),
                Via: route.Chosen?.Via,
                Scope: route.Chosen?.Scope,
                Route: ownershipRoute,
                Latest: latest?.Version,
                LatestError: latest?.Error,
                Reason: route.Reason,
                LastError: state.LastError.GetValueOrDefault(id),
                IsOutdated: isOutdated));
        }

        return statuses;
    }

    public static async Task<ToolProbeResult> ProbeToolAsync(
        string id,
        ToolSpec tool,
        CatalogDocument catalog,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        SemaphoreSlim? gate = null,
        CancellationToken cancellationToken = default)
    {
        if (!CatalogTemplate.EvaluatePredicates(tool.When, facts))
            return new ToolProbeResult(false, null, null);

        var primaryBin = catalog.PrimaryBin(id, tool);
        var resolvedPath = FindFirstBinary(catalog.EffectiveBins(id, tool), effectivePath, facts.Os);
        var binDir = ResolveBinDir(catalog, facts);
        var vars = TemplateVariables.Identity(facts, binDir, id, primaryBin);

        if (tool.Detect?.Cmd is { } rawCmd)
        {
            var cmd = CatalogTemplate.Expand(rawCmd, vars, ExpandContext.Shell);
            var matchedExecutable = resolvedPath is not null
                && SoftwareShell.TryParseSimpleCommand(cmd, facts.Os) is { } parsed
                && MatchesResolvedBinary(resolvedPath, parsed.Executable, facts.Os)
                ? resolvedPath
                : null;
            var res = await CaptureGatedAsync(runner, cmd, matchedExecutable, facts, effectivePath, DetectTimeout, gate, cancellationToken).ConfigureAwait(false);
            var combined = (string.IsNullOrWhiteSpace(res.Stdout) ? res.Stderr : res.Stdout).Trim();
            var version = res.ExitCode == 0 ? ExtractVersion(combined, tool.Detect.Version) : null;
            return new ToolProbeResult(res.ExitCode == 0, version, resolvedPath, cmd, res.ExitCode, combined);
        }

        if (resolvedPath is null)
            return new ToolProbeResult(false, null, null);

        IReadOnlyList<string> defaultArgv = [resolvedPath, "--version"];
        var defaultCmd = $"{SoftwareShell.Quote(resolvedPath, facts.Os)} --version";
        var defaultRes = await CaptureGatedArgvAsync(runner, defaultArgv, facts, effectivePath, DetectTimeout, gate, cancellationToken).ConfigureAwait(false);
        var defaultOut = (string.IsNullOrWhiteSpace(defaultRes.Stdout) ? defaultRes.Stderr : defaultRes.Stdout).Trim();
        var defaultVersion = defaultRes.ExitCode == 0 ? ExtractVersion(defaultOut, tool.Detect?.Version) : null;
        return new ToolProbeResult(true, defaultVersion, resolvedPath, defaultCmd, defaultRes.ExitCode, defaultOut);
    }

    public static string? ExtractVersion(string output, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        var regex = string.IsNullOrWhiteSpace(pattern)
            ? DefaultVersionRegex()
            : GetCompiledRegex(pattern);
        var match = regex.Match(output);
        if (!match.Success)
            return null;
        return match.Groups.Count > 1 && match.Groups[1].Success
            ? match.Groups[1].Value.Trim()
            : match.Groups[0].Value.Trim();
    }

    private static Regex GetCompiledRegex(string pattern)
    {
        if (RegexCache.TryGetValue(pattern, out var existing))
            return existing;
        var compiled = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(2));
        if (RegexCache.Count >= MaxCompiledRegexCache)
            RegexCache.Clear();
        RegexCache.TryAdd(pattern, compiled);
        return compiled;
    }

    private static bool MatchesResolvedBinary(string resolvedPath, string commandExecutable, string os)
    {
        if (commandExecutable.Contains('/') || commandExecutable.Contains('\\'))
            return false;
        var fileName = Path.GetFileName(resolvedPath);
        if (os == "windows")
        {
            return fileName.Equals(commandExecutable, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(resolvedPath).Equals(commandExecutable, StringComparison.OrdinalIgnoreCase);
        }
        return fileName.Equals(commandExecutable, StringComparison.Ordinal);
    }

    private static async Task<CommandOutput> CaptureGatedAsync(
        ISoftwareCommandRunner runner,
        string cmd,
        string? resolvedExecutable,
        SoftwareFacts facts,
        string effectivePath,
        TimeSpan timeout,
        SemaphoreSlim? gate,
        CancellationToken cancellationToken)
    {
        if (gate is null)
            return await runner.CaptureAsync(cmd, resolvedExecutable, facts, effectivePath, timeout, cancellationToken).ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await runner.CaptureAsync(cmd, resolvedExecutable, facts, effectivePath, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<CommandOutput> CaptureGatedArgvAsync(
        ISoftwareCommandRunner runner,
        IReadOnlyList<string> argv,
        SoftwareFacts facts,
        string effectivePath,
        TimeSpan timeout,
        SemaphoreSlim? gate,
        CancellationToken cancellationToken)
    {
        if (gate is null)
            return await runner.CaptureArgvAsync(argv, facts, effectivePath, timeout, cancellationToken).ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await runner.CaptureArgvAsync(argv, facts, effectivePath, timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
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

    private static string? ReadJsonScalar(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Number => Encoding.UTF8.GetString(reader.ValueSpan),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => null,
    };

    private static string? WalkJsonPath(ref Utf8JsonReader reader, string[] segments, int depth)
    {
        if (!reader.Read())
            return null;

        if (depth >= segments.Length)
            return ReadJsonScalar(ref reader);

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
                        return ReadJsonScalar(ref reader);
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    {
                        var nextTarget = segments[depth + 1];
                        if (reader.TokenType == JsonTokenType.StartObject)
                        {
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                            {
                                var prop = reader.GetString();
                                if (string.Equals(prop, nextTarget, StringComparison.Ordinal))
                                    return WalkJsonPath(ref reader, segments, depth + 2);
                                if (!reader.Read())
                                    return null;
                                reader.Skip();
                            }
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

    private static async Task<Dictionary<string, string>> RunInstalledQueriesAsync(
        CatalogDocument catalog,
        SoftwareFacts facts,
        string effectivePath,
        ISoftwareCommandRunner runner,
        IReadOnlySet<string> presentIds,
        IReadOnlyDictionary<string, RouteSelectionResult> routesById,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        HashSet<string> commands = new(StringComparer.Ordinal);
        foreach (var id in presentIds)
        {
            if (!routesById.TryGetValue(id, out var route) ||
                route.Chosen?.InstalledQuery?.Cmd is not { } cmd ||
                string.IsNullOrWhiteSpace(cmd))
            {
                continue;
            }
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
            var res = await CaptureGatedAsync(runner, cmd, resolvedExecutable: null, facts, effectivePath, QueryTimeout, gate, cancellationToken).ConfigureAwait(false);
            if (!res.TimedOut && !string.IsNullOrWhiteSpace(res.Stdout))
            {
                lock (results)
                    results[cmd] = res.Stdout;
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
        IReadOnlyDictionary<string, RouteSelectionResult> routesById,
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

        foreach (var (id, _) in catalog.Tools)
        {
            if (itemFilter is not null && !itemFilter.Contains(id))
                continue;
            var route = routesById[id];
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
                var res = await CaptureGatedAsync(runner, query.Cmd, resolvedExecutable: null, facts, effectivePath, TimeSpan.FromSeconds(20), gate, cancellationToken).ConfigureAwait(false);
                if (res.ExitCode != 0)
                    return new LatestOutcome(Error: $"exit {res.ExitCode}");
                rawText = res.Stdout;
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

    internal static string ResolveBinDir(CatalogDocument catalog, SoftwareFacts facts)
    {
        var raw = facts.Os == "windows"
            ? catalog.Env.BinDir.WindowsUser
            : catalog.Env.BinDir.User;
        return SoftwareShell.ExpandHome(raw, facts.HomeDir);
    }

    private static (string? Ownership, SoftwareRoute? Route) ClassifyOwnership(
        string id,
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
            return ("managed", new SoftwareRoute(chosen?.EntryIndex ?? 0, rec.Via ?? chosen?.Via ?? "manual", rec.Scope ?? chosen?.Scope ?? "user", rec.EntryKey ?? chosen?.EntryKey ?? ""));

        var inUserHome = IsWithinDirectory(binPath, facts.HomeDir);
        if (chosen is not null && (matchedByMethodQuery || inUserHome))
            return ("adoptable", new SoftwareRoute(chosen.EntryIndex, chosen.Via, chosen.Scope, chosen.EntryKey));
        return ("external", null);
    }

    private static bool IsWithinDirectory(string? filePath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(rootDir))
            return false;
        try
        {
            var normalizedRoot = Path.TrimEndingDirectorySeparator(CanonicalFilePath.Canonicalize(rootDir));
            var canonicalFile = CanonicalFilePath.Canonicalize(filePath);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(canonicalFile, normalizedRoot, comparison))
                return true;
            var rootPrefix = Path.EndsInDirectorySeparator(normalizedRoot)
                ? normalizedRoot
                : $"{normalizedRoot}{Path.DirectorySeparatorChar}";
            return canonicalFile.StartsWith(rootPrefix, comparison);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    private static bool IsVersionOutdated(string? installed, string? latest)
        => !string.IsNullOrWhiteSpace(installed) &&
           !string.IsNullOrWhiteSpace(latest) &&
           VersionComparer.IsNewer(installed, latest);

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
