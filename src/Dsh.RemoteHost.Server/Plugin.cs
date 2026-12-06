using Dsh.Agent;
using Dsh.Plugins;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.RemoteHost.RemoteHostServerPlugin.ServerPackage)]
[assembly: DshPlugin(Dsh.RemoteHost.RemoteHostServerPlugin.ToolsPackage)]

namespace Dsh.RemoteHost;

public sealed class RemoteHostServerPlugin(string packageName) : IDshPlugin
{
    public const string ServerPackage = "@deepseek-ai/dsh-remote-host-server";
    public const string ToolsPackage = "@deepseek-ai/dsh-tool-host-share";

    public RemoteHostServerPlugin() : this(ServerPackage) { }

    public string[] Inject => packageName switch
    {
        ServerPackage => [],
        ToolsPackage => [ToolRuntime.ServiceName],
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    public Task<IDisposable?> ApplyAsync(Context ctx, object? config, CancellationToken cancellationToken = default)
    {
        IDisposable result = packageName switch
        {
            ServerPackage => RegisterServerFactory(ctx),
            ToolsPackage => HostShareTools.Apply(ctx),
            _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
        };
        return Task.FromResult<IDisposable?>(result);
    }

    private static IDisposable RegisterServerFactory(Context ctx)
    {
        ctx.Provide(RemoteHostServerFactory.ServiceName, new RemoteHostServerFactory());
        return new NoopDisposable();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
