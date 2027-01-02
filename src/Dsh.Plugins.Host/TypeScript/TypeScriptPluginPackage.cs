#pragma warning disable SHARPTS_HOSTING001

using System.Runtime.CompilerServices;
using SharpTS.Hosting;

namespace Dsh.Plugins;

/** Result of loading one compiled TypeScript package directory. */
public sealed record TypeScriptPluginLoad(ManagedPlugin? Managed, IReadOnlyList<PluginSkip> Skipped)
{
    public static TypeScriptPluginLoad Skip(string file, string reason)
        => new(null, [new PluginSkip(file, reason)]);
}

internal static class TypeScriptPluginPackage
{
    public static TypeScriptPluginLoad Load(PluginHost host, string packageDirectory)
    {
        var directory = Path.GetFullPath(packageDirectory);
        var manifestFile = TypeScriptPluginManifest.PathIn(directory);
        var manifest = TypeScriptPluginManifest.TryRead(directory, out var failure);
        if (manifest is null)
            return TypeScriptPluginLoad.Skip(manifestFile, failure ?? "invalid TypeScript plugin manifest");
        if (!RuntimeFeature.IsDynamicCodeSupported)
            return TypeScriptPluginLoad.Skip(manifestFile,
                "编译型 TypeScript 插件需要可回收 ALC 与 hosted runtime, 当前 NativeAOT 宿主不支持");
        var artifactPath = Path.GetFullPath(Path.Combine(directory, manifest.Artifact));
        var context = new PluginLoadContext(artifactPath, null, mapManagedFiles: true, probePluginDirectory: true);
        var retained = false;
        var registered = false;
        try
        {
            var assembly = context.LoadManagedAssembly(artifactPath);
            var hosted = assembly.GetCustomAttributes(typeof(SharpTSHostedProgramAttribute), inherit: false).Length > 0;
            if (!hosted && FindFallbackMain(assembly) is null)
                return TypeScriptPluginLoad.Skip(artifactPath,
                    "制品不是 SharpTS hosted TypeScript 插件(缺少 SharpTSHostedProgramAttribute)且缺少 $Program.Main 入口");
            var descriptor = PluginDescriptor.For(manifest.Package, PluginForm.CompiledTypeScript) with
            {
                Entry = manifest.Entry,
            };
            Register(host, descriptor, () => TypeScriptPluginFactory.Create(manifest.Package, manifest, assembly),
                artifactPath, out var skipped);
            if (skipped is not null)
                return TypeScriptPluginLoad.Skip(artifactPath, skipped);
            registered = true;
            retained = true;
            var managed = new ManagedPlugin(manifest.Package, context, [], directory, artifactPath);
            return new TypeScriptPluginLoad(managed, []);
        }
        catch (BadImageFormatException error)
        {
            return TypeScriptPluginLoad.Skip(artifactPath, $"TypeScript 插件制品不是托管程序集: {error.Message}");
        }
        catch (Exception error)
        {
            return TypeScriptPluginLoad.Skip(artifactPath, $"TypeScript 插件装载失败: {error.Message}");
        }
        finally
        {
            if (!retained)
            {
                if (registered)
                    host.Catalog.Remove(manifest.Package);
                context.Unload();
            }
        }
    }

    private static void Register(PluginHost host, PluginDescriptor descriptor, Func<IDshPlugin> create,
        string artifactPath, out string? skipped)
    {
        skipped = null;
        try
        {
            host.Catalog.Register(descriptor, create);
        }
        catch (InvalidOperationException) when (host.Catalog.TryDescribe(descriptor.Package, out var existing)
            && existing.Form == PluginForm.CompiledIn)
        {
            host.Catalog.Remove(descriptor.Package);
            host.Catalog.Register(descriptor, create);
        }
        catch (InvalidOperationException error)
        {
            skipped = $"{error.Message} ({artifactPath})";
        }
    }

    private static System.Reflection.MethodInfo? FindFallbackMain(System.Reflection.Assembly assembly)
        => assembly.GetType("$Program")?.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .FirstOrDefault(method => method.Name == "Main"
                && (method.GetParameters().Length == 0
                    || method.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(string[])));

}
