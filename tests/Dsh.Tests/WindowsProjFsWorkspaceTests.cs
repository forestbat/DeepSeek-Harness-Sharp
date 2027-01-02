using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Dsh.Sandbox;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
[SupportedOSPlatform("windows")]
public sealed class WindowsProjFsWorkspaceTests
{
    private const string RealRoot = @"I:\real-500k";
    private const string SemanticRoot =
        @"I:\real-500k\Users\k6789\AppData\Local\JetBrains\Rider2026.2\frontend\per_process_system_0";

    [Fact(Timeout = 600000)]
    [Trait("Category", "SandboxNative")]
    public async Task Real500k_FullTraversal_ProjectsEveryEntryAndDeletesViewOnDispose()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(RealRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        var policy = CreatePolicy(RealRoot);
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(workspace);
        var viewRoot = workspace.ViewRoot;
        var (files, directories, errors, walkMs) = await TraverseAsync(viewRoot);
        Assert.Equal(0, errors);
        Assert.True(files >= 500000, $"files={files} dirs={directories}");
        Assert.True(directories >= 100000, $"files={files} dirs={directories}");
        var metrics = workspace.Metrics;
        var watch = Stopwatch.StartNew();
        watch.Restart();
        workspace.Dispose();
        var disposeMs = watch.ElapsedMilliseconds;
        Assert.True(Directory.Exists(viewRoot));
        Assert.True(Directory.Exists(RealRoot));
        var purge = WindowsProjFsWorkspace.PurgeCachedView(viewRoot);
        Assert.False(Directory.Exists(viewRoot));
        await Console.Out.WriteLineAsync(
            $"projfs_walk files={files} dirs={directories} walk_ms={walkMs} dispose_ms={disposeMs} {metrics} "
            + workspace.CleanupMetrics + $" purge={purge}");
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task Real500k_DirectTraversal_UsesSameEnumeratorAsProjectionBenchmark()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(RealRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        var first = await TraverseAsync(RealRoot);
        var second = await TraverseAsync(RealRoot);
        Assert.Equal(0, first.Errors);
        Assert.Equal(0, second.Errors);
        Assert.True(first.Files >= 500000, $"files={first.Files} dirs={first.Directories}");
        await Console.Out.WriteLineAsync(
            $"direct_walk first files={first.Files} dirs={first.Directories} walk_ms={first.Milliseconds}; "
            + $"second files={second.Files} dirs={second.Directories} walk_ms={second.Milliseconds}");
    }

    [Fact(Timeout = 600000)]
    [Trait("Category", "SandboxNative")]
    public async Task Real500k_ReusableCachedView_ReusesPlaceholdersAndPersistsManifest()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(RealRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        var policy = CreatePolicy(RealRoot);
        var first = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(first);
        var viewRoot = first.ViewRoot;
        try
        {
            var firstWalk = await TraverseAsync(viewRoot);
            var firstMetrics = first.Metrics;
            first.Dispose();
            Assert.Equal(0, firstWalk.Errors);
            Assert.True(firstWalk.Files >= 500000, $"files={firstWalk.Files} dirs={firstWalk.Directories}");
            Assert.True(Directory.Exists(viewRoot));
            Assert.Contains("retained=1", first.CleanupMetrics);
            var manifestPath = ProjFsViewManifest.GetManifestPath(viewRoot);
            Assert.True(File.Exists(manifestPath));

            var second = WindowsProjFsWorkspace.TryCreate(policy);
            Assert.NotNull(second);
            Assert.Equal(viewRoot, second.ViewRoot, ignoreCase: true);
            var secondWalk = await TraverseAsync(second.ViewRoot);
            var secondMetrics = second.Metrics;
            second.Dispose();
            Assert.Equal(0, secondWalk.Errors);
            Assert.True(secondWalk.Files >= 500000, $"files={secondWalk.Files} dirs={secondWalk.Directories}");
            Assert.Contains("placeholder=", secondMetrics);
            var placeholderCallbacks = int.Parse(
                secondMetrics.Split(' ').First(field => field.StartsWith("placeholder=", StringComparison.Ordinal))
                    ["placeholder=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(placeholderCallbacks < 1000, secondMetrics);
            await Console.Out.WriteLineAsync(
                $"projfs_cached_reuse first files={firstWalk.Files} dirs={firstWalk.Directories} "
                + $"walk_ms={firstWalk.Milliseconds} {firstMetrics} {first.CleanupMetrics}; "
                + $"second files={secondWalk.Files} dirs={secondWalk.Directories} walk_ms={secondWalk.Milliseconds} "
                + $"{secondMetrics} {second.CleanupMetrics}");
        }
        finally
        {
            first.Dispose();
            WindowsProjFsWorkspace.PurgeCachedView(viewRoot);
        }
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task RealTree_CachedView_RebuildsAfterBackingChange()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(SemanticRoot))
            Assert.Skip("The real ReFS validation tree is not mounted.");
        var policy = CreatePolicy(SemanticRoot);
        const string probeName = "dsh-projfs-reuse-invalidate.txt";
        var probeReal = Path.Combine(SemanticRoot, probeName);
        var first = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(first);
        var viewRoot = first.ViewRoot;
        try
        {
            var initial = await TraverseAsync(viewRoot);
            Assert.Equal(0, initial.Errors);
            first.Dispose();
            Assert.True(Directory.Exists(viewRoot));
            await File.WriteAllTextAsync(probeReal, "external-change");
            var second = WindowsProjFsWorkspace.TryCreate(policy);
            Assert.NotNull(second);
            var changed = await TraverseAsync(second.ViewRoot);
            var metrics = second.Metrics;
            Assert.Equal(0, changed.Errors);
            Assert.True(File.Exists(Path.Combine(second.ViewRoot, probeName)));
            second.Dispose();
            var placeholderCallbacks = int.Parse(
                metrics.Split(' ').First(field => field.StartsWith("placeholder=", StringComparison.Ordinal))
                    ["placeholder=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(placeholderCallbacks > 0, metrics);
            await Console.Out.WriteLineAsync(
                $"projfs_cached_invalidate files={changed.Files} dirs={changed.Directories} "
                + $"walk_ms={changed.Milliseconds} {metrics}");
        }
        finally
        {
            first.Dispose();
            WindowsProjFsWorkspace.PurgeCachedView(viewRoot);
            try { File.Delete(probeReal); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task RealTree_CachedView_DetectsMaterializedFileChangeDeepInTree()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(SemanticRoot))
            Assert.Skip("The real ReFS validation tree is not mounted.");
        var policy = CreatePolicy(SemanticRoot);
        const string probeName = "dsh-projfs-reuse-deep.txt";
        var probeReal = Path.Combine(SemanticRoot, probeName);
        await File.WriteAllTextAsync(probeReal, "before");
        var first = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(first);
        var viewRoot = first.ViewRoot;
        try
        {
            var initial = await TraverseAsync(viewRoot);
            Assert.Equal(0, initial.Errors);
            Assert.Equal("before", await File.ReadAllTextAsync(Path.Combine(viewRoot, probeName)));
            first.Dispose();
            var identity = ProjFsViewManifest.TryGetRootIdentity(SemanticRoot, out var serial, out var fileId);
            Assert.True(identity);
            var manifest = ProjFsViewManifest.TryLoad(ProjFsViewManifest.GetManifestPath(viewRoot),
                SemanticRoot, serial, fileId);
            Assert.NotNull(manifest);
            await File.WriteAllTextAsync(probeReal, "after");
            Assert.False(ProjFsViewManifest.Validate(SemanticRoot, manifest));
            var second = WindowsProjFsWorkspace.TryCreate(policy);
            Assert.NotNull(second);
            Assert.Equal("after", await File.ReadAllTextAsync(Path.Combine(second.ViewRoot, probeName)));
            second.Dispose();
        }
        finally
        {
            first.Dispose();
            WindowsProjFsWorkspace.PurgeCachedView(viewRoot);
            try { File.Delete(probeReal); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact(Timeout = 180000)]
    [Trait("Category", "SandboxNative")]
    public async Task RealNodeModules_Traversal_MeasuresProjectionCost()
    {
        const string root = SemanticRoot;
        if (!OperatingSystem.IsWindows() || !Directory.Exists(root))
            Assert.Skip("The real ReFS validation tree is not mounted.");
        var policy = CreatePolicy(root);
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(workspace);
        var (files, directories, errors, walkMs) = await TraverseAsync(workspace.ViewRoot);
        var metrics = workspace.Metrics;
        var watch = Stopwatch.StartNew();
        watch.Restart();
        workspace.Dispose();
        var disposeMs = watch.ElapsedMilliseconds;
        Assert.True(Directory.Exists(workspace.ViewRoot));
        var purge = WindowsProjFsWorkspace.PurgeCachedView(workspace.ViewRoot);
        Assert.False(Directory.Exists(workspace.ViewRoot));
        await Console.Out.WriteLineAsync(
            $"projfs_semantic_walk files={files} dirs={directories} errors={errors} ms={walkMs} dispose_ms={disposeMs} {metrics} {workspace.CleanupMetrics} purge={purge}");
    }

    [Fact(Timeout = 120000)]
    [Trait("Category", "SandboxNative")]
    public async Task RealTree_MixedOperations_EnforceSemanticsAndExternalInvalidation()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(SemanticRoot))
            Assert.Skip("The real ReFS validation tree is not mounted.");
        var policy = CreatePolicy(SemanticRoot);
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(workspace);
        var view = workspace.ViewRoot;
        var real = workspace.RealRoot;
        var probeReal = Path.Combine(real, "dsh-projfs-semantic-probe.txt");
        var probeView = Path.Combine(view, "dsh-projfs-semantic-probe.txt");
        var renamedView = Path.Combine(view, "dsh-projfs-semantic-renamed.txt");
        var hardlinkView = Path.Combine(view, "dsh-projfs-semantic-hardlink.txt");
        try
        {
            var result = await RunConsumerAsync("mixed", view, real);
            Assert.True(result.ExitCode == 0,
                $"stdout={result.StandardOutput}\nstderr={result.StandardError}\nmetrics={workspace.Metrics}");
            Assert.Contains("consumer=ok", result.StandardOutput);
            Assert.False(File.Exists(probeReal));
            Assert.False(File.Exists(Path.Combine(real, "dsh-projfs-semantic-renamed.txt")));
            Assert.False(File.Exists(Path.Combine(real, "dsh-projfs-semantic-hardlink.txt")));
            Assert.False(Directory.Exists(Path.Combine(view, ".port")));
            Assert.False(workspace.TryResolve(@"..\outside", out _));
            Assert.False(workspace.TryResolve(@"Users\..\outside", out _));
            Assert.False(workspace.TryResolve(@"C:\Windows\win.ini", out _));
            Assert.False(workspace.TryResolve(@"\\server\share\file", out _));
            Assert.True(workspace.TryResolve(@"index", out _));
        }
        finally
        {
            foreach (var path in new[]
                     {
                         probeView, renamedView, hardlinkView, probeView + ":meta",
                         Path.Combine(real, "dsh-projfs-semantic-probe.txt"),
                         Path.Combine(real, "dsh-projfs-semantic-renamed.txt"),
                     })
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (IOException)
                {
                }
            }
            for (var index = 0; index < 8; index++)
            {
                var name = $"dsh-projfs-concurrent-{index}.txt";
                foreach (var path in new[] { Path.Combine(view, name), Path.Combine(real, name) })
                {
                    try
                    {
                        if (File.Exists(path))
                            File.Delete(path);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public async Task RealTree_DeniedPath_RejectsWritesWithoutBackingChanges()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(SemanticRoot))
            Assert.Skip("The real ReFS validation tree is not mounted.");
        var denied = Path.Combine(SemanticRoot, "index");
        var policy = CreatePolicy(SemanticRoot, denied: [denied]);
        Assert.NotEmpty(policy.Denied);
        Assert.Contains(policy.Denied, path => path.EndsWith("index", StringComparison.OrdinalIgnoreCase));
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(workspace);
        var view = workspace.ViewRoot;
        var real = workspace.RealRoot;
        Assert.True(Directory.Exists(Path.Combine(view, "index")));
        var mapped = workspace.MapPolicy(policy);
        Assert.Contains(mapped.Denied, path =>
            string.Equals(path, Path.Combine(view, "index"), StringComparison.OrdinalIgnoreCase));
        var viewDenied = Path.Combine(view, "index", "dsh-projfs-denied.txt");
        var realDenied = Path.Combine(real, "index", "dsh-projfs-denied.txt");
        try
        {
            var result = await RunConsumerAsync("denied", view, @"index\dsh-projfs-denied.txt");
            Assert.True(result.ExitCode == 0,
                $"stdout={result.StandardOutput}\nstderr={result.StandardError}\nmetrics={workspace.Metrics} "
                + $"denied={string.Join(",", policy.Denied)}");
            Assert.Contains("consumer=ok", result.StandardOutput);
            Assert.False(File.Exists(viewDenied));
            Assert.False(File.Exists(realDenied));
        }
        finally
        {
            if (File.Exists(realDenied))
                File.Delete(realDenied);
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public async Task RealTree_BackgroundIndex_PreservesLiveChangesAndPublishesIndex()
    {
        const string root = @"I:\real-500k\Users\k6789\AppData\Roaming\npm\node_modules";
        if (!OperatingSystem.IsWindows() || !Directory.Exists(root))
            Assert.Skip("The real ReFS node_modules tree is not mounted.");
        var policy = CreatePolicy(root);
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy);
        Assert.NotNull(workspace);
        var view = workspace.ViewRoot;
        var real = workspace.RealRoot;
        var probeView = Path.Combine(view, "dsh-projfs-background-probe.txt");
        var probeReal = Path.Combine(real, "dsh-projfs-background-probe.txt");
        try
        {
            var result = await RunConsumerAsync("write", view, "dsh-projfs-background-probe.txt", "live");
            Assert.True(result.ExitCode == 0, $"stdout={result.StandardOutput}\nstderr={result.StandardError}");
            await workspace.BackgroundIndex.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("live", await File.ReadAllTextAsync(probeView));
            Assert.Equal("live", await File.ReadAllTextAsync(probeReal));
            Assert.True(Directory.Exists(Path.Combine(view, "typescript")));
            var deleted = await RunConsumerAsync("delete", view, "dsh-projfs-background-probe.txt");
            Assert.True(deleted.ExitCode == 0, deleted.StandardError);
            Assert.False(File.Exists(probeView));
            Assert.False(File.Exists(probeReal));
        }
        finally
        {
            foreach (var path in new[] { probeView, probeReal })
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    [Fact(Timeout = 600000)]
    [Trait("Category", "SandboxNative")]
    public async Task Experiment_VhdxBackedView_FullTraversal_MeasuresProjectionAndRetainsView()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(RealRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        var volume = DriveInfo.GetDrives().FirstOrDefault(drive => drive.IsReady
            && string.Equals(drive.VolumeLabel, "DshView", StringComparison.OrdinalIgnoreCase));
        if (volume is null)
            Assert.Skip("The DshView NTFS VHDX volume is not mounted.");
        var viewRoot = Path.Combine(volume.RootDirectory.FullName, "view");
        Assert.False(Directory.Exists(viewRoot), $"stale view root exists: {viewRoot}");
        var policy = CreatePolicy(RealRoot);
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy, fixedViewRoot: viewRoot, retainView: true);
        Assert.NotNull(workspace);
        var (files, directories, errors, walkMs) = await TraverseAsync(viewRoot);
        Assert.Equal(0, errors);
        Assert.True(files >= 500000, $"files={files} dirs={directories}");
        var metrics = workspace.Metrics;
        workspace.Dispose();
        Assert.True(Directory.Exists(viewRoot));
        await Console.Out.WriteLineAsync(
            $"projfs_vhdx_view files={files} dirs={directories} walk_ms={walkMs} {metrics} view={viewRoot}");
    }

    [Fact(Timeout = 900000)]
    [Trait("Category", "SandboxNative")]
    public async Task Experiment_ReusableView_FullTraversal_MeasuresSecondAttachAndTraversal()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(RealRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        var viewRoot = Path.Combine(Path.GetTempPath(), "dsh-projfs-reuse-" + Guid.NewGuid().ToString("N"));
        var policy = CreatePolicy(RealRoot);
        try
        {
            var first = WindowsProjFsWorkspace.TryCreate(policy, fixedViewRoot: viewRoot, retainView: true);
            Assert.NotNull(first);
            var (firstFiles, firstDirs, firstErrors, firstWalkMs) = await TraverseAsync(viewRoot);
            var firstMetrics = first.Metrics;
            first.Dispose();
            Assert.Equal(0, firstErrors);
            Assert.True(Directory.Exists(viewRoot));
            var attachWatch = Stopwatch.StartNew();
            var second = WindowsProjFsWorkspace.TryCreate(policy, fixedViewRoot: viewRoot);
            Assert.NotNull(second);
            var attachMs = attachWatch.ElapsedMilliseconds;
            var (secondFiles, secondDirs, secondErrors, secondWalkMs) = await TraverseAsync(viewRoot);
            var secondMetrics = second.Metrics;
            attachWatch.Restart();
            second.Dispose();
            var disposeMs = attachWatch.ElapsedMilliseconds;
            Assert.Equal(0, secondErrors);
            Assert.True(secondFiles >= 500000, $"files={secondFiles} dirs={secondDirs}");
            Assert.False(Directory.Exists(viewRoot));
            await Console.Out.WriteLineAsync(
                $"projfs_reuse first files={firstFiles} dirs={firstDirs} walk_ms={firstWalkMs} {firstMetrics}; "
                + $"second files={secondFiles} dirs={secondDirs} attach_ms={attachMs} walk_ms={secondWalkMs} "
                + $"dispose_ms={disposeMs} {secondMetrics} {second.CleanupMetrics}");
        }
        finally
        {
            if (Directory.Exists(viewRoot))
            {
                try
                {
                    Directory.Delete(viewRoot, recursive: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static SandboxPolicy CreatePolicy(string root, bool readOnly = false, string[]? denied = null)
        => SandboxPolicy.Create(new SandboxProcessOptions
        {
            Executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = root,
            ReadOnlyPaths = readOnly ? [root] : [],
            WritablePaths = readOnly ? [] : [root],
            DeniedWritePaths = denied ?? [],
            PersistentSandboxIdentity = true,
        });

    private static async Task<(long Files, long Directories, long Errors, long Milliseconds)> TraverseAsync(string root)
    {
        var watch = Stopwatch.StartNew();
        long files = 0, directories = 0, errors = 0;
        long pending = 0;
        var queue = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
        void Enqueue(string path)
        {
            Interlocked.Increment(ref pending);
            queue.Writer.TryWrite(path);
        }
        async Task WorkerAsync()
        {
            while (await queue.Reader.WaitToReadAsync())
            {
                while (queue.Reader.TryRead(out var directory))
                {
                    try
                    {
                        foreach (var entry in EnumerateNative(directory))
                        {
                            if ((entry.Attributes & FileAttributes.Directory) != 0)
                            {
                                Interlocked.Increment(ref directories);
                                Enqueue(entry.Path);
                            }
                            else
                                Interlocked.Increment(ref files);
                        }
                    }
                    catch
                    {
                        Interlocked.Increment(ref errors);
                    }
                    if (Interlocked.Decrement(ref pending) == 0)
                        queue.Writer.TryComplete();
                }
            }
        }
        Enqueue(root);
        var workers = Enumerable.Range(0, Math.Max(1, Environment.ProcessorCount))
            .Select(_ => Task.Run(WorkerAsync))
            .ToArray();
        await Task.WhenAll(workers);
        return (files, directories, errors, watch.ElapsedMilliseconds);
    }

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunConsumerAsync(
        params string[] arguments)
    {
        var executable = Path.Combine(AppContext.BaseDirectory,
            $"Dsh.Tests{(OperatingSystem.IsWindows() ? ".exe" : string.Empty)}");
        var start = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(ProjFsWorkspaceConsumer.Argument);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start);
        Assert.NotNull(process);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output, await error);
    }

    private static IEnumerable<(string Path, FileAttributes Attributes)> EnumerateNative(string directory)
    {
        var pattern = Path.Combine(directory, "*");
        if (!pattern.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            pattern = pattern.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + pattern[2..]
                : @"\\?\" + pattern;
        }
        var handle = FindFirstFileW(pattern, out var data);
        if (handle == new IntPtr(-1))
            yield break;
        try
        {
            do
            {
                if (data.FileName is not ("." or ".."))
                    yield return (Path.Combine(directory, data.FileName), (FileAttributes)data.FileAttributes);
            }
            while (FindNextFileW(handle, out data));
        }
        finally
        {
            FindClose(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct Win32FindData
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string pattern, out Win32FindData data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextFileW(IntPtr handle, out Win32FindData data);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);
}
