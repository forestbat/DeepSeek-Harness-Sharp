using System.Reflection;
using System.Runtime.CompilerServices;

namespace Dsh.Plugins;

/** 一次目录扫描的结果:装载的托管插件、持有的原生句柄与逐文件跳过原因。 */
public sealed record PluginScanResult(
    IReadOnlyList<ManagedPlugin> Managed,
    IReadOnlyList<INativePlugin> Native,
    IReadOnlyList<PluginSkip> Skipped);

/** 一次托管装载的结果:登记成功的包、逐项跳过原因、共享依赖声明与持有的加载上下文。 */
public sealed record PluginLoadResult(
    IReadOnlyList<string> Packages,
    IReadOnlyList<PluginSkip> Skipped,
    IReadOnlyList<string> SharedDependencies,
    PluginLoadContext? Context);

public readonly record struct PluginCatalogLoadResult(IReadOnlyList<string> Packages, PluginScanResult Loaded);

/** 托管插件的一次装载:包名、共享依赖声明、持有它的可回收加载上下文,以及装载来源目录 (仅在 per-plugin 布局下非空,供 remove 卸载)。 */
public sealed record ManagedPlugin(
    string Package,
    PluginLoadContext Context,
    IReadOnlyList<string> SharedDependencies,
    string? InstallDirectory = null,
    string? ArtifactPath = null);

public class PluginHost
{
    public const string ManifestTypeName ="Dsh.Plugins.Generated.DshPluginManifest";
    private const string RegistrationsMethodName = "Registrations";
    private const string SharedDependenciesMethodName = "SharedDependencies";
    public const string SharedPoolDirectoryName = ".shared";

    public PluginCatalog Catalog { get; } = new();

    /** 共享程序集池:由宿主在扫描前挂接,根目录为插件目录下的 .shared。 */
    public SharedAssemblyPool? SharedPool { get; set; }

    public static string SharedPoolDirectory(string artifactPath, string? sharedRoot = null)
    {
        if (sharedRoot is not null)
            return Path.Combine(sharedRoot, SharedPoolDirectoryName);
        var directory = Path.GetDirectoryName(artifactPath)!;
        var local = Path.Combine(directory, SharedPoolDirectoryName);
        return Directory.Exists(local) ? local : Path.Combine(Path.GetDirectoryName(directory) ?? directory, SharedPoolDirectoryName);
    }

    public static PluginForm InspectForm(string? artifactPath)
    {
        if (artifactPath is null)
            return PluginForm.CompiledIn;
        artifactPath = global::Dsh.Runtime.CanonicalFilePath.Canonicalize(artifactPath);
        global::Dsh.Runtime.FilePathAccess.DemandOrdinaryFile(artifactPath, allowMissing: false);
        if (!Path.GetExtension(artifactPath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            return PluginForm.NativeLibrary;
        if (Path.GetDirectoryName(artifactPath) is { } directory
            && TypeScriptPluginManifest.ExistsIn(directory)
            && TypeScriptPluginManifest.TryRead(directory, out _) is { } manifest
            && string.Equals(manifest.Artifact, Path.GetFileName(artifactPath), StringComparison.OrdinalIgnoreCase))
            return PluginForm.CompiledTypeScript;
        try
        {
            return PluginLoadContext.InspectPe(artifactPath).HasMetadata
                ? PluginForm.ManagedAssembly
                : PluginForm.NativeLibrary;
        }
        catch (BadImageFormatException)
        {
            return PluginForm.NativeLibrary;
        }
    }

    public virtual IReadOnlyList<PluginSkip> Failures
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual string? ArtifactPath(string package)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual PluginForm? Form(string package)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual IReadOnlyList<string> DomainPackages(string package)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual bool IsFaulted(string package)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual Task RetireDomainAsync(string package, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual Task<IReadOnlyList<string>> InspectPackagesAsync(string path, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual Task<PluginCatalogLoadResult> LoadAsync(string path, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");
    public virtual Task<PluginScanResult> ScanAsync(CancellationToken cancellationToken = default)
        => throw new NotSupportedException("This plugin host does not support isolated execution.");

    /** 镜像内插件:由生成目录在模块初始化时自注册。 */
    public void RegisterCompiledIn()
    {
        foreach (var registration in DshPluginCatalogRegistry.Snapshot())
            Catalog.Register(Descriptor(registration, PluginForm.CompiledIn), registration.Create);
    }

    public void Release(PluginScanResult loaded)
    {
        var releasedContexts = new HashSet<PluginLoadContext>();
        foreach (var managed in loaded.Managed)
        {
            if (Catalog.TryDescribe(managed.Package, out var descriptor)
                && descriptor.Form == PluginForm.CompiledTypeScript
                && releasedContexts.Add(managed.Context))
                TypeScriptPluginPackage.ReleaseSharedKeyedEphemerons(managed.Context);
            Catalog.Remove(managed.Package);
        }
        foreach (var native in loaded.Native)
        {
            Catalog.Remove(native.Package);
            native.Dispose();
        }
        var contexts = new HashSet<PluginLoadContext>();
        foreach (var managed in loaded.Managed)
            if (contexts.Add(managed.Context))
            {
                SharedPool?.Release(managed.SharedDependencies);
                managed.Context.Unload();
            }
    }

    /// <summary>Reads the legacy managed plugin manifest without keeping the artifact or its managed dependencies mapped.</summary>
    public static IReadOnlyList<string> InspectManagedPackages(string path)
    {
        var preview = new PluginHost();
        var loaded = preview.TryLoad(path, mapManagedFiles: false);
        loaded.Context?.Unload();
        return loaded.Packages;
    }

    /** 从文件装载托管插件:按类型名读取插件自带的生成清单,不反射遍历插件类型。 */
    public PluginLoadResult TryLoad(string path)
    {
        try
        {
            return TryLoad(path, mapManagedFiles: true);
        }
        catch (PluginLoadContext.StaleMappedAssemblyException)
        {
            // CoreCLR's path-keyed PEImage cache can return a prior image after an in-place hot reload; fall back to stream bytes.
            return TryLoad(path, mapManagedFiles: false);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PluginLoadResult TryLoad(string path, bool mapManagedFiles)
    {
        var fullPath = Path.GetFullPath(path);
        var context = new PluginLoadContext(fullPath, name: null, mapManagedFiles);
        IReadOnlyList<string> sharedDependencies = [];
        var referencesAdded = false;
        var retained = false;
        try
        {
            var assembly = context.LoadManagedAssembly(fullPath);
            var registrations = ReadManifest(assembly, out var failure);
            if (failure is not null)
                return new PluginLoadResult([], [new PluginSkip(fullPath, failure)], [], null);
            if (registrations.Count == 0)
            {
                // Host image assemblies are not plugin-private dependencies.
                if (HostImageNames().Contains(Path.GetFileNameWithoutExtension(fullPath)))
                    return new PluginLoadResult([], [new PluginSkip(fullPath, "该程序集随宿主镜像分发,不随插件打包;请从插件目录删除")], [], null);
                return new PluginLoadResult([], [], [], null);
            }
            sharedDependencies = ReadSharedDependencies(assembly);
            context.ConfigureShared(SharedPool, sharedDependencies);
            SharedPool?.AddReferences(sharedDependencies);
            referencesAdded = true;
            var packages = new List<string>();
            var skipped = new List<PluginSkip>();
            foreach (var registration in registrations)
            {
                if (registration.DescriptorVersion != PluginDescriptor.CurrentVersion)
                {
                    skipped.Add(new PluginSkip(fullPath,
                        $"插件描述符版本 {registration.DescriptorVersion} 与宿主 {PluginDescriptor.CurrentVersion} 不兼容"));
                    continue;
                }
                try
                {
                    Catalog.Register(Descriptor(registration, PluginForm.ManagedAssembly), registration.Create);
                }
                catch (InvalidOperationException) when (Catalog.TryDescribe(registration.Package, out var existing)
                    && existing.Form == PluginForm.CompiledIn)
                {
                    // File artifacts can replace compiled-in registrations, but not another file artifact.
                    Catalog.Remove(registration.Package);
                    Catalog.Register(Descriptor(registration, PluginForm.ManagedAssembly), registration.Create);
                }
                catch (InvalidOperationException error)
                {
                    skipped.Add(new PluginSkip(fullPath, error.Message));
                    continue;
                }
                packages.Add(registration.Package);
            }
            if (packages.Count == 0)
                return new PluginLoadResult(packages, skipped, sharedDependencies, null);
            retained = true;
            return new PluginLoadResult(packages, skipped, sharedDependencies, context);
        }
        finally
        {
            if (!retained)
            {
                if (referencesAdded)
                    SharedPool?.Release(sharedDependencies);
                context.Unload();
            }
        }
    }

    /** 统一扫描插件目录:每插件一个子目录(兼容期仍读平铺并 WARN);托管进可回收上下文,原生库经 nativeBridge 登记。 */
    public PluginScanResult Scan(string directory, Func<INativePlugin, IDshPlugin>? nativeBridge)
    {
        var packages = new List<string>();
        var managed = new List<ManagedPlugin>();
        var nativePlugins = new List<INativePlugin>();
        var skipped = new List<PluginSkip>();
        if (!Directory.Exists(directory))
            return new PluginScanResult(managed, nativePlugins, skipped);
        var seenAssemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var subdirectory in Directory.EnumerateDirectories(directory).OrderBy(path => path, StringComparer.Ordinal))
        {
            if (Path.GetFileName(subdirectory) == SharedPoolDirectoryName)
                continue;
            if (TypeScriptPluginManifest.ExistsIn(subdirectory))
            {
                var typeScript = TryLoadTypeScriptPackage(subdirectory);
                skipped.AddRange(typeScript.Skipped);
                if (typeScript.Managed is { } managedPlugin)
                {
                    managed.Add(managedPlugin);
                    packages.Add(managedPlugin.Package);
                }
                continue;
            }
            foreach (var file in Directory.EnumerateFiles(subdirectory).OrderBy(path => path, StringComparer.Ordinal))
                LoadArtifact(file, subdirectory, seenAssemblies, nativeBridge, packages, managed, nativePlugins, skipped, flatLayout: false);
        }
        foreach (var file in Directory.EnumerateFiles(directory).OrderBy(path => path, StringComparer.Ordinal))
            LoadArtifact(file, directory, seenAssemblies, nativeBridge, packages, managed, nativePlugins, skipped, flatLayout: true);
        return new PluginScanResult(managed, nativePlugins, skipped);
    }

    /** Loads one `plugins/<directory>/dsh-plugin.json` compiled TypeScript package. */
    public TypeScriptPluginLoad TryLoadTypeScriptPackage(string packageDirectory)
        => TypeScriptPluginPackage.Load(this, packageDirectory);

    /** Removes known shared-framework ephemeron keys before unloading a compiled TypeScript load context. */
    public static void ReleaseTypeScriptEphemerons(PluginLoadContext context)
        => TypeScriptPluginPackage.ReleaseSharedKeyedEphemerons(context);

    private void LoadArtifact(
        string file,
        string containerDirectory,
        Dictionary<string, string> seenAssemblies,
        Func<INativePlugin, IDshPlugin>? nativeBridge,
        List<string> packages,
        List<ManagedPlugin> managed,
        List<INativePlugin> nativePlugins,
        List<PluginSkip> skipped,
        bool flatLayout)
    {
        var extension = Path.GetExtension(file);
        if (extension is not (".dll" or ".so" or ".dylib"))
            return;
        // 同名程序集散落在多个插件目录意味着类型身份分裂风险;提示作者改用共享依赖声明。
        var simpleName = Path.GetFileNameWithoutExtension(file);
        if (seenAssemblies.TryGetValue(simpleName, out var firstDirectory)
            && !string.Equals(firstDirectory, containerDirectory, StringComparison.Ordinal))
        {
            skipped.Add(new PluginSkip(file,
                $"同名程序集也存在于 {firstDirectory};若它的类型会跨插件流动(服务契约/事件载荷),"
                + "请声明 [assembly: DshSharedDependency] 并移入 .shared,否则两个插件各持一份类型"));
        }
        else
        {
            seenAssemblies[simpleName] = containerDirectory;
        }
        if (extension == ".dll" && RuntimeFeature.IsDynamicCodeSupported)
        {
            TryLoadManaged(file, packages, managed, skipped, flatLayout ? null : containerDirectory, out var handled);
            if (handled)
                return;
            // 托管装载拒绝(BadImageFormat)→ 可能是原生共享库(Windows 下同样是 .dll),继续走原生探测。
        }
        if (nativeBridge is not null)
        {
            if (TryLoadNative(file, nativeBridge, packages, nativePlugins, skipped, flatLayout, out var native))
                return;
            // 非静默:原生候选失败时给出结构化原因,不再默默跳过。
            var reason = native.Reason ?? "未知原因";
            skipped.Add(new PluginSkip(file, extension is ".so" or ".dylib"
                ? $"原生插件装载失败: {reason}"
                : $"既不是可热载的托管程序集,也不是原生插件: {reason}"));
        }
        else if (extension == ".dll")
        {
            skipped.Add(new PluginSkip(file,
                "既不是可热载的托管程序集(NativeAOT 底座),也不是原生插件(宿主未挂接原生桥): "
                + "请把它编译进镜像,或改用原生共享库"));
        }
    }

    private void TryLoadManaged(
        string file,
        List<string> packages,
        List<ManagedPlugin> managed,
        List<PluginSkip> skipped,
        string? installDirectory,
        out bool handled)
    {
        PluginLoadResult result;
        try
        {
            result = TryLoad(file);
        }
        catch (BadImageFormatException)
        {
            handled = false;   // 原生共享库(Windows 下同样是 .dll)交给原生装载
            return;
        }
        catch (Exception error)
        {
            skipped.Add(new PluginSkip(file, $"托管插件装载失败:{error.Message}"));
            handled = true;
            return;
        }
        skipped.AddRange(result.Skipped);
        handled = result.Packages.Count > 0 || result.Skipped.Count > 0;
        if (installDirectory is null && result.Packages.Count > 0)
        {
            skipped.Add(new PluginSkip(file,
                "平铺布局已废弃,将在下个版本停止扫描:请把插件及其依赖移入 plugins/<目录>/"));
        }
        var fullPath = Path.GetFullPath(file);
        foreach (var package in result.Packages)
        {
            managed.Add(new ManagedPlugin(package, result.Context!, result.SharedDependencies, installDirectory, fullPath));
            packages.Add(package);
        }
    }

    private bool TryLoadNative(
        string file,
        Func<INativePlugin, IDshPlugin> bridge,
        List<string> packages,
        List<INativePlugin> nativePlugins,
        List<PluginSkip> skipped,
        bool flatLayout,
        out NativePluginLoad load)
    {
        load = NativePluginLibrary.TryLoad(file);
        if (!load.Succeeded)
            return false;
        var captured = load;
        try
        {
            Catalog.Register(PluginDescriptor.For(load.Plugin!.Package, PluginForm.NativeLibrary), () => bridge(captured.Plugin!));
        }
        catch (InvalidOperationException error)
        {
            load.Plugin!.Dispose();
            skipped.Add(new PluginSkip(file, error.Message));
            return true;
        }
        if (flatLayout)
        {
            skipped.Add(new PluginSkip(file,
                "平铺布局已废弃,将在下个版本停止扫描:请把插件及其依赖移入 plugins/<目录>/"));
        }
        nativePlugins.Add(load.Plugin!);
        packages.Add(load.Plugin!.Package);
        return true;
    }

    /** /plugins add 的原生装载:登记到目录并返回插件句柄;失败给出结构化原因。 */
    public NativePluginLoad LoadNativePlugin(string file, Func<INativePlugin, IDshPlugin> bridge)
    {
        var load = NativePluginLibrary.TryLoad(file);
        if (!load.Succeeded)
            return load;
        var captured = load;
        try
        {
            Catalog.Register(PluginDescriptor.For(load.Plugin!.Package, PluginForm.NativeLibrary), () => bridge(captured.Plugin!));
        }
        catch (InvalidOperationException error)
        {
            load.Plugin!.Dispose();
            return NativePluginLoad.Fail(NativePluginFailureKind.DuplicatePackage, error.Message);
        }
        return load;
    }

    private static PluginDescriptor Descriptor(DshPluginRegistration registration, PluginForm form)
        => PluginDescriptor.For(registration.Package, form) with
        {
            Entry = registration.Entry,
            Version = registration.DescriptorVersion,
        };

    /** 宿主镜像(可执行文件旁)的程序集名集合:按磁盘事实判定,不按命名前缀。 */
    private static HashSet<string> HostImageNames()
        => new(
            Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string> ReadSharedDependencies(Assembly assembly)
        => assembly.GetType(ManifestTypeName)
            ?.GetMethod(SharedDependenciesMethodName, Type.EmptyTypes)
            ?.Invoke(null, null) as IReadOnlyList<string> ?? [];

    private static IReadOnlyList<DshPluginRegistration> ReadManifest(Assembly assembly, out string? failure)
    {
        failure = null;
        var method = assembly.GetType(ManifestTypeName)?.GetMethod(RegistrationsMethodName, Type.EmptyTypes);
        if (method is null)
            return [];
        try
        {
            return method.Invoke(null, null) as IReadOnlyList<DshPluginRegistration> ?? [];
        }
        catch (Exception error)
        {
            failure = $"插件清单读取失败:{error.GetBaseException().Message}";
            return [];
        }
    }
}
