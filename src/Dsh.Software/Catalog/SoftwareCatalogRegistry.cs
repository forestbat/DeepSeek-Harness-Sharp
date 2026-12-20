using System.Runtime.CompilerServices;

namespace Dsh.Software.Catalog;

/** Curated recommended bundle IDs and dynamic catalog-derived command/bin resolution. */
public static class SoftwareCatalogRegistry
{
    public const string RecommendedBundleId = "dsh-recommended";

    private static readonly ConditionalWeakTable<CatalogDocument, HashSet<string>> RecommendedCache = new();
    private static readonly ConditionalWeakTable<CatalogDocument, Dictionary<string, string>> BinMapCache = new();

    private static readonly Lazy<IReadOnlyList<string>> EmbeddedRecommendedIdsLazy = new(
        static () => CatalogLoader.Load().Document.ExpandBundle(RecommendedBundleId),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["dotnet"] = "dotnet-sdk",
        ["dotnet-sdk"] = "dotnet-sdk",
        ["es"] = "everything",
        ["everything"] = "everything",
        ["claude-code"] = "claude",
        ["kilo-code"] = "kilo",
        ["npx"] = "nodejs",
        ["node"] = "nodejs",
        ["nodejs"] = "nodejs",
        ["npm"] = "nodejs",
        ["uvx"] = "uv",
        ["bunx"] = "bun",
    };

    public static IReadOnlyList<string> RecommendedIds => EmbeddedRecommendedIdsLazy.Value;

    public static bool IsRecommended(CatalogDocument catalog, string id)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var set = RecommendedCache.GetValue(catalog,
            static doc => new HashSet<string>(doc.ExpandBundle(RecommendedBundleId), StringComparer.OrdinalIgnoreCase));
        return set.Contains(id);
    }

    public static bool IsRecommended(string id) => IsRecommended(CatalogLoader.Load().Document, id);

    public static string? TryResolveItemId(string? capabilityOrCommand)
        => TryResolveItemId(capabilityOrCommand, CatalogLoader.Load().Document);

    public static string? TryResolveItemId(string? capabilityOrCommand, CatalogDocument catalog)
    {
        if (string.IsNullOrWhiteSpace(capabilityOrCommand))
            return null;
        var trimmed = capabilityOrCommand.Trim();
        var byBin = BinMapCache.GetValue(catalog, BuildBinMap);
        if (byBin.TryGetValue(trimmed, out var hit))
            return hit;
        if (Aliases.TryGetValue(trimmed, out var alias) && catalog.Tools.ContainsKey(alias))
            return alias;
        return null;
    }

    private static Dictionary<string, string> BuildBinMap(CatalogDocument catalog)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, tool) in catalog.Tools.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            map.TryAdd(id, id);
            foreach (var bin in catalog.EffectiveBins(id, tool))
                map.TryAdd(bin, id);
        }
        return map;
    }
}
