using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;

namespace Dsh.Tests;

/** Verifies YAML/JSON catalog loading, caching, overlay rules, validation, and registry mappings. */
public sealed class SoftwareCatalogAndFormatTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("software-catalog");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void EmbeddedCatalog_ValidatesCleanlyIncludesTrimmedUserToolsAndOptionalAiAgents()
    {
        var load = CatalogLoader.Load();
        Assert.Empty(load.Warnings);

        var errors = CatalogValidator.Validate(load.Document);
        Assert.Empty(errors);

        Assert.True(load.Document.Methods.ContainsKey("brew"));
        Assert.False(load.Document.Methods.ContainsKey("file"));
        Assert.True(load.Document.Tools.ContainsKey("bat"));
        Assert.True(load.Document.Tools.ContainsKey("neovim"));
        Assert.True(load.Document.Bundles.ContainsKey("full"));
        Assert.False(load.Document.Bundles.ContainsKey("user"));

        Assert.True(load.Document.Methods.ContainsKey("dotnet-tool"));
        foreach (var expectedTool in new[] { "dotnet-sdk", "csharpier", "dotnet-script", "dotnet-outdated", "everything", "fd", "officecli", "ripgrep", "gh", "jq", "lazydocker", "dive" })
            Assert.True(load.Document.Tools.ContainsKey(expectedTool), $"Expected catalog tool '{expectedTool}'.");

        foreach (var removedTool in new[] { "homebrew", "winget", "scoop", "choco", "git", "curl", "wget", "unzip", "p7zip", "python3", "vim", "nuget", "libatomic", "tmux", "docker", "docker-service", "docker-group", "bat-link" })
            Assert.False(load.Document.Tools.ContainsKey(removedTool), $"System/built-in tool '{removedTool}' should be removed from embedded catalog.");

        Assert.Contains("os:windows", load.Document.Tools["everything"].When);
        Assert.Equal(["fd", "fdfind"], load.Document.EffectiveBins("fd", load.Document.Tools["fd"]));

        var optionalAgents = new[] { "codex", "claude", "opencode", "kilo" };
        Assert.Equal(optionalAgents, load.Document.Bundles["ai-agents"].Items);
        var recommendedExpanded = load.Document.ExpandBundle(SoftwareCatalogRegistry.RecommendedBundleId);
        var fullExpanded = load.Document.ExpandBundle("full");
        foreach (var agentId in optionalAgents)
        {
            Assert.True(load.Document.Tools.TryGetValue(agentId, out var agentTool), $"Expected optional agent '{agentId}'.");
            Assert.Equal("ai-agents", agentTool.Category);
            Assert.False(SoftwareCatalogRegistry.IsRecommended(agentId), $"Optional agent '{agentId}' must not be marked recommended.");
            Assert.DoesNotContain(agentId, recommendedExpanded);
            Assert.DoesNotContain(agentId, fullExpanded);
        }

        var officeCli = load.Document.Tools["officecli"];
        Assert.Equal("office", officeCli.Category);
        Assert.Equal("officecli --version", officeCli.Detect?.Cmd);
        Assert.False(SoftwareCatalogRegistry.IsRecommended("officecli"));
        Assert.Equal(["officecli"], load.Document.Bundles["office"].Items);
        Assert.Contains("officecli", fullExpanded);
        Assert.DoesNotContain("officecli", recommendedExpanded);

        var brewEntry = Assert.Single(officeCli.Install, e => e.Method == "brew");
        Assert.Equal("officecli", brewEntry.Params["package"].AsString());
        Assert.Empty(brewEntry.Depends);

        var psEntry = Assert.Single(officeCli.Install, e => e.Method == "ps-script");
        Assert.Equal("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.ps1", psEntry.Params["url"].AsString());
        Assert.Equal("tag_name", psEntry.Latest?.Json);

        var scriptEntry = Assert.Single(officeCli.Install, e => e.Method == "script");
        Assert.Equal("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.sh", scriptEntry.Params["url"].AsString());
        Assert.Equal("bash", scriptEntry.Params["shell"].AsString());
        Assert.Empty(scriptEntry.Depends);
        Assert.Equal("tag_name", scriptEntry.Latest?.Json);

        var npmEntry = Assert.Single(officeCli.Install, e => e.Method == "npm");
        Assert.Equal("@officecli/officecli", npmEntry.Params["package"].AsString());
        Assert.Equal(["nodejs"], npmEntry.Depends);

        var releaseEntry = Assert.Single(officeCli.Install, e => e.Method == "github-release");
        Assert.Equal("iOfficeAI/OfficeCLI", releaseEntry.Params["repo"].AsString());

        Assert.Equal(SoftwareCatalogRegistry.RecommendedIds, load.Document.Bundles[SoftwareCatalogRegistry.RecommendedBundleId].Items);
        Assert.Equal(["dotnet-sdk", "csharpier", "dotnet-script", "dotnet-outdated"], load.Document.Bundles["dotnet"].Items);

        Assert.Equal("officecli", SoftwareCatalogRegistry.TryResolveItemId("officecli"));
        Assert.Equal("codex", SoftwareCatalogRegistry.TryResolveItemId("codex"));
        Assert.Equal("claude", SoftwareCatalogRegistry.TryResolveItemId("claude"));
        Assert.Equal("claude", SoftwareCatalogRegistry.TryResolveItemId("claude-code"));
        Assert.Equal("opencode", SoftwareCatalogRegistry.TryResolveItemId("opencode"));
        Assert.Equal("kilo", SoftwareCatalogRegistry.TryResolveItemId("kilo"));
        Assert.Equal("kilo", SoftwareCatalogRegistry.TryResolveItemId("kilo-code"));
        Assert.Equal("dotnet-sdk", SoftwareCatalogRegistry.TryResolveItemId("dotnet"));
        Assert.Equal("csharpier", SoftwareCatalogRegistry.TryResolveItemId("csharpier"));
        Assert.Equal("everything", SoftwareCatalogRegistry.TryResolveItemId("es"));
        Assert.Equal("everything", SoftwareCatalogRegistry.TryResolveItemId("everything"));
        Assert.Equal("fd", SoftwareCatalogRegistry.TryResolveItemId("fdfind"));
        Assert.Equal("fd", SoftwareCatalogRegistry.TryResolveItemId("fd"));
        Assert.Equal("ripgrep", SoftwareCatalogRegistry.TryResolveItemId("rg"));
        Assert.Equal("gh", SoftwareCatalogRegistry.TryResolveItemId("gh"));
        Assert.Equal("nodejs", SoftwareCatalogRegistry.TryResolveItemId("npx"));
        Assert.Equal("uv", SoftwareCatalogRegistry.TryResolveItemId("uvx"));
    }

    [Fact]
    public void CatalogLoader_LoadsYamlYmlJsonOverlaysCachesUnchangedAndReloadsOnEdit()
    {
        var stateDir = Path.Combine(_root, "state");
        var catalogsDir = Path.Combine(stateDir, "catalogs");
        var configDir = Path.Combine(_root, "config");
        var configOverlayDir = Path.Combine(configDir, "catalog.d");
        Directory.CreateDirectory(catalogsDir);
        Directory.CreateDirectory(configOverlayDir);

        File.WriteAllText(Path.Combine(stateDir, "catalog.yaml"), """
            tools:
              custom-root-yaml:
                desc: "Root YAML overlay tool"
                detect:
                  cmd: "custom-root-yaml --version"
                  version: '(\S+)'
                install:
                  - { run: "echo install custom-root-yaml" }
            """);
        File.WriteAllText(Path.Combine(catalogsDir, "extra.yml"), """
            tools:
              custom-sub-yml:
                desc: "Directory .yml overlay tool"
                detect:
                  cmd: "custom-sub-yml --version"
                install:
                  - { run: "echo install custom-sub-yml" }
            """);
        File.WriteAllText(Path.Combine(catalogsDir, "extra-bundle.json"), """
            {
              "bundles": {
                "team-custom": {
                  "name": "Team Custom",
                  "items": ["custom-root-yaml", "custom-sub-yml"]
                }
              }
            }
            """);
        File.WriteAllText(Path.Combine(configOverlayDir, "from-config.yaml"), """
            tools:
              custom-config-tool:
                desc: "Config catalog.d overlay tool"
                install:
                  - { run: "echo install custom-config-tool" }
            """);

        // Runtime files in stateDir must never be parsed as catalog layers.
        File.WriteAllText(Path.Combine(stateDir, "state.json"), """{"tools":{"rogue-state":{"version":"1.0.0"}}}""");
        File.WriteAllText(Path.Combine(stateDir, "latest.json"), """{"items":{"rogue-latest":{"version":"2.0.0"}}}""");
        File.WriteAllText(Path.Combine(stateDir, "run.json"), """{"runId":"r1","units":[]}""");

        var explicitPath = Path.Combine(_root, "explicit.json");
        File.WriteAllText(explicitPath, """
            {
              "tools": {
                "explicit-json-tool": {
                  "desc": "Explicit JSON overlay",
                  "install": [{ "run": "echo install explicit" }]
                }
              }
            }
            """);

        var loaded = CatalogLoader.Load(configDir, [explicitPath], stateDir);
        Assert.Empty(loaded.Warnings);
        Assert.Empty(CatalogValidator.Validate(loaded.Document));

        Assert.True(loaded.Document.Tools.ContainsKey("custom-root-yaml"));
        Assert.True(loaded.Document.Tools.ContainsKey("custom-sub-yml"));
        Assert.True(loaded.Document.Tools.ContainsKey("custom-config-tool"));
        Assert.True(loaded.Document.Tools.ContainsKey("explicit-json-tool"));
        Assert.True(loaded.Document.Bundles.ContainsKey("team-custom"));
        Assert.False(loaded.Document.Tools.ContainsKey("rogue-state"));
        Assert.False(loaded.Document.Tools.ContainsKey("rogue-latest"));

        var cachedHit = CatalogLoader.Load(configDir, [explicitPath], stateDir);
        Assert.Same(loaded.Document, cachedHit.Document);

        File.WriteAllText(explicitPath, """
            {
              "tools": {
                "explicit-json-tool-v2": {
                  "desc": "Updated Explicit JSON overlay",
                  "install": [{ "run": "echo install explicit v2" }]
                }
              }
            }
            """);
        var reloaded = CatalogLoader.Load(configDir, [explicitPath], stateDir);
        Assert.True(reloaded.Document.Tools.ContainsKey("explicit-json-tool-v2"));
        Assert.False(reloaded.Document.Tools.ContainsKey("explicit-json-tool"));
    }

    [Fact]
    public void SoftwareCatalogParser_ParsesYamlAndJsonConsistently()
    {
        const string yamlText = """
            enabled: true
            count: 42
            ratio: 1.5
            tags: ["dotnet", "tools"]
            nested:
              title: "DSH"
              port: 8080
            """;
        const string jsonText = """
            {
              "enabled": true,
              "count": 42,
              "ratio": 1.5,
              "tags": ["dotnet", "tools"],
              "nested": {
                "title": "DSH",
                "port": 8080
              }
            }
            """;

        var yamlMap = SoftwareCatalogParser.ParseYaml(yamlText, "sample.yaml");
        var jsonMap = SoftwareCatalogParser.ParseJson(jsonText, "sample.json");

        Assert.Equal(true, yamlMap.Entries["enabled"].AsBool());
        Assert.Equal(jsonMap.Entries["enabled"].AsBool(), yamlMap.Entries["enabled"].AsBool());
        Assert.Equal(42L, yamlMap.Entries["count"].AsInt());
        Assert.Equal(jsonMap.Entries["count"].AsInt(), yamlMap.Entries["count"].AsInt());
        Assert.Equal(1.5, yamlMap.Entries["ratio"].AsDouble());
        Assert.Equal(2, yamlMap.Entries["tags"].AsArray()!.Count);
        Assert.Equal("DSH", yamlMap.Entries["nested"].AsMap()!.Entries["title"].AsString());
        Assert.Equal(8080L, yamlMap.Entries["nested"].AsMap()!.Entries["port"].AsInt());
    }

    [Fact]
    public void CatalogValidator_DetectsDependencyAndBundleCyclesAndVariantErrors()
    {
        var cyclic = CatalogLoader.LoadFromTexts(("cycles.yaml", """
            tools:
              a:
                depends: ["b"]
                install: [{ run: "echo a" }]
              b:
                depends: ["a"]
                install: [{ run: "echo b" }]
            bundles:
              b1:
                bundles: ["b2"]
              b2:
                bundles: ["b1"]
            """));
        var errors = CatalogValidator.Validate(cyclic.Document);
        Assert.Contains(errors, e => e.Contains("Dependency cycle", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, e => e.Contains("Cycle detected in bundles", StringComparison.OrdinalIgnoreCase));

        var facts = SoftwareFacts.Probe(homeDirOverride: _root) with { Os = "linux", Arch = "x86_64" };
        var vars = TemplateVariables.Identity(facts, Path.Combine(_root, "bin"), "demo", "demo", new Dictionary<string, CatalogValue>
        {
            ["asset"] = new CatalogMapValue(new Dictionary<string, CatalogValue>
            {
                ["windows-x86_64"] = new CatalogStringValue("demo.zip"),
            }),
        });
        Assert.Throws<TemplateVariantException>(() => CatalogTemplate.Expand("{asset}", vars, ExpandContext.Raw));
    }

    [Fact]
    public void CatalogSchema_RejectsSystemOrAnyScopeAndUnusedPredicates()
    {
        Assert.Throws<FormatException>(() => CatalogLoader.LoadFromTexts(("sys.yaml", """
            tools:
              sys-tool:
                install:
                  - { run: "echo sys", scope: system }
            """)));
        Assert.Throws<FormatException>(() => CatalogLoader.LoadFromTexts(("any.yaml", """
            tools:
              any-tool:
                install:
                  - { run: "echo any", scope: any }
            """)));

        foreach (var removed in new[] { "root", "admin", "gpu", "container", "wsl", "distro:ubuntu", "family:debian", "arch:x86_64", "shell:bash" })
            Assert.Throws<FormatException>(() => CatalogTemplate.ValidatePredicate(removed));
    }

    [Fact]
    public void EmbeddedCatalog_RoutesAllCrossPlatformToolsAcrossLinuxMacosAndWindows()
    {
        var catalog = CatalogLoader.Load().Document;
        var targets = new[]
        {
            new SoftwareFacts("linux", "x86_64", "u", _root, _root, _root, ["bash", "curl", "unzip", "python3"]),
            new SoftwareFacts("linux", "aarch64", "u", _root, _root, _root, ["bash", "curl", "unzip", "python3"]),
            new SoftwareFacts("macos", "x86_64", "u", _root, _root, _root, ["zsh", "bash", "brew", "curl"]),
            new SoftwareFacts("macos", "aarch64", "u", _root, _root, _root, ["zsh", "bash", "brew", "curl"]),
            new SoftwareFacts("windows", "x86_64", "u", _root, _root, _root, ["pwsh", "winget", "scoop"]),
        };

        foreach (var facts in targets)
        {
            foreach (var (id, tool) in catalog.Tools)
            {
                if (id == "everything" && facts.Os != "windows")
                    continue;
                var route = SoftwarePlanner.ChooseToolRoute(id, tool, catalog, facts);
                Assert.True(route.Chosen is not null, $"Tool '{id}' has no route on {facts.Os}/{facts.Arch}: {route.Reason}");
            }
        }

        var minimalLinux = new SoftwareFacts("linux", "x86_64", "u", _root, _root, _root, ["bash"]);
        foreach (var releaseTool in new[] { "git-lfs", "gh", "jq", "ripgrep", "fd", "bat", "fzf", "lazygit", "lsd", "delta", "duf", "dust", "zoxide", "yazi", "texlab", "lazydocker", "dive", "officecli", "uv", "pixi", "bun" })
        {
            var route = SoftwarePlanner.ChooseToolRoute(releaseTool, catalog.Tools[releaseTool], catalog, minimalLinux);
            Assert.NotNull(route.Chosen);
            Assert.Equal("github-release", route.Chosen.Via);
        }
    }
}
