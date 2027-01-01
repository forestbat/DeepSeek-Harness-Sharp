using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

internal static class InspectionTestPlugin
{
    public static PluginDefinition Definition(string package)
    {
        var plugin = new Dsh.Inspection.Plugin(package);
        return new PluginDefinition
        {
            Name = package,
            Inject = plugin.Inject,
            Apply = (ctx, config, _) => Task.FromResult<object?>(plugin.Apply(ctx, config)),
        };
    }
}
