using Dsh.Core;
using Dsh.Interaction;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.Persistence.Database.Plugin.DatabaseBackend)]

namespace Dsh.Persistence.Database;

/**
 * 本地库后端(`@deepseek-ai/dsh-persistence-database`)。
 *
 * 引擎(`turso_sdk_kit`)与 `turso.h` 随本模块打包, 装这个插件包就自带, 不必另装 turso。
 * 只有 `storage.session_store.backend: database` 时才接手; 否则什么都不注册, 由文件后端提供会话库。
 */
public sealed class Plugin(string packageName) : IDshPlugin
{
    internal const string DatabaseBackend = "@deepseek-ai/dsh-persistence-database";

    public string[] Inject => packageName switch
    {
        DatabaseBackend => [SessionStore.ServiceName, CommandsService.ServiceName],
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    public IDisposable Apply(Context ctx, object? config) => packageName switch
    {
        DatabaseBackend => RegisterDatabase(ctx),
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    private static IDisposable RegisterDatabase(Context ctx)
    {
        var paths = DshPaths.FromContext(ctx)
            ?? throw new InvalidOperationException("dshPaths/dshHomePath is required for the database persistence plugin");
        var settings = SessionStorageSettings.FromContext(ctx);
        // 文件后端被选中: 由那个插件提供会话库, 这里不注册任何东西。
        if (!settings.UsesDatabase)
            return new DisposableBundle();
        var logger = ctx.LoggerFor("sessionPersistence");
        var persistence = Create(paths, settings, logger);
        return PersistenceWiring.Install(ctx, persistence, persistence);
    }

    /** 按设置打开本地库; 库文件第一次出现时把现成的 jsonl 日志原样导进来(头帧与帧字节都不重编码)。 */
    internal static DatabaseSessionPersistence Create(DshPaths paths, SessionStorageSettings settings, Logger logger)
    {
        var databasePath = settings.ResolveDatabasePath(paths);
        var fresh = !File.Exists(databasePath);
        var options = new EventStoreOptions
        {
            Driver = string.Equals(settings.Io, "io_uring", StringComparison.OrdinalIgnoreCase)
                ? TursoIoDriver.IoUring
                : TursoIoDriver.Sync,
            Lanes = settings.Lanes is { } lanes
                ? CommitLaneOptions.Default with { LaneCount = Math.Max(1, lanes) }
                : CommitLaneOptions.Default,
        };
        var persistence = new DatabaseSessionPersistence(databasePath, options, warn: message => logger.Warn(message));
        if (fresh && Directory.Exists(paths.SessionsPath))
            logger.Info($"session database: import {persistence.ImportFrom(paths.SessionsPath)} session(s) from {paths.SessionsPath}");
        logger.Info($"session database: {databasePath} (engine {persistence.EngineVersion}, node {persistence.NodeId})");
        return persistence;
    }
}
