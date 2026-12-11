using System.Security.Cryptography;
using System.Text;
using Dsh.Software.Catalog;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;
using Dsh.Software.Storage;

namespace Dsh.Software.Engine;

public sealed record ChosenToolRoute(
    int EntryIndex,
    string Via,
    string Scope,
    string EntryKey,
    IReadOnlyList<string> Deps,
    IReadOnlyList<string> Lanes,
    IReadOnlyList<SoftwarePlanStep> InstallSteps,
    IReadOnlyList<SoftwarePlanStep> UpdateSteps,
    QuerySpec? InstalledQuery,
    QuerySpec? LatestQuery,
    bool HasLatestOverride,
    string RouteId);

public sealed record RouteSelectionResult(ChosenToolRoute? Chosen, string? Reason);

/** Plans dependency-ordered install, update, and retry DAGs for user-scope tools. */
public static class SoftwarePlanner
{
    private const ulong LowSpaceThresholdBytes = 500UL * 1024 * 1024;

    public static IReadOnlyList<string> ExpandTargets(CatalogDocument catalog, IReadOnlyList<string> requested)
    {
        List<string> expanded = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var id in requested)
        {
            if (catalog.Bundles.ContainsKey(id))
            {
                foreach (var item in catalog.ExpandBundle(id))
                {
                    if (seen.Add(item))
                        expanded.Add(item);
                }
            }
            else if (seen.Add(id))
            {
                expanded.Add(id);
            }
        }
        return expanded;
    }

    public static SoftwarePlan PlanInstall(
        IReadOnlyList<string> requestedIds,
        IReadOnlyList<SoftwareItemStatus> statuses,
        CatalogDocument catalog,
        SoftwareFacts facts,
        bool force = false)
    {
        var targets = ExpandTargets(catalog, requestedIds);
        var byId = statuses.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var presentIds = new HashSet<string>(statuses.Where(s => s.Present).Select(s => s.Id), StringComparer.Ordinal);
        Dictionary<string, SoftwarePlanUnit> units = new(StringComparer.Ordinal);
        List<SoftwareSkippedItem> skipped = [];
        HashSet<string> visiting = new(StringComparer.Ordinal);
        HashSet<string> visited = new(StringComparer.Ordinal);

        void Visit(string id, bool isExplicit)
        {
            if (visited.Contains(id) || !visiting.Add(id))
                return;

            var status = byId.GetValueOrDefault(id);
            if (!force && status is { Present: true })
            {
                if (isExplicit)
                    skipped.Add(new SoftwareSkippedItem(id, "already present"));
                visiting.Remove(id);
                visited.Add(id);
                return;
            }

            if (catalog.Tools.TryGetValue(id, out var tool))
            {
                var route = ChooseToolRoute(id, tool, catalog, facts, preferSystem: !facts.UserMode, presentIds);
                if (route.Chosen is null)
                {
                    skipped.Add(new SoftwareSkippedItem(id, route.Reason ?? "not applicable"));
                    visiting.Remove(id);
                    visited.Add(id);
                    return;
                }

                List<string> unitDeps = [];
                foreach (var dep in route.Chosen.Deps)
                {
                    Visit(dep, isExplicit: false);
                    if (units.ContainsKey(dep))
                        unitDeps.Add(dep);
                }

                units[id] = new SoftwarePlanUnit(
                    Id: id,
                    Kind: "tool",
                    Action: "install",
                    Via: route.Chosen.Via,
                    Scope: route.Chosen.Scope,
                    Steps: route.Chosen.InstallSteps,
                    Deps: unitDeps,
                    Reason: "requested",
                    Lanes: route.Chosen.Lanes,
                    RouteId: route.Chosen.RouteId,
                    EntryKey: route.Chosen.EntryKey,
                    ExpectedVersion: status?.Latest);
            }
            else if (isExplicit)
            {
                skipped.Add(new SoftwareSkippedItem(id, "unknown catalog item"));
            }

            visiting.Remove(id);
            visited.Add(id);
        }

        foreach (var target in targets)
            Visit(target, isExplicit: true);

        return BuildPlanResult([.. units.Values], skipped, facts);
    }

    public static SoftwarePlan PlanUpdate(
        IReadOnlyList<string> requestedIds,
        IReadOnlyList<SoftwareItemStatus> statuses,
        CatalogDocument catalog,
        SoftwareFacts facts)
    {
        var expanded = ExpandTargets(catalog, requestedIds);
        var byId = statuses.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var presentIds = new HashSet<string>(statuses.Where(s => s.Present).Select(s => s.Id), StringComparer.Ordinal);
        IReadOnlyList<string> candidates = expanded.Count > 0
            ? expanded
            : [.. statuses.Where(s => s.Kind == "tool" && s.Present).Select(s => s.Id)];

        List<SoftwarePlanUnit> units = [];
        List<SoftwareSkippedItem> skipped = [];

        foreach (var id in candidates)
        {
            if (!catalog.Tools.TryGetValue(id, out var tool))
            {
                if (expanded.Count > 0)
                    skipped.Add(new SoftwareSkippedItem(id, "not an updatable tool"));
                continue;
            }
            var status = byId.GetValueOrDefault(id);
            if (status is not { Present: true })
            {
                if (expanded.Count > 0)
                    skipped.Add(new SoftwareSkippedItem(id, "not installed"));
                continue;
            }

            var route = ChooseToolRoute(id, tool, catalog, facts, preferSystem: !facts.UserMode, presentIds);
            if (route.Chosen is null)
            {
                skipped.Add(new SoftwareSkippedItem(id, route.Reason ?? "no applicable update route"));
                continue;
            }

            var useInstallForScopeFallback = route.Chosen.Scope == "user" && status.Scope == "system" && facts.UserMode;
            var steps = useInstallForScopeFallback ? route.Chosen.InstallSteps : route.Chosen.UpdateSteps;
            var action = useInstallForScopeFallback ? "install" : "update";
            var depIds = route.Chosen.Deps.Where(candidates.Contains).ToList();

            units.Add(new SoftwarePlanUnit(
                Id: id,
                Kind: "tool",
                Action: action,
                Via: route.Chosen.Via,
                Scope: route.Chosen.Scope,
                Steps: steps,
                Deps: depIds,
                Reason: status.Label == "outdated" ? "outdated" : "requested",
                Lanes: route.Chosen.Lanes,
                RouteId: route.Chosen.RouteId,
                EntryKey: route.Chosen.EntryKey,
                ExpectedVersion: status.Latest));
        }

        return BuildPlanResult(units, skipped, facts);
    }

    public static SoftwarePlan PlanRetry(
        RunRecord? lastRun,
        IReadOnlyList<SoftwareItemStatus> statuses,
        CatalogDocument catalog,
        SoftwareFacts facts)
    {
        if (lastRun is null)
            return new SoftwarePlan([], [new SoftwareSkippedItem("retry", "no previous run recorded")], false);

        List<string> retryInstallIds = [];
        List<string> retryUpdateIds = [];

        foreach (var unit in lastRun.Units)
        {
            if (unit.Status is "ok" or "done" or "skipped_already")
                continue;
            if (unit.Action == "update")
                retryUpdateIds.Add(unit.Id);
            else
                retryInstallIds.Add(unit.Id);
        }

        var updates = retryUpdateIds.Count > 0 ? PlanUpdate(retryUpdateIds, statuses, catalog, facts) : new SoftwarePlan([], [], false);
        var installs = retryInstallIds.Count > 0 ? PlanInstall(retryInstallIds, statuses, catalog, facts) : new SoftwarePlan([], [], false);

        List<SoftwarePlanUnit> combined = [.. updates.Units, .. installs.Units];
        List<SoftwareSkippedItem> skipped = [.. updates.Skipped, .. installs.Skipped];
        return BuildPlanResult(combined, skipped, facts);
    }

    public static void ValidateApprovedPlan(SoftwarePlan plan, CatalogDocument catalog, SoftwareFacts facts)
    {
        if (plan.NeedsSudo)
            throw new InvalidOperationException("Refused plan requiring elevated privileges; only user-scope installs are permitted.");

        foreach (var unit in plan.Units)
        {
            if (!catalog.Tools.TryGetValue(unit.Id, out var tool))
                throw new InvalidOperationException($"Approved plan references unknown catalog tool '{unit.Id}'.");

            var selection = ChooseToolRoute(unit.Id, tool, catalog, facts, preferSystem: !facts.UserMode);
            if (selection.Chosen is not { } chosen)
                throw new InvalidOperationException($"Approved route for '{unit.Id}' is no longer applicable ({selection.Reason ?? "unavailable"}).");

            if (!string.Equals(chosen.RouteId, unit.RouteId, StringComparison.Ordinal) ||
                !string.Equals(chosen.EntryKey, unit.EntryKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Approved plan route for '{unit.Id}' no longer matches the active catalog.");
            }
        }
    }

    public static RouteSelectionResult ChooseToolRoute(
        string id,
        ToolSpec tool,
        CatalogDocument catalog,
        SoftwareFacts facts,
        bool preferSystem,
        IReadOnlySet<string>? presentIds = null,
        HashSet<string>? visiting = null)
    {
        visiting ??= new HashSet<string>(StringComparer.Ordinal);
        if (!visiting.Add(id))
            return new RouteSelectionResult(null, "dependency cycle");
        try
        {
            if (!CatalogTemplate.EvaluatePredicates(tool.When, facts))
                return new RouteSelectionResult(null, "not applicable on this host");
            if (!string.IsNullOrWhiteSpace(tool.Manual))
                return new RouteSelectionResult(null, $"manual install required: {tool.Manual}");

            List<string> rejections = [];
            for (var index = 0; index < tool.Install.Count; index++)
            {
                var entry = tool.Install[index];
                if (!CatalogTemplate.EvaluatePredicates(entry.When, facts))
                {
                    rejections.Add($"entry {index}: predicate not matched");
                    continue;
                }

                MethodSpec? method = null;
                if (!string.IsNullOrWhiteSpace(entry.Method))
                {
                    if (!catalog.Methods.TryGetValue(entry.Method, out method))
                    {
                        rejections.Add($"unknown method '{entry.Method}'");
                        continue;
                    }
                    if (!CatalogTemplate.EvaluatePredicates(method.When, facts))
                    {
                        rejections.Add($"{entry.Method}: not available on this OS/distro");
                        continue;
                    }
                }

                var resolvedScope = ResolveScope(entry.Scope ?? method?.Scope ?? ScopeSpec.User, preferSystem);
                if (resolvedScope == ScopeSpec.System && !facts.CanElevate)
                {
                    rejections.Add($"{entry.Method ?? "run"}: requires elevated privileges (user mode)");
                    continue;
                }

                List<string> mergedDeps = [];
                foreach (var dep in tool.Depends.Concat(entry.Depends))
                {
                    if (!mergedDeps.Contains(dep, StringComparer.Ordinal))
                        mergedDeps.Add(dep);
                }

                var depBlocked = CheckDependenciesFeasible(mergedDeps, catalog, facts, preferSystem, presentIds, visiting);
                if (depBlocked is not null)
                {
                    rejections.Add(depBlocked);
                    continue;
                }

                var binDir = SoftwareStatusProbe.ResolveBinDir(catalog, facts, resolvedScope);
                var primaryBin = catalog.PrimaryBin(id, tool);
                var mergedParams = MergeParams(method?.Defaults, entry.Params);
                var vars = new TemplateVariables(facts, binDir, id, primaryBin, mergedParams);

                try
                {
                    var via = entry.Method ?? "run";
                    var scopeStr = resolvedScope.ToString().ToLowerInvariant();
                    var installTemplate = entry.Run ?? method!.Install!;
                    var updateTemplate = entry.Update ?? method?.Update ?? installTemplate;
                    var installSteps = BuildToolSteps(id, tool, installTemplate, vars, catalog);
                    var updateSteps = BuildToolSteps(id, tool, updateTemplate, vars, catalog);
                    var installedQuery = method?.Installed is { } iq ? CatalogTemplate.ExpandQuery(iq, vars) : null;
                    var latestRaw = entry.Latest ?? method?.Latest;
                    var latestQuery = latestRaw is { } lq ? CatalogTemplate.ExpandQuery(lq, vars) : null;
                    var entryKey = ComputeShortHexHash(
                        $"{entry.Method}|{entry.Run}|{string.Join(',', entry.Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))}",
                        16);
                    var routeId = ComputeShortHexHash(
                        $"{via}|{scopeStr}|{string.Join(";;", installSteps.Select(s => s.Cmd ?? s.Label))}",
                        32);
                    var lanes = entry.Lanes.Count > 0 ? entry.Lanes : DetectLanes(via, scopeStr, installSteps);

                    return new RouteSelectionResult(
                        new ChosenToolRoute(
                            index, via, scopeStr, entryKey, mergedDeps, lanes,
                            installSteps, updateSteps, installedQuery, latestQuery,
                            entry.Latest is not null, routeId),
                        null);
                }
                catch (TemplateVariantException error)
                {
                    rejections.Add(error.Message);
                }
            }

            var reason = rejections.FirstOrDefault(r => !r.Contains("not available on this OS", StringComparison.Ordinal))
                ?? rejections.FirstOrDefault()
                ?? "no applicable install method";
            return new RouteSelectionResult(null, reason);
        }
        finally
        {
            visiting.Remove(id);
        }
    }

    private static List<SoftwarePlanStep> BuildToolSteps(
        string id,
        ToolSpec tool,
        string template,
        TemplateVariables vars,
        CatalogDocument catalog)
    {
        if (template.StartsWith("native:fetch-release", StringComparison.Ordinal))
        {
            var repo = ResolveParamString(vars, "repo");
            var assets = ResolveParamWords(vars, "asset");
            var bins = vars.Params is not null && vars.Params.ContainsKey("bins")
                ? ResolveParamWords(vars, "bins")
                : [.. catalog.EffectiveBins(id, tool)];
            Dictionary<string, string> p = new(StringComparer.Ordinal)
            {
                ["repo"] = repo,
                ["asset"] = string.Join('\n', assets),
                ["to"] = vars.BinDir,
            };
            return [new SoftwarePlanStep(
                Label: $"fetch {repo}",
                Cmd: $"github-release {repo}",
                NativeApply: new NativeStepSpec(NativeStepKind.FetchRelease, p, Bins: bins))];
        }

        var expanded = CatalogTemplate.Expand(template, vars, ExpandContext.Shell);
        return [new SoftwarePlanStep($"run {id}", expanded)];
    }

    private static string ResolveParamString(TemplateVariables vars, string key)
        => CatalogTemplate.Expand($"{{{key}}}", vars, ExpandContext.Raw);

    private static IReadOnlyList<string> ResolveParamWords(TemplateVariables vars, string key)
    {
        if (vars.Params is null || !vars.Params.TryGetValue(key, out var raw))
            return [];
        var selected = raw is CatalogMapValue table
            ? table.Entries.TryGetValue(vars.Facts.VariantKey, out var variant)
                ? variant
                : throw new TemplateVariantException($"Parameter '{key}' has no entry for platform '{vars.Facts.VariantKey}'.")
            : raw;
        return selected is CatalogArrayValue arr
            ? [.. arr.Items.Select(item => CatalogTemplate.Expand(item.AsScalarString(), vars, ExpandContext.Raw))]
            : [CatalogTemplate.Expand(selected.AsScalarString(), vars, ExpandContext.Raw)];
    }

    private static string? CheckDependenciesFeasible(
        IReadOnlyList<string> deps,
        CatalogDocument catalog,
        SoftwareFacts facts,
        bool preferSystem,
        IReadOnlySet<string>? presentIds,
        HashSet<string> visiting)
    {
        foreach (var dep in deps)
        {
            if (presentIds is not null && presentIds.Contains(dep))
                continue;
            if (catalog.Tools.TryGetValue(dep, out var depTool))
            {
                if (!CatalogTemplate.EvaluatePredicates(depTool.When, facts))
                    continue;
                var sub = ChooseToolRoute(dep, depTool, catalog, facts, preferSystem, presentIds, visiting);
                if (sub.Chosen is null)
                    return $"dependency '{dep}' unavailable: {sub.Reason}";
            }
            else
            {
                return $"unknown dependency '{dep}'";
            }
        }
        return null;
    }

    private static ScopeSpec ResolveScope(ScopeSpec spec, bool preferSystem) => spec switch
    {
        ScopeSpec.Any => preferSystem ? ScopeSpec.System : ScopeSpec.User,
        _ => spec,
    };

    private static IReadOnlyDictionary<string, CatalogValue> MergeParams(
        IReadOnlyDictionary<string, CatalogValue>? defaults,
        IReadOnlyDictionary<string, CatalogValue> overrides)
    {
        if (defaults is null || defaults.Count == 0)
            return overrides;
        Dictionary<string, CatalogValue> merged = new(defaults, StringComparer.Ordinal);
        foreach (var (key, value) in overrides)
            merged[key] = value;
        return merged;
    }

    public static IReadOnlyList<string> DetectLanes(string via, string scope, IReadOnlyList<SoftwarePlanStep> steps)
    {
        HashSet<string> lanes = new(StringComparer.Ordinal);
        if (via is "brew" or "winget" or "scoop" || (via == "script" && scope == "system"))
            lanes.Add("packages");
        if (via == "pipx") lanes.Add("pipx");
        if (via == "npm") lanes.Add("npm");
        if (via is "cargo" or "go" or "dotnet-tool") lanes.Add("build");

        foreach (var step in steps)
        {
            var cmd = step.Cmd ?? "";
            if (ContainsToken(cmd, ["brew", "winget", "scoop"]))
                lanes.Add("packages");
            if (ContainsToken(cmd, ["pipx", "pip", "pip3"]))
                lanes.Add("pipx");
            if (ContainsToken(cmd, ["npm"]))
                lanes.Add("npm");
            if (ContainsToken(cmd, ["cargo", "go", "make", "dotnet"]))
                lanes.Add("build");
        }
        return [.. lanes];
    }

    private static bool ContainsToken(string command, IReadOnlyList<string> tokens)
    {
        var words = command.Split([' ', '\t', '\r', '\n', ';', '&', '|', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        return words.Any(word => tokens.Contains(word, StringComparer.OrdinalIgnoreCase));
    }

    private static SoftwarePlan BuildPlanResult(List<SoftwarePlanUnit> units, List<SoftwareSkippedItem> skipped, SoftwareFacts facts)
    {
        var ordered = TopoSort(units);
        var needsSudo = ordered.Any(u => u.Scope == "system" && !facts.IsRoot);
        var lowSpace = ProbeLowDiskSpace(facts.HomeDir, facts.StateDir);
        return new SoftwarePlan(ordered, skipped, needsSudo, lowSpace, Guid.NewGuid().ToString("N"));
    }

    private static List<SoftwarePlanUnit> TopoSort(List<SoftwarePlanUnit> units)
    {
        var byId = units.ToDictionary(u => u.Id, StringComparer.Ordinal);
        List<SoftwarePlanUnit> ordered = new(units.Count);
        HashSet<string> visited = new(StringComparer.Ordinal);

        void Visit(SoftwarePlanUnit unit)
        {
            if (!visited.Add(unit.Id))
                return;
            foreach (var depId in unit.Deps)
            {
                if (byId.TryGetValue(depId, out var depUnit))
                    Visit(depUnit);
            }
            ordered.Add(unit);
        }

        foreach (var unit in units)
            Visit(unit);
        return ordered;
    }

    private static IReadOnlyList<SoftwareLowSpace> ProbeLowDiskSpace(params string[] paths)
    {
        List<SoftwareLowSpace> low = [];
        HashSet<string> checkedRoots = new(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            try
            {
                var full = Path.GetFullPath(path);
                var root = Path.GetPathRoot(full);
                if (string.IsNullOrWhiteSpace(root) || !checkedRoots.Add(root))
                    continue;
                var drive = new DriveInfo(root);
                if (drive.IsReady && (ulong)drive.AvailableFreeSpace < LowSpaceThresholdBytes)
                    low.Add(new SoftwareLowSpace(root, (ulong)drive.AvailableFreeSpace));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        return low;
    }

    private static string ComputeShortHexHash(string payload, int hexLength)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..hexLength];
}
