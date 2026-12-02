using System.Reflection;
using System.Runtime.Loader;
using Dsh.Plugins;
using Dsh.Runtime;

namespace Dsh.Lsp;

public static class CompilerAdapterProbe
{
    public static IDisposable? TryLoad(Context context, string adapterName, out string? error)
    {
        error = null;
        var assemblyName = Path.GetFileNameWithoutExtension(adapterName);
        // 已经加载过就不再从磁盘读第二份; 但也不能因此跳过注册(宿主可能直接引用了这个 adapter)。
        var assembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(loaded => loaded.GetName().Name == assemblyName);
        if (assembly is null)
        {
            var adapter = CandidateDirectories()
                .Select(directory => Path.Combine(directory, adapterName))
                .FirstOrDefault(File.Exists);
            if (adapter is null)
                return null;
            assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(adapter);
        }

        try
        {
            var pluginType = assembly.GetTypes().FirstOrDefault(type =>
                type.Name == "Plugin" && typeof(IDshPlugin).IsAssignableFrom(type));
            if (pluginType is null)
            {
                error = $"{adapterName} does not contain a plugin entry point";
                return null;
            }

            return ((IDshPlugin)Activator.CreateInstance(pluginType)!).Apply(context, null);
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return null;
        }
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        yield return AppContext.BaseDirectory;
        yield return Path.Combine(AppContext.BaseDirectory, "plugins");
        yield return Path.Combine(AppContext.BaseDirectory, "plugins", "lsp-python");
        yield return Path.Combine(AppContext.BaseDirectory, "Dsh.Lsp.Python");
    }
}
