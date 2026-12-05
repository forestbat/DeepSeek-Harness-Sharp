namespace Dsh.Software.Catalog;

/** Curated recommended bundle IDs and runtime-command-to-catalog-item resolution. */
public static class SoftwareCatalogRegistry
{
    public const string RecommendedBundleId = "dsh-recommended";

    public static IReadOnlyList<string> RecommendedIds { get; } =
    [
        "codex",
        "claude",
        "opencode",
        "kilo",
        "nodejs",
        "uv",
        "bun",
        "ripgrep",
        "fd",
        "gh",
        "git",
        "lazygit",
    ];

    private static readonly HashSet<string> RecommendedSet = new(RecommendedIds, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> CapabilityMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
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
        ["gh"] = "gh",
        ["git"] = "git",
        ["lazygit"] = "lazygit",
        ["texlab"] = "texlab",
    };

    public static bool IsRecommended(string id) => RecommendedSet.Contains(id);

    public static string? TryResolveItemId(string? capabilityOrCommand)
    {
        if (string.IsNullOrWhiteSpace(capabilityOrCommand))
            return null;
        return CapabilityMap.GetValueOrDefault(capabilityOrCommand.Trim());
    }
}
