using System.Text.Json;
using Dsh.Core;

namespace Dsh.Gui.Services;

/**
 * 投影结果的磁盘缓存: 每台机器的每个会话一个文件, 内容是按 (格式版本, 日志修订) 校验过的投影快照。
 *
 * 缓存是**可以没有**的东西: 读不出来、版本不对、修订对不上、文件坏了, 一律当作没命中, 由调用方退回
 * "解析 + 重放"那条正路。唯一的硬约束是绝不能把过期的投影当成当前状态 —— 那表现为"重开之后少一段",
 * 比慢难查得多, 所以校验分四层: 文件头格式版本、日志修订(长度与事件数只增不减)、覆盖的连续前缀
 * (Contiguous 为真且 NextSeq 不超过当前总条数)、末事件锚点(时刻+类型)。
 *
 * 存下来的是**前缀**而不是最终状态: `NextSeq` 之后的事件由调用方取回来重放, 忙闲/压缩进度这些
 * "当下状态"也因此由那段尾部重新算出来。这一条让"一直在跑的大会话"也能有缓存 —— 以前那种会话
 * 永远等不到"投影到末尾且不忙"的时刻, 于是每次打开都要从 0 重放。
 */
public sealed class ProjectionCache(string root)
{
    /** 与远端会话日志目录区分开: 这是**客户端**的派生数据, 换机器就不用再算一遍重放。 */
    public const string DirectoryName = "projection-cache";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lock TicketSync = new();
    private static readonly Dictionary<string, long> LatestTickets = new(StringComparer.Ordinal);
    private static long _nextTicket;

    public string Root { get; } = root;

    public static ProjectionCache ForHome(string homeRoot)
        => new(Path.Combine(homeRoot, "cache", DirectoryName));

    /**
     * 读一份可能命中的缓存。
     *
     * `logLength`/`totalEvents` 是宿主报的当前修订: 两者都不小于缓存写下的值才算前缀兼容(日志只追加);
     * 末事件锚点用来兜住"回退之后又追加到同样长度"这种长度看不出来的改写。
     *
     * `variant` 给同一条会话的另一种投影留位置(子代理只读视图与主会话的投影字段集不同, 存一起会互相顶掉)。
     */
    public ProjectionSnapshot? TryLoad(string machine, string sessionId, long logLength, long totalEvents, string variant = "")
    {
        var path = PathFor(machine, sessionId, variant);
        ProjectionSnapshot? snapshot;
        try
        {
            if (!File.Exists(path))
                return null;
            snapshot = ProjectionSnapshotCodec.Decode(File.ReadAllBytes(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (snapshot is null)
            return null;
        if (snapshot.LogLength > logLength || snapshot.TotalEvents > totalEvents || snapshot.NextSeq > totalEvents)
            return null;
        // 只认"到 NextSeq 为止没有缺口"的投影: 缺口的投影把它前面那段还原出来, 缺的那一段永远不会再补,
        // 就成了"重开之后少一段"。它**不必**覆盖到日志末尾 —— 覆盖到哪儿就续到哪儿, 后续事件由调用方补。
        if (!snapshot.Contiguous)
            return null;
        return snapshot;
    }

    /**
     * 锚点校验: 缓存写下的最后一条事件, 现在还是不是同一条?
     * 调用方把当前日志里 `NextSeq - 1` 那条事件取来比对; 对不上就当作没命中。
     */
    public static bool AnchorMatches(ProjectionSnapshot snapshot, SessionEvent? anchor)
    {
        if (snapshot.NextSeq == 0)
            return true;
        if (anchor is null || anchor.Seq != snapshot.NextSeq - 1)
            return false;
        if (snapshot.LastEventTime is { } time && anchor.Time != time)
            return false;
        return snapshot.LastEventType is not { Length: > 0 } type || string.Equals(anchor.Type, type, StringComparison.Ordinal);
    }

    /**
     * 存一份(原子替换: 先写临时文件再换过去, 半个文件不会被下次当成缓存读出来)。
     *
     * 落盘的门槛只有"**连续**": 覆盖 [0, NextSeq) 没有缺口, 并且 NextSeq 到了日志里的真实位置。
     * 它不必是"最终状态" —— 恢复后本来就要重放 [NextSeq, 末尾), 忙闲、压缩进度这类当下状态
     * 由那段尾部重新算出来, 所以运行中的会话照样可以存(以前"忙就不存"正是大会话永远没有缓存的原因)。
     */
    public async Task SaveAsync(
        string machine, string sessionId, ProjectionSnapshot snapshot, CancellationToken cancellationToken = default, string variant = "")
    {
        if (!snapshot.Contiguous || snapshot.NextSeq > snapshot.TotalEvents)
            return;
        var path = PathFor(machine, sessionId, variant);
        var key = TicketKey(path);
        long ticket;
        lock (TicketSync)
        {
            ticket = ++_nextTicket;
            LatestTickets[key] = ticket;
        }
        byte[] bytes;
        try
        {
            // 编码是 CPU 活(百万条会话 5MB 快照约 0.5s), 不能占着调用方的线程做: 这个调用是打开会话时
            // 顺手发起的, 卡住的就是那一帧界面。
            bytes = await Task.Run(() => ProjectionSnapshotCodec.Encode(snapshot), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return;
        }
        if (IsSuperseded(key, ticket))
            return;
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (IsSuperseded(key, ticket))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 缓存写不下去不是错误: 下次重开只是慢一次。
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
            Gate.Release();
        }
    }

    /** 日志被回退/重写(长度变小)时直接删掉: 留着只会在下次读的时候被判失效, 白占磁盘。 */
    public void Drop(string machine, string sessionId, string variant = "")
    {
        try
        {
            var path = PathFor(machine, sessionId, variant);
            var key = TicketKey(path);
            lock (TicketSync)
                LatestTickets[key] = ++_nextTicket;
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string TicketKey(string path)
        => OperatingSystem.IsWindows() ? Path.GetFullPath(path).ToUpperInvariant() : Path.GetFullPath(path);

    private static bool IsSuperseded(string key, long ticket)
    {
        lock (TicketSync)
            return LatestTickets.TryGetValue(key, out var latest) && latest != ticket;
    }

    public string PathFor(string machine, string sessionId, string variant = "")
        => Path.Combine(
            Root,
            SafeSegment(machine),
            $"{SafeSegment(variant.Length == 0 ? sessionId : $"{sessionId}.{variant}")}.projection");

    private static string SafeSegment(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_');
        return builder.ToString();
    }
}