namespace Dsh.Runtime;

/**
 * 会话后端的选择: `jsonl`(默认, 现状) 或 `database`(一个中心一个本地库)。
 *
 * 两个后端长期并存、由用户选: 选中 `database` 时, 持久化插件每次启动都把 jsonl 目录同步进库(库里没有的会话导进来, 库里少一段的接上尾巴; 没动过的日志按库里记的账跳过)。
 */
public sealed record SessionStorageSettings
{
    public const string PropName = "sessionStorage";

    public const string Jsonl = "jsonl";

    public const string DatabaseBackend = "database";

    public string Backend { get; init; } = Jsonl;

    /** 库文件; 留空用 `<持久化根>/sessions.db`, 相对路径相对持久化根。 */
    public string? Database { get; init; }

    /** 提交道数; 留空用 `min(4, CPU/2)`。 */
    public int? Lanes { get; init; }

    /** `sync`(默认) 或 `io_uring`(Linux 内核 ≥5.19, 不可用时自动退回)。 */
    public string Io { get; init; } = "sync";

    public bool UsesDatabase => string.Equals(Backend, DatabaseBackend, StringComparison.OrdinalIgnoreCase);

    public string ResolveDatabasePath(DshPaths paths)
        => Database is not { Length: > 0 } configured
            ? Path.GetFullPath(Path.Combine(paths.Root, "sessions.db"))
            : Path.GetFullPath(Path.IsPathRooted(configured) ? configured : Path.Combine(paths.Root, configured));

    public static SessionStorageSettings FromContext(Context ctx)
        => ctx.GetProp(PropName) as SessionStorageSettings ?? new SessionStorageSettings();
}


