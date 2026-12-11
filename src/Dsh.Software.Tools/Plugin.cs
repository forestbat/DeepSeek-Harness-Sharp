using Dsh.Agent;
using Dsh.Boot;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Software;
using Dsh.Software.Catalog;
using Dsh.Subprocess;

[assembly: DshPlugin("@deepseek-ai/dsh-software")]

namespace Dsh.Software.Tools;

public sealed class Plugin : IDshPlugin
{
    private const string SoftwareCatalogResolverPropName = "dsh.software.resolveCatalogItemId";

    public Type ConfigType => typeof(SoftwareOptions);

    public string[] Inject => [ToolRuntime.ServiceName, SubprocessService.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var home = (ctx.GetProp("harnessOptions") as HarnessOptions)?.Home
            ?? (ctx.GetProp("dshHomePath") is string root
                ? new HarnessHome(root)
                : throw new InvalidOperationException("dshHomePath is required for the @deepseek-ai/dsh-software plugin."));
        var options = config as SoftwareOptions ?? new SoftwareOptions();
        var service = new SoftwareService(home, options, ctx);
        var provided = ctx.Provide(SoftwareService.ServiceName, service);
        ctx.SetOwn(SoftwareCatalogResolverPropName, (Func<string, string?>)SoftwareCatalogRegistry.TryResolveItemId);
        var tools = new SoftwareTools(service).Register(ctx);
        return new CallbackDisposable(() =>
        {
            tools.Dispose();
            ctx.SetOwn(SoftwareCatalogResolverPropName, null);
            provided.Dispose();
            service.Dispose();
        });
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose();
        }
    }
}
