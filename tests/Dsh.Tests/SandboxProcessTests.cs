using System.Net;
using System.Net.Sockets;
using Dsh.Runtime;
using Dsh.Sandbox;

namespace Dsh.Tests;

public sealed class SandboxProcessTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("sandbox-native");
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    public void Dispose() => TempTree.Delete(_root);

    private static async Task<OwnedProcess> StartNativeAsync(SandboxProcessOptions options)
    {
        await SandboxTestBackend.RequireAsync();
        return await SandboxedProcess.StartAsync(options, TestContext.Current.CancellationToken);
    }


    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task NativeStdio_WithRuntimeDirectoryRoots_RoundTripsWithoutProtocolPollution()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The Windows path consumer covers redirected native IO.");
        await SandboxTestBackend.RequireAsync();
        var options = Options("/") with
        {
            Arguments = ["-c", "IFS= read -r value; printf '%s\\n' \"$value\"; printf '%s\\n' diagnostic >&2"]
        };
        if (OperatingSystem.IsLinux())
        {
            var script = Path.Combine(_root, "runtime-consumer.sh");
            await File.WriteAllTextAsync(script, "#!/bin/sh\nexec /bin/sh \"$@\"\n", TestContext.Current.CancellationToken);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            options = options with
            {
                Executable = script, WorkingDirectory = _root, RuntimePaths = SandboxRuntimePaths.ForExecutable(script)
            };
        }
        await using var sandbox = await SandboxedProcess.StartAsync(options, TestContext.Current.CancellationToken);
        await sandbox.StandardInput.WriteAsync("native-pipe\n"u8.ToArray(), TestContext.Current.CancellationToken);
        await sandbox.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = new StreamReader(sandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
        var exitCode = await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.True(exitCode == 0, $"Sandbox PID {sandbox.Id} exited with {exitCode}: {await error}");
        Assert.Equal("native-pipe\n", await output);
        Assert.Equal("diagnostic\n", await error);
    }

    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task LinuxNativeIo_EnforcesDeclaredPathReadsAndWrites()
    {
        RequireLinuxPython();
        var working = Directory.CreateDirectory(Path.Combine(_root, "working")).FullName;
        var input = Path.Combine(_root, "readable.txt");
        var secret = Path.Combine(_root, "not-granted.txt");
        var denied = Path.Combine(working, "settings.yaml");
        File.WriteAllText(input, "readable");
        File.WriteAllText(secret, "host-only");
        File.WriteAllText(denied, "unchanged");
        const string script = """
            import os, sys
            root, readable, secret, denied = sys.argv[1:]
            with open(readable) as source:
                assert source.read() == 'readable'
            def blocked(path, mode):
                try:
                    with open(path, mode):
                        pass
                except OSError:
                    return
                raise RuntimeError('ungranted operation succeeded')
            blocked(secret, 'r')
            blocked(readable, 'w')
            blocked(denied, 'w')
            with open(os.path.join(root, 'allowed.txt'), 'w') as target:
                target.write('allowed')
            print('path-policy')
            """;
        await using var sandbox = await StartNativeAsync(PythonOptions(working) with
        {
            Arguments = ["-I", "-c", script, working, input, secret, denied],
            ReadOnlyPaths = [input], WritablePaths = [working], DeniedWritePaths = [denied]
        });
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = new StreamReader(sandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
        var exit = await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.True(exit == 0, $"The real Linux path consumer exited with {exit}: {await error}");
        Assert.Equal("path-policy\n", await output);
        Assert.Equal("allowed", File.ReadAllText(Path.Combine(working, "allowed.txt")));
        Assert.Equal("unchanged", File.ReadAllText(denied));
        Assert.Equal("readable", File.ReadAllText(input));
        Assert.Equal("host-only", File.ReadAllText(secret));
    }

    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task LinuxLinkedWorktree_ReadOnlyAllowsGitStatus_AndWritableBlocksHooksAndConfig()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/git"))
            Assert.Skip("This native linked-worktree sandbox test requires Linux with /usr/bin/git.");

        var mainRepo = Path.Combine(_root, "main-repo");
        var worktree = Path.Combine(_root, "linked-wt");
        var scratchRo = Path.Combine(_root, "scratch-ro");
        var scratchRw = Path.Combine(_root, "scratch-rw");
        Directory.CreateDirectory(mainRepo);
        Directory.CreateDirectory(scratchRo);
        Directory.CreateDirectory(scratchRw);

        await RunGitAsync(mainRepo, ["init"]);
        await RunGitAsync(mainRepo, ["config", "user.email", "test@example.com"]);
        await RunGitAsync(mainRepo, ["config", "user.name", "Test User"]);
        await File.WriteAllTextAsync(Path.Combine(mainRepo, "tracked.txt"), "initial\n", TestContext.Current.CancellationToken);
        await RunGitAsync(mainRepo, ["add", "tracked.txt"]);
        await RunGitAsync(mainRepo, ["commit", "-m", "init"]);
        await RunGitAsync(mainRepo, ["worktree", "add", "-b", "feat/sbx", worktree]);

        var commonGit = Path.Combine(mainRepo, ".git");
        var hooksDir = Path.Combine(commonGit, "hooks");
        Directory.CreateDirectory(hooksDir);
        var hookPath = Path.Combine(hooksDir, "pre-commit");
        await File.WriteAllTextAsync(hookPath, "#!/bin/sh\nexit 0\n", TestContext.Current.CancellationToken);

        var extraGitCore = Directory.Exists("/usr/libexec/git-core") ? new[] { "/usr/libexec/git-core" } : [];
        var roSpec = new SubprocessSpawnSpec
        {
            Argv = ["/usr/bin/git", "status", "--short"],
            Cwd = worktree,
        };
        var roBase = SubprocessSandboxOptions.Create(roSpec, "/usr/bin/git", scratchRo, allowRead: true, allowWrite: false, allowNetwork: false);
        var roOptions = roBase with
        {
            RuntimePaths = [.. roBase.RuntimePaths, .. UnixRuntimePaths(), .. extraGitCore],
        };
        await using (var roSandbox = await StartNativeAsync(roOptions))
        {
            var roErr = await new StreamReader(roSandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
            var roExit = await roSandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
            Assert.True(roExit == 0, $"Read-only git status exited {roExit}: {roErr}");
        }

        // Writable sandbox allows committing in the linked worktree while blocking writes to shared hooks and config.
        var configPath = Path.Combine(commonGit, "config");
        var rwScript = $"""
            set -e
            printf 'updated\n' >> tracked.txt
            /usr/bin/git -c user.email=test@example.com -c user.name=Test add tracked.txt
            /usr/bin/git -c user.email=test@example.com -c user.name=Test commit -m "wt commit"
            if (printf 'pwn\n' > "{hookPath}") 2>/dev/null; then echo "HOOK_WRITE_ALLOWED"; exit 91; fi
            if (printf '\n# tamper\n' >> "{configPath}") 2>/dev/null; then echo "CONFIG_WRITE_ALLOWED"; exit 92; fi
            """;
        var rwSpec = new SubprocessSpawnSpec
        {
            Argv = ["/bin/sh", "-c", rwScript],
            Cwd = worktree,
        };
        var rwBase = SubprocessSandboxOptions.Create(rwSpec, "/bin/sh", scratchRw, allowRead: true, allowWrite: true, allowNetwork: false);
        var rwOptions = rwBase with
        {
            RuntimePaths = [.. rwBase.RuntimePaths, .. UnixRuntimePaths(), "/usr/bin/git", .. extraGitCore],
        };
        await using var rwSandbox = await StartNativeAsync(rwOptions);
        var rwOut = new StreamReader(rwSandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        var rwErr = new StreamReader(rwSandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
        var rwExit = await rwSandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.True(rwExit == 0, $"Writable sandbox git exited {rwExit}: out={await rwOut} err={await rwErr}");
        Assert.Equal("#!/bin/sh\nexit 0\n", await File.ReadAllTextAsync(hookPath, TestContext.Current.CancellationToken));
    }

    private static async Task RunGitAsync(string workingDirectory, string[] arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("/usr/bin/git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(startInfo)!;
        var err = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {err}");
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "SandboxNative")]
    public async Task LinuxNativeSocket_UsesTheRequestedNetworkNamespace(bool allowNetwork)
    {
        RequireLinuxPython();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        const string script = """
            import socket, sys
            try:
                with socket.socket() as connection:
                    connection.settimeout(2)
                    connection.connect(('127.0.0.1', int(sys.argv[1])))
            except OSError:
                print('blocked')
            else:
                print('connected')
            """;
        await using var sandbox = await StartNativeAsync(PythonOptions("/") with
        {
            Arguments = ["-I", "-c", script, port.ToString(System.Globalization.CultureInfo.InvariantCulture)], AllowNetwork = allowNetwork
        });
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken));
        Assert.Equal(allowNetwork ? "connected\n" : "blocked\n", await output);
        Assert.Equal(allowNetwork, listener.Pending());
    }

    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task LinuxRootExit_TerminatesDescendantsHoldingStdio()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("This test exercises the Linux PID namespace boundary.");
        var sleep = new[] { "/usr/bin/sleep", "/bin/sleep" }.First(File.Exists);
        await using var sandbox = await StartNativeAsync(Options("/") with
        {
            Arguments = ["-c", "\"$1\" 60 & printf '%s\\n' ready; exit 0", "sandbox", sleep],
            RuntimePaths = UnixRuntimePaths().Append(sleep).ToArray(), AllowChildProcesses = true
        });
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken));
        Assert.Equal("ready\n", await output.WaitAsync(Deadline, TestContext.Current.CancellationToken));
    }

    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task LinuxWaitCancellation_KillsOwnedTree()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("This test exercises Linux sandbox cancellation.");
        var sleep = new[] { "/usr/bin/sleep", "/bin/sleep" }.First(File.Exists);
        await using var sandbox = await StartNativeAsync(Options("/") with
        {
            Executable = sleep, Arguments = ["60"]
        });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sandbox.WaitForExitAsync(cancelled.Token).WaitAsync(Deadline, TestContext.Current.CancellationToken));
    }


    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task LoaderInjectionEnvironment_IsRejectedBeforeLaunchingTheTrustedWrapper()
    {
        await SandboxTestBackend.RequireAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => SandboxedProcess.StartAsync(Options(_root) with
        {
            Environment = new Dictionary<string, string?> { ["LD_PRELOAD"] = "/not-a-permitted-loader" }
        }, TestContext.Current.CancellationToken));
    }


    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task MacNativeIo_WithRuntimeTree_DeniesReadonlyAndSymbolicAliasWrites()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Skip("This test exercises native shell IO under Seatbelt without spawning a child process.");
        var working = Directory.CreateDirectory(Path.Combine(_root, "working")).FullName;
        var target = Path.Combine(working, "settings.yaml");
        var alias = Path.Combine(working, "settings-alias");
        var allowed = Path.Combine(working, "allowed.txt");
        var readOnly = Path.Combine(_root, "readonly.txt");
        File.WriteAllText(readOnly, "protected");
        File.WriteAllText(allowed, "before");
        File.WriteAllText(target, "unchanged");
        File.CreateSymbolicLink(alias, target);
        const string script = """
            if printf forbidden > "$1"; then exit 91; fi
            if printf forbidden > "$2"; then exit 92; fi
            if printf forbidden >> "$4"; then exit 93; fi
            printf allowed > "$3"
            printf 'protected\n'
            """;
        await using var sandbox = await StartNativeAsync(Options(working) with
        {
            RuntimePaths = [.. UnixRuntimePaths(), AppContext.BaseDirectory, System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()],
            Arguments = ["-c", script, "sandbox", target, alias, allowed, readOnly], ReadOnlyPaths = [readOnly],
            WritablePaths = [working], DeniedWritePaths = [target]
        });
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = new StreamReader(sandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
        var exit = await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.True(exit == 0, $"Sandbox PID {sandbox.Id} exited with {exit}: {await error}");
        Assert.Equal("protected\n", await output);
        Assert.Equal("unchanged", File.ReadAllText(target));
        Assert.Equal("allowed", File.ReadAllText(allowed));
        Assert.Equal("protected", File.ReadAllText(readOnly));
    }

    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task MacImageReplacement_RetainsTheOwnedPid_WhileNativeForkRemainsDenied()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Skip("This consumer requires native macOS exec and fork enforcement.");
        var working = Directory.CreateDirectory(Path.Combine(_root, "working")).FullName;
        await using var sandbox = await StartNativeAsync(Options(working) with
        {
            Executable = "/usr/bin/perl",
            RuntimePaths = ["/bin/bash"],
            Arguments = ["-e", """defined(fork()) and die "fork escaped"; exec @ARGV or die "exec failed: $!";""",
                "--", "/bin/bash", "-c", "printf '%s\\nfork-denied\\n' \"$$\""]
        });
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = new StreamReader(sandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
        var exit = await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        Assert.True(exit == 0, $"Sandbox PID {sandbox.Id} exited with {exit}: {await error}");
        Assert.Equal($"{sandbox.Id}\nfork-denied\n", await output);
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "SandboxNative")]
    public async Task MacNativeSocket_UsesTheRequestedSeatbeltNetworkPolicy(bool allowNetwork)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/nc"))
            Assert.Skip("This test requires macOS with its native nc executable.");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var sandbox = await StartNativeAsync(Options("/") with
        {
            Executable = "/usr/bin/nc", Arguments = ["-G", "2", "-w", "2", "127.0.0.1", port.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            AllowNetwork = allowNetwork
        });
        var output = new StreamReader(sandbox.StandardOutput).ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = new StreamReader(sandbox.StandardError).ReadToEndAsync(TestContext.Current.CancellationToken);
        await sandbox.StandardInput.DisposeAsync();
        if (allowNetwork)
        {
            using var connection = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Deadline, TestContext.Current.CancellationToken);
            await connection.GetStream().WriteAsync("native-network\n"u8.ToArray(), TestContext.Current.CancellationToken);
        }
        var exit = await sandbox.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(Deadline, TestContext.Current.CancellationToken);
        if (allowNetwork)
        {
            Assert.Equal(0, exit);
            Assert.Equal("native-network\n", await output);
        }
        else
        {
            const int firstSignaledExit = 128;
            Assert.True(exit > 0 && exit < firstSignaledExit, $"Native network payload PID {sandbox.Id} exited with {exit}: {await error}");
            Assert.Equal(string.Empty, await output);
        }
    }

    [Fact]
    [Trait("Category", "SandboxNative")]
    public async Task MacChildProcesses_FailClosedInsteadOfClaimingProcessGroupOwnership()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Skip("The unsupported ownership combination is macOS-specific.");
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => SandboxedProcess.StartAsync(
            Options("/") with { AllowChildProcesses = true }, TestContext.Current.CancellationToken));
    }

    private static SandboxProcessOptions Options(string workingDirectory) => new()
    {
        Executable = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe") : "/bin/sh",
        WorkingDirectory = workingDirectory,
        RuntimePaths = OperatingSystem.IsWindows() ? [] : UnixRuntimePaths(),
    };

    private static SandboxProcessOptions PythonOptions(string workingDirectory) => Options(workingDirectory) with { Executable = "/usr/bin/python3" };
    private static string[] UnixRuntimePaths() => new[] { "/lib", "/lib64", "/usr/lib" }.Where(Directory.Exists)
        .Concat(OperatingSystem.IsMacOS() ? ["/bin/bash"] : []).ToArray();
    private static void RequireLinuxPython()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/python3"))
            Assert.Skip("This native boundary test requires Linux with the distribution's Python 3 executable.");
    }

}
