using Dsh.Runtime;
using Dsh.Llm;
using Dsh.Runtime.Events;
using Dsh.Core;

namespace Dsh.Agent;

public sealed class RuntimeContextProjection : IDisposable
{
    /** 运行期上下文快照的消息来源; agent loop 在请求投影里按这个来源把快照并回用户消息。 */
    public const string Source = "@deepseek-ai/dsh-system-prompt";
    private const string Cleared = "Current runtime context: none. Earlier runtime-context snapshots no longer apply.";

    private (long Seq, string? Text)? _retained;
    private bool _neverExisted;
    private readonly Func<bool> _unsubscribe;


    public RuntimeContextProjection(Context ctx, Session session)
    {
        Rebuild(session);

        _unsubscribe = ctx.On<SessionEventNotification>(notification =>
        {
            if (!ReferenceEquals(notification.Session, session))
                return;
            var sessionEvent = notification.Event;
            if (sessionEvent.Is<UserMessagePayload>(out var message) && IsOwned(message.Message))
            {
                _neverExisted = false;
                _retained = (sessionEvent.Seq, SnapshotOf(message.Message));
            }
            else if (_retained is { } retained
                && sessionEvent is { SurfaceOp: SurfaceOp.Replace } replacement
                && replacement.SourceEventSeqs?.Contains(retained.Seq) == true)
            {
                _retained = null;
            }
        });
    }

    public void Dispose()
    {
        _unsubscribe();

    }

    private void Rebuild(Session session)
    {
        _retained = null;
        _neverExisted = true;
        var surface = new HashSet<long>(session.SurfaceManager.Nodes);
        // 只看常驻尾窗: 窗口化恢复的会话往前扫到 seq 0 等于把整份日志按页读回来。尾窗里没有就等于"这次进程没有留过快照"。
        for (var index = session.Seq - 1; index >= session.ResidentFrom; index--)
        {
            // 先按类型筛: 全驻留的百万条会话上"每条取一次 Data"就是把整份日志解压一遍(一次几十秒)。
            if (session.EventAt(index) is not { } candidate || !candidate.Is<UserMessagePayload>(out var userMessage))
                continue;
            if (!IsOwned(userMessage.Message))
                continue;
            _neverExisted = false;
            if (surface.Contains(candidate.Seq))
            {
                _retained = (candidate.Seq, SnapshotOf(userMessage.Message));
                break;
            }
        }
    }

    private static bool IsOwned(UserMessage message)
        => message.Source is PluginMessageSource { Plugin: Source };

    private static string? TextOf(UserMessage message)
        => message.Content is [TextBlock text] ? text.Text : null;

    /**
     * 快照正文以来源里记录的 sections 为准: 同一条消息可能被追加 system-reminder(内容变成多个块),
     * 只按单个文本块取会得到 null, 下一步就会把整份未变的快照再注入一遍。
     */
    private static string? SnapshotOf(UserMessage message)
        => message.Source is PluginMessageSource { Plugin: Source, Sections: { Count: > 0 } sections }
            ? PromptRender.JoinContextSections(sections)
            : TextOf(message);

    public UserMessage? Project(string current, IReadOnlyList<ContextSnapshotSection> sections)
    {
        if (_neverExisted && _retained is null && current.Length == 0)
            return null;
        var snapshot = current.Length == 0 ? Cleared : current;
        if (_retained?.Text == snapshot)
            return null;
        var source = sections.Count == 0
            ? new PluginMessageSource(Source)
            : new PluginMessageSource(Source, ContextForms.Snapshot, sections);
        return MessageFactory.CreateUserMessage([new TextBlock(snapshot)], source);
    }
}
