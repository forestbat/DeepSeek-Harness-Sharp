using System.Text.Json;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;

namespace Dsh.Tests;

public sealed class DeepSeekWireTests
{
    [Fact]
    public void SerializeRequestIncludesTopLevelSystemAndMessagesContent()
    {
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-flash",
            System = "system prompt",
            Messages = [MessageFactory.CreateUserText("hello")],
        };

        var wire = WireSerialize.SerializeRequest(options, new RequestDefaults());
        var json = JsonSerializer.Serialize(wire, DeepSeekJson.Options);
        using var document = JsonDocument.Parse(json);

        Assert.Equal("system prompt", document.RootElement.GetProperty("system").GetString());
        Assert.Equal("enabled", document.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high", document.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
        var messages = document.RootElement.GetProperty("messages");
        Assert.Single(messages.EnumerateArray());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("hello", messages[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void ReasoningOffDisablesThinkingAndOmitsOutputConfig()
    {
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-flash",
            Messages = [MessageFactory.CreateUserText("hello")],
            ReasoningEffort = ReasoningEffortId.Create("off"),
        };

        var wire = WireSerialize.SerializeRequest(options, new RequestDefaults());
        var json = JsonSerializer.Serialize(wire, DeepSeekJson.Options);
        using var document = JsonDocument.Parse(json);

        Assert.Equal("disabled", document.RootElement.GetProperty("thinking").GetProperty("type").GetString());
        Assert.False(document.RootElement.TryGetProperty("output_config", out _));
    }

    [Fact]
    public void InHistorySystemUpdateFlushesAfterUserTurnBeforeAssistant()
    {
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-flash",
            Messages =
            [
                MessageFactory.CreateSystemMessage([new TextBlock("initial system")], new PluginMessageSource("test")),
                MessageFactory.CreateUserText("turn 1"),
                MessageFactory.CreateAssistantMessage([new TextBlock("answer 1")], "deepseek-official", "deepseek-flash"),
                MessageFactory.CreateSystemMessage([new TextBlock("mid update")], new PluginMessageSource("test")),
                MessageFactory.CreateUserText("turn 2"),
            ],
        };

        var wire = WireSerialize.SerializeRequest(options, new RequestDefaults());
        var json = JsonSerializer.Serialize(wire, DeepSeekJson.Options);
        using var document = JsonDocument.Parse(json);

        Assert.Equal("initial system", document.RootElement.GetProperty("system").GetString());
        var messages = document.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength());
        Assert.Equal(["user", "assistant", "user", "system"],
            [.. messages.EnumerateArray().Select(item => item.GetProperty("role").GetString()!)]);
        Assert.Equal("mid update", messages[3].GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void HistoricalMalformedToolArgumentsFallBackToEmptyObject()
    {
        var callId = ToolCallId.Create("call_bad");
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-flash",
            Messages =
            [
                MessageFactory.CreateUserText("run"),
                MessageFactory.CreateAssistantMessage(
                    [new ToolCallBlock(callId, "bash", "{truncated")],
                    "deepseek-official",
                    "deepseek-flash"),
                MessageFactory.CreateToolResultMessage(callId, [new TextBlock("err")], true),
            ],
        };

        var wire = WireSerialize.SerializeRequest(options, new RequestDefaults());
        var json = JsonSerializer.Serialize(wire, DeepSeekJson.Options);
        using var document = JsonDocument.Parse(json);

        var toolUse = document.RootElement.GetProperty("messages")[1].GetProperty("content")[0];
        Assert.Equal("tool_use", toolUse.GetProperty("type").GetString());
        Assert.Equal("{}", toolUse.GetProperty("input").GetRawText());
    }
}
