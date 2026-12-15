using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;

namespace Dsh.Tests;

/** DeepSeek Messages wire serialization contracts for assistant blocks and native signatures. */
public sealed class DeepSeekWireSerializeTests
{
    private static JsonObject SerializeAssistant(Message message, string targetModel = "deepseek-flash")
    {
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = targetModel,
            Messages = [message],
        };
        var wire = WireSerialize.SerializeMessages(options);
        var json = JsonSerializer.Serialize(wire[0], DeepSeekWireJsonContext.Default.WireMessage);
        return JsonNode.Parse(json)!.AsObject();
    }

    [Fact]
    public void ToolCall_EmitsMessagesToolUseBlock()
    {
        var wire = SerializeAssistant(new Message
        {
            Id = MessageFactory.NewId(),
            Role = MessageRole.Assistant,
            Content = [new ToolCallBlock(ToolCallId.Create("call_00_x"), "bash", """{"command":"ls"}""")],
        });

        var call = wire["content"]![0]!;
        Assert.Equal("assistant", wire["role"]!.GetValue<string>());
        Assert.Equal("tool_use", call["type"]!.GetValue<string>());
        Assert.Equal("call_00_x", call["id"]!.GetValue<string>());
        Assert.Equal("bash", call["name"]!.GetValue<string>());
        Assert.Equal("ls", call["input"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void ToolCallWithReasoning_EmitsThinkingBlockWithOptionalSignature()
    {
        var replay = DeepSeekReplay.Encode("deepseek-flash",
        [
            new DeepSeekReplayBlock("reasoning", "sig_abc"),
            new DeepSeekReplayBlock("tool-call"),
        ]);
        var assistant = MessageFactory.CreateAssistantMessage(
        [
            new ReasoningBlock("check files first"),
            new ToolCallBlock(ToolCallId.Create("toon-0"), "bash", """{"command":"ls"}"""),
        ], "deepseek-official", "deepseek-flash", replay.Response);

        var sameModel = SerializeAssistant(assistant, "deepseek-flash");
        var thinking = sameModel["content"]![0]!;
        Assert.Equal("thinking", thinking["type"]!.GetValue<string>());
        Assert.Equal("check files first", thinking["thinking"]!.GetValue<string>());
        Assert.Equal("sig_abc", thinking["signature"]!.GetValue<string>());

        var crossModel = SerializeAssistant(assistant, "deepseek-v4-pro");
        Assert.Null(crossModel["content"]![0]!["signature"]);
    }

    [Fact]
    public void PlainText_EmitsSingleTextBlock()
    {
        var wire = SerializeAssistant(new Message
        {
            Id = MessageFactory.NewId(),
            Role = MessageRole.Assistant,
            Content = [new TextBlock("hello")],
        });

        var content = wire["content"]!.AsArray();
        Assert.Single(content);
        Assert.Equal("text", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("hello", content[0]!["text"]!.GetValue<string>());
    }
}
