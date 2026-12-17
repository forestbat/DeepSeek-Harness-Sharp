using System.Text.Json;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;

namespace Dsh.Tests;

public sealed class TranslateTests
{
    private const string Model = "deepseek-flash";

    private static async IAsyncEnumerable<SseFrame> Feed(params (string Event, object Payload)[] frames)
    {
        foreach (var (name, payload) in frames)
            yield return new SseFrame(name, payload is string text ? text : JsonSerializer.Serialize(payload));
        await Task.CompletedTask;
    }

    private static async Task<List<StreamChunk>> Collect(IAsyncEnumerable<StreamChunk> stream)
    {
        var output = new List<StreamChunk>();
        await foreach (var chunk in stream)
            output.Add(chunk);
        return output;
    }

    [Fact]
    public async Task Text_StreamsBlocksUsageAndReplayState()
    {
        var chunks = await Collect(WireTranslate.Translate(Feed(
            ("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 3, cache_read_input_tokens = 2 } } }),
            ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "Hel" } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "lo" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 2 } }),
            ("message_stop", new { type = "message_stop" })),
            Model,
            TestContext.Current.CancellationToken));

        Assert.Equal(6, chunks.Count);
        Assert.Equal(new StreamChunk.BlockStart(0, "text"), chunks[0]);
        Assert.Equal(new StreamChunk.TextDelta(0, "Hel"), chunks[1]);
        Assert.Equal(new StreamChunk.TextDelta(0, "lo"), chunks[2]);
        Assert.Equal(new StreamChunk.BlockEnd(0, new TextBlock("Hello")), chunks[3]);
        Assert.Equal(new StreamChunk.Usage(new TokenUsage(5, 2, 7, CacheReadTokens: 2)), chunks[4]);
        var finish = Assert.IsType<StreamChunk.Finish>(chunks[5]);
        Assert.Equal(new FinishReason.Stop(), finish.Reason);
        Assert.Equal(DeepSeekReplay.Kind, finish.ReplayState!.Response.GetProperty("response").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Thinking_CapturesSignatureInReplayState()
    {
        var chunks = await Collect(WireTranslate.Translate(Feed(
            ("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 5 } } }),
            ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "reason" } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = "sig_1" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            ("content_block_start", new { type = "content_block_start", index = 1, content_block = new { type = "text", text = "ok" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 1 }),
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 4 } }),
            ("message_stop", new { type = "message_stop" })),
            Model,
            TestContext.Current.CancellationToken));

        var finish = chunks.OfType<StreamChunk.Finish>().Single();
        var blocks = finish.ReplayState!.Response.GetProperty("blocks");
        Assert.Equal("sig_1", blocks[0].GetProperty("signature").GetString());
    }

    [Fact]
    public async Task Refusal_EmitsBilledUsageBeforeThrowingContentRefused()
    {
        var stream = WireTranslate.Translate(Feed(
            ("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 12, cache_read_input_tokens = 8 } } }),
            ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "unsafe prefix" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            ("message_delta", new
            {
                type = "message_delta",
                delta = new { stop_reason = "refusal", stop_details = new { explanation = "blocked image content" } },
                usage = new { output_tokens = 5 },
            }),
            ("message_stop", new { type = "message_stop" })),
            Model,
            TestContext.Current.CancellationToken);

        var received = new List<StreamChunk>();
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var chunk in stream)
                received.Add(chunk);
        });

        Assert.Equal(LlmFailureCodes.ContentRefused, error.Failure.Code);
        Assert.Contains("blocked image content", error.Message);
        var usage = Assert.Single(received.OfType<StreamChunk.Usage>());
        Assert.Equal(new TokenUsage(20, 5, 25, CacheReadTokens: 8), usage.Value);
    }

    [Fact]
    public async Task ToolCall_InvalidArgumentsThrowInvalidToolArguments()
    {
        var stream = WireTranslate.Translate(Feed(
            ("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 5 } } }),
            ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "call_1", name = "bash", input = new { } } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = "[1,2]" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = "tool_use" }, usage = new { output_tokens = 2 } }),
            ("message_stop", new { type = "message_stop" })),
            Model,
            TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<LlmException>(async () => await Collect(stream));
        Assert.Equal(LlmFailureCodes.InvalidToolArguments, error.Failure.Code);
        Assert.Contains("bash", error.Message);
    }

    [Fact]
    public async Task ToolCall_MaxTokensAllowsTruncatedArguments()
    {
        var chunks = await Collect(WireTranslate.Translate(Feed(
            ("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 5 } } }),
            ("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "tool_use", id = "call_1", name = "bash", input = new { } } }),
            ("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "input_json_delta", partial_json = "{\"cmd\":" } }),
            ("content_block_stop", new { type = "content_block_stop", index = 0 }),
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = "max_tokens" }, usage = new { output_tokens = 2 } }),
            ("message_stop", new { type = "message_stop" })),
            Model,
            TestContext.Current.CancellationToken));

        Assert.Equal(new FinishReason.MaxTokens(), chunks.OfType<StreamChunk.Finish>().Single().Reason);
    }

    [Fact]
    public async Task EmptyStopThrowsEmptyResponse()
    {
        var stream = WireTranslate.Translate(Feed(
            ("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 3 } } }),
            ("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 0 } }),
            ("message_stop", new { type = "message_stop" })),
            Model,
            TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<LlmException>(async () => await Collect(stream));
        Assert.Equal(LlmFailureCodes.EmptyResponse, error.Failure.Code);
    }

    [Fact]
    public async Task TruncatedStreamThrowsStreamClosed()
    {
        var error = await Assert.ThrowsAsync<LlmException>(async () => await Collect(WireTranslate.Translate(
            Feed(("message_start", new { type = "message_start", message = new { usage = new { input_tokens = 3 } } })),
            Model,
            TestContext.Current.CancellationToken)));
        Assert.Equal(LlmFailureCodes.StreamClosed, error.Failure.Code);
    }

    [Fact]
    public async Task InBandErrorEventMapsFailureCode()
    {
        var error = await Assert.ThrowsAsync<LlmException>(async () => await Collect(WireTranslate.Translate(
            Feed(("error", new { type = "error", error = new { type = "rate_limit_error", message = "slow down" } })),
            Model,
            TestContext.Current.CancellationToken)));
        Assert.Equal(LlmFailureCodes.RateLimit, error.Failure.Code);
        Assert.Equal("slow down", error.Message);
    }
}
