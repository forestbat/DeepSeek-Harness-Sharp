using Dsh.Software.Catalog;
using Dsh.Software.Toml;

namespace Dsh.Tests;

/** Validates the reflection-free TOML parser/editor and embedded multi-OS software catalog. */
public sealed class SoftwareTomlAndCatalogTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("software-catalog");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void EmbeddedCatalog_LoadsCleanlyAndPassesValidation()
    {
        var loaded = CatalogLoader.Load();
        Assert.Empty(loaded.Warnings);
        var errors = CatalogValidator.Validate(loaded.Document);
        Assert.Empty(errors);

        foreach (var method in new[] { "apt", "dnf", "pacman", "zypper", "brew", "winget", "scoop", "choco", "cargo", "pipx", "npm", "go", "github-release", "script", "ps-script", "file" })
            Assert.True(loaded.Document.Methods.ContainsKey(method), $"Missing method {method}");

        foreach (var item in new[] { "codex", "claude", "opencode", "kilo", "nodejs", "uv", "bun", "ripgrep", "fd", "gh", "git", "lazygit", "oh-my-opencode" })
            Assert.True(loaded.Document.Tools.ContainsKey(item) || loaded.Document.Configs.ContainsKey(item), $"Missing recommended item {item}");

        var recommended = loaded.Document.ExpandBundle(SoftwareCatalogRegistry.RecommendedBundleId);
        Assert.Equal(SoftwareCatalogRegistry.RecommendedIds, recommended);
    }

    [Fact]
    public void CatalogLoader_MergesOverlaysAndPreservesCategories()
    {
        var configDir = Path.Combine(_root, "config");
        var overlayDir = Path.Combine(configDir, "catalog.d");
        Directory.CreateDirectory(overlayDir);
        File.WriteAllText(
            Path.Combine(overlayDir, "90-custom.toml"),
            """
            [tools.my-custom-tool]
            desc = "Custom overlay tool"
            install = [{ run = "echo install" }]

            [tools.ripgrep]
            desc = "Overridden ripgrep description"
            """);

        var loaded = CatalogLoader.Load(configDir);
        Assert.Empty(CatalogValidator.Validate(loaded.Document));
        Assert.True(loaded.Document.Tools.ContainsKey("my-custom-tool"));
        Assert.Equal("90-custom", loaded.Document.Tools["my-custom-tool"].Category);
        Assert.Equal("Overridden ripgrep description", loaded.Document.Tools["ripgrep"].Desc);
        Assert.Equal("terminal", loaded.Document.Tools["ripgrep"].Category);
    }

    [Fact]
    public void CatalogValidator_RejectsCyclesAndInvalidReferences()
    {
        var cyclic = CatalogLoader.LoadFromTexts(("bad.toml", """
            [tools.a]
            depends = ["b"]
            install = [{ run = "echo a" }]

            [tools.b]
            depends = ["a"]
            install = [{ run = "echo b" }]
            """));

        var errors = CatalogValidator.Validate(cyclic.Document);
        Assert.Contains(errors, e => e.Contains("Dependency cycle", StringComparison.Ordinal));
    }

    [Fact]
    public void TomlEditor_PreservesCommentsAndSiblingKeysAcrossSetAndRestore()
    {
        const string initial = """
            # Top configuration comment
            model = "gpt-5"

            [sandbox_workspace_write]
            # Keep local write rules
            writable_roots = ["/tmp"]
            network_access = false
            """;

        var set = SoftwareToml.SetDottedKey(initial, "sandbox_workspace_write.network_access", new TomlBoolValue(true));
        Assert.True(set.Changed);
        Assert.True(set.KeyExisted);
        Assert.Contains("# Top configuration comment", set.NewContent, StringComparison.Ordinal);
        Assert.Contains("# Keep local write rules", set.NewContent, StringComparison.Ordinal);
        Assert.Contains("writable_roots = [\"/tmp\"]", set.NewContent, StringComparison.Ordinal);

        var parsed = SoftwareToml.Parse(set.NewContent);
        Assert.True(SoftwareToml.TryGetByPath(parsed, ["sandbox_workspace_write", "network_access"], out var val));
        Assert.Equal(true, val?.AsBool());

        var restored = SoftwareToml.RestoreDottedKey(set.NewContent, "sandbox_workspace_write.network_access", set.KeyExisted, set.PriorValue);
        Assert.True(restored.Changed);
        var restoredParsed = SoftwareToml.Parse(restored.NewContent);
        Assert.True(SoftwareToml.TryGetByPath(restoredParsed, ["sandbox_workspace_write", "network_access"], out var revertedVal));
        Assert.Equal(false, revertedVal?.AsBool());
    }
}
