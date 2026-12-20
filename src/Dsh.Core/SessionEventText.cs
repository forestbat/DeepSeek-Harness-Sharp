using Dsh.Llm;

namespace Dsh.Core;

/** 全文索引收的正文: 只取消息与工具结果里的文本块, 思考/工具参数/流式 chunk 不进。 */
public static class SessionEventText
{
    /** 一条事件的正文; 不带正文的事件(非消息类)返回空串。 */
    public static string Of(SessionEventPayload payload)
    {
        var blocks = payload switch
        {
            UserMessagePayload user => user.Message.Content,
            AssistantMessagePayload assistant => assistant.Message.Content,
            ToolResultPayload toolResult => toolResult.Message.Content,
            _ => null,
        };
        if (blocks is null)
            return "";
        var builder = new System.Text.StringBuilder();
        foreach (var block in blocks)
        {
            if (block is TextBlock text)
                builder.Append(text.Text).Append('\n');
        }
        return builder.ToString();
    }

    /** 把一批内存里的事件筛成待索引的正文行(非正文事件与空正文直接丢掉)。 */
    public static List<SessionTextEntry> EntriesOf(IEnumerable<SessionEvent> events)
    {
        var entries = new List<SessionTextEntry>();
        foreach (var sessionEvent in events)
        {
            if (!SessionEventTypes.IsSearchableText(sessionEvent.Type))
                continue;
            var text = Of(sessionEvent.Data);
            if (text.Length > 0)
                entries.Add(new SessionTextEntry(sessionEvent.Seq, sessionEvent.Type, text));
        }
        return entries;
    }
}
