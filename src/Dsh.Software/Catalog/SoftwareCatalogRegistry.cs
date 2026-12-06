namespace Dsh.Software.Catalog;

/** Curated recommended bundle IDs and runtime-command-to-catalog-item resolution. */
public static class SoftwareCatalogRegistry
{
    public const string RecommendedBundleId = "dsh-recommended";

    public static IReadOnlyList<string> RecommendedIds { get; } =
    [
        "dotnet-sdk",
        "nuget",
        "git",
        "gh",
        "ripgrep",
        "fd",
        "everything",
        "jq",
        "curl",
    ];

    private static readonly HashSet<string> RecommendedSet = new(RecommendedIds, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> CapabilityMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["dotnet"] = "dotnet-sdk",
        ["dotnet-sdk"] = "dotnet-sdk",
        ["nuget"] = "nuget",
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
        ["git"] = "git",
        ["jq"] = "jq",
        ["curl"] = "curl",
        ["lazygit"] = "lazygit",
        ["texlab"] = "texlab",
        ["officecli"] = "officecli",
    };

    public static bool IsRecommended(string id) => RecommendedSet.Contains(id);

    public static string? TryResolveItemId(string? capabilityOrCommand)
    {
        if (string.IsNullOrWhiteSpace(capabilityOrCommand))
            return null;
        return CapabilityMap.GetValueOrDefault(capabilityOrCommand.Trim());
    }
}
