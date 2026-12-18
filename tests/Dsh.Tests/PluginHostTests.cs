using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Ide.Bridge;
using Dsh.Runtime;
using Dsh.Runtime.Composition;
using Dsh.Runtime.Events;
using Dsh.Plugins;
using Dsh.Plugins.Generator;
using Dsh.Ide;
using Dsh.Agent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

[assembly: DshPlugin("test/local")]

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class PluginHostTests
{
    private const string SampleArtifact = "Dsh.ManagedPluginSample.dll";
    private const string SamplePackage = "test/local";

    [Fact]
    public void ManagedInspectionReleasesTheArtifactWithoutWaitingForCollection()
    {
        var root = TempTree.CreateDirectory("plugin-inspection");
        var artifact = Path.Combine(root, SampleArtifact);
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleArtifact), artifact);

            Assert.Equal(new[] { SamplePackage }, PluginHost.InspectManagedPackages(artifact));

            using var writable = File.Open(artifact, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.True(writable.Length > 0);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact]
    public async Task ReloadKeepsTheInstalledArtifactWhileItsOldLoadContextIsReferenced()
    {
        var root = TempTree.CreateDirectory("plugin-reload");
        try
        {
            var home = new HarnessHome(root);
            var plugins = Path.Combine(root, "plugins");
            var source = Path.Combine(root, SampleArtifact);
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleArtifact), source);
            var host = new PluginHost();
            var composition = await Composition.StartAsync(new Context(), []);
            using var manager = new HarnessPluginManager(host, composition, home, HarnessSettings.Load(home), [], [], [], null, plugins, null);
            await manager.AddAsync(source, cancellationToken: TestContext.Current.CancellationToken);
            AssertSampleActive(composition);
            var installed = Path.Combine(plugins, Path.GetFileNameWithoutExtension(SampleArtifact), SampleArtifact);
            var originalLength = new FileInfo(installed).Length;
            await File.AppendAllTextAsync(source, "replacement payload", TestContext.Current.CancellationToken);

            var (retainedFactory, context) = RetainSampleFactory(host);
            try
            {
                var result = await manager.ReloadAsync(SamplePackage, source, cancellationToken: TestContext.Current.CancellationToken);
                var retry = await manager.ReloadAsync(SamplePackage, source, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Contains("still referenced", result);
                Assert.Contains("still referenced", retry);
                Assert.Contains("leaked", manager.Describe(SamplePackage));
                Assert.Equal(originalLength, new FileInfo(installed).Length);
            }
            finally { retainedFactory.Value = null; }

            Assert.True(PluginUnloader.WaitForCollection(context, out var report), report);
            var recovered = await manager.ReloadAsync(SamplePackage, source, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("reloaded", recovered);
            AssertSampleActive(composition);
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(installed));
            Assert.Null(await manager.DetachForExternalMutationAsync(
                SamplePackage,
                reclaimArtifact: true,
                cancellationToken: TestContext.Current.CancellationToken));
        }
        finally { TempTree.Delete(root); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (StrongBox<Func<IDshPlugin>?> Factory, WeakReference Context) RetainSampleFactory(PluginHost host)
    {
        Assert.True(host.Catalog.TryGet(SamplePackage, out var factory));
        var context = AssemblyLoadContext.GetLoadContext(factory!.Method.DeclaringType!.Assembly);
        return (new StrongBox<Func<IDshPlugin>?>(factory), new WeakReference(context, trackResurrection: true));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertSampleActive(Composition composition)
        => Assert.Equal(ActivationState.Active, composition.Find(SamplePackage)?.State);

    [Fact]
    public async Task KnownArtifactReloadDoesNotRequireDiscoveringNewFiles()
    {
        var root = TempTree.CreateDirectory("plugin-reconcile");
        var signal = TestContext.Current.CancellationToken;
        try
        {
            var home = new HarnessHome(root);
            var plugins = Path.Combine(root, "plugins");
            var directory = Directory.CreateDirectory(Path.Combine(plugins, Path.GetFileNameWithoutExtension(SampleArtifact)));
            File.Copy(Path.Combine(AppContext.BaseDirectory, SampleArtifact), Path.Combine(directory.FullName, SampleArtifact));
            var host = new PluginHost();
            var composition = await Composition.StartAsync(new Context(), []);
            using var manager = new HarnessPluginManager(host, composition, home, HarnessSettings.Load(home), [], [], [], null, plugins, null);

            await manager.SynchronizeWithDiskAsync(signal, discoverArtifacts: false);
            Assert.Null(composition.Find(SamplePackage));
            await manager.SynchronizeWithDiskAsync(signal);
            Assert.Equal(ActivationState.Active, composition.Find(SamplePackage)?.State);
            Assert.Null(await manager.DetachForExternalMutationAsync(SamplePackage, reclaimArtifact: true, signal));
            Assert.Null(composition.Find(SamplePackage));

            await manager.SynchronizeWithDiskAsync(signal, discoverArtifacts: false);

            Assert.Equal(ActivationState.Active, composition.Find(SamplePackage)?.State);
            await manager.DetachForExternalMutationAsync(SamplePackage, reclaimArtifact: true, signal);
        }
        finally { TempTree.Delete(root); }
    }

    [Fact]
    public async Task RegisterCompiledIn_RegistersDefinitionAndActivates()
    {
        TestPlugin.Applied = false;
        var host = new PluginHost();
        host.RegisterCompiledIn();

        Assert.True(host.Catalog.TryDescribe("test/local", out var descriptor));
        Assert.Equal(PluginForm.CompiledIn, descriptor.Form);
        Assert.True(host.Catalog.TryCreateDefinition("test/local", out var definition));

        var web = Assert.Single(host.Catalog.Descriptors, entry => entry.Entry == "web");
        Assert.Equal("@deepseek-ai/dsh-web-bridge", web.Package);
        Assert.True(host.Catalog.TryGet(web.Package, out var createWeb));
        Assert.IsType<Dsh.WebBridge.Plugin>(createWeb());
        Assert.True(host.Catalog.TryDescribe("@deepseek-ai/dsh-fleet", out _));
        Assert.Contains(host.Catalog.Descriptors, entry => entry.Package == "@deepseek-ai/dsh-tool-web");

        var ctx = new Context();
        var activation = ctx.Plugin(definition!);
        await activation.WaitAsync();
        Assert.True(TestPlugin.Applied);
        Assert.Equal(ActivationState.Active, activation.State);
    }

    [Fact(Timeout = 5000)]
    public async Task DisabledWebBridgePlugin_CannotResolveOrRunWebEntry()
    {
        var root = TempTree.CreateSocketDirectory("wpo");
        try
        {
            var home = Dsh.Boot.HarnessHome.Resolve(root);
            var settings = Dsh.Boot.HarnessSettings.Load(home);
            settings.Plugins["@deepseek-ai/dsh-web-bridge"] = new Dsh.Plugins.PluginSetting { Enabled = false };
            settings.SavePlugins(home);
            using var app = await Dsh.Boot.ConfigBoot.Compose(new Dsh.Boot.HarnessOptions(home, Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            Assert.Null(app.Composition!.Find("@deepseek-ai/dsh-web-bridge"));
            Assert.Null(app.Ctx.Get(Dsh.WebBridge.WebBridgeRuntime.ServiceName, false));
            var failure = await Assert.ThrowsAsync<RuntimeException>(() => app.RunEntrypointAsync(
                "web", new Dsh.Boot.PluginEntrypointOptions(home, root,
                    Arguments: [Dsh.WebBridge.WebBridgeCommand.PortOption, "0"]), TestContext.Current.CancellationToken));
            Assert.Equal("ENTRYPOINT_NOT_ACTIVE", failure.Code);
            Assert.False(File.Exists(Dsh.WebBridge.WebBridgeEndpoint.PortFile(root)));
            Assert.False(File.Exists(Dsh.WebBridge.WebBridgeEndpoint.TokenFile(root)));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceBackend_DeactivationClosesOwnedLinksWithoutIdeButKeepsHostSessions(bool unloadWorkspace)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await HarnessHostFixture.CreateAsync("fpl", ct);
        await server.StopHostAsync();
        await server.Environment.App.Composition!.Find("@deepseek-ai/dsh-ide")!.DeactivateAsync();
        await server.StartHostAsync(ct);
        var host = new PluginHost();
        host.RegisterCompiledIn();
        Assert.True(host.Catalog.TryCreateDefinition("@deepseek-ai/dsh-workspace", out var workspaceDefinition));
        Assert.True(host.Catalog.TryCreateDefinition("@deepseek-ai/dsh-fleet", out var definition));
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", server.Root);
        // fleet 在 Apply 里把自己的会话工具注册到 ToolRuntime, 所以这两个依赖得先就位。
        Assert.True(host.Catalog.TryCreateDefinition("@deepseek-ai/dsh-core", out var coreDefinition));
        Assert.True(host.Catalog.TryCreateDefinition("@deepseek-ai/dsh-agent", out var agentDefinition));
        await ctx.Plugin(coreDefinition!).WaitAsync();
        await ctx.Plugin(agentDefinition!).WaitAsync();
        var workspaceActivation = ctx.Plugin(workspaceDefinition!);
        await workspaceActivation.WaitAsync();
        var activation = ctx.Plugin(definition!);
        await activation.WaitAsync();
        Assert.Equal(ActivationState.Active, activation.State);
        Assert.Null(ctx.Get<IEditorService>(IEditorService.ServiceName, false));
        var registry = Assert.IsType<WorkspaceService>(ctx.Get(WorkspaceService.ServiceName));
        var provider = Assert.IsType<Dsh.Fleet.FleetService>(ctx.Get<IWorkspaceProvider>(IWorkspaceProvider.ServiceName));
        var services = provider.Create(new Dsh.Boot.HarnessHome(server.Root), "workspace-plugin-test");
        var client = services.CreateClient();
        client.Start();
        var lease = await Assert.Single(client.Machines).WaitConnectedAsync(ct);
        Assert.Null(lease.Client.GetCapability<IRemoteEditors>());
        var session = await lease.Client.CreateSessionAsync(server.Root, ct);
        try
        {
            await (unloadWorkspace ? workspaceActivation : activation).DeactivateAsync();
            Assert.True(lease.Lifetime.IsCancellationRequested);
            Assert.Null(ctx.Get(Dsh.Fleet.FleetService.ServiceName, false));
            Assert.Null(ctx.Get<IWorkspaceProvider>(IWorkspaceProvider.ServiceName, false));
            Assert.Throws<ObjectDisposedException>(() => services.CreateClient());
            await client.DisposeAsync();
            provider.Dispose();
            if (unloadWorkspace)
                Assert.Throws<ObjectDisposedException>(() => registry.Register(ctx, provider));
            var observer = await server.ConnectAsync("after-fleet-unload", ct);
            Assert.Contains(await observer.ListHostSessionsAsync(ct), item => item.SessionId == session.Id);
            if (!unloadWorkspace)
            {
                activation = ctx.Plugin(definition!);
                await activation.WaitAsync();
                var replacement = Assert.IsType<Dsh.Fleet.FleetService>(ctx.Get<IWorkspaceProvider>(IWorkspaceProvider.ServiceName));
                Assert.NotSame(provider, replacement);
                await using var restored = replacement.Create(new Dsh.Boot.HarnessHome(server.Root), "workspace-plugin-reload").CreateClient();
                restored.Start();
                var restoredLease = await Assert.Single(restored.Machines).WaitConnectedAsync(ct);
                Assert.Contains(await restoredLease.Client.ListHostSessionsAsync(ct), item => item.SessionId == session.Id);
            }
        }
        finally
        {
            await activation.DeactivateAsync();
            await workspaceActivation.DeactivateAsync();
        }
    }

    [Fact(Timeout = 5000)]
    public async Task WebBridgePlugin_DeactivationStopsServerAndRemovesCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateSocketDirectory("wpl");
        var app = await Dsh.Boot.ConfigBoot.Compose(new Dsh.Boot.HarnessOptions(new Dsh.Boot.HarnessHome(root), Cwd: root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        var ctx = app.Ctx;
        var activation = Assert.IsType<PluginActivation>(app.Composition!.Find("@deepseek-ai/dsh-web-bridge"));
        Assert.Equal(ActivationState.Active, activation.State);
        var runtime = Assert.IsType<Dsh.WebBridge.WebBridgeRuntime>(ctx.Get(Dsh.WebBridge.WebBridgeRuntime.ServiceName));
        ctx.Provide(Dsh.WebBridge.WebBridgeRuntime.ApplicationServiceName, new Dsh.WebBridge.WebBridgeApplication());
        string? startedHome = null;
        var options = new Dsh.Boot.PluginEntrypointOptions(new Dsh.Boot.HarnessHome(root), root,
            StartLocalHost: (home, _) =>
            {
                startedHome = home;
                return Task.CompletedTask;
            },
            Arguments: [Dsh.WebBridge.WebBridgeCommand.PortOption, "0"]);
        try
        {
            var run = app.RunEntrypointAsync("web", options, ct);
            await WebSocketRpc.WaitForAsync(() => File.Exists(Dsh.WebBridge.WebBridgeEndpoint.PortFile(root)));
            Assert.Equal(root, startedHome);
            Assert.True(File.Exists(Dsh.WebBridge.WebBridgeEndpoint.TokenFile(root)));
            var port = int.Parse(await File.ReadAllTextAsync(Dsh.WebBridge.WebBridgeEndpoint.PortFile(root), ct),
                System.Globalization.CultureInfo.InvariantCulture);
            await activation.DeactivateAsync();
            Assert.Equal(0, await run);
            Assert.False(File.Exists(Dsh.WebBridge.WebBridgeEndpoint.PortFile(root)));
            Assert.False(File.Exists(Dsh.WebBridge.WebBridgeEndpoint.TokenFile(root)));
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            Assert.Null(ctx.Get(Dsh.WebBridge.WebBridgeRuntime.ServiceName, false));
            Assert.Throws<ObjectDisposedException>(() =>
            {
                _ = runtime.RunAsync(new Dsh.WebBridge.WebBridgeOptions(root, 0), (_, _) => Task.FromResult(0), ct);
            });
        }
        finally
        {
            await activation.DeactivateAsync();
            app.Dispose();
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void Register_DuplicatePackage_ThrowsAndKeepsFirst()
    {
        var host = new PluginHost();
        host.Catalog.Register(PluginDescriptor.For("dup/pkg", PluginForm.ManagedAssembly), () => new TestPlugin());

        var error = Assert.Throws<InvalidOperationException>(() =>
            host.Catalog.Register(PluginDescriptor.For("dup/pkg", PluginForm.NativeLibrary), () => new TestPlugin()));

        Assert.Contains("dup/pkg", error.Message);
        Assert.True(host.Catalog.TryDescribe("dup/pkg", out var descriptor));
        Assert.Equal(PluginForm.ManagedAssembly, descriptor.Form);
    }

    [Fact]
    public void Scan_LoadsPluginFromPerPackageSubdirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-scan-{Guid.NewGuid():N}");
        // 被扫描的必须是真正的插件产物: 测试程序集自己已经在 Default 上下文里跑着, 再装一份也无法回收。
        var pluginDir = Path.Combine(root, "plugins", "Dsh.ManagedPluginSample");
        Directory.CreateDirectory(pluginDir);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll"),
            Path.Combine(pluginDir, "Dsh.ManagedPluginSample.dll"));
        var weak = ScanPerPackageAndUnload(pluginDir);
        try
        {
            // Windows 上被装载的程序集持有内存映射(ERROR_ACCESS_DENIED),必须先回收 ALC 才能删目录。
            Assert.True(PluginUnloader.WaitForCollection(weak, out var report, maxRounds: 60), report);
        }
        finally
        {
            // ALC 回收后仍可能有加载器残留句柄(Windows 上被映射的 DLL 无法立即删除); 清理失败不应让用例失败。
            TempTree.Delete(root);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ScanPerPackageAndUnload(string pluginDir)
    {
        var host = new PluginHost();
        var result = host.Scan(Path.GetDirectoryName(pluginDir)!, null);
        Assert.Contains(result.Managed, plugin => plugin.Package == "test/local");
        Assert.DoesNotContain(result.Skipped, skip => skip.Reason.Contains("平铺"));
        return PluginUnloader.Unload(Assert.Single(result.Managed).Context);
    }

    [Fact]
    public void Scan_FlatLayoutStillLoadsButWarns()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-scan-{Guid.NewGuid():N}");
        var pluginsDir = Path.Combine(root, "plugins");
        Directory.CreateDirectory(pluginsDir);
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll"),
            Path.Combine(pluginsDir, "Dsh.ManagedPluginSample.dll"));
        var weak = ScanFlatAndUnload(pluginsDir);
        try
        {
            Assert.True(PluginUnloader.WaitForCollection(weak, out var report, maxRounds: 60), report);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ScanFlatAndUnload(string pluginsDir)
    {
        var host = new PluginHost();
        var result = host.Scan(pluginsDir, null);
        Assert.Contains(result.Managed, plugin => plugin.Package == "test/local");
        Assert.Contains(result.Skipped, skip => skip.Reason.Contains("平铺"));
        return PluginUnloader.Unload(Assert.Single(result.Managed).Context);
    }

    [Fact]
    public void SharedPool_LoadsOnceAndRejectsMajorVersionMismatch()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-pool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var pool = new SharedAssemblyPool(root);
            var source = typeof(ToolRuntime).Assembly.Location;
            var name = typeof(ToolRuntime).Assembly.GetName();

            var first = pool.ResolveOrLoad(name, () => source);
            var second = pool.ResolveOrLoad(name, () => throw new InvalidOperationException("must not reload"));
            Assert.Same(first, second);

            var conflict = new AssemblyName(name.Name!) { Version = new Version(999, 0) };
            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                _ = pool.ResolveOrLoad(conflict, () => source);
            });
            Assert.Contains(name.Name!, error.Message);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void DependencyDllReplacement_BypassesStalePeCacheEvenWhenPrimaryMvidMatches()
    {
        var root = TempTree.CreateDirectory("plugin-dep-reload");
        try
        {
            var depPath = Path.Combine(root, "DepSample.dll");
            var pluginPath = Path.Combine(root, "PrimaryDepPlugin.dll");
            EmitLibrary(depPath, "DepSample", """public static class DepBanner { public static string Text => "dep-v1"; }""", [], false);
            var pluginSource = """
                using System;
                using Dsh.Plugins;
                using Dsh.Runtime;

                [assembly: DshPlugin("test/dep-reload")]

                namespace SampleDepPlugin;

                public sealed class Plugin : IDshPlugin
                {
                    public string[] Inject => [];

                    public IDisposable Apply(Context ctx, object? config)
                    {
                        ctx.SetOwn("depValue", DepBanner.Text);
                        return new Scope();
                    }

                    private sealed class Scope : IDisposable
                    {
                        public void Dispose() { }
                    }
                }
                """;
            MetadataReference[] refs =
            [
                MetadataReference.CreateFromFile(typeof(IDshPlugin).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Context).Assembly.Location),
                MetadataReference.CreateFromFile(depPath),
            ];
            EmitLibrary(pluginPath, "PrimaryDepPlugin", pluginSource, refs, true);
            File.WriteAllText(Path.Combine(root, "PrimaryDepPlugin.deps.json"), """
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0" },
                  "targets": {
                    ".NETCoreApp,Version=v11.0": {
                      "DepSample/1.0.0": { "runtime": { "DepSample.dll": {} } }
                    }
                  },
                  "libraries": {
                    "DepSample/1.0.0": { "type": "project", "serviceable": false, "sha512": "" }
                  }
                }
                """);

            (string? firstValue, WeakReference firstWeak) = LoadApplyAndUnloadDependencyValue(pluginPath);
            Assert.Equal("dep-v1", firstValue);
            Assert.True(PluginUnloader.WaitForCollection(firstWeak, out var firstReport, maxRounds: 60), firstReport);

            var depReplacement = Path.Combine(root, "DepSample.v2.dll");
            EmitLibrary(depReplacement, "DepSample", """public static class DepBanner { public static string Text => "dep-v2"; }""", [], false);
            File.Move(depReplacement, depPath, overwrite: true);

            (string? secondValue, WeakReference secondWeak) = LoadApplyAndUnloadDependencyValue(pluginPath);
            Assert.Equal("dep-v2", secondValue);
            Assert.True(PluginUnloader.WaitForCollection(secondWeak, out var secondReport, maxRounds: 60), secondReport);
        }
        finally { TempTree.Delete(root); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string? Value, WeakReference Context) LoadApplyAndUnloadDependencyValue(string pluginPath)
    {
        var host = new PluginHost();
        var result = host.TryLoad(pluginPath);
        Assert.Contains("test/dep-reload", result.Packages);
        Assert.True(host.Catalog.TryGet("test/dep-reload", out var factory));
        var context = new Context();
        using var scope = factory!().Apply(context, null);
        return (context.GetProp("depValue") as string, PluginUnloader.Unload(result.Context!));
    }

    private static void EmitLibrary(
        string outputPath,
        string assemblyName,
        string source,
        IEnumerable<MetadataReference> extraReferences,
        bool runPluginGenerator)
    {
        var trusted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => !string.IsNullOrEmpty(path))
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            trusted.Concat(extraReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        if (runPluginGenerator)
        {
            CSharpGeneratorDriver.Create(new DshPluginCatalogGenerator())
                .RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var diagnostics);
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            compilation = (CSharpCompilation)updated;
        }
        var emit = compilation.Emit(outputPath);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    }

    [Fact]
    public async Task ActivePackageIdentities_CachesResultAndInvalidatesOnStateChange()
    {
        const string package = "test/identities-cache";
        var root = TempTree.CreateDirectory("plugin-identities-cache");
        try
        {
            var home = new HarnessHome(root);
            var plugins = Path.Combine(root, "plugins");
            var host = new PluginHost();
            var factoryCalls = 0;
            host.Catalog.Register(PluginDescriptor.For(package, PluginForm.CompiledIn), () =>
            {
                Interlocked.Increment(ref factoryCalls);
                return new CacheProbePlugin();
            });
            var composition = await Composition.StartAsync(new Context(), [new PluginEntry(host.Catalog.CreateDefinition(package), null)]);
            using var manager = new HarnessPluginManager(host, composition, home, HarnessSettings.Load(home), [], [], [], null, plugins, null);

            var callsBefore = Volatile.Read(ref factoryCalls);
            var first = manager.ActivePackageIdentities();
            var callsAfterFirst = Volatile.Read(ref factoryCalls);
            Assert.Contains(first, item => item.Name == package);
            Assert.Equal(callsBefore + 1, callsAfterFirst);

            for (var index = 0; index < 5; index++)
            {
                var cached = manager.ActivePackageIdentities();
                Assert.Same(first, cached);
            }
            Assert.Equal(callsAfterFirst, Volatile.Read(ref factoryCalls));

            await manager.DisableAsync(package);
            var afterDisable = manager.ActivePackageIdentities();
            Assert.DoesNotContain(afterDisable, item => item.Name == package);

            await manager.EnableAsync(package);
            var afterEnable = manager.ActivePackageIdentities();
            Assert.Contains(afterEnable, item => item.Name == package);

            manager.Dispose();
            host.Catalog.Remove(package);
        }
        finally { TempTree.Delete(root); }
    }

    private sealed class CacheProbePlugin : IDshPlugin
    {
        public string[] Inject => [];

        public IDisposable Apply(Context ctx, object? config) => new NoopDisposable();

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }
}

public sealed record ThirdPartyNotification(string Text) : INotification
{
    public static string EventName => "third-party/notification";
}

[Collection(SerialProcessCollection.Name)]
public sealed class TestPlugin : IDshPlugin
{
    public static bool Applied { get; set; }
    public static string? ReceivedText { get; set; }

    public string[] Inject => [];

    public IDisposable Apply(Context ctx, object? config)
    {
        Applied = true;
        ctx.On<ThirdPartyNotification>(notification => ReceivedText = notification.Text);
        ctx.Emit(new ThirdPartyNotification("third-party-hello"));
        return new NoopDisposable();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

