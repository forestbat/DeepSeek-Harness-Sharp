using Dsh.Software.Serialization;

namespace Dsh.Software.Catalog;

public enum ScopeSpec
{
    User,
    System,
    Any,
}

public sealed record BinDirs(
    string User = "~/.local/bin",
    string System = "/usr/local/bin",
    string WindowsUser = "~/AppData/Local/dsh-software/bin");

public sealed record EnvSettings(
    IReadOnlyList<string> Path,
    IReadOnlyList<string> ShellPath,
    BinDirs BinDir);

public sealed record QuerySpec(
    string? Cmd = null,
    string? Http = null,
    string? Json = null,
    string? Regex = null);

public sealed record DetectSpec(
    string? Cmd = null,
    string? Version = null);

public sealed record ShellSpec(
    IReadOnlyList<string> Path,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyDictionary<string, string> Alias,
    IReadOnlyDictionary<string, string> Init);

public sealed record MethodSpec(
    string? Desc,
    IReadOnlyList<string> When,
    ScopeSpec? Scope,
    IReadOnlyList<string> Expects,
    IReadOnlyDictionary<string, CatalogValue> Defaults,
    string? Install,
    string? Update,
    QuerySpec? Installed,
    QuerySpec? Latest);

public sealed record ActionSpec(
    string? Desc,
    IReadOnlyDictionary<string, CatalogValue> Defaults,
    string? Check,
    string? Apply,
    string? Revert);

public sealed record InstallEntry(
    string? Method,
    string? Run,
    IReadOnlyList<string> Depends,
    IReadOnlyList<string> When,
    ScopeSpec? Scope,
    bool Portable,
    IReadOnlyList<string> Lanes,
    string? Update,
    QuerySpec? Latest,
    IReadOnlyDictionary<string, CatalogValue> Params);

public sealed record ToolSpec(
    string? Desc,
    string? Category,
    string? Bin,
    IReadOnlyList<string> Bins,
    bool ExplicitEmptyBins,
    DetectSpec? Detect,
    IReadOnlyList<InstallEntry> Install,
    string? Manual,
    IReadOnlyList<string> Depends,
    IReadOnlyList<string> When,
    ShellSpec? Shell);

public sealed record StepSpec(
    string? Use,
    string? Check,
    string? Run,
    string? Revert,
    IReadOnlyDictionary<string, CatalogValue> Params);

public sealed record ConfigSpec(
    string? Desc,
    string? Category,
    IReadOnlyList<string> Depends,
    IReadOnlyList<string> When,
    ScopeSpec? Scope,
    IReadOnlyList<StepSpec> Steps,
    string? Check,
    string? Apply,
    string? Revert);

public sealed record BundleSpec(
    string? Name,
    string? Desc,
    IReadOnlyList<string> Items,
    IReadOnlyList<string> Bundles);

public sealed record CatalogDocument(
    int Schema,
    string? MinEngineVersion,
    EnvSettings Env,
    IReadOnlyDictionary<string, MethodSpec> Methods,
    IReadOnlyDictionary<string, ActionSpec> Actions,
    IReadOnlyDictionary<string, ToolSpec> Tools,
    IReadOnlyDictionary<string, ConfigSpec> Configs,
    IReadOnlyDictionary<string, BundleSpec> Bundles)
{
    public IReadOnlyList<string> ExpandBundle(string bundleId)
    {
        List<string> items = [];
        HashSet<string> seenBundles = new(StringComparer.Ordinal);
        HashSet<string> seenItems = new(StringComparer.Ordinal);

        void Visit(string currentId)
        {
            if (!seenBundles.Add(currentId) || !Bundles.TryGetValue(currentId, out var bundle))
                return;
            foreach (var sub in bundle.Bundles)
                Visit(sub);
            foreach (var item in bundle.Items)
            {
                if (seenItems.Add(item))
                    items.Add(item);
            }
        }

        Visit(bundleId);
        return items;
    }

    public IReadOnlyList<string> EffectiveBins(string id, ToolSpec tool)
    {
        if (tool.ExplicitEmptyBins)
            return [];
        if (tool.Bins.Count > 0)
            return tool.Bins;
        return [tool.Bin ?? id];
    }

    public string PrimaryBin(string id, ToolSpec tool)
        => tool.Bin ?? (tool.Bins.Count > 0 ? tool.Bins[0] : id);

    public IReadOnlyList<string> Reaches(string id)
    {
        HashSet<string> visited = new(StringComparer.Ordinal);
        void Walk(string current)
        {
            if (!visited.Add(current))
                return;
            if (Tools.TryGetValue(current, out var tool))
            {
                foreach (var dep in tool.Depends)
                    Walk(dep);
                foreach (var entry in tool.Install)
                {
                    foreach (var dep in entry.Depends)
                        Walk(dep);
                }
            }
            else if (Configs.TryGetValue(current, out var cfg))
            {
                foreach (var dep in cfg.Depends)
                    Walk(dep);
            }
        }
        Walk(id);
        visited.Remove(id);
        return [.. visited];
    }
}

public sealed record CatalogLayer(string SourceName, string OriginKind);

public sealed record CatalogLoadResult(
    CatalogDocument Document,
    IReadOnlyList<CatalogLayer> Layers,
    IReadOnlyList<string> Warnings);
