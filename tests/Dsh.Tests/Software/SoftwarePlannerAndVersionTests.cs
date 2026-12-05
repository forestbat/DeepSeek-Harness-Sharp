using Dsh.Software;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Platform;
using Dsh.Software.Storage;

namespace Dsh.Tests;

/** Verifies version comparators and cross-platform planning across Linux, macOS, and Windows. */
public sealed class SoftwarePlannerAndVersionTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("software-planner");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void VersionComparer_HandlesSemverDpkgRpmAndPacman()
    {
        Assert.True(VersionComparer.IsNewer("v1.2.3", "v1.2.10"));
        Assert.False(VersionComparer.IsNewer("1.2.10", "1.2.3"));
        Assert.False(VersionComparer.IsNewer("unknown", "1.0.0"));

        Assert.True(VersionComparer.IsNewerPackage("1.0~rc1-1", "1.0-1", PackageVersionScheme.Dpkg));
        Assert.True(VersionComparer.IsNewerPackage("1:1.0-1", "2:0.5-1", PackageVersionScheme.Dpkg));
        Assert.True(VersionComparer.IsNewerPackage("1.0-1", "1.0^post1-1", PackageVersionScheme.Rpm));
        Assert.True(VersionComparer.IsNewerPackage("1.0a-1", "1.0-1", PackageVersionScheme.Pacman));
    }

    [Fact]
    public void Planner_SelectsWindowsWingetScoopAndSkipsSystemChocoInUserMode()
    {
        var catalog = CatalogLoader.Load().Document;
        var winFacts = CreateFacts("windows", "windows", ["windows"], ["pwsh", "winget", "scoop", "choco"], userMode: true);
        var wingetPresent = new[]
        {
            new SoftwareItemStatus("winget", "tool", "base", "installed", Present: true, Version: "1.9.0"),
        };

        var ripgrepPlan = SoftwarePlanner.PlanInstall(["ripgrep"], wingetPresent, catalog, winFacts);
        var rgUnit = Assert.Single(ripgrepPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("winget", rgUnit.Via);
        Assert.Equal("user", rgUnit.Scope);
        Assert.Contains("BurntSushi.ripgrep.MSVC", rgUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var ripgrepFallbackPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], catalog, winFacts);
        var rgFallbackUnit = Assert.Single(ripgrepFallbackPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("scoop", rgFallbackUnit.Via);
        Assert.Equal(["scoop"], rgFallbackUnit.Deps);

        var chocoPlan = SoftwarePlanner.PlanInstall(["choco"], [], catalog, winFacts);
        Assert.Empty(chocoPlan.Units);
        Assert.Contains(chocoPlan.Skipped, s => s.Id == "choco" && s.Reason.Contains("elevated", StringComparison.OrdinalIgnoreCase));

        var scoopPlan = SoftwarePlanner.PlanInstall(["duf"], [], catalog, winFacts);
        var dufUnit = Assert.Single(scoopPlan.Units, u => u.Id == "duf");
        Assert.Equal("scoop", dufUnit.Via);
        Assert.Equal(["scoop"], dufUnit.Deps);
    }

    [Fact]
    public void Planner_SelectsLinuxUserScopeRoutesAndMacOsBrewWhenHomebrewIsPresent()
    {
        var catalog = CatalogLoader.Load().Document;
        var linuxFacts = CreateFacts("linux", "ubuntu", ["ubuntu", "debian"], ["bash", "zsh"], userMode: true);
        var linuxPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], catalog, linuxFacts);
        var linuxRg = Assert.Single(linuxPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("github-release", linuxRg.Via);
        Assert.Equal("user", linuxRg.Scope);

        var macFacts = CreateFacts("macos", "macos", ["macos", "darwin"], ["zsh", "bash"], userMode: true);
        var presentStatuses = new[]
        {
            new SoftwareItemStatus("homebrew", "tool", "base", "installed", Present: true, Version: "4.4.0"),
        };
        var macPlan = SoftwarePlanner.PlanInstall(["ripgrep"], presentStatuses, catalog, macFacts);
        var macRg = Assert.Single(macPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("brew", macRg.Via);
        Assert.Empty(macRg.Deps);
    }

    [Fact]
    public void Planner_RevertsConfigInReverseOrderOnlyForRecordedChangedSteps()
    {
        var catalog = CatalogLoader.LoadFromTexts(("cfg.toml", """
            [actions.line]
            check = "native:fs:line --check {file} --match {match} --line {line} --after {after}"
            apply = "native:fs:line {file} --match {match} --line {line} --after {after}"
            revert = "native:fs:restore {file} --key {match}"

            [configs.sample]
            steps = [
              { use = "line", file = "~/sample.rc", match = "^A=", line = "A=1", after = "" },
              { use = "line", file = "~/sample.rc", match = "^B=", line = "B=2", after = "" },
            ]
            """)).Document;

        var facts = CreateFacts("linux", "ubuntu", ["ubuntu"], ["bash"], userMode: true);
        var steps = SoftwarePlanner.ExpandConfigSteps("sample", catalog.Configs["sample"], catalog, facts);
        Assert.Equal(2, steps.Count);

        var state = new SoftwareState();
        state.Configs["sample"] = new ConfigRecord(Applied: true, Changed: [steps[0].StepKey!, steps[1].StepKey!]);

        var revertPlan = SoftwarePlanner.PlanRevert(["sample"], state, catalog, facts);
        var unit = Assert.Single(revertPlan.Units);
        Assert.Equal("revert", unit.Action);
        Assert.Equal(2, unit.Steps.Count);
        Assert.Equal(steps[1].StepKey, unit.Steps[0].StepKey);
        Assert.Equal(steps[0].StepKey, unit.Steps[1].StepKey);
    }

    private SoftwareFacts CreateFacts(string os, string distroId, IReadOnlyList<string> families, IReadOnlyList<string> shells, bool userMode)
        => new(
            os,
            distroId,
            distroId,
            families,
            "x86_64",
            PrivilegeKind.None,
            Gpu: false,
            Container: false,
            Wsl: false,
            Shells: shells,
            Hostname: "test-host",
            User: "tester",
            HomeDir: _root,
            UserMode: userMode,
            StateDir: Path.Combine(_root, "state"),
            ConfigDir: Path.Combine(_root, "config"));
}
