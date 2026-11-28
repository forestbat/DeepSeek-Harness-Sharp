using System.Reflection;
using System.Text;
using Dsh.Boot;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Plugins.Sandbox;
using Dsh.Pty;
using Dsh.Runtime;
using Dsh.Runtime.Composition;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class ReviewRound2PluginsPtyPlatformTests
{
    private const string SampleArtifact = "Dsh.ManagedPluginSample.dll";
    private const string SampleDeps = "Dsh.ManagedPluginSample.deps.json";
    private const string SamplePackage = "test/local";
    private const string SandboxArtifact = "Dsh.SandboxPluginSample.dll";
    private const string SandboxDeps = "Dsh.SandboxPluginSample.deps.json";
    private const string SandboxPackage = "test/sandbox-alpha";

    [Fact]
    public void PluginInstall_ConflictPreValidation_LeavesNoPartialFiles()
    {
        var root = TempTree.CreateDirectory("r2-install-prevalidate");
        try
        {
            var sourceDir = Path.Combine(root, "source");
            var pluginsDir = Path.Combine(root, "plugins");
            Directory.CreateDirectory(sourceDir);
            var sourceDll = Path.Combine(sourceDir, SampleArtifact);
            var sourceDeps = Path.Combine(sourceDir, SampleDeps);
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleArtifact), sourceDll);
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleDeps), sourceDeps);

            var installedDir = Path.Combine(pluginsDir, Path.GetFileNameWithoutExtension(SampleArtifact));
            Directory.CreateDirectory(installedDir);
            var existingDeps = Path.Combine(installedDir, SampleDeps);
            File.WriteAllText(existingDeps, "{\"conflicting\":true}");

            Assert.Throws<InvalidOperationException>(() => PluginInstall.Install(sourceDll, pluginsDir, overwrite: false));

            Assert.False(File.Exists(Path.Combine(installedDir, SampleArtifact)));
            Assert.Equal("{\"conflicting\":true}", File.ReadAllText(existingDeps));
            var stagingRoot = Path.Combine(pluginsDir, PluginHost.StagingDirectoryName);
            Assert.False(Directory.Exists(stagingRoot) && Directory.EnumerateFileSystemEntries(stagingRoot).Any());
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task Scanners_SkipStagingDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("r2-skip-staging");
        try
        {
            var pluginsDir = Path.Combine(root, "plugins");
            var stagedDir = Path.Combine(pluginsDir, PluginHost.StagingDirectoryName, "Dsh.ManagedPluginSample-pending");
            Directory.CreateDirectory(stagedDir);
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleArtifact), Path.Combine(stagedDir, SampleArtifact));
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleDeps), Path.Combine(stagedDir, SampleDeps));

            var host = new PluginHost();
            var scan = host.Scan(pluginsDir, null);
            try
            {
                Assert.Empty(scan.Managed);
                Assert.Empty(scan.Native);
                Assert.Empty(scan.Skipped);
            }
            finally
            {
                host.Release(scan);
            }

            var home = new HarnessHome(Path.Combine(root, "home"));
            var composition = await Composition.StartAsync(new Context(), []);
            using var manager = new HarnessPluginManager(
                new PluginHost(), composition, home, HarnessSettings.Load(home), [], [], [], null, pluginsDir, null);
            await manager.SynchronizeWithDiskAsync(ct);
            Assert.Null(composition.Find(SamplePackage));

            var sandboxStagedDir = Path.Combine(pluginsDir, PluginHost.StagingDirectoryName, "Dsh.SandboxPluginSample-pending");
            Directory.CreateDirectory(sandboxStagedDir);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "sandbox-plugin", SandboxArtifact), Path.Combine(sandboxStagedDir, SandboxArtifact));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "sandbox-plugin", SandboxDeps), Path.Combine(sandboxStagedDir, SandboxDeps));

            var sandboxHome = HarnessHome.Resolve(Path.Combine(root, "sandbox-home"));
            sandboxHome.Ensure();
            var settings = HarnessSettings.Load(sandboxHome);
            settings.Sandbox = new SandboxSettings { Enabled = true };
            settings.Save(sandboxHome);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(sandboxHome, Cwd: root, PluginsDirectory: pluginsDir),
                PluginSandboxModule.CreateRuntime);
            Assert.Null(app.Composition!.Find(SandboxPackage));
            Assert.Empty(app.Ctx.Get<HarnessPluginManager>("pluginManager")!.LoadFailures);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task ReloadFailure_RestoresPriorMultiFileInstallationAndActivation()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("r2-reload-restore");
        try
        {
            var home = new HarnessHome(Path.Combine(root, "home"));
            var pluginsDir = Path.Combine(root, "plugins");
            var sourceDir = Path.Combine(root, "source");
            var brokenDir = Path.Combine(root, "broken");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(brokenDir);

            var sourceDll = Path.Combine(sourceDir, SampleArtifact);
            var sourceDeps = Path.Combine(sourceDir, SampleDeps);
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleArtifact), sourceDll);
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleDeps), sourceDeps);

            var brokenDll = Path.Combine(brokenDir, SampleArtifact);
            var brokenDeps = Path.Combine(brokenDir, SampleDeps);
            var extraDep = Path.Combine(brokenDir, "SampleExtraDep.dll");
            File.Copy(sourceDll, brokenDll);
            var depsContent = await File.ReadAllTextAsync(sourceDeps, ct);
            var patchedDeps = depsContent.Replace(
                """
                      "DryIoc.dll/6.0.0": {
                """,
                """
                      "SampleExtraDep/1.0.0": {
                        "runtime": {
                          "SampleExtraDep.dll": {}
                        }
                      },
                      "DryIoc.dll/6.0.0": {
                """,
                StringComparison.Ordinal);
            await File.WriteAllTextAsync(brokenDeps, patchedDeps, ct);
            await File.WriteAllTextAsync(extraDep, "unreadable-dep", ct);

            var host = new PluginHost();
            var composition = await Composition.StartAsync(new Context(), []);
            using var manager = new HarnessPluginManager(host, composition, home, HarnessSettings.Load(home), [], [], [], null, pluginsDir, null);

            await manager.AddAsync(sourceDll, cancellationToken: ct);
            Assert.Equal(ActivationState.Active, composition.Find(SamplePackage)?.State);

            var installedDir = Path.Combine(pluginsDir, Path.GetFileNameWithoutExtension(SampleArtifact));
            var installedDll = Path.Combine(installedDir, SampleArtifact);
            var installedDeps = Path.Combine(installedDir, SampleDeps);
            var originalDllBytes = await File.ReadAllBytesAsync(installedDll, ct);
            var originalDepsBytes = await File.ReadAllBytesAsync(installedDeps, ct);

            FileStream? windowsLock = null;
            if (OperatingSystem.IsWindows())
                windowsLock = File.Open(extraDep, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            else
                File.SetUnixFileMode(extraDep, UnixFileMode.None);

            string result;
            try
            {
                result = await manager.ReloadAsync(SamplePackage, brokenDll, cancellationToken: ct);
            }
            finally
            {
                windowsLock?.Dispose();
                if (!OperatingSystem.IsWindows() && File.Exists(extraDep))
                    File.SetUnixFileMode(extraDep, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            Assert.Contains("plugin install failed:", result, StringComparison.Ordinal);
            Assert.Contains("previous activation restore:", result, StringComparison.Ordinal);
            Assert.Contains("activated", result, StringComparison.Ordinal);
            Assert.Equal(ActivationState.Active, composition.Find(SamplePackage)?.State);
            Assert.Equal(originalDllBytes, await File.ReadAllBytesAsync(installedDll, ct));
            Assert.Equal(originalDepsBytes, await File.ReadAllBytesAsync(installedDeps, ct));
            var stagingRoot = Path.Combine(pluginsDir, PluginHost.StagingDirectoryName);
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));

            Assert.Null(await manager.DetachForExternalMutationAsync(SamplePackage, reclaimArtifact: true, ct));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task PtyHost_StopAsync_DisposesSession_AndPreservesReplacementWithSameId()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = new PtyHost();

        var disposedId = $"pty-stop-{Guid.NewGuid():N}";
        var stoppedSession = await host.StartAsync(new PtyStartInfo
        {
            FileName = TestShell.FileName,
            Arguments = TestShell.RunThenWait(TestShell.EchoAnswer("dispose"), 30),
        }, disposedId, ct);

        Assert.True(await host.StopAsync(disposedId));
        Assert.Null(host.Get(disposedId));
        Assert.Equal(PtySessionStatus.Exited, stoppedSession.Status);
        var disposedField = typeof(PtySession).GetField("_disposed", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Equal(1, Assert.IsType<int>(disposedField.GetValue(stoppedSession)));
        if (!OperatingSystem.IsWindows())
            Assert.Throws<ObjectDisposedException>(() => stoppedSession.Resize(24, 80));
        stoppedSession.Dispose();

        var reusedId = $"pty-reuse-{Guid.NewGuid():N}";
        var exitedInfo = new PtyStartInfo
        {
            FileName = TestShell.FileName,
            Arguments = [.. TestShell.Arguments, OperatingSystem.IsWindows() ? "/c" : "-c", "exit 0"],
        };
        var first = await host.StartAsync(exitedInfo, reusedId, ct);
        await first.WaitForExitAsync(ct);
        Assert.Equal(PtySessionStatus.Exited, first.Status);

        var pumpCtsField = typeof(PtySession).GetField("_pumpCts", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var pumpCts = Assert.IsType<CancellationTokenSource>(pumpCtsField.GetValue(first));
        var stopInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowStopFinish = new ManualResetEventSlim(false);
        using var registration = pumpCts.Token.Register(() =>
        {
            stopInFlight.TrySetResult();
            allowStopFinish.Wait(TimeSpan.FromSeconds(5));
        });

        var stopTask = host.StopAsync(reusedId);
        await stopInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var replacement = await host.StartAsync(new PtyStartInfo
        {
            FileName = TestShell.FileName,
            Arguments = TestShell.RunThenWait(TestShell.EchoAnswer("replacement"), 30),
        }, reusedId, ct);

        allowStopFinish.Set();
        Assert.True(await stopTask);
        Assert.Same(replacement, host.Get(reusedId));
        Assert.Equal(PtySessionStatus.Running, replacement.Status);
        Assert.True(await host.StopAsync(reusedId));
    }

    [Fact]
    public async Task ImageAttachments_ReadBounded_EnforcesLimitAbortsAtLimitPlusOneAndDetectsEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        const int limit = 64;
        const int chunkStep = 10;

        var exactPayload = Enumerable.Range(0, limit).Select(index => (byte)(index & 0xFF)).ToArray();
        using (var exactStream = new TrackingStream(exactPayload, canSeek: false, maxReadStep: chunkStep))
        {
            var exact = ImageAttachments.ReadBounded(exactStream, limit);
            Assert.False(exact.IsEmpty);
            Assert.False(exact.ExceedsLimit);
            Assert.Equal(exactPayload, exact.Bytes);
            Assert.Equal(limit, exactStream.TotalBytesRead);
        }

        var oversizedPayload = new byte[limit * 4];
        using (var syncOversized = new TrackingStream(oversizedPayload, canSeek: false, maxReadStep: chunkStep))
        {
            var result = ImageAttachments.ReadBounded(syncOversized, limit);
            Assert.Null(result.Bytes);
            Assert.False(result.IsEmpty);
            Assert.True(result.ExceedsLimit);
            Assert.Equal(limit + 1, syncOversized.TotalBytesRead);
        }

        using (var asyncOversized = new TrackingStream(oversizedPayload, canSeek: false, maxReadStep: chunkStep))
        {
            var result = await ImageAttachments.ReadBoundedAsync(asyncOversized, limit, ct);
            Assert.Null(result.Bytes);
            Assert.False(result.IsEmpty);
            Assert.True(result.ExceedsLimit);
            Assert.Equal(limit + 1, asyncOversized.TotalBytesRead);
        }

        using (var seekableOversized = new TrackingStream(oversizedPayload, canSeek: true, maxReadStep: chunkStep))
        {
            var result = await ImageAttachments.ReadBoundedAsync(seekableOversized, limit, ct);
            Assert.Null(result.Bytes);
            Assert.False(result.IsEmpty);
            Assert.True(result.ExceedsLimit);
            Assert.Equal(0, seekableOversized.TotalBytesRead);
        }

        using (var emptySync = new TrackingStream([], canSeek: false, maxReadStep: chunkStep))
        {
            var result = ImageAttachments.ReadBounded(emptySync, limit);
            Assert.Null(result.Bytes);
            Assert.True(result.IsEmpty);
            Assert.False(result.ExceedsLimit);
        }

        using (var emptyAsync = new TrackingStream([], canSeek: false, maxReadStep: chunkStep))
        {
            var result = await ImageAttachments.ReadBoundedAsync(emptyAsync, limit, ct);
            Assert.Null(result.Bytes);
            Assert.True(result.IsEmpty);
            Assert.False(result.ExceedsLimit);
        }

        using var cancelledCts = new CancellationTokenSource();
        await cancelledCts.CancelAsync();
        using var nonEmpty = new TrackingStream(exactPayload, canSeek: false, maxReadStep: chunkStep);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ImageAttachments.ReadBoundedAsync(nonEmpty, limit, cancelledCts.Token));
    }

    [Fact(Timeout = 10000)]
    public async Task PtyDaemon_CustomEndpoint_SavesRecordToCustomRunRoot_AndRecoversAcrossRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateSocketDirectory("r2d");
        var sessionId = $"pty-r2-{Guid.NewGuid():N}";
        try
        {
            var socketPath = Path.Combine(root, "dsh.sock");
            var portFile = OperatingSystem.IsWindows() ? Path.Combine(root, "dsh.port") : null;

            await using (var daemon = new PtyDaemon(new PtyHost(), socketPath, portFile))
            {
                await daemon.StartAsync(ct);
                var started = await PtyDaemonRetry.StartAsync(new PtyDaemonStartParams
                {
                    Id = sessionId,
                    FileName = TestShell.FileName,
                    Arguments = [.. TestShell.Arguments, OperatingSystem.IsWindows() ? "/c" : "-c", TestShell.EchoAnswer("revive")],
                    Rows = 24,
                    Columns = 80,
                }, socketPath, portFile, ct);
                Assert.Equal(sessionId, started.Id);

                var customRecord = PtyRecords.TryLoad(sessionId, root);
                Assert.NotNull(customRecord);
                Assert.Equal(sessionId, customRecord.Id);
                Assert.Equal(TestShell.FileName, customRecord.FileName);
                Assert.Null(PtyRecords.TryLoad(sessionId));
            }

            await using var restarted = new PtyDaemon(new PtyHost(), socketPath, portFile);
            await restarted.StartAsync(ct);
            Assert.True(await PtyDaemonRetry.Async(
                () => PtyDaemonClient.ProbeAsync(sessionId, socketPath, portFile, ct), ct));

            using var input = new CancellationWaitingStream();
            using var output = new MemoryStream();
            await PtyDaemonRetry.Async(async () =>
            {
                await PtyDaemonClient.AttachAsync(sessionId, input, output, socketPath, portFile, ct);
                return true;
            }, ct);
            Assert.Contains("revive-42", Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private sealed class TrackingStream(byte[] payload, bool canSeek, int maxReadStep) : Stream
    {
        private int _position;

        public int TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => canSeek;
        public override bool CanWrite => false;
        public override long Length => canSeek ? payload.Length : throw new NotSupportedException();
        public override long Position
        {
            get => canSeek ? _position : throw new NotSupportedException();
            set => _position = canSeek ? checked((int)value) : throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = payload.Length - _position;
            if (available <= 0)
                return 0;
            var toCopy = Math.Min(Math.Min(count, maxReadStep), available);
            Array.Copy(payload, _position, buffer, offset, toCopy);
            _position += toCopy;
            TotalBytesRead += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var available = payload.Length - _position;
            if (available <= 0)
                return ValueTask.FromResult(0);
            var toCopy = Math.Min(Math.Min(buffer.Length, maxReadStep), available);
            payload.AsSpan(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            TotalBytesRead += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancellationWaitingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
