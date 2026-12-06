using System.Collections.Concurrent;
using Dsh.Software;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;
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
        var catalog = CatalogLoader.LoadFromTexts(("cfg.yaml", """
            actions:
              line:
                check: "native:fs:line --check {file} --match {match} --line {line} --after {after}"
                apply: "native:fs:line {file} --match {match} --line {line} --after {after}"
                revert: "native:fs:restore {file} --key {match}"

            configs:
              sample:
                steps:
                  - { use: "line", file: "~/sample.rc", match: "^A=", line: "A=1", after: "" }
                  - { use: "line", file: "~/sample.rc", match: "^B=", line: "B=2", after: "" }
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

    [Fact]
    public async Task ProbeSnapshot_SkipsInstalledQueriesForMissingToolsAndDeduplicatesPresentWingetTools()
    {
        var catalog = CatalogLoader.Load().Document;
        var winFacts = CreateFacts("windows", "windows", ["windows"], ["pwsh", "winget"], userMode: true);
        var fs = new SoftwareFs(Path.Combine(_root, "backups"), _root);

        // 1. Multiple uninstalled winget tools must trigger 0 winget list calls even when winget itself is present.
        var missingRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "winget --version" => new CommandOutput(0, "v1.9.0", ""),
            _ => new CommandOutput(127, "", "not found"),
        });
        var missingStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new SoftwareState(), winFacts, _root, missingRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(missingRunner.Commands, c => c.StartsWith("winget list", StringComparison.Ordinal));
        Assert.DoesNotContain(missingRunner.Commands, c => c.StartsWith("scoop list", StringComparison.Ordinal));
        Assert.DoesNotContain(missingRunner.Commands, c => c.StartsWith("choco list", StringComparison.Ordinal));
        Assert.Contains(missingStatuses, s => s.Id == "winget" && s.Present);

        // 2. Multiple installed winget tools must run deduplicated winget list exactly once.
        const string wingetListStdout = """
            Name      Id                        Version Source
            --------------------------------------------------
            Git       Git.Git                   2.45.2  winget
            bat       sharkdp.bat               0.24.0  winget
            ripgrep   BurntSushi.ripgrep.MSVC   14.1.0  winget
            """;
        var presentRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "winget --version" => new CommandOutput(0, "v1.9.0", ""),
            "git --version" => new CommandOutput(0, "git version 2.45.2.windows.1", ""),
            "bat --version" => new CommandOutput(0, "bat 0.24.0", ""),
            "rg --version" => new CommandOutput(0, "ripgrep 14.1.0", ""),
            "winget list --accept-source-agreements --disable-interactivity" => new CommandOutput(0, wingetListStdout, ""),
            _ => new CommandOutput(127, "", "not found"),
        });
        var presentStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new SoftwareState(), winFacts, _root, presentRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        var wingetListCmd = Assert.Single(presentRunner.Commands, c => c.StartsWith("winget list", StringComparison.Ordinal));
        Assert.Equal("winget list --accept-source-agreements --disable-interactivity", wingetListCmd);
        Assert.DoesNotContain(presentRunner.Commands, c => c.StartsWith("scoop list", StringComparison.Ordinal));

        var gitStatus = Assert.Single(presentStatuses, s => s.Id == "git");
        Assert.True(gitStatus.Present);
        Assert.Equal("2.45.2", gitStatus.MethodVersion);
        Assert.Equal("adoptable", gitStatus.Ownership);
        Assert.Equal("winget", gitStatus.Via);

        var rgStatus = Assert.Single(presentStatuses, s => s.Id == "ripgrep");
        Assert.True(rgStatus.Present);
        Assert.Equal("14.1.0", rgStatus.MethodVersion);

        // 3. Package manager query timeout must degrade cleanly and preserve detect.Version.
        var timeoutRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "winget --version" => new CommandOutput(0, "v1.9.0", ""),
            "git --version" => new CommandOutput(0, "git version 2.45.2", ""),
            "winget list --accept-source-agreements --disable-interactivity" => new CommandOutput(-1, wingetListStdout, "", TimedOut: true),
            _ => new CommandOutput(127, "", "not found"),
        });
        var timeoutStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new SoftwareState(), winFacts, _root, timeoutRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        var degradedGit = Assert.Single(timeoutStatuses, s => s.Id == "git");
        Assert.True(degradedGit.Present);
        Assert.Equal("2.45.2", degradedGit.Version);
        Assert.Null(degradedGit.MethodVersion);

        // 4. Scoop deduplication and choco regex matching behave identically.
        const string scoopListStdout = """
            Installed apps:

            Name      Version Source Updated
            ----      ------- ------ -------
              git-lfs 3.5.1   main   2024-06-01
              git     2.45.2  main   2024-06-01
              ripgrep 14.1.0  main   2024-06-01
            """;
        var scoopRunner = new RecordingProbeRunner(cmd => cmd switch
        {
            "scoop --version" => new CommandOutput(0, "2.0.0", ""),
            "git --version" => new CommandOutput(0, "git version 2.45.2", ""),
            "rg --version" => new CommandOutput(0, "ripgrep 14.1.0", ""),
            "scoop list" => new CommandOutput(0, scoopListStdout, ""),
            _ => new CommandOutput(127, "", "not found"),
        });
        var scoopStatuses = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new SoftwareState(), winFacts, _root, scoopRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        Assert.Single(scoopRunner.Commands, c => c == "scoop list");
        var scoopGit = Assert.Single(scoopStatuses, s => s.Id == "git");
        Assert.Equal("2.45.2", scoopGit.MethodVersion);

        var chocoQuery = CatalogTemplate.ExpandQuery(
            catalog.Methods["choco"].Installed!,
            new TemplateVariables(winFacts, _root, false, "git", "git", new Dictionary<string, CatalogValue>
            {
                ["package"] = new CatalogStringValue("git"),
            }));
        Assert.Equal("choco list --limit-output", chocoQuery.Cmd);
        Assert.Equal("2.45.2", SoftwareStatusProbe.ExtractVersion("git-lfs|3.5.1\nGit|2.45.2\n", chocoQuery.Regex));
    }

    [Fact]
    public async Task PlannerAndProbe_HandleDotNetSdkNuGetAndDotNetGlobalTools()
    {
        var catalog = CatalogLoader.Load().Document;
        var winFacts = CreateFacts("windows", "windows", ["windows"], ["pwsh", "winget"], userMode: true);
        var wingetPresent = new[]
        {
            new SoftwareItemStatus("winget", "tool", "base", "installed", Present: true, Version: "1.9.0"),
        };

        var winPlan = SoftwarePlanner.PlanInstall(["dotnet-sdk", "nuget", "csharpier"], wingetPresent, catalog, winFacts);
        var winDotnet = Assert.Single(winPlan.Units, u => u.Id == "dotnet-sdk");
        Assert.Equal("winget", winDotnet.Via);
        Assert.Contains("Microsoft.DotNet.SDK.10", winDotnet.Steps[0].Cmd, StringComparison.Ordinal);

        var winNuget = Assert.Single(winPlan.Units, u => u.Id == "nuget");
        Assert.Equal("winget", winNuget.Via);
        Assert.Contains("Microsoft.NuGet", winNuget.Steps[0].Cmd, StringComparison.Ordinal);

        var winCsharpier = Assert.Single(winPlan.Units, u => u.Id == "csharpier");
        Assert.Equal("dotnet-tool", winCsharpier.Via);
        Assert.Equal(["dotnet-sdk"], winCsharpier.Deps);
        Assert.Contains("dotnet tool install -g csharpier", winCsharpier.Steps[0].Cmd, StringComparison.Ordinal);

        // When dotnet-sdk and global tools are missing, dotnet tool list -g must not run.
        var fs = new SoftwareFs(Path.Combine(_root, "backups"), _root);
        var emptyRunner = new RecordingProbeRunner(_ => new CommandOutput(127, "", "not found"));
        _ = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new SoftwareState(), winFacts, _root, emptyRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(emptyRunner.Commands, c => c == "dotnet tool list -g");

        // When multiple dotnet-tool packages are present, dotnet tool list -g runs once and parses all versions.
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
            catalog, new SoftwareState(), winFacts, _root, dotnetRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);

        Assert.Single(dotnetRunner.Commands, c => c == "dotnet tool list -g");
        Assert.Equal("0.30.6", Assert.Single(dotnetStatuses, s => s.Id == "csharpier").MethodVersion);
        Assert.Equal("1.5.0", Assert.Single(dotnetStatuses, s => s.Id == "dotnet-script").MethodVersion);
    }

    [Fact]
    public async Task PlannerAndProbe_SupportEverythingOnWindowsOnlyAndFdAcrossPlatforms()
    {
        var catalog = CatalogLoader.Load().Document;
        var winFacts = CreateFacts("windows", "windows", ["windows"], ["pwsh", "winget"], userMode: true);
        var wingetPresent = new[]
        {
            new SoftwareItemStatus("winget", "tool", "base", "installed", Present: true, Version: "1.9.0"),
        };

        var winEverything = SoftwarePlanner.PlanInstall(["everything"], wingetPresent, catalog, winFacts);
        var winEverythingUnit = Assert.Single(winEverything.Units, u => u.Id == "everything");
        Assert.Equal("winget", winEverythingUnit.Via);
        Assert.Contains("voidtools.Everything", winEverythingUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var linuxFacts = CreateFacts("linux", "ubuntu", ["ubuntu", "debian"], ["bash"], userMode: true);
        var linuxEverything = SoftwarePlanner.PlanInstall(["everything"], [], catalog, linuxFacts);
        Assert.Empty(linuxEverything.Units);
        Assert.Contains(linuxEverything.Skipped, s => s.Id == "everything");

        // Non-Windows platforms must not run the Everything PowerShell probe.
        var fs = new SoftwareFs(Path.Combine(_root, "backups"), _root);
        var linuxRunner = new RecordingProbeRunner(_ => new CommandOutput(127, "", "not found"));
        _ = await SoftwareStatusProbe.ProbeSnapshotAsync(
            catalog, new SoftwareState(), linuxFacts, _root, linuxRunner, fs,
            LatestFetchMode.CacheOnly, stateStore: null, concurrency: 4, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(linuxRunner.Commands, c => c.Contains("Everything.exe", StringComparison.OrdinalIgnoreCase));

        // fd supports both fd and fdfind binaries and selects native install routes on Windows and Debian.
        Assert.Equal(["fd", "fdfind"], catalog.EffectiveBins("fd", catalog.Tools["fd"]));
        Assert.Equal("9.0.0", SoftwareStatusProbe.ExtractVersion("fdfind 9.0.0", catalog.Tools["fd"].Detect?.Version));
        Assert.Equal("10.2.0", SoftwareStatusProbe.ExtractVersion("fd 10.2.0", catalog.Tools["fd"].Detect?.Version));

        var winFd = SoftwarePlanner.PlanInstall(["fd"], wingetPresent, catalog, winFacts);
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

        var macFacts = CreateFacts("macos", "macos", ["macos", "darwin"], ["zsh", "bash"], userMode: true);
        var homebrewPresent = new[]
        {
            new SoftwareItemStatus("homebrew", "tool", "base", "installed", Present: true, Version: "4.4.0"),
        };
        var macBrewPlan = SoftwarePlanner.PlanInstall(["officecli"], homebrewPresent, catalog, macFacts);
        var macBrewUnit = Assert.Single(macBrewPlan.Units, u => u.Id == "officecli");
        Assert.Equal("brew", macBrewUnit.Via);
        Assert.Equal("user", macBrewUnit.Scope);
        Assert.Contains("brew install officecli", macBrewUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var curlPresent = new[]
        {
            new SoftwareItemStatus("curl", "tool", "base", "installed", Present: true, Version: "8.7.1"),
        };
        var macScriptPlan = SoftwarePlanner.PlanInstall(["officecli"], curlPresent, catalog, macFacts);
        var macScriptUnit = Assert.Single(macScriptPlan.Units, u => u.Id == "officecli");
        Assert.Equal("script", macScriptUnit.Via);
        Assert.Contains("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.sh", macScriptUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var winFacts = CreateFacts("windows", "windows", ["windows"], ["pwsh"], userMode: true);
        var winPlan = SoftwarePlanner.PlanInstall(["officecli"], [], catalog, winFacts);
        var winUnit = Assert.Single(winPlan.Units, u => u.Id == "officecli");
        Assert.Equal("ps-script", winUnit.Via);
        Assert.Equal("user", winUnit.Scope);
        Assert.Contains("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.ps1", winUnit.Steps[0].Cmd, StringComparison.Ordinal);
        Assert.Contains("| iex", winUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var linuxFacts = CreateFacts("linux", "ubuntu", ["ubuntu", "debian"], ["bash"], userMode: true);
        var linuxScriptPlan = SoftwarePlanner.PlanInstall(["officecli"], curlPresent, catalog, linuxFacts);
        var linuxScriptUnit = Assert.Single(linuxScriptPlan.Units, u => u.Id == "officecli");
        Assert.Equal("script", linuxScriptUnit.Via);
        Assert.Equal("user", linuxScriptUnit.Scope);
        Assert.Contains("https://raw.githubusercontent.com/iOfficeAI/OfficeCLI/main/install.sh", linuxScriptUnit.Steps[0].Cmd, StringComparison.Ordinal);
        Assert.Contains("bash -s --", linuxScriptUnit.Steps[0].Cmd, StringComparison.Ordinal);

        var nodePresent = new[]
        {
            new SoftwareItemStatus("nodejs", "tool", "toolchains", "installed", Present: true, Version: "22.14.0"),
        };
        var linuxNpmPlan = SoftwarePlanner.PlanInstall(["officecli"], nodePresent, catalog, linuxFacts);
        var linuxNpmUnit = Assert.Single(linuxNpmPlan.Units, u => u.Id == "officecli");
        Assert.Equal("npm", linuxNpmUnit.Via);
        Assert.Equal("user", linuxNpmUnit.Scope);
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

        public Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
            => Task.FromResult(0);

        public Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken)
            => Task.FromResult(new HttpQueryResult(404, ""));

        public Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken)
            => throw new NotSupportedException();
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
