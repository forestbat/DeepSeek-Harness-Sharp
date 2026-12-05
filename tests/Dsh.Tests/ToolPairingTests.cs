using Dsh.Compaction;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Tests;

/**
 * 工具调用与工具结果在表面上的配对。
 *
 * 现场故障: 会话里压缩过一次之后, 再按 `/compact` 直接报
 * `tool-pairing balance: tool/result at surface seq 75785 has no matching tool-call (corrupt surface)`,
 * 日志本身却是配平的(把那份日志逐条折到出事那一刻, 余额一直是 0)。
 * 两个来源都在这里兜住: 一次"目标已经被收掉"的原地重写不许把节点插到表头;
 * 扫描表面期间表面被改写时, 不能把错位的节点序列当成结论。
 */
public sealed class ToolPairingTests
{
    private static Session NewSession(string id)
    {
        var header = new SessionHeader
        {
            Id = SessionId.Create(id),
            Version = SessionHeader.SessionFormatVersion,
            Cwd = Environment.CurrentDirectory,
            CreatedAt = 1_700_000_000_000,
            IsSeeded = false,
        };
        return Session.Create(header.Id, null, header);
    }

    /** 追加一条覆盖 [start, end] 的摘要节点(与压缩提交的事件形态一致: replace + 来源序号)。 */
    private static long AppendSummary(Session session, long start, long end)
    {
        var shadowed = session.SurfaceManager.Nodes
            .SkipWhile(seq => seq != start)
            .TakeWhile(seq => seq != end)
            .Append(end)
            .ToList();
        return session.Append(
            new UserMessagePayload(MessageFactory.CreateUserText($"summary of {shadowed.Count} node(s)")),
            new SurfaceOp.Replace(start, end),
            shadowed).Seq;
    }

    /** 一个回合: 用户消息 + 带工具调用的助手消息 + 工具结果。 */
    private static (long CallSeq, long ResultSeq) AppendToolTurn(Session session, int turn, string callId)
    {
        var id = ToolCallId.Create(callId);
        session.Append(new TurnStartPayload(turn));
        session.Append(new StepStartPayload(turn, 1));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn-{turn}")), new SurfaceOp.Append());
        var assistant = MessageFactory.CreateAssistantMessage([new ToolCallBlock(id, "echo", "{}")], "test", "test-model");
        session.Append(new AssistantMessagePayload(turn, 1, assistant), new SurfaceOp.Append());
        var callSeq = session.Append(new ToolCallPayload(turn, 1, id, "echo", "{}")).Seq;
        var resultSeq = session.Append(
            new ToolResultPayload(turn, 1, MessageFactory.CreateToolResultMessage(id, [new TextBlock("result")], false)),
            new SurfaceOp.Append(),
            [callSeq]).Seq;
        session.Append(new StepEndPayload(turn, 1));
        session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
        return (callSeq, resultSeq);
    }

    /**
     * 目标节点已经被压缩收掉时的原地重写(剪枝就是这种形态)不许把新节点插到表头。
     *
     * 插到表头的那条结果是"前面没有对应工具调用"的, 表面从此配不平: 下一次压缩读余额就会失败。
     */
    [Fact]
    public void Rewrite_WhoseTargetIsAlreadyShadowed_LeavesTheSurfaceUntouched()
    {
        var session = NewSession("pairing-rewrite-shadowed");
        var (_, resultSeq) = AppendToolTurn(session, 1, "call-1");
        var replacedSeq = AppendToolTurn(session, 2, "call-2").ResultSeq;
        Assert.Contains(replacedSeq, session.SurfaceManager.Nodes);

        // 压缩把前两个回合整段收进摘要: 那条结果不再在表面上。
        var summary = AppendSummary(session, session.SurfaceManager.Nodes[0], session.SurfaceManager.Nodes[^1]);
        var surfaceBefore = session.SurfaceManager.Nodes.ToList();
        Assert.Equal([summary], surfaceBefore);
        Assert.DoesNotContain(replacedSeq, surfaceBefore);

        // 剪枝落在已经被收掉的那条结果上。
        var pruned = MessageFactory.CreateToolResultMessage(ToolCallId.Create("call-2"), [new TextBlock("pruned")], false);
        session.Append(new ToolResultPayload(2, 1, pruned), new SurfaceOp.Replace(replacedSeq, replacedSeq), [replacedSeq]);

        Assert.Equal(surfaceBefore, session.SurfaceManager.Nodes);
        Assert.Equal(summary, session.SurfaceManager.Nodes[0]);
        Assert.True(ToolPairing.BalancedBefore(session, session.SurfaceManager.Nodes[0]));
        Assert.True(ToolPairing.BalancedAfter(session, session.SurfaceManager.Nodes[^1]));
        // 那条被收掉的结果与它在日志里的位置都还在, 只是不再进请求。
        Assert.NotNull(session.EventAt(resultSeq));
    }

    /**
     * 表面在被扫描期间被追加时, 余额仍必须按一份一致的节点表算出来。
     *
     * 修之前这里读的是活的节点表: 追加落在扫描中间就会读到错位的序号, 于是凭空出现
     * "有结果、没调用"并抛异常(压缩于是对一个完好的会话报 corrupt surface)。
     */
    [Fact(Timeout = 180_000)]
    public async Task Balance_SurvivesConcurrentAppends()
    {
        var session = NewSession("pairing-concurrent");
        var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            var turn = 0;
            while (!stop.IsCancellationRequested)
            {
                turn += 1;
                AppendToolTurn(session, turn, $"call-{turn}");
            }
        }, TestContext.Current.CancellationToken);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(2);
            var reads = 0;
            while (DateTime.UtcNow < deadline)
            {
                var nodes = session.SurfaceManager.Nodes;
                if (nodes.Count == 0)
                    continue;
                // 每一对都是成对追加的: 表头一定是"干净的"起点, 任何时候都该配平。
                Assert.True(ToolPairing.BalancedBefore(session, nodes[0]),
                    $"the first surface node must start a balanced pair (surface {nodes.Count} nodes, "
                    + $"last: {string.Join(", ", nodes.TakeLast(4).Select(seq => $"#{seq}:{session.EventAt(seq)?.Type}"))})");
                reads += 1;
            }
            Assert.True(reads > 0, "the probe made no reads");
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
            stop.Dispose();
        }
        // 写线程每轮都写完一整个回合, 所以收尾时表面必须配平(最后一条是工具结果)。
        Assert.True(ToolPairing.BalancedAfter(session, session.SurfaceManager.Nodes[^1]));
    }
}
