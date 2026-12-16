using System.Diagnostics.CodeAnalysis;
using Dsh.Runtime;

namespace Dsh.Plugins;

/** 插件登记表:每包一条,工厂直接构造实例;形态、能力与入口由描述符承载。 */
public sealed class PluginCatalog
{
    private readonly Dictionary<string, PluginHolder> _plugins = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    public event Action? Changed;

    public IReadOnlyCollection<string> PackageNames
    {
        get
        {
            lock (_sync)
                return [.. _plugins.Keys];
        }
    }

    public IReadOnlyList<PluginDescriptor> Descriptors
    {
        get
        {
            lock (_sync)
                return [.. _plugins.Values.Select(holder => holder.Descriptor)];
        }
    }

    /** 包名全局唯一:后登记者拒绝,先登记者优先;重复登记是打包/组合错误,必须显式抛错而非静默覆盖。 */
    public void Register(PluginDescriptor descriptor, Func<IDshPlugin> create)
    {
        lock (_sync)
        {
            if (_plugins.TryGetValue(descriptor.Package, out var existing))
                throw new InvalidOperationException(
                    $"duplicate plugin package: {descriptor.Package} (already registered as {existing.Descriptor.Form}, refused {descriptor.Form})");
            _plugins[descriptor.Package] = new PluginHolder(descriptor, create);
        }
        Changed?.Invoke();
    }

    public bool TryDescribe(string packageName, [NotNullWhen(true)] out PluginDescriptor? descriptor)
    {
        lock (_sync)
        {
            if (_plugins.TryGetValue(packageName, out var holder))
            {
                descriptor = holder.Descriptor;
                return true;
            }
        }
        descriptor = null;
        return false;
    }

    public bool TryGet(string packageName, [NotNullWhen(true)] out Func<IDshPlugin>? create)
    {
        lock (_sync)
        {
            if (_plugins.TryGetValue(packageName, out var holder))
            {
                create = holder.Create;
                return true;
            }
        }
        create = null;
        return false;
    }

    public PluginDefinition CreateDefinition(string packageName)
    {
        PluginHolder? holder;
        lock (_sync)
        {
            if (!_plugins.TryGetValue(packageName, out holder))
                throw new KeyNotFoundException($"Plugin package '{packageName}' is not registered.");
        }
        return CreateDefinition(holder.Descriptor, holder.Create);
    }

    public static PluginDefinition CreateDefinition(PluginDescriptor descriptor, Func<IDshPlugin> create)
    {
        var probe = create();
        var configType = probe.ConfigType;
        return new PluginDefinition
        {
            Name = descriptor.Package,
            Inject = probe.Inject,
            InjectTypes = probe.InjectTypes,
            ConfigType = configType,
            Apply = async (ctx, config, cancellationToken) => await create().ApplyAsync(ctx,
                configType is null ? config : PluginConfigBinding.Bind(configType, config,
                    message => ctx.LoggerFor("config").Warn("%s", message)), cancellationToken).ConfigureAwait(false),
        };
    }

    public bool TryCreateDefinition(string packageName, out PluginDefinition? definition)
    {
        PluginHolder? holder;
        lock (_sync)
        {
            if (!_plugins.TryGetValue(packageName, out holder))
            {
                definition = null;
                return false;
            }
        }
        definition = CreateDefinition(holder.Descriptor, holder.Create);
        return true;
    }

    public void Remove(string packageName)
    {
        bool removed;
        lock (_sync)
            removed = _plugins.Remove(packageName);
        if (removed)
            Changed?.Invoke();
    }

    private sealed record PluginHolder(PluginDescriptor Descriptor, Func<IDshPlugin> Create);
}
