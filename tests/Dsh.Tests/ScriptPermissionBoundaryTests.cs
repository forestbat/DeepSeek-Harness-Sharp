using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.CSharpRepl;
using Dsh.Csx;
using Dsh.Llm;
using Dsh.Plugins.Sandbox;
using Dsh.Runtime;
using Dsh.Subprocess;
using Dsh.Tools;
using Dsh.Agent;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class ScriptPermissionBoundaryTests
{
    [Theory(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ExplicitScriptEntry_EnforcesWorkspacePermissions(bool read, bool write)
    {
        await RequireLinuxAsync();
        using var fixture = new Fixture(true, read, write, false, TestContext.Current.CancellationToken);
        using var child = await fixture.Processes.SpawnScriptAsync(new SubprocessSpawnSpec
        {
            Argv = ["/bin/sh", "-c", "if test -r host-input; then printf readable; fi; printf script > script-output"],
            Cwd = fixture.Workspace,
            Signal = TestContext.Current.CancellationToken,
        });
        var outcome = await child.Done.WaitAsync(TimeSpan.FromSeconds(45), TestContext.Current.CancellationToken);
        if (read && !write)
            Assert.NotEqual(0, outcome.ExitCode);
        Assert.Equal(read, child.StdoutReader.ReadFrom(0).Text.Contains("readable", StringComparison.Ordinal));
        Assert.Equal(write, File.Exists(fixture.Output));
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitScriptEntry_EnforcesNetworkPermission(bool network)
    {
        await RequireLinuxAsync();
        using var fixture = new Fixture(true, true, false, network, TestContext.Current.CancellationToken);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var child = await fixture.Processes.SpawnScriptAsync(new SubprocessSpawnSpec
        {
            Argv = ["/bin/bash", "-c", $"printf probe > /dev/tcp/127.0.0.1/{port}"],
            Cwd = fixture.Workspace,
            Signal = TestContext.Current.CancellationToken,
        });
        Assert.Equal(network, (await child.Done.WaitAsync(TimeSpan.FromSeconds(45), TestContext.Current.CancellationToken)).ExitCode == 0);
        Assert.Equal(network, listener.Pending());
    }

    [Fact(Timeout = 60000)]
    public async Task WriteOnlyScriptGrant_RefusesBeforeExecutingInsteadOfGrantingRead()
    {
        using var fixture = new Fixture(true, false, true, false, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Processes.SpawnScriptAsync(new SubprocessSpawnSpec
        {
            Argv = [Environment.ProcessPath!],
            Cwd = fixture.Workspace,
            Signal = TestContext.Current.CancellationToken,
        }));
        Assert.False(File.Exists(fixture.Output));
    }

    [Theory(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BashTool_NestedInterpreter_StaysInsideSandbox(bool write)
    {
        await RequireLinuxAsync();
        using var fixture = new Fixture(true, true, write, false, TestContext.Current.CancellationToken);
        using var registration = BashTool.Register(fixture.Context);
        var result = await fixture.Execute("bash", new
        {
            command = "cat host-input; python3 -c \"open('script-output','w').write('nested')\"",
            description = "Exercise nested interpreter sandbox",
            workdir = fixture.Workspace,
        });
        Assert.False(result.IsError, TextOf(result));
        Assert.True(StdoutOf(result).Contains("host input", StringComparison.Ordinal), TextOf(result) + StdoutOf(result));
        Assert.Equal(write, File.Exists(fixture.Output));
        if (write)
            Assert.Equal("nested", await File.ReadAllTextAsync(fixture.Output, TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 60000)]
    public async Task OrdinaryProcessEntry_DoesNotInheritScriptDenials()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("This direct process control uses the installed Linux bash executable.");
        using var fixture = new Fixture(true, false, false, false, TestContext.Current.CancellationToken);
        using var child = await fixture.Processes.SpawnAsync(new SubprocessSpawnSpec
        {
            Argv = ["/bin/sh", "-c", "printf direct > script-output"],
            Cwd = fixture.Workspace,
            Signal = TestContext.Current.CancellationToken,
        });
        Assert.Equal(0, (await child.Done.WaitAsync(TimeSpan.FromSeconds(45), TestContext.Current.CancellationToken)).ExitCode);
        Assert.Equal("direct", await File.ReadAllTextAsync(fixture.Output, TestContext.Current.CancellationToken));
    }

    [Theory(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task InstalledCSharpFrontends_AreScriptsAndNotDotnetExempt(bool repl, bool write)
    {
        await RequireLinuxAsync();
        using var fixture = new Fixture(true, true, write, true, TestContext.Current.CancellationToken);
        string executable;
        try
        {
            executable = await fixture.Processes.ResolveExecutable(repl ? "csharprepl" : "dotnet-script", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real C# frontend is not installed.");
            return;
        }
        var program = """
            System.Console.WriteLine("frontend-started-中文");
            try
            {
                System.IO.File.WriteAllText("script-output", "frontend output 中文");
                System.Console.WriteLine("frontend-write=True");
            }
            catch (System.Exception error) when (error is System.UnauthorizedAccessException || error is System.IO.IOException)
            {
                System.Console.WriteLine($"frontend-denied={error.GetType().Name}");
                throw;
            }
            """;
        var script = Path.Combine(fixture.Workspace, "frontend.csx");
        await File.WriteAllTextAsync(script, program, TestContext.Current.CancellationToken);
        using var registration = repl
            ? ToolRunCSharpRepl.Register(fixture.Context, new CSharpReplConfig { Executable = executable })
            : ToolRunCsx.Register(fixture.Context, fixture.Workspace, new CsxPluginConfig { Executable = executable });
        var result = repl
            ? await fixture.Execute("run_csharp_repl", new { code = program, description = "Exercise real script permission boundary", workdir = fixture.Workspace })
            : await fixture.Execute("run_csx", new { script, workdir = fixture.Workspace });
        var diagnostic = System.Text.RegularExpressions.Regex.Replace(TextOf(result),
            """(?i)(?:[a-z][a-z0-9+.-]*://[^\s"'<>]+|(?:[a-z]:[\\/]|/)[^\s"'<>]*|[\w.+-]+@[\w.-]+)""", "<redacted>");
        diagnostic = diagnostic[..Math.Min(diagnostic.Length, 8192)];
        Assert.True(result.IsError == !write, diagnostic);
        if (write)
        {
            var value = Assert.IsType<ToolExecutionResult.Success>(result).Value;
            var stdout = repl ? value.GetProperty("stdout").GetProperty("text").GetString() : value.GetProperty("stdout").GetString();
            Assert.True(stdout?.Contains("frontend-started-中文", StringComparison.Ordinal) == true, diagnostic);
            Assert.True(stdout?.Contains("frontend-write=True", StringComparison.Ordinal) == true, diagnostic);
            Assert.Equal("frontend output 中文", await File.ReadAllTextAsync(fixture.Output, TestContext.Current.CancellationToken));
        }
        else
        {
            var error = TextOf(result);
            Assert.True(error.Contains("frontend-started-中文", StringComparison.Ordinal), diagnostic);
            Assert.True(error.Contains("frontend-denied=", StringComparison.Ordinal), diagnostic);
            Assert.True(!error.Contains("frontend-write=True", StringComparison.Ordinal), diagnostic);
        }
        Assert.Equal(write, File.Exists(fixture.Output));
    }


    [Fact(Timeout = 60000)]
    public void ScriptSettings_RoundTripWithoutChangingPluginPermissionsOrSafety()
    {
        using var fixture = new Fixture(false, false, true, false, TestContext.Current.CancellationToken);
        var settings = HarnessSettings.Load(fixture.Home);
        Assert.False(settings.Scripts!.Permissions!.Read);
        Assert.True(settings.Scripts.Permissions.Write);
        Assert.False(settings.Scripts.Permissions.Network);
        Assert.True(settings.Plugins["permission-probe"].Permissions!.Network);
        settings.Scripts.Permissions.Write = false;
        settings.Save(fixture.Home);
        var reloaded = HarnessSettings.Load(fixture.Home);
        Assert.False(reloaded.Scripts!.Permissions!.Write);
        Assert.True(reloaded.Plugins["permission-probe"].Permissions!.Read);
        Assert.True(reloaded.Plugins["permission-probe"].Permissions!.Write);
        Assert.True(reloaded.Safety!.AutoApprove);
        Assert.Contains("allow-all", reloaded.Safety.Whitelist.Keys);
    }



    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public async Task ScriptPrivateScratch_RejectsGuestTmpCwd_AndDoesNotExposeHostTmp()
    {
        await RequireLinuxAsync();
        using var fixture = new Fixture(true, false, false, false, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Processes.SpawnScriptAsync(new SubprocessSpawnSpec
        {
            Argv = ["/bin/sh", "-c", "exit 0"],
            Cwd = "/tmp",
            Signal = TestContext.Current.CancellationToken,
        }));
        var guestMarker = "/tmp/dsh-guest-only-" + Guid.NewGuid().ToString("N");
        Assert.False(File.Exists(guestMarker));
        string scratch;
        using (var handle = await fixture.Processes.SpawnScriptAsync(new SubprocessSpawnSpec
        {
            Argv = ["/bin/sh", "-c", "printf scratch > \"$TMPDIR/scratch-output\"; printf guest > \"$1\"; printf '%s\\n' \"$TMPDIR\"; IFS= read -r done", "scratch-probe", guestMarker],
            Cwd = fixture.Workspace,
            KeepStandardInputOpen = true,
            Signal = TestContext.Current.CancellationToken,
        }))
        {
            using var readiness = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            readiness.CancelAfter(TimeSpan.FromSeconds(30));
            while (!handle.StdoutReader.ReadFrom(0).Text.Contains('\n'))
            {
                if (handle.Done.IsCompleted)
                {
                    var outcome = await handle.Done;
                    var stderr = System.Text.RegularExpressions.Regex.Replace(
                        handle.StderrReader.ReadFrom(0).Text, """(?:[A-Za-z]:[\\/]|/)[^\s"'<>]+""", "<path>");
                    Assert.Fail($"The scratch probe exited before readiness: exit={outcome.ExitCode}, signal={outcome.Signal}, stderr={stderr[..Math.Min(stderr.Length, 2048)]}");
                }
                await Task.Delay(10, readiness.Token);
            }
            scratch = handle.StdoutReader.ReadFrom(0).Text.Trim();
            Assert.Equal("scratch", await File.ReadAllTextAsync(Path.Combine(scratch, "scratch-output"), TestContext.Current.CancellationToken));
            Assert.False(File.Exists(guestMarker));
            await handle.StandardInput.WriteLineAsync("done");
            await handle.StandardInput.FlushAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, (await handle.Done.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken)).ExitCode);
        }
        Assert.False(Directory.Exists(scratch));
        Assert.False(File.Exists(guestMarker));
        Assert.False(File.Exists(fixture.Output));
    }

    [Fact(Timeout = 300000)]
    [Trait("Category", "SandboxNative")]
    public async Task WindowsScriptDefaults_UsePrivateScratchAndPersistentIdentity()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("These script sandbox settings require Windows AppContainer.");
        using var fixture = new Fixture(true, true, true, true, TestContext.Current.CancellationToken);
        string executable;
        try
        {
            executable = await fixture.Processes.ResolveExecutable("csharprepl", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real C# frontend is not installed.");
            return;
        }
        using var registration = ToolRunCSharpRepl.Register(fixture.Context, new CSharpReplConfig { Executable = executable });
        var workdir = Directory.CreateDirectory(Path.Combine(fixture.Root, "sandbox-work")).FullName;
        var program = $$"""
            await System.Console.Out.WriteLineAsync("sid=" + System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value);
            await System.Console.Out.WriteLineAsync("cwd=" + System.Environment.CurrentDirectory);
            await System.IO.File.WriteAllTextAsync("probe.txt", "sandbox-output");
            await System.Console.Out.WriteLineAsync("probe=" + await System.IO.File.ReadAllTextAsync("probe.txt"));
            await System.IO.File.WriteAllTextAsync("rename-src.txt", "rename-output");
            System.IO.File.Move("rename-src.txt", "rename-dst.txt", overwrite: true);
            await System.IO.File.WriteAllTextAsync("delete-me.txt", "delete-output");
            System.IO.File.Delete("delete-me.txt");
            try { await System.IO.File.ReadAllTextAsync(@"{{fixture.Input}}"); await System.Console.Out.WriteLineAsync("host-read=allowed"); }
            catch (System.Exception error) { await System.Console.Out.WriteLineAsync("host-read=" + error.GetType().Name); }
            """;

        var scratchResult = await fixture.Execute("run_csharp_repl", new
        {
            code = program,
            description = "Verify private script scratch",
            timeoutMs = 120000,
        });
        Assert.False(scratchResult.IsError, TextOf(scratchResult));
        var scratchOutput = StdoutOf(scratchResult);
        var scratchCwd = ValueOf(scratchOutput, "cwd=");
        Assert.NotEqual(Path.GetFullPath(fixture.Workspace), Path.GetFullPath(scratchCwd));
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(scratchCwd), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(scratchCwd), "The default script scratch directory must be deleted after the call.");
        Assert.Contains("probe=sandbox-output", scratchOutput);
        Assert.Contains("host-read=UnauthorizedAccessException", scratchOutput);

        var baseline = DaclSids(workdir);
        var first = await fixture.Execute("run_csharp_repl", new
        {
            code = program,
            description = "Verify persistent sandbox identity",
            workdir,
            timeoutMs = 120000,
        });
        Assert.False(first.IsError, TextOf(first));
        var firstCwd = Path.GetFullPath(ValueOf(StdoutOf(first), "cwd="));
        Assert.NotEqual(Path.GetFullPath(workdir), firstCwd);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), firstCwd, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sandbox-output", await File.ReadAllTextAsync(Path.Combine(workdir, "probe.txt"), TestContext.Current.CancellationToken));
        Assert.Equal("rename-output", await File.ReadAllTextAsync(Path.Combine(workdir, "rename-dst.txt"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(workdir, "rename-src.txt")));
        Assert.False(File.Exists(Path.Combine(workdir, "delete-me.txt")));
        var added = DaclSids(workdir).Except(baseline, StringComparer.OrdinalIgnoreCase).ToArray();
        var sid = Assert.Single(added);
        Assert.StartsWith("S-1-15-2-", sid, StringComparison.Ordinal);
        Assert.DoesNotContain(sid, DaclSids(Path.Combine(workdir, "probe.txt")), StringComparer.OrdinalIgnoreCase);
        var second = await fixture.Execute("run_csharp_repl", new
        {
            code = program,
            description = "Reuse persistent sandbox grants",
            workdir,
            timeoutMs = 120000,
        });
        Assert.False(second.IsError, TextOf(second));
        Assert.Equal(added, DaclSids(workdir).Except(baseline, StringComparer.OrdinalIgnoreCase).ToArray());

        Dsh.Sandbox.WindowsAclLease.RemovePersistentGrants();
        Assert.Empty(DaclSids(workdir).Except(baseline, StringComparer.OrdinalIgnoreCase));
    }

    [Fact(Timeout = 300000)]
    [Trait("Category", "SandboxNative")]
    public async Task WindowsCsxWithoutWorkdir_UsesPrivateScratch()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("These script sandbox settings require Windows AppContainer.");
        using var fixture = new Fixture(true, true, true, true, TestContext.Current.CancellationToken);
        string executable;
        try
        {
            executable = await fixture.Processes.ResolveExecutable("dotnet-script", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real dotnet-script frontend is not installed.");
            return;
        }
        using var registration = ToolRunCsx.Register(fixture.Context, fixture.Workspace, new CsxPluginConfig { Executable = executable });
        var script = Path.Combine(fixture.Workspace, "default-scratch.csx");
        await File.WriteAllTextAsync(script, $$"""
            await Console.Out.WriteLineAsync("cwd=" + Environment.CurrentDirectory);
            await File.WriteAllTextAsync("csx-probe.txt", "csx-output");
            await Console.Out.WriteLineAsync("probe=" + await File.ReadAllTextAsync("csx-probe.txt"));
            try { await File.ReadAllTextAsync(@"{{fixture.Input}}"); await Console.Out.WriteLineAsync("host-read=allowed"); }
            catch (Exception error) { await Console.Out.WriteLineAsync("host-read=" + error.GetType().Name); }
            """, TestContext.Current.CancellationToken);

        var result = await fixture.Execute("run_csx", new
        {
            script = "default-scratch.csx",
            timeoutMs = 240000,
        });

        Assert.False(result.IsError, TextOf(result));
        var stdout = Assert.IsType<ToolExecutionResult.Success>(result).Value.GetProperty("stdout").GetString()!;
        var cwd = ValueOf(stdout, "cwd=");
        Assert.NotEqual(Path.GetFullPath(fixture.Workspace), Path.GetFullPath(cwd));
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(cwd), StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(cwd), "The default script scratch directory must be deleted after the call.");
        Assert.Contains("probe=csx-output", stdout);
        Assert.Contains("host-read=UnauthorizedAccessException", stdout);
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task WindowsPwshTool_RunsSandboxedCommandsWithOutputAndWriteAccess()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("These script sandbox settings require Windows AppContainer.");
        using var fixture = new Fixture(true, true, true, false, TestContext.Current.CancellationToken);
        using var registration = PwshTool.Register(fixture.Context);
        var outputPath = Path.Combine(fixture.Workspace, "pwsh-sandbox.txt");
        var result = await fixture.Execute("pwsh", new
        {
            command = "$cwd = [Environment]::CurrentDirectory; $location = (Get-Location).Path; if ([IO.Path]::GetFullPath($location) -ne [IO.Path]::GetFullPath($cwd)) { throw \"location=$location expected=$cwd\" }; Write-Output 'pwsh-sandbox-ok'; Set-Content -LiteralPath 'pwsh-sandbox.txt' -Value 'written'; $value = Get-Content -LiteralPath 'pwsh-sandbox.txt'; Remove-Item -LiteralPath 'pwsh-sandbox.txt'; Write-Output \"provider=$value\"",
            description = "Verify sandboxed pwsh output and write access",
            workdir = fixture.Workspace,
        });
        Assert.False(result.IsError, TextOf(result));
        var stdout = StdoutOf(result);
        Assert.True(stdout.Contains("pwsh-sandbox-ok", StringComparison.Ordinal), TextOf(result));
        Assert.True(stdout.Contains("provider=written", StringComparison.Ordinal), TextOf(result));
        Assert.False(File.Exists(outputPath), TextOf(result));
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task WindowsReadOnlyWorkdir_UsesProjFsWithoutWriteAccess()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("These script sandbox settings require Windows AppContainer.");
        using var fixture = new Fixture(true, true, false, false, TestContext.Current.CancellationToken);
        string executable;
        try
        {
            executable = await fixture.Processes.ResolveExecutable("csharprepl", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real C# frontend is not installed.");
            return;
        }
        using var registration = ToolRunCSharpRepl.Register(fixture.Context, new CSharpReplConfig { Executable = executable });
        var program = """
            await System.Console.Out.WriteLineAsync("cwd=" + System.Environment.CurrentDirectory);
            await System.Console.Out.WriteLineAsync("input=" + await System.IO.File.ReadAllTextAsync("host-input"));
            try
            {
                await System.IO.File.WriteAllTextAsync("denied.txt", "nope");
                await System.Console.Out.WriteLineAsync("write=allowed");
            }
            catch (System.Exception error)
            {
                await System.Console.Out.WriteLineAsync("write=" + error.GetType().Name);
            }
            """;
        var result = await fixture.Execute("run_csharp_repl", new
        {
            code = program,
            description = "Verify read-only ProjFS workdir",
            workdir = fixture.Workspace,
            timeoutMs = 60000,
        });
        Assert.False(result.IsError, TextOf(result));
        var stdout = StdoutOf(result);
        var cwd = Path.GetFullPath(ValueOf(stdout, "cwd="));
        Assert.NotEqual(Path.GetFullPath(fixture.Workspace), cwd);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), cwd, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("input=host input 中文", stdout);
        Assert.Contains("write=UnauthorizedAccessException", stdout);
        Assert.False(File.Exists(Path.Combine(fixture.Workspace, "denied.txt")));
    }

    [Fact(Timeout = 600000)]
    [Trait("Category", "SandboxNative")]
    public async Task Real500k_ProjFsWorkdir_ReadsWritesAndTraversesRealTree()
    {
        const string realRoot = @"I:\real-500k";
        if (!OperatingSystem.IsWindows() || !Directory.Exists(realRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        using var fixture = new Fixture(true, true, true, true, TestContext.Current.CancellationToken);
        string executable;
        try
        {
            executable = await fixture.Processes.ResolveExecutable("csharprepl", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real C# frontend is not installed.");
            return;
        }
        using var registration = ToolRunCSharpRepl.Register(fixture.Context, new CSharpReplConfig { Executable = executable });
        var program = """
            using System.Threading.Channels;
            using System.Diagnostics;
            using System.Linq;
            using System.Runtime.InteropServices;
            using System.Threading;
            await System.Console.Out.WriteLineAsync("cwd=" + System.Environment.CurrentDirectory);
            var root = System.Environment.CurrentDirectory;
            var read = await System.IO.File.ReadAllTextAsync(@"Users\k6789\AppData\Roaming\npm\bash-language-server.cmd");
            await System.Console.Out.WriteLineAsync("read_len=" + read.Length);
            await System.IO.File.WriteAllTextAsync("dsh-real-probe.txt", "real-probe");
            await System.Console.Out.WriteLineAsync("probe=" + await System.IO.File.ReadAllTextAsync("dsh-real-probe.txt"));
            System.IO.File.Move("dsh-real-probe.txt", "dsh-real-renamed.txt", overwrite: true);
            await System.Console.Out.WriteLineAsync("renamed=" + await System.IO.File.ReadAllTextAsync("dsh-real-renamed.txt"));
            System.IO.File.Delete("dsh-real-renamed.txt");
            var watch = Stopwatch.StartNew();
            long files = 0, dirs = 0, errors = 0, pending = 0;
            var queue = Channel.CreateUnbounded<string>();
            void Enqueue(string path) { Interlocked.Increment(ref pending); queue.Writer.TryWrite(path); }
            var kernel = NativeLibrary.Load("kernel32.dll");
            var findFirst = Marshal.GetDelegateForFunctionPointer<FindFirstFileFn>(NativeLibrary.GetExport(kernel, "FindFirstFileW"));
            var findNext = Marshal.GetDelegateForFunctionPointer<FindNextFileFn>(NativeLibrary.GetExport(kernel, "FindNextFileW"));
            var findClose = Marshal.GetDelegateForFunctionPointer<FindCloseFn>(NativeLibrary.GetExport(kernel, "FindClose"));
            System.Collections.Generic.IEnumerable<(string Path, uint Attributes)> ReadChildren(string directory)
            {
                var full = directory == "." ? root : System.IO.Path.Combine(root, directory);
                var handle = findFirst(@"\\?\" + full + "\\*", out var data);
                if (handle == new System.IntPtr(-1))
                {
                    Interlocked.Increment(ref errors);
                    yield break;
                }
                try
                {
                    do
                    {
                        if (data.FileName is not ("." or ".."))
                            yield return (directory == "." ? data.FileName : directory + "\\" + data.FileName, data.FileAttributes);
                    }
                    while (findNext(handle, out data));
                }
                finally
                {
                    findClose(handle);
                }
            }
            async System.Threading.Tasks.Task WorkerAsync()
            {
                while (await queue.Reader.WaitToReadAsync())
                {
                    while (queue.Reader.TryRead(out var dir))
                    {
                        try
                        {
                            foreach (var entry in ReadChildren(dir))
                            {
                                if ((entry.Attributes & (uint)System.IO.FileAttributes.Directory) != 0)
                                {
                                    Interlocked.Increment(ref dirs);
                                    Enqueue(entry.Path);
                                }
                                else
                                    Interlocked.Increment(ref files);
                            }
                        }
                        catch { Interlocked.Increment(ref errors); }
                        if (Interlocked.Decrement(ref pending) == 0)
                            queue.Writer.TryComplete();
                    }
                }
            }
            Enqueue(".");
            var workers = Enumerable.Range(0, System.Environment.ProcessorCount).Select(_ => System.Threading.Tasks.Task.Run(WorkerAsync)).ToArray();
            await System.Threading.Tasks.Task.WhenAll(workers);
            await System.Console.Out.WriteLineAsync($"walk files={files} dirs={dirs} errors={errors} ms={watch.ElapsedMilliseconds}");
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
            struct FindData
            {
                public uint FileAttributes;
                public long CreationTime, LastAccessTime, LastWriteTime;
                public uint FileSizeHigh, FileSizeLow, Reserved0, Reserved1;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
                public string FileName;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
                public string AlternateFileName;
            }
            [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
            delegate System.IntPtr FindFirstFileFn(string pattern, out FindData data);
            [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            delegate bool FindNextFileFn(System.IntPtr handle, out FindData data);
            [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            delegate bool FindCloseFn(System.IntPtr handle);
            """;
        var baseline = DaclSids(realRoot);
        try
        {
            var result = await fixture.Execute("run_csharp_repl", new
            {
                code = program,
                description = "Validate real >500k ReFS ProjFS projection",
                workdir = realRoot,
                timeoutMs = 300000,
            });
            Assert.False(result.IsError, TextOf(result));
            var stdout = StdoutOf(result);
            var cwd = Path.GetFullPath(ValueOf(stdout, "cwd="));
            Assert.NotEqual(Path.GetFullPath(realRoot), cwd);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), cwd, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("read_len=346", stdout);
            Assert.Contains("probe=real-probe", stdout);
            Assert.Contains("renamed=real-probe", stdout);
            Assert.False(File.Exists(Path.Combine(realRoot, "dsh-real-probe.txt")));
            Assert.False(File.Exists(Path.Combine(realRoot, "dsh-real-renamed.txt")));
            var walkLine = stdout.Split('\n').First(line => line.StartsWith("walk files=", StringComparison.Ordinal)).Trim();
            var walkFields = walkLine.Split(' ');
            var walkedFiles = long.Parse(walkFields[1]["files=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            var walkedErrors = long.Parse(walkFields[3]["errors=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(walkedFiles >= 500000, walkLine);
            Assert.Equal(0, walkedErrors);
        }
        finally
        {
            Dsh.Sandbox.WindowsAclLease.RemovePersistentGrants();
        }
        Assert.Empty(DaclSids(realRoot).Except(baseline, StringComparer.OrdinalIgnoreCase));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public async Task RefsVhdx_Real500k_ProjFsWorkdir_ReadsWritesAndCleansAcl()
    {
        const string vhdx = @"F:\DshFsLab\DshFsLabReFSWork.vhdx";
        const string realRoot = @"I:\real-500k";
        if (!OperatingSystem.IsWindows() || !File.Exists(vhdx) || !Directory.Exists(realRoot))
            Assert.Skip("The real ReFS VHDX validation tree is not mounted.");
        if (!string.Equals(new DriveInfo(Path.GetPathRoot(realRoot)!).DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
            Assert.Skip("The real validation mount is not ReFS.");
        var baseline = DaclSids(realRoot);
        using var fixture = new Fixture(true, true, true, true, TestContext.Current.CancellationToken);
        string executable;
        try
        {
            executable = await fixture.Processes.ResolveExecutable("csharprepl", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real C# frontend is not installed.");
            return;
        }
        using var registration = ToolRunCSharpRepl.Register(fixture.Context, new CSharpReplConfig { Executable = executable });
        var program = """
            using System.Linq;
            using System.Threading;
            await System.Console.Out.WriteLineAsync("cwd=" + System.Environment.CurrentDirectory);
            var read = await System.IO.File.ReadAllTextAsync(@"Users\k6789\AppData\Roaming\npm\bash-language-server.cmd");
            await System.Console.Out.WriteLineAsync("read_len=" + read.Length);
            await System.IO.File.WriteAllTextAsync("dsh-vhdx-probe.txt", "vhdx-probe");
            await System.Console.Out.WriteLineAsync("probe=" + await System.IO.File.ReadAllTextAsync("dsh-vhdx-probe.txt"));
            System.IO.File.Move("dsh-vhdx-probe.txt", "dsh-vhdx-renamed.txt", overwrite: true);
            await System.Console.Out.WriteLineAsync("renamed=" + await System.IO.File.ReadAllTextAsync("dsh-vhdx-renamed.txt"));
            System.IO.File.Delete("dsh-vhdx-renamed.txt");
            """;
        try
        {
            var result = await fixture.Execute("run_csharp_repl", new
            {
                code = program,
                description = "Validate real ReFS VHDX ProjFS read/write/cleanup",
                workdir = realRoot,
                timeoutMs = 45000,
            });
            Assert.False(result.IsError, TextOf(result));
            var stdout = StdoutOf(result);
            var cwd = Path.GetFullPath(ValueOf(stdout, "cwd="));
            Assert.NotEqual(Path.GetFullPath(realRoot), cwd);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), cwd, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("read_len=346", stdout);
            Assert.Contains("probe=vhdx-probe", stdout);
            Assert.Contains("renamed=vhdx-probe", stdout);
            Assert.False(File.Exists(Path.Combine(realRoot, "dsh-vhdx-probe.txt")));
            Assert.False(File.Exists(Path.Combine(realRoot, "dsh-vhdx-renamed.txt")));
            var added = DaclSids(realRoot).Except(baseline, StringComparer.OrdinalIgnoreCase).ToArray();
            var addedSid = Assert.Single(added);
            Assert.StartsWith("S-1-15-2-", addedSid, StringComparison.Ordinal);
            Assert.DoesNotContain(addedSid, DaclSids(Path.Combine(realRoot, "Users")), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Dsh.Sandbox.WindowsAclLease.RemovePersistentGrants();
        }
        Assert.Empty(DaclSids(realRoot).Except(baseline, StringComparer.OrdinalIgnoreCase));
    }

    [Fact(Timeout = 300000)]
    [Trait("Category", "SandboxNative")]
    public async Task Real500k_TrivialScripts_MeasureToolCallOverhead()
    {
        const string realRoot = @"I:\real-500k";
        if (!OperatingSystem.IsWindows() || !Directory.Exists(realRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        string? cachedView = null;
        if (Dsh.Sandbox.ProjFsViewManifest.TryGetRootIdentity(realRoot, out var serial, out var fileId))
        {
            cachedView = Dsh.Sandbox.ProjFsViewManifest.GetViewRoot(realRoot, serial, fileId);
            Dsh.Sandbox.WindowsProjFsWorkspace.PurgeCachedView(cachedView);
        }
        using var fixture = new Fixture(true, true, true, true, TestContext.Current.CancellationToken);
        string replExecutable, csxExecutable;
        try
        {
            replExecutable = await fixture.Processes.ResolveExecutable("csharprepl", signal: TestContext.Current.CancellationToken);
            csxExecutable = await fixture.Processes.ResolveExecutable("dotnet-script", signal: TestContext.Current.CancellationToken);
        }
        catch (FileNotFoundException)
        {
            Assert.Skip("The optional real script frontends are not installed.");
            return;
        }
        using var replRegistration = ToolRunCSharpRepl.Register(fixture.Context, new CSharpReplConfig { Executable = replExecutable });
        using var csxRegistration = ToolRunCsx.Register(fixture.Context, fixture.Workspace,
            new CsxPluginConfig { Executable = csxExecutable });
        var csxScript = Path.Combine(fixture.Workspace, "overhead.csx");
        await File.WriteAllTextAsync(csxScript, "await Console.Out.WriteLineAsync(\"ok\");",
            TestContext.Current.CancellationToken);
        try
        {
            for (var round = 1; round <= 2; round++)
            {
                var replWatch = System.Diagnostics.Stopwatch.StartNew();
                var replResult = await fixture.Execute("run_csharp_repl", new
                {
                    code = "await System.Console.Out.WriteLineAsync(\"ok\");",
                    description = "Measure trivial csharprepl overhead on real tree",
                    workdir = realRoot,
                    timeoutMs = 60000,
                });
                replWatch.Stop();
                Assert.False(replResult.IsError, TextOf(replResult));
                var csxWatch = System.Diagnostics.Stopwatch.StartNew();
                var csxResult = await fixture.Execute("run_csx", new
                {
                    script = csxScript,
                    workdir = realRoot,
                    timeoutMs = 60000,
                });
                csxWatch.Stop();
                Assert.False(csxResult.IsError, TextOf(csxResult));
                await Console.Out.WriteLineAsync(
                    $"trivial_tool_call round={round} csharp_repl_ms={replWatch.ElapsedMilliseconds} "
                    + $"csx_ms={csxWatch.ElapsedMilliseconds}");
            }
        }
        finally
        {
            if (cachedView is not null)
                Dsh.Sandbox.WindowsProjFsWorkspace.PurgeCachedView(cachedView);
            Dsh.Sandbox.WindowsAclLease.RemovePersistentGrants();
        }
    }


    [Theory(Timeout = 60000)]
    [InlineData("scripts: false\n")]
    [InlineData("scripts:\n  permission: {write: false}\n")]
    [InlineData("scripts:\n  permissions: []\n")]
    [InlineData("scripts:\n  permissions: {wirte: false}\n")]
    [InlineData("scripts:\n  permissions: {write: deny}\n")]
    public void InvalidScriptConfiguration_IsRejectedByActualSettingsLoader(string document)
    {
        using var fixture = new Fixture(false, true, true, true, TestContext.Current.CancellationToken);
        File.WriteAllText(fixture.Home.SettingsFile, document);
        // 语义非法的段落改 YAML 结构修不了: 启动路径隔离原文后抛 InvalidDataException, 内层保留原始 RuntimeException。
        var error = Assert.Throws<InvalidDataException>(() => HarnessSettings.Load(fixture.Home));
        Assert.Contains("修好这一段再启动", error.Message);
        Assert.IsType<RuntimeException>(error.InnerException);
    }


    private static async Task RequireLinuxAsync()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("These script filesystem and network controls require the Linux bubblewrap backend.");
        await SandboxTestBackend.RequireAsync();
    }

    private static string TextOf(ToolExecutionResult result) => string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));

    private static string StdoutOf(ToolExecutionResult result)
        => Assert.IsType<ToolExecutionResult.Success>(result).Value.GetProperty("stdout").GetProperty("text").GetString()!;

    private static string ValueOf(string output, string prefix)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => line.Trim())
            .First(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];

    private static string[] DaclSids(string path)
        => [.. new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(rule => rule.IdentityReference.Value)];

    private sealed class Fixture : IDisposable
    {
        private readonly CancellationToken _signal;
        public string Root { get; } = TempTree.CreateDirectory("script-permissions");
        public string Workspace { get; }
        public string Input => Path.Combine(Workspace, "host-input");
        public string Output => Path.Combine(Workspace, "script-output");
        public HarnessHome Home { get; }
        public Context Context { get; } = new();
        public SubprocessService Processes { get; }
        public ToolRuntime Tools { get; }

        public Fixture(bool enabled, bool read, bool write, bool network, CancellationToken signal)
        {
            _signal = signal;
            Workspace = Path.Combine(Root, "workspace");
            Directory.CreateDirectory(Workspace);
            Home = new HarnessHome(Path.Combine(Root, "config"));
            Directory.CreateDirectory(Home.Root);
            File.WriteAllText(Input, "host input 中文");
            File.WriteAllText(Home.SettingsFile, $$"""
                sandbox:
                  enabled: {{enabled.ToString().ToLowerInvariant()}}
                scripts:
                  permissions:
                    autoApprove: true
                    read: {{read.ToString().ToLowerInvariant()}}
                    write: {{write.ToString().ToLowerInvariant()}}
                    network: {{network.ToString().ToLowerInvariant()}}
                safety:
                  autoApprove: true
                  whitelist: { allow-all: {} }
                plugins:
                  permission-probe:
                    permissions:
                      read: true
                      write: true
                      network: true
                """);
            _ = new SystemPrompt(Context, new SystemPromptConfig());
            Processes = new SubprocessService(Context);
            Tools = new ToolRuntime(Context);
            var settings = HarnessSettings.Load(Home);
            _ = new SafetyPolicySource(Context, HarnessSettings.CreatePolicyReader(Home, settings));
            Context.Provide(SubprocessService.ScriptLauncherServiceName,
                (Func<SubprocessService, SubprocessSpawnSpec, Task<SubprocessHandle>>)new ScriptExecutionPolicy(
                    new PluginExecutionEnvironment(Home, settings, Home.Root)).SpawnAsync);
        }


        public Task<ToolExecutionResult> Execute(string name, object arguments, IAgent? agent = null)
            => Tools.Execute(new ToolExecutionInput
            {
                Name = name,
                CallId = ToolCallId.Create("script-permissions"),
                Arguments = JsonSerializer.SerializeToElement(arguments),
                Agent = agent,
                Signal = _signal,
            });


        public void Dispose()
        {
            Processes.Dispose();
            TempTree.Delete(Root);
        }
    }
}
