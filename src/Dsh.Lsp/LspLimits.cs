namespace Dsh.Lsp;

/**
 * 语言服务器常驻副本的容量上限。
 *
 * 淘汰判据是容量超限而不是空闲时间: 工程师可能停两小时再回来继续同一个工作区,
 * 按时间释放会在回归时白付一次全量导入。超限时淘汰最久未用的一份, 不淘汰当前调用正在用的那份。
 * 上限在 plugins."@deepseek-ai/dsh-lsp" 里配置, 不用环境变量。
 */
public sealed record LspLimits(
    int MaxLiveWorkspaces = LspLimits.DefaultMaxLiveWorkspaces,
    int MaxLiveSessions = LspLimits.DefaultMaxLiveSessions)
{
    public const int DefaultMaxLiveWorkspaces = 4;
    public const int DefaultMaxLiveSessions = 4;

    private const string WorkspacesKey = "max_live_workspaces";
    private const string SessionsKey = "max_live_sessions";

    public static LspLimits From(object? config)
        => new(Read(config, WorkspacesKey, DefaultMaxLiveWorkspaces), Read(config, SessionsKey, DefaultMaxLiveSessions));

    private static int Read(object? config, string key, int fallback)
    {
        if (config is not IReadOnlyDictionary<string, object?> map)
            return fallback;
        var value = map.GetValueOrDefault(key) switch
        {
            int number => number,
            long number when number is > 0 and <= int.MaxValue => (int)number,
            _ => 0,
        };
        return value > 0 ? value : fallback;
    }
}
