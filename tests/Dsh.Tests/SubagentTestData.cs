using Dsh.Core;
using Dsh.Llm;
using Dsh.Subagent;
using Dsh.Sdk;

namespace Dsh.Tests;

/** GUI 子代理测试的输入装配: 用真实 SessionStore 直接把一个带 descriptor 的子会话放进存储, 不重写运行时逻辑。 */
internal static class SubagentTestData
{
    public static Session AddChild(
        SessionStore store,
        SessionId parent,
        string label,
        long createdAt,
        int depth = 1,
        string mode = SubagentDescriptorPayload.OneShotMode,
        bool withToolCall = false,
        int toolTurns = 0,
        int resultLines = 1)
    {
        var id = SessionId.Create($"session-sub-{Guid.NewGuid():N}");
        // 头部带身份(与 ChildComposition.ChildSessionHeader 一致): 宿主重启后只剩磁盘上的头部,
        // 树要能靠它认出"这是个什么子代理"。descriptor 事件照旧追加, 与真实子会话形态一致。
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = createdAt,
            ParentSession = parent,
            IsSeeded = false,
            Origin = "subagent",
            DelegationDepth = depth,
            RootSession = parent,
            SubagentProvider = "spawn",
            SubagentMode = mode,
            SubagentLabel = label,
        };
        var session = store.Create(id, header: header);
        session.Append(new SubagentDescriptorPayload(SubagentDescriptorPayload.CurrentVersion, mode, "spawn", label));
        var turns = withToolCall ? 1 : 0;
        turns = Math.Max(turns, toolTurns);
        for (var turn = 1; turn <= turns; turn += 1)
        {
            var callId = ToolCallId.Create($"call-{id.Value}-{turn}");
            session.Append(new TurnStartPayload(turn));
            var callSeq = session.Seq;
            session.Append(new ToolCallPayload(turn, 1, callId, "bash", """{"command":"echo child"}"""));
            var text = string.Join('\n', Enumerable.Range(0, resultLines)
                .Select(line => $"child-out {turn}-{line}: a long result line that makes the card expand a lot."));
            session.Append(
                new ToolResultPayload(turn, 1, MessageFactory.CreateToolResultMessage(callId, [new TextBlock(text)], false)),
                new SurfaceOp.Append(),
                [callSeq]);
            session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
        }
        return session;
    }
}
