#pragma warning disable SHARPTS_HOSTING001

using System.Reflection;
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
            if (assembly.GetCustomAttributes(typeof(SharpTSHostedProgramAttribute), inherit: false).Length == 0)
                return TypeScriptPluginLoad.Skip(artifactPath,
                    "制品不是 SharpTS hosted TypeScript 插件(缺少 SharpTSHostedProgramAttribute)");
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

    /**
     * SharpTS main stores typeof(Task<object>) as a key in a static ConditionalWeakTable.
     * An ephemeron whose key outlives the collectible ALC keeps its value (and therefore the ALC) alive forever.
     * Removing that known shared key before unload breaks the path that would otherwise root the load context.
     */
    public static void ReleaseSharedKeyedEphemerons(PluginLoadContext context)
    {
        try
        {
            var sharedKeys = new object[] { typeof(Task<object>) };
            foreach (var assembly in context.Assemblies)
            {
                foreach (var type in assembly.GetTypes())
                foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!field.FieldType.IsGenericType
                        || field.FieldType.GetGenericTypeDefinition() != typeof(ConditionalWeakTable<,>)
                        || field.GetValue(null) is not { } table)
                        continue;
                    var remove = table.GetType().GetMethod("Remove", [field.FieldType.GetGenericArguments()[0]]);
                    if (remove is null)
                        continue;
                    foreach (var key in sharedKeys)
                        remove.Invoke(table, [key]);
                }
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup before ALC unload; a plugin with unusual static state must not break the release path.
        }
    }
}
