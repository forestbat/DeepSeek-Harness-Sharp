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

/** Plans dependency-ordered install, update, revert, and retry DAGs for tools and configs. */
public static class SoftwarePlanner
{
    private const ulong LowSpaceThresholdBytes = 500UL * 1024 * 1024;
    private const string StaleKeyMarker = "stale";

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
            else if (catalog.Configs.TryGetValue(id, out var cfg))
            {
                if (!CatalogTemplate.EvaluatePredicates(cfg.When, facts))
                {
                    skipped.Add(new SoftwareSkippedItem(id, "not applicable on this host"));
                    visiting.Remove(id);
                    visited.Add(id);
                    return;
                }
                var scope = (cfg.Scope ?? ScopeSpec.User).ToString().ToLowerInvariant();
                if (scope == "system" && !facts.CanElevate)
                {
                    skipped.Add(new SoftwareSkippedItem(id, "requires elevated privilege (user mode)"));
                    visiting.Remove(id);
                    visited.Add(id);
                    return;
                }

                List<string> unitDeps = [];
                foreach (var dep in cfg.Depends)
                {
                    if (!IsItemApplicable(dep, catalog, facts))
                        continue;
                    Visit(dep, isExplicit: false);
                    if (units.ContainsKey(dep))
                        unitDeps.Add(dep);
                }

                var steps = ExpandConfigSteps(id, cfg, catalog, facts);
                units[id] = new SoftwarePlanUnit(
                    Id: id,
                    Kind: "config",
                    Action: "apply",
                    Via: "config",
                    Scope: scope,
                    Steps: steps,
                    Deps: unitDeps,
                    Reason: "requested",
                    Lanes: ["config"],
                    RouteId: ComputeRouteId("config", scope, steps));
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

    public static SoftwarePlan PlanRevert(
        IReadOnlyList<string> requestedIds,
        SoftwareState state,
        CatalogDocument catalog,
        SoftwareFacts facts)
    {
        var targets = ExpandTargets(catalog, requestedIds);
        List<SoftwarePlanUnit> units = [];
        List<SoftwareSkippedItem> skipped = [];

        foreach (var id in targets)
        {
            if (!state.Configs.TryGetValue(id, out var record) || !record.Applied)
            {
                skipped.Add(new SoftwareSkippedItem(id, "not recorded as applied"));
                continue;
            }
            if (!catalog.Configs.TryGetValue(id, out var cfg))
            {
                skipped.Add(new SoftwareSkippedItem(id, "config no longer exists in catalog"));
                continue;
            }

            var changed = record.Changed ?? [];
            var expandedSteps = ExpandConfigSteps(id, cfg, catalog, facts);
            var byKey = expandedSteps.Where(s => s.StepKey is not null).ToDictionary(s => s.StepKey!, StringComparer.Ordinal);
            List<SoftwarePlanStep> revertSteps = [];
            foreach (var key in changed.Reverse())
            {
                if (byKey.TryGetValue(key, out var step))
                {
                    if (step.NativeRevert is not null || step.Cmd is not null)
                    {
                        // Reverse uses step's revert instruction; only_if checks apply guard on resume
                        var revertCmd = ExtractStepRevertCmd(id, cfg, key, catalog, facts);
                        if (step.NativeRevert is not null || !string.IsNullOrWhiteSpace(revertCmd))
                            revertSteps.Add(new SoftwarePlanStep($"revert {id}", revertCmd, StepKey: key, NativeApply: step.NativeRevert));
                    }
                }
                else
                {
                    revertSteps.Add(new SoftwarePlanStep(StaleKeyMarker, $"echo 'stale config step {key}' >&2; false", StepKey: key));
                }
            }

            var scope = (cfg.Scope ?? ScopeSpec.User).ToString().ToLowerInvariant();
            units.Add(new SoftwarePlanUnit(
                Id: id,
                Kind: "config",
                Action: "revert",
                Via: "config",
                Scope: scope,
                Steps: revertSteps,
                Deps: [],
                Reason: "revert",
                Lanes: ["config"],
                RouteId: ComputeRouteId("revert", scope, revertSteps)));
        }

        return BuildPlanResult(units, skipped, facts);
    }

    public static SoftwarePlan PlanRetry(
        RunRecord? lastRun,
        IReadOnlyList<SoftwareItemStatus> statuses,
        CatalogDocument catalog,
        SoftwareState state,
        SoftwareFacts facts)
    {
        if (lastRun is null)
            return new SoftwarePlan([], [new SoftwareSkippedItem("retry", "no previous run recorded")], false);

        List<string> retryInstallIds = [];
        List<string> retryUpdateIds = [];
        List<string> retryRevertIds = [];

        foreach (var unit in lastRun.Units)
        {
            if (unit.Status is "ok" or "done" or "skipped_already")
                continue;
            if (unit.Action == "update")
                retryUpdateIds.Add(unit.Id);
            else if (unit.Action == "revert")
                retryRevertIds.Add(unit.Id);
            else
                retryInstallIds.Add(unit.Id);
        }

        var updates = retryUpdateIds.Count > 0 ? PlanUpdate(retryUpdateIds, statuses, catalog, facts) : new SoftwarePlan([], [], false);
        var installs = retryInstallIds.Count > 0 ? PlanInstall(retryInstallIds, statuses, catalog, facts) : new SoftwarePlan([], [], false);
        var reverts = retryRevertIds.Count > 0 ? PlanRevert(retryRevertIds, state, catalog, facts) : new SoftwarePlan([], [], false);

        List<SoftwarePlanUnit> combined = [.. updates.Units, .. installs.Units, .. reverts.Units];
        List<SoftwareSkippedItem> skipped = [.. updates.Skipped, .. installs.Skipped, .. reverts.Skipped];
        return BuildPlanResult(combined, skipped, facts);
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
                var vars = new TemplateVariables(facts, binDir, resolvedScope == ScopeSpec.System && !facts.IsRoot, id, primaryBin, mergedParams);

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
                    var entryKey = ComputeEntryKey(entry);
                    var routeId = ComputeRouteId(via, scopeStr, installSteps);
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

    public static IReadOnlyList<SoftwarePlanStep> ExpandConfigSteps(
        string id,
        ConfigSpec cfg,
        CatalogDocument catalog,
        SoftwareFacts facts)
    {
        var scope = cfg.Scope ?? ScopeSpec.User;
        var binDir = SoftwareStatusProbe.ResolveBinDir(catalog, facts, scope);

        if (cfg.Steps.Count == 0 && cfg.Apply is not null)
        {
            var vars = TemplateVariables.Identity(facts, binDir, id, id);
            var checkCmd = cfg.Check is null ? null : CatalogTemplate.Expand(cfg.Check, vars, ExpandContext.Shell);
            var applyCmd = CatalogTemplate.Expand(cfg.Apply, vars, ExpandContext.Shell);
            var revertCmd = cfg.Revert is null ? null : CatalogTemplate.Expand(cfg.Revert, vars, ExpandContext.Shell);
            var key = ComputeStepKey(revertCmd, applyCmd);
            return [new SoftwarePlanStep($"apply {id}", applyCmd, CheckCmd: checkCmd, StepKey: key)];
        }

        List<SoftwarePlanStep> result = [];
        for (var i = 0; i < cfg.Steps.Count; i++)
        {
            var step = cfg.Steps[i];
            if (!string.IsNullOrWhiteSpace(step.Use) && catalog.Actions.TryGetValue(step.Use, out var action))
            {
                var mergedParams = MergeParams(action.Defaults, step.Params);
                var vars = TemplateVariables.Identity(facts, binDir, id, id, mergedParams);
                var expandedParams = ResolveRawParams(mergedParams, vars);
                var applyNative = ParseNativeFsKind(action.Apply, isCheck: false, expandedParams);
                var checkNative = ParseNativeFsKind(action.Check, isCheck: true, expandedParams);
                var revertNative = ParseNativeFsKind(action.Revert, isCheck: false, expandedParams);

                var applyCmd = applyNative is null ? CatalogTemplate.Expand(action.Apply!, vars, ExpandContext.Shell) : null;
                var checkCmd = checkNative is null && action.Check is not null ? CatalogTemplate.Expand(action.Check, vars, ExpandContext.Shell) : null;
                var revertKey = $"{step.Use}:{string.Join(':', expandedParams.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))}";
                var key = ComputeStepKey(revertKey, applyCmd ?? revertKey);

                result.Add(new SoftwarePlanStep(
                    Label: $"{step.Use} #{i + 1}",
                    Cmd: applyCmd,
                    CheckCmd: checkCmd,
                    StepKey: key,
                    NativeCheck: checkNative,
                    NativeApply: applyNative,
                    NativeRevert: revertNative));
            }
            else if (!string.IsNullOrWhiteSpace(step.Run))
            {
                var vars = TemplateVariables.Identity(facts, binDir, id, id);
                var checkCmd = step.Check is null ? null : CatalogTemplate.Expand(step.Check, vars, ExpandContext.Shell);
                var runCmd = CatalogTemplate.Expand(step.Run, vars, ExpandContext.Shell);
                var revertCmd = step.Revert is null ? null : CatalogTemplate.Expand(step.Revert, vars, ExpandContext.Shell);
                var key = ComputeStepKey(revertCmd, runCmd);
                result.Add(new SoftwarePlanStep($"step #{i + 1}", runCmd, CheckCmd: checkCmd, StepKey: key));
            }
        }
        return result;
    }

    private static string? ExtractStepRevertCmd(
        string id,
        ConfigSpec cfg,
        string targetStepKey,
        CatalogDocument catalog,
        SoftwareFacts facts)
    {
        var scope = cfg.Scope ?? ScopeSpec.User;
        var binDir = SoftwareStatusProbe.ResolveBinDir(catalog, facts, scope);
        if (cfg.Steps.Count == 0 && cfg.Apply is not null)
        {
            var vars = TemplateVariables.Identity(facts, binDir, id, id);
            var applyCmd = CatalogTemplate.Expand(cfg.Apply, vars, ExpandContext.Shell);
            var revertCmd = cfg.Revert is null ? null : CatalogTemplate.Expand(cfg.Revert, vars, ExpandContext.Shell);
            return ComputeStepKey(revertCmd, applyCmd) == targetStepKey ? revertCmd : null;
        }
        foreach (var step in cfg.Steps)
        {
            if (step.Run is not null)
            {
                var vars = TemplateVariables.Identity(facts, binDir, id, id);
                var runCmd = CatalogTemplate.Expand(step.Run, vars, ExpandContext.Shell);
                var revertCmd = step.Revert is null ? null : CatalogTemplate.Expand(step.Revert, vars, ExpandContext.Shell);
                if (ComputeStepKey(revertCmd, runCmd) == targetStepKey)
                    return revertCmd;
            }
        }
        return null;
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

    private static NativeStepSpec? ParseNativeFsKind(string? template, bool isCheck, IReadOnlyDictionary<string, string> p)
    {
        if (string.IsNullOrWhiteSpace(template) || !template.StartsWith("native:fs:", StringComparison.Ordinal))
            return null;
        if (template.StartsWith("native:fs:write", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsWrite, p);
        if (template.StartsWith("native:fs:block --remove", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsBlockRemove, RemapBlockId(p));
        if (template.StartsWith("native:fs:block", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsBlock, RemapBlockId(p));
        if (template.StartsWith("native:fs:json-set", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsJsonSet, p);
        if (template.StartsWith("native:fs:yaml-set", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsYamlSet, p);
        if (template.StartsWith("native:fs:ini-set", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsIniSet, p);
        if (template.StartsWith("native:fs:line", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsLine, p);
        if (template.StartsWith("native:fs:link", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsLink, p);
        if (template.StartsWith("native:fs:keep", StringComparison.Ordinal))
            return new NativeStepSpec(NativeStepKind.FsKeep, p);
        if (template.StartsWith("native:fs:restore", StringComparison.Ordinal))
        {
            Dictionary<string, string> restoreParams = new(p, StringComparer.Ordinal);
            if (!isCheck)
            {
                if (template.Contains("--key {section}.{key}", StringComparison.Ordinal) &&
                    p.TryGetValue("section", out var sec) && p.TryGetValue("key", out var k))
                {
                    restoreParams["key"] = string.IsNullOrEmpty(sec) ? k : $"{sec}.{k}";
                }
                else if (template.Contains("--key {match}", StringComparison.Ordinal) &&
                         p.TryGetValue("match", out var match))
                {
                    restoreParams["key"] = match;
                }
            }
            return new NativeStepSpec(NativeStepKind.FsRestore, restoreParams);
        }
        return null;
    }

    private static IReadOnlyDictionary<string, string> RemapBlockId(IReadOnlyDictionary<string, string> p)
    {
        if (!p.TryGetValue("block", out var block) || p.ContainsKey("id"))
            return p;
        Dictionary<string, string> copy = new(p, StringComparer.Ordinal) { ["id"] = block };
        return copy;
    }

    private static IReadOnlyDictionary<string, string> ResolveRawParams(
        IReadOnlyDictionary<string, CatalogValue> parameters,
        TemplateVariables vars)
    {
        Dictionary<string, string> resolved = new(StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
        {
            resolved[key] = CatalogTemplate.Expand($"{{{key}}}", vars, ExpandContext.Raw);
        }
        return resolved;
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
            else if (catalog.Configs.TryGetValue(dep, out var depCfg))
            {
                if (!CatalogTemplate.EvaluatePredicates(depCfg.When, facts))
                    continue;
                if ((depCfg.Scope ?? ScopeSpec.User) == ScopeSpec.System && !facts.CanElevate)
                    return $"dependency '{dep}' requires elevated privileges";
            }
            else
            {
                return $"unknown dependency '{dep}'";
            }
        }
        return null;
    }

    private static bool IsItemApplicable(string id, CatalogDocument catalog, SoftwareFacts facts)
    {
        if (catalog.Tools.TryGetValue(id, out var t))
            return CatalogTemplate.EvaluatePredicates(t.When, facts);
        if (catalog.Configs.TryGetValue(id, out var c))
            return CatalogTemplate.EvaluatePredicates(c.When, facts);
        return true;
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
        if (via is "apt" or "dnf" or "pacman" or "zypper" or "brew" or "winget" or "scoop" or "choco" ||
            (via == "script" && scope == "system"))
        {
            lanes.Add("packages");
        }
        if (via == "pipx") lanes.Add("pipx");
        if (via == "npm") lanes.Add("npm");
        if (via is "cargo" or "go" or "dotnet-tool") lanes.Add("build");
        if (via == "config") lanes.Add("config");

        foreach (var step in steps)
        {
            var cmd = step.Cmd ?? "";
            if (ContainsToken(cmd, ["apt", "apt-get", "dpkg", "dnf", "yum", "pacman", "zypper", "brew", "winget", "scoop", "choco"]))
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
        return new SoftwarePlan(ordered, skipped, needsSudo, lowSpace);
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

    private static string ComputeEntryKey(InstallEntry entry)
    {
        var raw = $"{entry.Method}|{entry.Run}|{string.Join(',', entry.Params.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"))}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16];
    }

    private static string ComputeStepKey(string? revertCmd, string applyCmd)
    {
        var payload = revertCmd is not null ? $"revert\0{revertCmd}" : $"apply\0{applyCmd}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    private static string ComputeRouteId(string via, string scope, IReadOnlyList<SoftwarePlanStep> steps)
    {
        var payload = $"{via}|{scope}|{string.Join(";;", steps.Select(s => s.Cmd ?? s.Label))}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..32];
    }
}
