using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Tests;

/**
 * 会话日志测试用的日志脚手架: 统一头部形状与"与现场比例一致"的事件流。
 * 断言留在各用例里; 这里只负责造输入(会话日志落盘与窗口化打开各用例的输入本来就同形)。
 */
internal static class SessionLogFixture
{
    /** 日志用例共用固定时间戳: 落盘字节与事件排序不依赖墙钟, 断言可复现。 */
    internal const long FixedTime = 1_700_000_000_000;

    /** 新会话 id: 日志用例不关心 id 取值, 只要互不碰撞。 */
    internal static SessionId NewId() => SessionId.Create(Guid.NewGuid().ToString("N"));

    /** 默认形状的头部: 新 id、固定时间戳、非种子。 */
    internal static SessionHeader Header(string? cwd = null, long createdAt = FixedTime)
        => HeaderFor(NewId(), cwd, createdAt);

    /** 用给定根目录派生的 workspace 作为 cwd: 多份日志用例的根目录外形一致。 */
    internal static SessionHeader HeaderIn(string root, long createdAt = FixedTime)
        => Header(Path.Combine(root, "workspace"), createdAt);

    /** 用已有 id 造头部(Session.Create 要求 id 与 header.Id 一致)。 */
    internal static SessionHeader HeaderFor(SessionId id, string? cwd = null, long createdAt = FixedTime) => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = id,
        CreatedAt = createdAt,
        Cwd = cwd,
        IsSeeded = false,
    };

    /** 现场比例: 大量 chunk, 每 40 个回合一次请求头与请求上下文。 */
    internal static List<SessionEvent> Events(SessionHeader header, int count)
    {
        var session = Session.Create(header.Id, null, header);
        FillEvents(session, count);
        return [.. session.SnapshotEvents()];
    }

    /** 向已有会话按现场比例填事件: 大量 chunk, 每 40 个回合一次请求头与请求上下文。 */
    internal static void FillEvents(Session session, int count)
    {
        var turn = 1;
        while (session.Seq < count)
        {
            if (turn % 40 == 1)
            {
                session.Append(new RequestHeaderPayload(
                    new EpochHeader(new LlmCallConfig("deepseek-official", "deepseek-v4-flash")),
                    RequestHeaderReasons.Initial));
                if (session.Seq >= count) break;
                session.Append(new RequestContextPayload("deepseek-official", "deepseek-v4-flash"));
                if (session.Seq >= count) break;
            }
            session.Append(new TurnStartPayload(turn));
            if (session.Seq >= count) break;
            session.Append(new StepStartPayload(turn, 1));
            if (session.Seq >= count) break;
            session.Append(new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"chunk {session.Seq} 行内容\n")));
            if (session.Seq >= count) break;
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"q{turn}")), new SurfaceOp.Append());
            if (session.Seq >= count) break;
            session.Append(
                new AssistantMessagePayload(turn, 1,
                    MessageFactory.CreateAssistantMessage([new TextBlock($"a{turn}")], "deepseek-official", "deepseek-v4-flash")),
                new SurfaceOp.Append(),
                [session.Seq - 2]);
            turn += 1;
        }
    }

    /** 只有 chunk 的稠密序列: 打开与回读路径最便宜的事件形状。 */
    internal static List<SessionEvent> ChunkEvents(int count, int start = 0)
        => [.. Enumerable.Range(start, count).Select(index => new SessionEvent
        {
            Type = SessionEventTypes.AssistantChunk,
            Seq = index,
            Time = FixedTime + index,
            Data = new AssistantChunkPayload(1, index % 3, new StreamChunk.TextDelta(0, $"tok{index}")),
        })];
}
