using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Dsh.Plugins;

/** 可回收插件加载上下文:按插件路径解析依赖,支持 Unload() 后回收。
 *  解析顺序按事实而非前缀:宿主镜像(Default 可解析) → 声明共享的进共享池 → 插件目录私有副本。 */
public sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string _pluginPath;
    private readonly bool _mapManagedFiles;
    private SharedAssemblyPool? _pool;
    private HashSet<string> _sharedNames = new(StringComparer.OrdinalIgnoreCase);

    public PluginLoadContext(string pluginPath, string? name = null)
        : this(pluginPath, name, mapManagedFiles: true) { }

    internal PluginLoadContext(string pluginPath, string? name, bool mapManagedFiles)
        : base(name ?? $"dsh-plugin:{Path.GetFileNameWithoutExtension(pluginPath)}", isCollectible: true)
    {
        _pluginPath = Path.GetFullPath(pluginPath);
        _resolver = new AssemblyDependencyResolver(pluginPath);
        _mapManagedFiles = mapManagedFiles;
    }

    internal Assembly LoadManagedAssembly(string path)
    {
        if (_mapManagedFiles)
        {
            var assembly = LoadFromAssemblyPath(path);
            // Verify only the primary plugin artifact so multi-dependency loads do not open every dependency PE file.
            if (string.Equals(Path.GetFullPath(path), _pluginPath, StringComparison.OrdinalIgnoreCase)
                && InspectPe(path, readMvid: true).Mvid is { } expected
                && assembly.ManifestModule.ModuleVersionId != expected)
                throw new StaleMappedAssemblyException();
            return assembly;
        }
        using var source = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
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
