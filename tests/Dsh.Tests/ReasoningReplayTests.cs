using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 从日志回放出来的思维链必须原样进到下一次请求里。
 *
 * 有的供应商(尤其 Responses 风格)即使收不到思维链也不会报错, 只是模型能力明显下降 ——
 * 所以这条链路只能靠"回放之后请求里还有没有它"来钉住, 不能等接口报错。
 * 关心两样东西: 文本(DeepSeek 走 reasoning_content)与推理凭据(Responses 用加密推理项, 靠 ProtectedData/ItemId 重建)。
 */
public sealed class ReasoningReplayTests : IDisposable
{
    private const string Reasoning = "先看目录里有什么, 再决定读哪个文件; 这一步只是探查。";
    private const string ProtectedData = "gAAAAAB-encrypted-reasoning-payload";
    private const string ItemId = "rs_00abc";

    private readonly List<string> _roots = [];

    [Fact]
    public void AssistantReasoning_SurvivesTheLogAndReachesTheWire()
    {
        var root = NewRoot();
        var header = NewHeader(root);
        using (var store = new JsonlSessionPersistence(root))
        {
            using var writer = store.Create(header);
            writer.Append([
                Event(0, SessionEventTypes.TurnStart, new TurnStartPayload(1)),
                Event(1, SessionEventTypes.UserMessage,
                    new UserMessagePayload(MessageFactory.CreateUserText("看下目录")), new SurfaceOp.Append()),
                Event(2, SessionEventTypes.AssistantMessage,
                    new AssistantMessagePayload(1, 1, AssistantMessage()), new SurfaceOp.Append()),
                Event(3, SessionEventTypes.UserMessage,
                    new UserMessagePayload(MessageFactory.CreateUserText("再来一次")), new SurfaceOp.Append()),
            ]);
            writer.Flush();
        }

        using var reopened = new JsonlSessionPersistence(root);
        using var handle = reopened.Open(header.Id, SessionAccess.Read);
        var session = SessionRestore.Restore(header.Id, reopened, handle);
        var restored = session.DeriveMessages()
            .SelectMany(message => message.Content.OfType<ReasoningBlock>())
            .ToList();
        Assert.Single(restored);
        Assert.Equal(Reasoning, restored[0].Text);
        Assert.Equal(ProtectedData, restored[0].ProtectedData);
        Assert.Equal(ItemId, restored[0].ItemId);

        var wire = WireSerialize.SerializeMessages(new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-v4-flash",
            Messages = session.DeriveMessages(),
        });
        var carried = wire.Where(message => message.ReasoningContent is { Length: > 0 }).ToList();
        Assert.Single(carried);
        Assert.Equal(Reasoning, carried[0].ReasoningContent);
    }

    private static AssistantMessage AssistantMessage()
        => MessageFactory.CreateAssistantMessage(
        [
            new ReasoningBlock(Reasoning, ProtectedData, ItemId),
            new TextBlock("好的"),
            new ToolCallBlock(ToolCallId.Create("call_00_1"), "bash", """{"command":"ls"}"""),
        ], "deepseek-official", "deepseek-v4-flash");

    private static SessionEvent Event(int seq, string type, SessionEventPayload payload, SurfaceOp? surfaceOp = null) => new()
    {
        Type = type,
        Seq = seq,
        Time = 1_700_000_000_000 + seq,
        Data = payload,
        SurfaceOp = surfaceOp,
    };

    private string NewRoot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"dsh-reasoning-replay-{Guid.NewGuid():N}");
        _roots.Add(directory);
        return directory;
    }

    private static SessionHeader NewHeader(string root) => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = SessionId.Create(Guid.NewGuid().ToString("N")),
        CreatedAt = 1_700_000_000_000,
        Cwd = Path.Combine(root, "workspace"),
        IsSeeded = false,
    };

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
