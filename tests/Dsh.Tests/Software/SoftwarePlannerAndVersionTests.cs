using System.Collections.Concurrent;
using Dsh.Agent;
using Dsh.Software;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;

namespace Dsh.Tests;

/** Verifies version comparators, cross-platform user-mode planning, and probe deduplication. */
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
    public void Planner_SelectsWindowsWingetScoopOrRelease()
    {
        var mergedCatalog = CatalogLoader.Load().Document;

        var winWingetFacts = CreateFacts("windows", ["pwsh", "winget", "scoop"]);
        var ripgrepPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], mergedCatalog, winWingetFacts);
        var rgUnit = Assert.Single(ripgrepPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("winget", rgUnit.Via);
        Assert.Equal("user", rgUnit.Scope);
        Assert.Contains("BurntSushi.ripgrep.MSVC", rgUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var winScoopFacts = CreateFacts("windows", ["pwsh", "scoop"]);
        var ripgrepScoopPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], mergedCatalog, winScoopFacts);
        var rgScoopUnit = Assert.Single(ripgrepScoopPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("scoop", rgScoopUnit.Via);

        var winReleaseFacts = CreateFacts("windows", ["pwsh"]);
        var rgFallbackPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], mergedCatalog, winReleaseFacts);
        var rgFallbackUnit = Assert.Single(rgFallbackPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("github-release", rgFallbackUnit.Via);
    }

    [Fact]
    public void Planner_SelectsLinuxUserScopeRoutesMacOsBrewAndValidatesApprovedRoutes()
    {
        var catalog = CatalogLoader.Load().Document;
        var linuxFacts = CreateFacts("linux", ["bash", "zsh"]);
        var linuxPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], catalog, linuxFacts);
        var linuxRg = Assert.Single(linuxPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("github-release", linuxRg.Via);
        Assert.Equal("user", linuxRg.Scope);

        SoftwarePlanner.ValidateApprovedPlan(linuxPlan, catalog, linuxFacts);
        var driftedPlan = linuxPlan with { Units = [linuxRg with { RouteId = "wrong-route-id" }] };
        Assert.Throws<InvalidOperationException>(() => SoftwarePlanner.ValidateApprovedPlan(driftedPlan, catalog, linuxFacts));

        var macFacts = CreateFacts("macos", ["zsh", "bash", "brew"]);
        var macPlan = SoftwarePlanner.PlanInstall(["ripgrep"], [], catalog, macFacts);
        var macRg = Assert.Single(macPlan.Units, u => u.Id == "ripgrep");
        Assert.Equal("brew", macRg.Via);
        Assert.Empty(macRg.Deps);
    }

    [Fact]
    public void ValidateApprovedPlan_AcceptsAlreadyInstalledDependencyWithoutInstallRoute()
    {
        var catalog = CatalogLoader.LoadFromTexts(("dep-manual.yaml", """
            tools:
              manual-dep:
                desc: "Externally installed dependency"
                manual: "Install manually"
              my-app:
                desc: "Depends on manual-dep"
                depends: ["manual-dep"]
                install:
                  - { run: "echo install my-app" }
            """)).Document;
        var facts = CreateFacts("linux", ["bash"]);
        SoftwareItemStatus[] statuses =
        [
            new("manual-dep", "tool", "custom", "installed", Present: true, Version: "1.0.0"),
            new("my-app", "tool", "custom", "missing", Present: false),
        ];

        var plan = SoftwarePlanner.PlanInstall(["my-app"], statuses, catalog, facts);
        Assert.Single(plan.Units, u => u.Id == "my-app");

        SoftwarePlanner.ValidateApprovedPlan(plan, catalog, facts, new HashSet<string>(["manual-dep"], StringComparer.Ordinal));
        Assert.Throws<InvalidOperationException>(() => SoftwarePlanner.ValidateApprovedPlan(plan, catalog, facts));
    }

    [Fact]
    public async Task ProbeSnapshot_SkipsInstalledQueriesForMissingToolsAndDeduplicatesPresentWingetAndScoop()
    {
        var catalog = CatalogLoader.Load().Document;
        var winWingetFacts = CreateFacts("windows", ["pwsh", "winget"]);

        // 1. Missing tools trigger 0 winget list calls even when winget is available.
        var missingRunner = new RecordingProbeRunner(_ => new CommandOutput(127, "", "not found"));
        _ = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), winWingetFacts, _root, missingRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(missingRunner.Commands, c => c.StartsWith("winget list", StringComparison.Ordinal));
        Assert.DoesNotContain(missingRunner.Commands, c => c.StartsWith("scoop list", StringComparison.Ordinal));

        // 2. Multiple installed winget tools run deduplicated winget list once.
        const string wingetListStdout = """
            Name      Id                        Version Source
            --------------------------------------------------
            bat       sharkdp.bat               0.24.0  winget
            ripgrep   BurntSushi.ripgrep.MSVC   14.1.0  winget
            """;
        var presentRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "bat --version" => new CommandOutput(0, "bat 0.24.0", ""),
            "rg --version" => new CommandOutput(0, "ripgrep 14.1.0", ""),
            "winget list --accept-source-agreements --disable-interactivity" => new CommandOutput(0, wingetListStdout, ""),
            _ => new CommandOutput(127, "", "not found"),
        });
        var presentStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), winWingetFacts, _root, presentRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        var wingetListCmd = Assert.Single(presentRunner.Commands, c => c.StartsWith("winget list", StringComparison.Ordinal));
        Assert.Equal("winget list --accept-source-agreements --disable-interactivity", wingetListCmd);

        var batStatus = Assert.Single(presentStatuses, s => s.Id == "bat");
        Assert.True(batStatus.Present);
        Assert.Equal("0.24.0", batStatus.MethodVersion);
        Assert.Equal("adoptable", batStatus.Ownership);
        Assert.Equal("winget", batStatus.Via);

        var rgStatus = Assert.Single(presentStatuses, s => s.Id == "ripgrep");
        Assert.True(rgStatus.Present);
        Assert.Equal("14.1.0", rgStatus.MethodVersion);

        // 3. Package manager query timeout degrades cleanly and preserves detect.Version.
        var timeoutRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "bat --version" => new CommandOutput(0, "bat 0.24.0", ""),
            "winget list --accept-source-agreements --disable-interactivity" => new CommandOutput(-1, wingetListStdout, "", TimedOut: true),
            _ => new CommandOutput(127, "", "not found"),
        });
        var timeoutStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), winWingetFacts, _root, timeoutRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        var degradedBat = Assert.Single(timeoutStatuses, s => s.Id == "bat");
        Assert.True(degradedBat.Present);
        Assert.Equal("0.24.0", degradedBat.Version);
        Assert.Null(degradedBat.MethodVersion);

        // 4. Scoop deduplication runs scoop list once across multiple installed tools.
        var winScoopFacts = CreateFacts("windows", ["pwsh", "scoop"]);
        const string scoopListStdout = """
            Installed apps:

            Name      Version Source Updated
            ----      ------- ------ -------
              bat     0.24.0  main   2024-06-01
              ripgrep 14.1.0  main   2024-06-01
            """;
        var scoopRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "bat --version" => new CommandOutput(0, "bat 0.24.0", ""),
            "rg --version" => new CommandOutput(0, "ripgrep 14.1.0", ""),
            "scoop list" => new CommandOutput(0, scoopListStdout, ""),
            _ => new CommandOutput(127, "", "not found"),
        });
        var scoopStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), winScoopFacts, _root, scoopRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        Assert.Single(scoopRunner.Commands, c => c == "scoop list");
        Assert.Equal("14.1.0", Assert.Single(scoopStatuses, s => s.Id == "ripgrep").MethodVersion);
    }

    [Fact]
    public async Task PlannerAndProbe_HandleDotNetSdkLtsAndDotNetGlobalTools()
    {
        var catalog = CatalogLoader.Load().Document;
        var winFacts = CreateFacts("windows", ["pwsh"]);

        var winPlan = SoftwarePlanner.PlanInstall(["dotnet-sdk", "csharpier"], [], catalog, winFacts);
        var winDotnet = Assert.Single(winPlan.Units, u => u.Id == "dotnet-sdk");
        Assert.Equal("run", winDotnet.Via);
        Assert.Contains("dotnet-install.ps1", winDotnet.Steps[0].Cmd, StringComparison.Ordinal);
        Assert.Contains("-Channel LTS", winDotnet.Steps[0].Cmd, StringComparison.Ordinal);

        var winCsharpier = Assert.Single(winPlan.Units, u => u.Id == "csharpier");
        Assert.Equal("dotnet-tool", winCsharpier.Via);
        Assert.Equal(["dotnet-sdk"], winCsharpier.Deps);
        Assert.Contains("dotnet tool install -g csharpier", winCsharpier.Steps[0].Cmd, StringComparison.Ordinal);

        var emptyRunner = new RecordingProbeRunner(_ => new CommandOutput(127, "", "not found"));
        _ = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), winFacts, _root, emptyRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(emptyRunner.Commands, c => c == "dotnet tool list -g");

        const string dotnetToolListOutput = """
            Package Id           Version      Commands
            -----------------------------------------------
            csharpier            0.30.6       dotnet-csharpier
            dotnet-script        1.5.0        dotnet-script
            """;
        var dotnetRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "dotnet --version" => new CommandOutput(0, "10.0.100", ""),
            "csharpier --version" => new CommandOutput(0, "0.30.6", ""),
            "dotnet-script --version" => new CommandOutput(0, "1.5.0", ""),
            "dotnet tool list -g" => new CommandOutput(0, dotnetToolListOutput, ""),
            _ => new CommandOutput(127, "", "not found"),
        });
        var dotnetStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), winFacts, _root, dotnetRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        Assert.Single(dotnetRunner.Commands, c => c == "dotnet tool list -g");
        Assert.Equal("0.30.6", Assert.Single(dotnetStatuses, s => s.Id == "csharpier").MethodVersion);
        Assert.Equal("1.5.0", Assert.Single(dotnetStatuses, s => s.Id == "dotnet-script").MethodVersion);
    }

    [Fact]
    public async Task PlannerAndProbe_SupportEverythingOnWindowsOnlyAndFdAcrossPlatforms()
    {
        var catalog = CatalogLoader.Load().Document;
        var winFacts = CreateFacts("windows", ["pwsh", "winget"]);

        var winEverything = SoftwarePlanner.PlanInstall(["everything"], [], catalog, winFacts);
        var winEverythingUnit = Assert.Single(winEverything.Units, u => u.Id == "everything");
        Assert.Equal("winget", winEverythingUnit.Via);
        Assert.Contains("voidtools.Everything", winEverythingUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var linuxFacts = CreateFacts("linux", ["bash"]);
        var linuxEverything = SoftwarePlanner.PlanInstall(["everything"], [], catalog, linuxFacts);
        Assert.Empty(linuxEverything.Units);
        Assert.Contains(linuxEverything.Skipped, s => s.Id == "everything");

        var linuxRunner = new RecordingProbeRunner(_ => new CommandOutput(127, "", "not found"));
        _ = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new(), linuxFacts, _root, linuxRunner,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(linuxRunner.Commands, c => c.Contains("Everything.exe", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(["fd", "fdfind"], catalog.EffectiveBins("fd", catalog.Tools["fd"]));
        Assert.Equal("9.0.0", SoftwareStatusProbe.ExtractVersion("fdfind 9.0.0", catalog.Tools["fd"].Detect?.Version));
        Assert.Equal("10.2.0", SoftwareStatusProbe.ExtractVersion("fd 10.2.0", catalog.Tools["fd"].Detect?.Version));

        var winFd = SoftwarePlanner.PlanInstall(["fd"], [], catalog, winFacts);
        Assert.Contains("sharkdp.fd", Assert.Single(winFd.Units, u => u.Id == "fd").Steps[0].Cmd, StringComparison.Ordinal);

        var linuxFd = SoftwarePlanner.PlanInstall(["fd"], [], catalog, linuxFacts);
        var linuxFdUnit = Assert.Single(linuxFd.Units, u => u.Id == "fd");
        Assert.Equal("github-release", linuxFdUnit.Via);
    }

    [Fact]
    public void Planner_SelectsCrossPlatformRoutesForOfficeCli()
    {
        var catalog = CatalogLoader.Load().Document;
        Assert.Equal("1.0.163", SoftwareStatusProbe.ExtractVersion("officecli 1.0.163", catalog.Tools["officecli"].Detect?.Version));

        var macBrewFacts = CreateFacts("macos", ["zsh", "bash", "brew"]);
        var macBrewPlan = SoftwarePlanner.PlanInstall(["officecli"], [], catalog, macBrewFacts);
        var macBrewUnit = Assert.Single(macBrewPlan.Units, u => u.Id == "officecli");
        Assert.Equal("brew", macBrewUnit.Via);
        Assert.Contains("brew install officecli", macBrewUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var macScriptFacts = CreateFacts("macos", ["zsh", "bash", "curl"]);
        var macScriptPlan = SoftwarePlanner.PlanInstall(["officecli"], [], catalog, macScriptFacts);
        var macScriptUnit = Assert.Single(macScriptPlan.Units, u => u.Id == "officecli");
        Assert.Equal("script", macScriptUnit.Via);
        Assert.Contains("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.sh", macScriptUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var winFacts = CreateFacts("windows", ["pwsh"]);
        var winPlan = SoftwarePlanner.PlanInstall(["officecli"], [], catalog, winFacts);
        var winUnit = Assert.Single(winPlan.Units, u => u.Id == "officecli");
        Assert.Equal("ps-script", winUnit.Via);
        Assert.Contains("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.ps1", winUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var linuxFacts = CreateFacts("linux", ["bash"]);
        var nodePresent = new[]
        {
            new SoftwareItemStatus("nodejs", "tool", "toolchains", "installed", Present: true, Version: "22.14.0"),
        };
        var linuxNpmPlan = SoftwarePlanner.PlanInstall(["officecli"], nodePresent, catalog, linuxFacts);
        var linuxNpmUnit = Assert.Single(linuxNpmPlan.Units, u => u.Id == "officecli");
        Assert.Equal("npm", linuxNpmUnit.Via);
        Assert.Contains("npm install -g", linuxNpmUnit.Steps[0].Cmd, StringComparison.Ordinal);
        Assert.Contains("@officecli/officecli", linuxNpmUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var linuxFallbackPlan = SoftwarePlanner.PlanInstall(["officecli"], [], catalog, linuxFacts);
        var linuxFallbackUnit = Assert.Single(linuxFallbackPlan.Units, u => u.Id == "officecli");
        Assert.Equal("github-release", linuxFallbackUnit.Via);
        Assert.Equal("iOfficeAI/OfficeCLI", linuxFallbackUnit.Steps[0].NativeApply?.Params["repo"]);
        Assert.Equal("officecli-linux-x64", linuxFallbackUnit.Steps[0].NativeApply?.Params["asset"]);
    }

    private sealed class RecordingProbeRunner(Func<string, CommandOutput> respond) : ISoftwareCommandRunner
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public int RecommendedConcurrency(int requestedJobs) => requestedJobs;

        public Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Commands.Enqueue(command);
            return Task.FromResult(respond(command));
        }

        public Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken, ToolRunContext? runContext = null)
            => Task.FromResult(0);

        public Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken)
            => Task.FromResult(new HttpQueryResult(404, ""));

        public Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private SoftwareFacts CreateFacts(string os, IReadOnlyList<string> commands)
        => new(
            os,
            "x86_64",
            "tester",
            _root,
            Path.Combine(_root, "state"),
            Path.Combine(_root, "config"),
            commands);
}
