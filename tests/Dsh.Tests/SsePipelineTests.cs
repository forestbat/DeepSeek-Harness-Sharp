using System.Text;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;

namespace Dsh.Tests;

public sealed class SsePipelineTests
{
    [Fact]
    public async Task ToolCallStream_ProducesAllChunks()
    {
        var lines = new[]
        {
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"call_1","name":"echo","input":{}}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":0}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":3}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
        };
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var chunks = new List<StreamChunk>();
        await foreach (var chunk in WireTranslate.Translate(
            SseParser.Parse(stream, null, TestContext.Current.CancellationToken),
            "deepseek-flash",
            TestContext.Current.CancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(5, chunks.Count);
        Assert.IsType<StreamChunk.BlockStart>(chunks[0]);
        Assert.IsType<StreamChunk.ToolCallDelta>(chunks[1]);
        Assert.IsType<StreamChunk.BlockEnd>(chunks[2]);
        Assert.IsType<StreamChunk.Usage>(chunks[3]);
        Assert.IsType<StreamChunk.Finish>(chunks[4]);
    }
}
