namespace Dsh.Memory;

/**
 * 记忆插件的参数面: 全部来自 plugins."@deepseek-ai/dsh-memory" 段。
 * 启用/禁用即插件的 enabled(由 /memory on|off 驱动); capture 控制回合末自动捕获, 可独立于插件启用状态关闭;
 * 其余整数项是注入索引、检索与自动捕获的阈值, 缺省值即默认行为。
 */
public sealed record MemoryPluginConfig
{
    public const string PackageName = "@deepseek-ai/dsh-memory";

    public string? Backend { get; init; }

    public string? File { get; init; }

    public bool Capture { get; init; } = true;

    /** 注入上下文的项目记忆索引字节上限。 */
    public int IndexBudgetBytes { get; init; } = 8192;

    /** 注入索引里附带的最近会话摘要条数。 */
    public int RecentDigests { get; init; } = 5;

    /** memory show 输出里附带的会话摘要条数。 */
    public int ShowDigestsLimit { get; init; } = 20;

    /** 检索与按查询删除的最短查询长度(字符)。 */
    public int MinQueryLength { get; init; } = 2;

    /** memory_read 的默认条数(每节目录项或结果条数)。 */
    public int ReadLimit { get; init; } = 5;

    /** memory_read 的 limit 上限。 */
    public int ReadMaxLimit { get; init; } = 20;

    /** 自动捕获送给模型做摘要与整固的会话转录字符上限。 */
    public int CaptureTranscriptChars { get; init; } = 24000;

    /** 同一会话两次自动捕获的最小间隔(秒)。 */
    public int CaptureMinIntervalSeconds { get; init; } = 300;

    /** 自动捕获单次(摘要 + 整固)的模型调用超时(秒)。 */
    public int CaptureTimeoutSeconds { get; init; } = 30;

    public MemoryMongoConfig Mongo { get; init; } = new();

    public static MemoryPluginConfig Resolve(object? config)
    {
        if (config is MemoryPluginConfig typed)
            return typed;
        if (config is not IReadOnlyDictionary<string, object?> map)
            return new MemoryPluginConfig();
        var defaults = new MemoryPluginConfig();
        return new MemoryPluginConfig
        {
            Backend = StringOf(map, "backend"),
            File = StringOf(map, "file"),
            Capture = !map.TryGetValue("capture", out var capture) || capture is not bool flag || flag,
            IndexBudgetBytes = IntOf(map, "indexBudgetBytes") ?? defaults.IndexBudgetBytes,
            RecentDigests = IntOf(map, "recentDigests") ?? defaults.RecentDigests,
            ShowDigestsLimit = IntOf(map, "showDigestsLimit") ?? defaults.ShowDigestsLimit,
            MinQueryLength = IntOf(map, "minQueryLength") ?? defaults.MinQueryLength,
            ReadLimit = IntOf(map, "readLimit") ?? defaults.ReadLimit,
            ReadMaxLimit = IntOf(map, "readMaxLimit") ?? defaults.ReadMaxLimit,
            CaptureTranscriptChars = IntOf(map, "captureTranscriptChars") ?? defaults.CaptureTranscriptChars,
            CaptureMinIntervalSeconds = IntOf(map, "captureMinIntervalSeconds") ?? defaults.CaptureMinIntervalSeconds,
            CaptureTimeoutSeconds = IntOf(map, "captureTimeoutSeconds") ?? defaults.CaptureTimeoutSeconds,
            Mongo = MemoryMongoConfig.Resolve(map.TryGetValue("mongo", out var mongo) ? mongo : null),
        };
    }

    /** 规范化后的阈值面: 越界值收敛到可用下限(字节/条数至少 1, 摘要条数至少 0), 默认条数不超过上限。 */
    public MemoryLimits ToLimits()
    {
        var readMaxLimit = Math.Max(1, ReadMaxLimit);
        return new MemoryLimits
        {
            IndexBudgetBytes = Math.Max(1, IndexBudgetBytes),
            RecentDigests = Math.Max(0, RecentDigests),
            ShowDigestsLimit = Math.Max(0, ShowDigestsLimit),
            MinQueryLength = Math.Max(1, MinQueryLength),
            ReadMaxLimit = readMaxLimit,
            ReadLimit = Math.Clamp(ReadLimit, 1, readMaxLimit),
            CaptureTranscriptChars = Math.Max(1, CaptureTranscriptChars),
            CaptureMinIntervalSeconds = Math.Max(0, CaptureMinIntervalSeconds),
            CaptureTimeoutSeconds = Math.Max(1, CaptureTimeoutSeconds),
        };
    }

    /** 回合末捕获的开关随 settings 即时重读(/memory on|off 之外的独立维度)。 */
    public static bool CaptureEnabled(Boot.HarnessSettings settings)
    {
        if (!settings.Plugins.TryGetValue(PackageName, out var setting))
            return true;
        return !setting.Parameters.TryGetValue("capture", out var capture) || capture is not bool flag || flag;
    }

    internal static string? StringOf(IReadOnlyDictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var value) ? value as string : null;

    private static int? IntOf(IReadOnlyDictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var value)
            ? value switch
            {
                long number => (int)number,
                int number => number,
                _ => null,
            }
            : null;
}

/** 记忆阈值的运行期取值: 由 MemoryPluginConfig.ToLimits() 规范化后交给 ProjectMemory、MemoryCapture 与 memory_read。 */
public sealed record MemoryLimits
{
    public static MemoryLimits Default { get; } = new MemoryPluginConfig().ToLimits();

    public required int IndexBudgetBytes { get; init; }

    public required int RecentDigests { get; init; }

    public required int ShowDigestsLimit { get; init; }

    public required int MinQueryLength { get; init; }

    public required int ReadLimit { get; init; }

    public required int ReadMaxLimit { get; init; }

    public required int CaptureTranscriptChars { get; init; }

    public required int CaptureMinIntervalSeconds { get; init; }

    public required int CaptureTimeoutSeconds { get; init; }

    /** 单次 memory_read 输出预算取注入索引预算的一半, 避免一次召回把上下文塞满。 */
    public int ReadResultBudgetBytes => Math.Max(1, IndexBudgetBytes / 2);

    public TimeSpan CaptureMinInterval => TimeSpan.FromSeconds(CaptureMinIntervalSeconds);

    public TimeSpan CaptureRunTimeout => TimeSpan.FromSeconds(CaptureTimeoutSeconds);
}

public sealed record MemoryMongoConfig
{
    public string ConnectionString { get; init; } = "mongodb://localhost:27017";

    public string Database { get; init; } = "dsh_memory";

    public string Collection { get; init; } = "memory";

    public string? Key { get; init; }

    public static MemoryMongoConfig Resolve(object? raw)
    {
        if (raw is not IReadOnlyDictionary<string, object?> map)
            return new MemoryMongoConfig();
        return new MemoryMongoConfig
        {
            ConnectionString = MemoryPluginConfig.StringOf(map, "connectionString") ?? "mongodb://localhost:27017",
            Database = MemoryPluginConfig.StringOf(map, "database") ?? "dsh_memory",
            Collection = MemoryPluginConfig.StringOf(map, "collection") ?? "memory",
            Key = MemoryPluginConfig.StringOf(map, "key"),
        };
    }
}
