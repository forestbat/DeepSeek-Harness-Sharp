using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Dsh.Boot;
using Dsh.Fleet;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class WslFleetTests : IDisposable
{
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);
    private readonly string _root = TempTree.CreateDirectory("wsl-fleet");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public void MachineStore_RoundTripsWslMachines_AndOmitsSshFields()
    {
        var store = new MachineStore(new HarnessHome(_root));
        File.WriteAllText(store.FilePath, "# header comment\nplugins: {}\n");
        var defaultDistro = MachineSpec.Wsl("wsl-default");
        var namedDistro = MachineSpec.Wsl("ubuntu", "Ubuntu-24.04", "dev", "~/work", "~/.dsh-wsl");

        store.Save(new FleetConfig([defaultDistro, namedDistro], new DeploySettings()));

        var yaml = File.ReadAllText(store.FilePath);
        Assert.Contains("# header comment", yaml, StringComparison.Ordinal);
        Assert.Contains("kind: wsl", yaml, StringComparison.Ordinal);
        Assert.Contains("wslDistro: Ubuntu-24.04", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("auth:", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("keyPath:", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("host:", yaml, StringComparison.Ordinal);

        var reloaded = store.Load();
        Assert.Equal([defaultDistro, namedDistro], reloaded.Machines);
        Assert.Equal("wsl:default", reloaded.Machines[0].Target);
        Assert.Equal("dev@wsl:Ubuntu-24.04", reloaded.Machines[1].Target);
    }

    [Theory]
    [InlineData("Ubuntu\n24", null, null)]
    [InlineData(null, "bad user", null)]
    [InlineData("Ubuntu-24.04", "dev", @"C:\repos\app")]
    [InlineData("Ubuntu-24.04", "dev", @"\\wsl$\Ubuntu-24.04\home\dev")]
    public void Validation_RejectsInvalidWslDistroUserRemotePath_AndOutboundTunnel(string? distro, string? user, string? remotePath)
    {
        var store = new MachineStore(new HarnessHome(_root));
        Assert.Throws<InvalidOperationException>(() => store.Upsert(MachineSpec.Wsl("bad", distro, user, remotePath)));
        Assert.Throws<InvalidOperationException>(() => store.Upsert(MachineSpec.Wsl("tunnel", "Ubuntu-24.04") with
        {
            OutboundTunnel = new OutboundTunnelSpec("proxyCommand", "http://127.0.0.1:3128"),
        }));
    }

    [Fact]
    public void CommandLine_IncludesDistroUserCdAndWindowsQuotedCommand()
    {
        var defaultMachine = MachineSpec.Wsl("default-wsl");
        var namedMachine = MachineSpec.Wsl("ubuntu", "Ubuntu-24.04", "alice");

        Assert.Equal("wsl.exe --cd ~ --exec /bin/sh -c \"echo ok\"", new WslTransport(defaultMachine).CommandLine("echo ok"));
        Assert.Equal("wsl.exe -d Ubuntu-24.04 -u alice --cd ~ --exec /bin/sh -c \"echo 'hi'\"", new WslTransport(namedMachine).CommandLine("echo 'hi'"));
        Assert.Equal("\"C:\\Program Files\\WSL\\wsl.exe\" -d Ubuntu-24.04 -u alice --cd ~ --exec /bin/sh -c \"echo ok\"",
            new WslTransport(namedMachine, @"C:\Program Files\WSL\wsl.exe").CommandLine("echo ok"));
    }

    [Fact]
    public async Task WslTransport_ListsDistros_CapturesCommands_AndUploadsFiles()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("POSIX shell shim only");
            return;
        }

        var wslHome = Directory.CreateDirectory(Path.Combine(_root, "wsl-home")).FullName;
        var logFile = Path.Combine(_root, "invocations.log");
        var shim = CreateWslShim(_root, wslHome, logFile);

        var distros = await WslTransport.ListDistrosAsync(Ct, shim);
        Assert.Equal(["Ubuntu-24.04", "Debian"], distros);

        var machine = MachineSpec.Wsl("ubuntu", "Ubuntu-24.04", "dev");
        var transport = new WslTransport(machine, shim);

        var probe = await transport.CaptureAsync("printf '%s|%s' \"$WSL_UTF8\" \"$HOME\"", Ct);
        Assert.Equal((0, false, $"1|{wslHome}"), (probe.ExitCode, probe.TransportFailed, probe.StdOut));

        var failed = await transport.CaptureAsync("echo nope >&2; exit 7", Ct);
        Assert.Equal((7, false), (failed.ExitCode, failed.TransportFailed));
        await Assert.ThrowsAsync<IOException>(() => transport.RunAsync("echo boom >&2; exit 3", Ct));

        var localPayload = Path.Combine(_root, "payload.bin");
        byte[] expectedBytes = [0x00, 0x01, 0x42, 0x7F, 0xFF, (byte)'\n'];
        await File.WriteAllBytesAsync(localPayload, expectedBytes, Ct);
        await transport.UploadAsync(localPayload, "nested/data.bin", Ct);
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(Path.Combine(wslHome, "nested", "data.bin"), Ct));

        var log = await File.ReadAllTextAsync(logFile, Ct);
        Assert.Contains("-d Ubuntu-24.04 -u dev --cd ~ --exec /bin/sh -c", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WslTransport_Doctor_AndHostLink_SurfaceStdoutOnlyErrors_AndMissingExecutable()
    {
        var missingOptions = new FleetOptions { WslExecutablePath = Path.Combine(_root, "missing-wsl.exe") };
        var missingChecks = await FleetDoctor.CheckAsync(MachineSpec.Wsl("missing-exe", "Ubuntu-24.04"), missingOptions, Ct);
        var missingCheck = Assert.Single(missingChecks);
        Assert.Equal(("wsl", DoctorOutcome.Failed), (missingCheck.Name, missingCheck.Outcome));
        Assert.Contains("WSL is not installed", missingCheck.Detail, StringComparison.Ordinal);

        var errorShim = CreatePlatformShim(
            _root,
            "wsl-stdout-error",
            cmdBody: """
                @echo off
                if "%~1"=="--list" (
                  echo Ubuntu-24.04
                  exit /b 0
                )
                echo Wsl/Service/WSL_E_DISTRO_NOT_FOUND
                exit /b 1
                """,
            shBody: """
                #!/bin/sh
                if [ "${1:-}" = "--list" ] && [ "${2:-}" = "--quiet" ]; then
                  printf 'Ubuntu-24.04\n'
                  exit 0
                fi
                printf 'Wsl/Service/WSL_E_DISTRO_NOT_FOUND\n'
                exit 1
                """);

        var machine = MachineSpec.Wsl("missing-distro", "NonExistent");
        var transport = new WslTransport(machine, errorShim);
        var captured = await transport.CaptureAsync("true", Ct);
        Assert.Equal(1, captured.ExitCode);
        Assert.Contains("WSL_E_DISTRO_NOT_FOUND", captured.FailureDetail, StringComparison.Ordinal);

        var runError = await Assert.ThrowsAsync<IOException>(() => transport.RunAsync("true", Ct));
        Assert.Contains("WSL_E_DISTRO_NOT_FOUND", runError.Message, StringComparison.Ordinal);

        var doctorChecks = await FleetDoctor.CheckAsync(machine, new FleetOptions { WslExecutablePath = errorShim }, Ct);
        var doctorCheck = Assert.Single(doctorChecks);
        Assert.Equal(("wsl", DoctorOutcome.Failed), (doctorCheck.Name, doctorCheck.Outcome));
        Assert.Contains("WSL_E_DISTRO_NOT_FOUND", doctorCheck.Detail, StringComparison.Ordinal);

        var linkError = await Assert.ThrowsAsync<IOException>(() => HostLink.OpenRemoteAsync(
            machine,
            commandPath: "dsharp",
            new FleetOptions { WslExecutablePath = errorShim, ClientName = "test" },
            Ct));
        Assert.Contains("WSL_E_DISTRO_NOT_FOUND", linkError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WslTransport_NormalizeFailure_TreatsOnlyNegativeExitCodesAsTransportFailed_AndTranslatesUnsupportedCd()
    {
        var flag255 = Path.Combine(_root, "mode-255.flag");
        var flagLegacy = Path.Combine(_root, "mode-legacy.flag");
        var shim = CreatePlatformShim(
            _root,
            "wsl-exit-codes",
            cmdBody: $"""
                @echo off
                if exist "{flag255}" (
                  echo guest command exited 255>&2
                  exit /b 255
                )
                if exist "{flagLegacy}" (
                  echo Invalid command line option: --cd
                  exit /b 1
                )
                echo Wsl/Service/E_FAIL
                exit /b -1
                """,
            shBody: $"""
                #!/bin/sh
                if [ -f {RemoteShell.Quote(flag255)} ]; then
                  printf 'guest command exited 255\n' >&2
                  exit 255
                fi
                if [ -f {RemoteShell.Quote(flagLegacy)} ]; then
                  printf 'Invalid command line option: --cd\n'
                  exit 1
                fi
                printf 'Wsl/Service/E_FAIL\n'
                exit 255
                """);

        var machine = MachineSpec.Wsl("wsl-codes", "Ubuntu-24.04");
        var transport = new WslTransport(machine, shim);

        await File.WriteAllTextAsync(flag255, "1", Ct);
        var exit255 = await transport.CaptureAsync("exit 255", Ct);
        Assert.Equal(255, exit255.ExitCode);
        Assert.False(exit255.TransportFailed);
        File.Delete(flag255);

        await File.WriteAllTextAsync(flagLegacy, "1", Ct);
        var legacy = await transport.CaptureAsync("true", Ct);
        Assert.False(legacy.TransportFailed);
        Assert.Contains("wsl.exe --update", legacy.FailureDetail, StringComparison.Ordinal);
        File.Delete(flagLegacy);

        if (OperatingSystem.IsWindows())
        {
            var neg = await transport.CaptureAsync("true", Ct);
            Assert.True(neg.ExitCode < 0, $"Expected negative exit code, saw {neg.ExitCode}");
            Assert.True(neg.TransportFailed);
        }
    }

    [Fact]
    public async Task WslExecutable_ProbeAndDoctor_RejectsEmptyDistros_AndNonWindowsRequireGivesPlatformMessage()
    {
        if (!OperatingSystem.IsWindows())
        {
            var nonWin = Assert.Throws<InvalidOperationException>(() => WslExecutable.Require());
            Assert.Contains("Windows", nonWin.Message, StringComparison.Ordinal);
            var nonWinProbe = WslExecutable.Probe();
            Assert.False(nonWinProbe.Available);
            Assert.Contains("Windows", nonWinProbe.Reason, StringComparison.Ordinal);
        }

        var emptyShim = CreatePlatformShim(
            _root,
            "wsl-empty-distros",
            cmdBody: "@echo off\r\nexit /b 0\r\n",
            shBody: "#!/bin/sh\nexit 0\n");

        var probe = WslExecutable.Probe(emptyShim);
        Assert.False(probe.Available);
        Assert.Contains("no installed distributions", probe.Reason, StringComparison.Ordinal);
        Assert.False(WslExecutable.IsAvailable(emptyShim));

        var doctorChecks = await FleetDoctor.CheckAsync(MachineSpec.Wsl("wsl-no-distro"), new FleetOptions { WslExecutablePath = emptyShim }, Ct);
        var doctorCheck = Assert.Single(doctorChecks);
        Assert.Equal(("wsl", DoctorOutcome.Failed), (doctorCheck.Name, doctorCheck.Outcome));
        Assert.Contains("no installed distributions", doctorCheck.Detail, StringComparison.Ordinal);

        var stubFailShim = CreatePlatformShim(
            _root,
            "wsl-stub-fail",
            cmdBody: "@echo off\r\necho Windows Subsystem for Linux has no installed distributions.\r\nexit /b 1\r\n",
            shBody: "#!/bin/sh\nprintf 'Windows Subsystem for Linux has no installed distributions.\\n'\nexit 1\n");

        var stubProbe = WslExecutable.Probe(stubFailShim);
        Assert.False(stubProbe.Available);
        Assert.Contains("WSL is not ready", stubProbe.Reason, StringComparison.Ordinal);
        Assert.Contains("no installed distributions", stubProbe.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WslTransport_CommandTimeoutExceedsServerDownloadBudget_AndAutoModeFallsBack()
    {
        Assert.True(WslTransport.DefaultCommandTimeout > TimeSpan.FromSeconds(RemoteDsharpInstaller.ServerDownloadMaxSeconds));
        Assert.Contains($"--max-time {RemoteDsharpInstaller.ServerDownloadMaxSeconds}",
            RemoteDsharpInstaller.BuildServerDownloadScript(new DeploySettings(), "linux-x64", ""),
            StringComparison.Ordinal);

        var store = new MachineStore(new HarnessHome(_root));
        await File.WriteAllTextAsync(store.FilePath, "fleet:\n  machines:\n    - name: bad-wsl\n      kind: wsl\n      wslDistro: \"bad\\nname\"\n", Ct);
        Assert.Throws<InvalidOperationException>(() => store.Load());

        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("POSIX shell shim only");
            return;
        }

        var wslHome = Directory.CreateDirectory(Path.Combine(_root, "wsl-auto-home")).FullName;
        var harness = TempTree.CreateSocketDirectory("wsla");
        try
        {
            var shim = CreateWslShim(_root, wslHome);
            var machine = MachineSpec.Wsl("wsl-auto", "Ubuntu-24.04", harnessHome: harness);
            var transport = WslTransport.Create(machine, new FleetOptions { WslExecutablePath = shim });
            var rid = RuntimeInformation.RuntimeIdentifier;

            var deployed = await new RemoteDsharpInstaller(transport).EnsureAsync(
                new DeploySettings
                {
                    Via = DownloadVia.Auto,
                    ReleaseBaseUrl = "http://127.0.0.1:1/unreachable",
                },
                null,
                Ct,
                (_, targetRid, _) => CreateFakeDsharpArchiveAsync(_root, targetRid));
            Assert.False(deployed.AlreadyPresent);
            Assert.Equal(Path.Combine(wslHome, ".dsharp", rid, "dsharp"), deployed.CommandPath);
        }
        finally
        {
            TempTree.Delete(harness);
        }
    }

    [Fact]
    public async Task FleetCli_RejectsWslWithIncompatibleSshFlags()
    {
        var result = await FleetCliProcess.RunAsync(
            RealHostProcesses.Executable,
            _root,
            "machine",
            "add",
            "wsl-bad",
            "--wsl",
            "--distro",
            "Ubuntu-24.04",
            "--auth",
            "key");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("--wsl cannot be combined with --auth", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Installer_Doctor_AndProxyProbe_WorkOverWslTransport()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("POSIX shell shim only");
            return;
        }

        var wslHome = Directory.CreateDirectory(Path.Combine(_root, "wsl-home")).FullName;
        var harness = TempTree.CreateSocketDirectory("wslh");
        try
        {
            var shim = CreateWslShim(_root, wslHome);
            var machine = MachineSpec.Wsl("wsl-box", "Ubuntu-24.04", harnessHome: harness);
            var options = new FleetOptions { WslExecutablePath = shim };
            var transport = WslTransport.Create(machine, options);
            var rid = RuntimeInformation.RuntimeIdentifier;

            var deployed = await new RemoteDsharpInstaller(transport).EnsureAsync(
                new DeploySettings { Via = DownloadVia.Client },
                null,
                Ct,
                (_, targetRid, _) => CreateFakeDsharpArchiveAsync(_root, targetRid));
            Assert.False(deployed.AlreadyPresent);
            Assert.Equal(Path.Combine(wslHome, ".dsharp", rid, "dsharp"), deployed.CommandPath);

            var reused = await new RemoteDsharpInstaller(transport).EnsureAsync(
                new DeploySettings { Via = DownloadVia.Client },
                null,
                Ct);
            Assert.True(reused.AlreadyPresent);

            var checks = await FleetDoctor.CheckAsync(machine, options, Ct, transport);
            var byName = checks.ToDictionary(check => check.Name, check => check);
            Assert.Equal(DoctorOutcome.Ok, byName["wsl"].Outcome);
            Assert.Equal(DoctorOutcome.Ok, byName["platform"].Outcome);
            Assert.Equal(DoctorOutcome.Ok, byName["dsharp"].Outcome);

            var probe = await new FleetProxyProbe(options).ProbeSshAsync(machine, Guid.NewGuid(), Ct);
            Assert.Equal(ProxyProbeOutcome.Unsupported, probe.Outcome);
        }
        finally
        {
            TempTree.Delete(harness);
        }
    }

    [Fact]
    public async Task MachineConnection_DeploysAndConnectsEndToEndOverWslTransport()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("POSIX shell shim only");
            return;
        }

        var wslHome = Directory.CreateDirectory(Path.Combine(_root, "wsl-e2e-home")).FullName;
        var harness = TempTree.CreateCompactSocketDirectory();
        TempTree.AssertFitsMacOsSocketLimit(RemoteHostEndpoint.SocketPath(harness));
        try
        {
            var shim = CreateWslShim(_root, wslHome);
            var machine = MachineSpec.Wsl("wsl-e2e", "Ubuntu-24.04", harnessHome: harness);
            var options = FleetConnectionTests.TestOptions with
            {
                Deploy = new DeploySettings { Via = DownloadVia.Client },
                WslExecutablePath = shim,
                ArchiveFactory = (_, rid, token) => FleetSshEndToEndTests.BuildArchiveAsync(RealHostProcesses.Executable, rid, _root, token),
            };
            await using var connection = new MachineConnection(machine, options);
            var states = FleetConnectionTests.RecordStates(connection);
            connection.Start();
            using (var settle = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                settle.CancelAfter(SettleTimeout);
                await connection.WaitSettledAsync(settle.Token);
            }

            Assert.True(connection.State == MachineConnectionState.Connected, connection.Detail);
            Assert.Contains(MachineConnectionState.Deploying, states);
            Assert.Equal(harness, connection.Info!.HomeRoot);

            var doctor = await FleetDoctor.CheckAsync(machine, options, Ct);
            foreach (var name in new[] { "wsl", "platform", "dsharp", "host", "permissions", "connection" })
                Assert.Equal(DoctorOutcome.Ok, Assert.Single(doctor, check => check.Name == name).Outcome);
        }
        finally
        {
            RealHostProcesses.KillAll(harness);
            TempTree.Delete(harness);
        }
    }

    private static string CreatePlatformShim(string root, string name, string cmdBody, string shBody)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmdPath = Path.Combine(root, $"{name}.cmd");
            File.WriteAllText(cmdPath, cmdBody.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));
            return cmdPath;
        }

        var shPath = Path.Combine(root, $"{name}.sh");
        File.WriteAllText(shPath, shBody);
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shPath;
    }

    private static string CreateWslShim(string root, string wslHome, string? logFile = null)
    {
        var shim = Path.Combine(root, "wsl-shim.sh");
        var logLine = logFile is null ? "" : $"printf '%s\\n' \"$*\" >> {RemoteShell.Quote(logFile)}\n";
        // Simulate UTF-16LE BOM output as produced by Windows `wsl.exe --list --quiet`.
        var script = $$"""
            #!/bin/sh
            set -eu
            {{logLine}}if [ "${1:-}" = "--list" ] && [ "${2:-}" = "--quiet" ]; then
              printf '\377\376U\000b\000u\000n\000t\000u\000-\0002\0004\000.\0000\0004\000\r\000\n\000D\000e\000b\000i\000a\000n\000\r\000\n\000'
              exit 0
            fi
            while [ $# -gt 0 ]; do
              case "$1" in
                -d|-u|--cd) shift 2 ;;
                --exec) shift; break ;;
                *) shift ;;
              esac
            done
            export HOME={{RemoteShell.Quote(wslHome)}}
            cd "$HOME"
            exec "$@"
            """;
        File.WriteAllText(shim, script);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return shim;
    }

    private static async Task<string> CreateFakeDsharpArchiveAsync(string root, string rid)
    {
        var stage = Directory.CreateDirectory(Path.Combine(root, $"fake-{rid}")).FullName;
        var binary = Path.Combine(stage, "dsharp");
        await File.WriteAllTextAsync(binary, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var archive = Path.Combine(root, RemoteDsharpInstaller.AssetName(rid));
        await using var file = File.Create(archive);
        await using var gzip = new GZipStream(file, CompressionMode.Compress);
        await TarFile.CreateFromDirectoryAsync(stage, gzip, includeBaseDirectory: false, Ct);
        return archive;
    }
}
