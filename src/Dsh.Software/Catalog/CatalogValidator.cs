using System.Text.RegularExpressions;
using Dsh.Software.Serialization;

namespace Dsh.Software.Catalog;

/** Validates schema, references, template placeholders, predicates, and dependency cycles in a catalog. */
public static class CatalogValidator
{
    public static readonly IReadOnlySet<string> ValidLanes = new HashSet<string>(StringComparer.Ordinal)
    {
        "packages",
        "pipx",
        "npm",
        "build",
        "config",
    };

    public static IReadOnlyList<string> Validate(CatalogDocument catalog)
    {
        List<string> errors = [];

        if (catalog.Schema > CatalogLoader.SupportedSchema)
            errors.Add($"Catalog schema version {catalog.Schema} exceeds supported version {CatalogLoader.SupportedSchema}.");

        foreach (var id in catalog.Tools.Keys)
        {
            if (catalog.Configs.ContainsKey(id))
                errors.Add($"ID '{id}' cannot exist in both [tools] and [configs].");
        }

        foreach (var (id, method) in catalog.Methods)
            ValidateMethod(id, method, errors);

        foreach (var (id, action) in catalog.Actions)
            ValidateAction(id, action, errors);

        foreach (var (id, tool) in catalog.Tools)
            ValidateTool(id, tool, catalog, errors);

        foreach (var (id, config) in catalog.Configs)
            ValidateConfig(id, config, catalog, errors);

        foreach (var (id, bundle) in catalog.Bundles)
            ValidateBundle(id, bundle, catalog, errors);

        DetectBundleCycles(catalog, errors);
        DetectDependencyCycles(catalog, errors);

        return errors;
    }

    private static void ValidateMethod(string id, MethodSpec method, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(method.Install))
            errors.Add($"Method '{id}' must specify 'install'.");
        ValidatePredicates($"method '{id}'", method.When, errors);
        if (method.Installed is not null)
            ValidateQuery($"method '{id}'.installed", method.Installed, errors);
        if (method.Latest is not null)
            ValidateQuery($"method '{id}'.latest", method.Latest, errors);
    }

    private static void ValidateAction(string id, ActionSpec action, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(action.Check))
            errors.Add($"Action '{id}' must specify 'check'.");
        if (string.IsNullOrWhiteSpace(action.Apply))
            errors.Add($"Action '{id}' must specify 'apply'.");
    }

    private static void ValidateTool(string id, ToolSpec tool, CatalogDocument catalog, List<string> errors)
    {
        ValidatePredicates($"tool '{id}'", tool.When, errors);
        var hasInstall = tool.Install.Count > 0;
        var hasManual = !string.IsNullOrWhiteSpace(tool.Manual);
        if (hasInstall == hasManual)
            errors.Add($"Tool '{id}' must specify exactly one of 'install' or 'manual'.");

        foreach (var dep in tool.Depends)
            CheckItemExists($"tool '{id}' depends", dep, catalog, errors);

        if (tool.Detect?.Version is { } detectRegex)
            ValidateRegex($"tool '{id}'.detect.version", detectRegex, errors);

        foreach (var entry in tool.Install)
        {
            ValidatePredicates($"tool '{id}' install entry", entry.When, errors);
            foreach (var dep in entry.Depends)
                CheckItemExists($"tool '{id}' install entry depends", dep, catalog, errors);
            foreach (var lane in entry.Lanes)
            {
                if (!ValidLanes.Contains(lane))
                    errors.Add($"Tool '{id}' has unknown lane '{lane}'.");
            }
            if (entry.Latest is not null)
                ValidateQuery($"tool '{id}' entry.latest", entry.Latest, errors);

            var hasMethod = !string.IsNullOrWhiteSpace(entry.Method);
            var hasRun = !string.IsNullOrWhiteSpace(entry.Run);
            if (hasMethod == hasRun)
            {
                errors.Add($"Tool '{id}' install entry must specify exactly one of 'method' or 'run'.");
                continue;
            }

            if (hasRun)
            {
                if (entry.Params.Count > 0)
                    errors.Add($"Tool '{id}' raw 'run' entry cannot define template parameters: {string.Join(", ", entry.Params.Keys)}.");
                CheckBuiltinsOnly($"tool '{id}' run", entry.Run!, errors);
                if (entry.Update is not null)
                    CheckBuiltinsOnly($"tool '{id}' update", entry.Update, errors);
            }
            else if (!catalog.Methods.TryGetValue(entry.Method!, out var method))
            {
                errors.Add($"Tool '{id}' references unknown method '{entry.Method}'.");
            }
            else
            {
                ValidatePlaceholdersForTemplate(
                    $"tool '{id}' method '{entry.Method}'",
                    [method.Install, entry.Update ?? method.Update, method.Installed?.Cmd, method.Installed?.Regex, method.Latest?.Http, method.Latest?.Cmd, method.Latest?.Regex, entry.Latest?.Http, entry.Latest?.Cmd, entry.Latest?.Regex],
                    method.Defaults,
                    entry.Params,
                    errors);
            }
        }
    }

    private static void ValidateConfig(string id, ConfigSpec config, CatalogDocument catalog, List<string> errors)
    {
        ValidatePredicates($"config '{id}'", config.When, errors);
        foreach (var dep in config.Depends)
            CheckItemExists($"config '{id}' depends", dep, catalog, errors);

        var hasSteps = config.Steps.Count > 0;
        var hasRaw = config.Check is not null || config.Apply is not null || config.Revert is not null;
        if (hasSteps == hasRaw)
        {
            errors.Add($"Config '{id}' must specify either 'steps' or raw 'check'/'apply'.");
            return;
        }

        if (hasRaw)
        {
            if (string.IsNullOrWhiteSpace(config.Check) || string.IsNullOrWhiteSpace(config.Apply))
                errors.Add($"Config '{id}' raw form must define both 'check' and 'apply'.");
            if (config.Check is not null)
                CheckBuiltinsOnly($"config '{id}' check", config.Check, errors);
            if (config.Apply is not null)
                CheckBuiltinsOnly($"config '{id}' apply", config.Apply, errors);
            if (config.Revert is not null)
                CheckBuiltinsOnly($"config '{id}' revert", config.Revert, errors);
            return;
        }

        for (var i = 0; i < config.Steps.Count; i++)
        {
            var step = config.Steps[i];
            var hasUse = !string.IsNullOrWhiteSpace(step.Use);
            var hasRun = !string.IsNullOrWhiteSpace(step.Run);
            if (hasUse == hasRun)
            {
                errors.Add($"Config '{id}' step {i} must specify exactly one of 'use' or 'run'.");
                continue;
            }
            if (hasUse)
            {
                if (step.Check is not null || step.Revert is not null)
                    errors.Add($"Config '{id}' step {i} with 'use' cannot specify inline 'check' or 'revert'.");
                if (!catalog.Actions.TryGetValue(step.Use!, out var action))
                    errors.Add($"Config '{id}' step {i} references unknown action '{step.Use}'.");
                else
                    ValidatePlaceholdersForTemplate(
                        $"config '{id}' step {i} ({step.Use})",
                        [action.Check, action.Apply, action.Revert],
                        action.Defaults,
                        step.Params,
                        errors);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(step.Check))
                    errors.Add($"Config '{id}' step {i} with 'run' must specify 'check'.");
                else
                    CheckBuiltinsOnly($"config '{id}' step {i} check", step.Check, errors);
                CheckBuiltinsOnly($"config '{id}' step {i} run", step.Run!, errors);
                if (step.Revert is not null)
                    CheckBuiltinsOnly($"config '{id}' step {i} revert", step.Revert, errors);
            }
        }
    }

    private static void ValidateBundle(string id, BundleSpec bundle, CatalogDocument catalog, List<string> errors)
    {
        foreach (var item in bundle.Items)
            CheckItemExists($"bundle '{id}'", item, catalog, errors);
        foreach (var sub in bundle.Bundles)
        {
            if (!catalog.Bundles.ContainsKey(sub))
                errors.Add($"Bundle '{id}' references unknown bundle '{sub}'.");
        }
    }

    private static void ValidatePredicates(string context, IReadOnlyList<string> predicates, List<string> errors)
    {
        foreach (var predicate in predicates)
        {
            try
            {
                CatalogTemplate.ValidatePredicate(predicate);
            }
            catch (FormatException error)
            {
                errors.Add($"In {context}: {error.Message}");
            }
        }
    }

    private static void ValidateQuery(string context, QuerySpec query, List<string> errors)
    {
        var hasCmd = !string.IsNullOrWhiteSpace(query.Cmd);
        var hasHttp = !string.IsNullOrWhiteSpace(query.Http);
        if (hasCmd == hasHttp)
            errors.Add($"Query {context} must specify exactly one of 'cmd' or 'http'.");
        if (query.Json is not null && !hasHttp)
            errors.Add($"Query {context} specifies 'json' without 'http'.");
        if (query.Regex is not null)
            ValidateRegex(context, query.Regex, errors);
    }

    private static void ValidateRegex(string context, string pattern, List<string> errors)
    {
        var probed = pattern;
        foreach (var name in CatalogTemplate.ReferencedPlaceholders(pattern))
            probed = probed.Replace($"{{{name}}}", "x", StringComparison.Ordinal);
        try
        {
            _ = new Regex(probed, RegexOptions.None, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException error)
        {
            errors.Add($"Invalid regex in {context}: {error.Message}");
        }
    }

    private static void CheckBuiltinsOnly(string context, string template, List<string> errors)
    {
        foreach (var token in CatalogTemplate.ReferencedPlaceholders(template))
        {
            if (!CatalogTemplate.Builtins.Contains(token))
                errors.Add($"Unknown placeholder '{{{token}}}' in {context}.");
        }
    }

    private static void ValidatePlaceholdersForTemplate(
        string context,
        IEnumerable<string?> templates,
        IReadOnlyDictionary<string, CatalogValue> defaults,
        IReadOnlyDictionary<string, CatalogValue> supplied,
        List<string> errors)
    {
        foreach (var template in templates)
        {
            if (string.IsNullOrWhiteSpace(template))
                continue;
            foreach (var name in CatalogTemplate.ReferencedPlaceholders(template))
            {
                if (!CatalogTemplate.Builtins.Contains(name) &&
                    !defaults.ContainsKey(name) &&
                    !supplied.ContainsKey(name))
                {
                    errors.Add($"Missing parameter '{{{name}}}' required by {context}.");
                }
            }
        }
    }

    private static void CheckItemExists(string context, string id, CatalogDocument catalog, List<string> errors)
    {
        if (!catalog.Tools.ContainsKey(id) && !catalog.Configs.ContainsKey(id))
            errors.Add($"{context} references unknown item '{id}'.");
    }

    private static void DetectBundleCycles(CatalogDocument catalog, List<string> errors)
    {
        Dictionary<string, int> state = new(StringComparer.Ordinal);
        foreach (var id in catalog.Bundles.Keys)
            VisitBundle(id);

        void VisitBundle(string current)
        {
            var status = state.GetValueOrDefault(current);
            if (status == 2)
                return;
            if (status == 1)
            {
                errors.Add($"Cycle detected in bundles involving '{current}'.");
                return;
            }
            state[current] = 1;
            if (catalog.Bundles.TryGetValue(current, out var bundle))
            {
                foreach (var sub in bundle.Bundles)
                    VisitBundle(sub);
            }
            state[current] = 2;
        }
    }

    private static void DetectDependencyCycles(CatalogDocument catalog, List<string> errors)
    {
        Dictionary<string, int> state = new(StringComparer.Ordinal);
        foreach (var id in catalog.Tools.Keys.Concat(catalog.Configs.Keys))
            VisitItem(id);

        void VisitItem(string current)
        {
            var status = state.GetValueOrDefault(current);
            if (status == 2)
                return;
            if (status == 1)
            {
                errors.Add($"Dependency cycle detected involving '{current}'.");
                return;
            }
            state[current] = 1;
            foreach (var dep in DirectDeps(current, catalog))
                VisitItem(dep);
            state[current] = 2;
        }
    }

    private static IEnumerable<string> DirectDeps(string id, CatalogDocument catalog)
    {
        if (catalog.Tools.TryGetValue(id, out var tool))
            return tool.Depends.Concat(tool.Install.SelectMany(entry => entry.Depends));
        if (catalog.Configs.TryGetValue(id, out var cfg))
            return cfg.Depends;
        return [];
    }
}
