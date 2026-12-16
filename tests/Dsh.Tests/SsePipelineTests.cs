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

    [Fact]
    public async Task DataFrames_PulseOnActivityWithoutHeartbeatComments()
    {
        var lines = new[]
        {
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hi"}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":0}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
        };
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var activityPulses = 0;
        var chunks = new List<StreamChunk>();
        await foreach (var chunk in WireTranslate.Translate(
            SseParser.Parse(stream, () => activityPulses++, TestContext.Current.CancellationToken),
            "deepseek-flash",
            TestContext.Current.CancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.True(activityPulses >= 6, $"expected data frames to pulse activity, got {activityPulses}");
        Assert.Contains(chunks, chunk => chunk is StreamChunk.TextDelta { Text: "hi" });
        Assert.Contains(chunks, chunk => chunk is StreamChunk.Finish { Reason: FinishReason.Stop });
    }

    [Fact]
    public async Task CommentLines_PulseOnActivity()
    {
        var lines = new[]
        {
            ": keep-alive",
            ": another heartbeat",
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":1}}}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"ok"}}""",
            "",
            "event: content_block_stop",
            """data: {"type":"content_block_stop","index":0}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}""",
            "",
        };
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var activityPulses = 0;
        await foreach (var _ in WireTranslate.Translate(
            SseParser.Parse(stream, () => activityPulses++, TestContext.Current.CancellationToken),
            "deepseek-flash",
            TestContext.Current.CancellationToken))
        {
        }

        Assert.True(activityPulses >= 2);
    }

    [Fact]
    public async Task TruncatedStreamThroughParser_ThrowsStreamClosed()
    {
        var lines = new[]
        {
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":5}}}""",
            "",
        };
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in WireTranslate.Translate(
                SseParser.Parse(stream, null, TestContext.Current.CancellationToken),
                "deepseek-flash",
                TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(LlmFailureCodes.StreamClosed, error.Failure.Code);
    }
}
