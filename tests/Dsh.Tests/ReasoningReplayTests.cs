using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * Verifies assistant thinking text and Messages replay signatures survive JSONL persistence and reach the wire.
 */
public sealed class ReasoningReplayTests : IDisposable
{
    private const string Reasoning = "Inspect the directory layout first before deciding what to read.";
    private const string Signature = "sig_native_v1_roundtrip";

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
                    new UserMessagePayload(MessageFactory.CreateUserText("inspect workspace")), new SurfaceOp.Append()),
                Event(2, SessionEventTypes.AssistantMessage,
                    new AssistantMessagePayload(1, 1, AssistantMessage()), new SurfaceOp.Append()),
                Event(3, SessionEventTypes.UserMessage,
                    new UserMessagePayload(MessageFactory.CreateUserText("continue")), new SurfaceOp.Append()),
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

        var wire = WireSerialize.SerializeMessages(new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-flash",
            Messages = session.DeriveMessages(),
        });
        var assistant = Assert.Single(wire, message => message.Role == "assistant");
        var thinking = Assert.Single(assistant.Content, block => block?["type"]?.GetValue<string>() == "thinking")!;
        Assert.Equal(Reasoning, thinking["thinking"]!.GetValue<string>());
        Assert.Equal(Signature, thinking["signature"]!.GetValue<string>());
    }

    private static AssistantMessage AssistantMessage()
    {
        var replay = DeepSeekReplay.Encode("deepseek-flash",
        [
            new DeepSeekReplayBlock("reasoning", Signature),
            new DeepSeekReplayBlock("text"),
            new DeepSeekReplayBlock("tool-call"),
        ]);
        return MessageFactory.CreateAssistantMessage(
        [
            new ReasoningBlock(Reasoning),
            new TextBlock("ok"),
            new ToolCallBlock(ToolCallId.Create("call_00_1"), "bash", """{"command":"ls"}"""),
        ], "deepseek-official", "deepseek-flash", replay.Response);
    }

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
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
