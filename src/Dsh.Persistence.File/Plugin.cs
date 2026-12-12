using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;

[assembly: DshPlugin(Dsh.Persistence.Plugin.FileBackend)]

namespace Dsh.Persistence;

/**
 * JSONL 目录后端(`@deepseek-ai/dsh-persistence`)。
 *
 * 两个后端分成两个插件包: 用哪个由 `storage.session_store.backend` 决定, 没被选中的那个什么都不注册
 * (会话库只能有一个提供者)。共用的"句柄登记表"留在本程序集, 数据库后端复用同一份。
 */
public sealed class Plugin(string packageName) : IDshPlugin
{
    internal const string FileBackend = "@deepseek-ai/dsh-persistence";

    public string[] Inject => packageName switch
    {
        FileBackend => [SessionStore.ServiceName, CommandsService.ServiceName],
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    public IDisposable Apply(Context ctx, object? config) => packageName switch
    {
        FileBackend => RegisterFile(ctx),
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    private static IDisposable RegisterFile(Context ctx)
    {
        var paths = DshPaths.FromContext(ctx)
            ?? throw new InvalidOperationException("dshPaths/dshHomePath is required for the persistence plugin");
        // 本进程不拥有会话库(UI、网关): 会话由 host 独占, 这里不注册任何东西。
        if (!SessionOwnership.Owns(ctx))
            return new DisposableBundle();
        // 另一个后端被选中: 由那个插件提供会话库, 这里不注册任何东西。
        if (SessionStorageSettings.FromContext(ctx).UsesDatabase)
            return new DisposableBundle();
        var logger = ctx.LoggerFor("sessionPersistence");
        var jsonl = new JsonlSessionPersistence(paths.SessionsPath, warn: message => logger.Warn(message));
        return PersistenceWiring.Install(ctx, jsonl, jsonl);
    }
}

