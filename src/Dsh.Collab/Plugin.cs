using Dsh.Agent;
using Dsh.Interaction;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.Collab.Plugin.Package)]

namespace Dsh.Collab;

public sealed class Plugin(string packageName) : IDshPlugin
{
    internal const string Package = "@deepseek-ai/dsh-collab";

    public string[] Inject => packageName switch
    {
        Package => [ToolRuntime.ServiceName, CommandsService.ServiceName],
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    public Type ConfigType => typeof(CollabPluginConfig);

    public IDisposable Apply(Context ctx, object? config) => packageName switch
    {
        Package => ApplyCollab(ctx, config),
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    private static IDisposable ApplyCollab(Context ctx, object? config)
    {
        var cfg = config as CollabPluginConfig ?? CollabPluginConfig.Resolve(config);
        if (!cfg.Enabled)
            return new DisposeBag();
        var rooms = new CollaborationRoomService(ctx, collabDirectory: cfg.CollabDir);
        var tools = CollabTools.Apply(ctx, rooms);
        var commands = CollabCommands.Apply(ctx, rooms);
        return new DisposeBag([commands, tools, rooms]);
    }
}
