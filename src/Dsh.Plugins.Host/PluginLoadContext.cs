using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Dsh.Plugins;

/** 可回收插件加载上下文:按插件路径解析依赖,支持 Unload() 后回收。
 *  解析顺序按事实而非前缀:宿主镜像(Default 可解析) → 声明共享的进共享池 → 插件目录私有副本。 */
public sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly ConcurrentDictionary<string, Guid> LoadedPathMvids = new(PathComparer);
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string _pluginPath;
    private readonly bool _mapManagedFiles;
    private readonly bool _probePluginDirectory;
    private SharedAssemblyPool? _pool;
    private HashSet<string> _sharedNames = new(StringComparer.OrdinalIgnoreCase);

    public PluginLoadContext(string pluginPath, string? name = null)
        : this(pluginPath, name, mapManagedFiles: true) { }

    internal PluginLoadContext(string pluginPath, string? name, bool mapManagedFiles, bool probePluginDirectory = false)
        : base(name ?? $"dsh-plugin:{Path.GetFileNameWithoutExtension(pluginPath)}", isCollectible: true)
    {
        _pluginPath = Path.GetFullPath(pluginPath);
        _resolver = new AssemblyDependencyResolver(pluginPath);
        _mapManagedFiles = mapManagedFiles;
        _probePluginDirectory = probePluginDirectory;
    }

    internal Assembly LoadManagedAssembly(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!_mapManagedFiles)
            return LoadFromStreamPath(fullPath);
        // CoreCLR's path-keyed PE cache retains the first mapped MVID, so load replaced plugins and dependencies from stream instead.
        if (LoadedPathMvids.TryGetValue(fullPath, out var mappedMvid)
            && InspectPe(fullPath, readMvid: true).Mvid is { } currentMvid
            && currentMvid != mappedMvid)
            return LoadFromStreamPath(fullPath);
        var assembly = LoadFromAssemblyPath(fullPath);
        var loadedMvid = assembly.ManifestModule.ModuleVersionId;
        LoadedPathMvids.TryAdd(fullPath, loadedMvid);
        if (PathComparer.Equals(fullPath, _pluginPath)
            && InspectPe(fullPath, readMvid: true).Mvid is { } expected
            && expected != loadedMvid)
            throw new StaleMappedAssemblyException();
        return assembly;
    }

    private Assembly LoadFromStreamPath(string fullPath)
    {
        using var source = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return LoadFromStream(source);
    }

    internal static (bool HasMetadata, Guid? Mvid) InspectPe(string path, bool readMvid = false)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var image = new PEReader(stream);
        if (!image.HasMetadata)
            return (false, null);
        if (!readMvid)
            return (true, null);
        var metadata = image.GetMetadataReader();
        return (true, metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
    }

    internal sealed class StaleMappedAssemblyException : Exception;

    /** 清单读出后调用:声明共享的依赖名进共享池解析,其余维持目录私有。 */
    internal void ConfigureShared(SharedAssemblyPool? pool, IEnumerable<string> sharedNames)
    {
        _pool = pool;
        _sharedNames = new HashSet<string>(sharedNames, StringComparer.OrdinalIgnoreCase);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (name is null)
            return null;
        // Host contracts keep their Default identity.
        if (ResolveHostAssembly(assemblyName) is { } host)
            return host;
        if (_pool is not null && _sharedNames.Contains(name))
            return _pool.ResolveOrLoad(assemblyName, () => _resolver.ResolveAssemblyToPath(assemblyName));
        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        if (path is null && _probePluginDirectory)
        {
            var candidate = Path.Combine(Path.GetDirectoryName(_pluginPath)!, $"{name}.dll");
            if (File.Exists(candidate))
                path = candidate;
        }
        return path is null ? null : LoadManagedAssembly(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
    }

    internal static Assembly? ResolveHostAssembly(AssemblyName assemblyName)
    {
        try
        {
            return Default.LoadFromAssemblyName(assemblyName);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

}
