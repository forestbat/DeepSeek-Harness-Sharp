namespace Dsh.Software.Catalog;

/** Curated recommended bundle IDs (sourced from embedded sets.json) and runtime-command-to-catalog-item resolution. */
public static class SoftwareCatalogRegistry
{
    public const string RecommendedBundleId = "dsh-recommended";

    private static readonly Lazy<IReadOnlyList<string>> RecommendedIdsLazy = new(
        static () => CatalogLoader.Load().Document.ExpandBundle(RecommendedBundleId),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<HashSet<string>> RecommendedSetLazy = new(
        static () => new HashSet<string>(RecommendedIdsLazy.Value, StringComparer.OrdinalIgnoreCase),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<string> RecommendedIds => RecommendedIdsLazy.Value;

    private static readonly IReadOnlyDictionary<string, string> CapabilityMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["dotnet"] = "dotnet-sdk",
        ["dotnet-sdk"] = "dotnet-sdk",
        ["csharpier"] = "csharpier",
        ["dotnet-script"] = "dotnet-script",
        ["dotnet-outdated"] = "dotnet-outdated",
        ["es"] = "everything",
        ["everything"] = "everything",
        ["codex"] = "codex",
        ["claude"] = "claude",
        ["claude-code"] = "claude",
        ["opencode"] = "opencode",
        ["kilo"] = "kilo",
        ["kilo-code"] = "kilo",
        ["npx"] = "nodejs",
        ["node"] = "nodejs",
        ["nodejs"] = "nodejs",
        ["npm"] = "nodejs",
        ["uvx"] = "uv",
        ["uv"] = "uv",
        ["bun"] = "bun",
        ["bunx"] = "bun",
        ["rg"] = "ripgrep",
        ["ripgrep"] = "ripgrep",
        ["fd"] = "fd",
        ["fdfind"] = "fd",
        ["gh"] = "gh",
        ["jq"] = "jq",
        ["lazygit"] = "lazygit",
        ["texlab"] = "texlab",
        ["officecli"] = "officecli",
    };

    public static bool IsRecommended(string id) => RecommendedSetLazy.Value.Contains(id);

    public static string? TryResolveItemId(string? capabilityOrCommand)
    {
        if (string.IsNullOrWhiteSpace(capabilityOrCommand))
            return null;
        return CapabilityMap.GetValueOrDefault(capabilityOrCommand.Trim());
    }
}
