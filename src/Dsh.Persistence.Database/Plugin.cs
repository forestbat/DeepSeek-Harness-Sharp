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
 * 库的排他写句柄只归会话归属进程: 其余组合根连打开都不会发生。
 */
public sealed class Plugin(string packageName) : IDshPlugin
{
    internal const string DatabaseBackend = "@deepseek-ai/dsh-persistence-database";

    /** 打开库时等前一个宿主退出的总预算: 升级重叠、被强杀后残留的句柄都在这个窗口里放开。 */
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);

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
        // 本进程不拥有会话库(UI、网关): 会话由 host 独占, 这里不注册任何东西。
        if (!SessionOwnership.Owns(ctx))
            return new DisposableBundle();
        var settings = SessionStorageSettings.FromContext(ctx);
        // 文件后端被选中: 由那个插件提供会话库, 这里不注册任何东西。
        if (!settings.UsesDatabase)
            return new DisposableBundle();
        var logger = ctx.LoggerFor("sessionPersistence");
        var persistence = Create(paths, settings, logger);
        return PersistenceWiring.Install(ctx, persistence, persistence);
    }

    /**
     * 按设置打开本地库, 并把 jsonl 目录的会话同步进来(库里没有的导入, 库里少一段的接上尾巴; 头帧与帧字节都不重编码)。
     * 库文件早就存在时同样做 —— 切换后不会只有新建库那一次才导。
     *
     * 打开发生在归属进程的启动阶段: 拿不到库就把原始错误写进 `run/host.health` 再抛出去, 由入口决定退出 —— 带着"没有会话后端"继续跑只会把故障推迟到用户点开会话那一刻。
     */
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
        string engineVersion;
        try
        {
            engineVersion = persistence.OpenWithRetry(DateTimeOffset.UtcNow + LockWait, (delay, error) =>
                logger.Warn($"session database: {databasePath} is held by another process, retrying in {delay.TotalMilliseconds:0} ms: {error.Message}"));
        }
        catch (SessionDatabaseException error)
        {
            HostHealth.Write(paths, new HostHealthEntry(
                Stage: "session-database",
                Status: HostHealthStatus.Failure,
                At: DateTimeOffset.UtcNow,
                DatabasePath: databasePath,
                ErrorType: error.GetType().Name,
                Error: error.Message));
            logger.Error($"session database: cannot open {databasePath}: {error.Message}");
            throw;
        }
        HostHealth.Write(paths, new HostHealthEntry(
            Stage: "session-database",
            Status: HostHealthStatus.Success,
            At: DateTimeOffset.UtcNow,
            Version: engineVersion,
            DatabasePath: databasePath));
        if (Directory.Exists(paths.SessionsPath))
        {
            // 库可能是上一轮实验留下的(里面有旧会话), 而日常用的 jsonl 目录还在长: 每次都同步,
            // 没动过的日志由库里的记账跳过, 所以"什么都没变"的启动只花一次目录枚举。
            var synced = persistence.SyncFrom(paths.SessionsPath);
            if (fresh || synced > 0)
                logger.Info($"session database: synced {synced} session(s) from {paths.SessionsPath}");
        }
        logger.Info($"session database: {databasePath} (engine {engineVersion}, node {persistence.NodeId})");
        return persistence;
    }
}

