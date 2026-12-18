using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Dsh.Llm.DeepSeek;

/**
 * Translates Messages API SSE frames into Harness StreamChunk events and durable replay state.
 */
public static class WireTranslate
{
    private const string MalformedResponseCode = "MALFORMED_RESPONSE";
    private const string UnsupportedContentCode = "UNSUPPORTED_CONTENT";
    private const string MessageStopEvent = "message_stop";

    private sealed class BlockState
    {
        public required int Index;
        public required string Kind;
        public string Text = "";
        public string Signature = "";
        public string? CallId;
        public string? Name;
        public string InitialJson = "{}";
        public string DeltaJson = "";
        public bool Closed;

        public DeepSeekReplayBlock ReplayBlock() => Kind == "reasoning" && Signature.Length > 0
            ? new DeepSeekReplayBlock(Kind, Signature)
            : new DeepSeekReplayBlock(Kind);

        public ContentBlock Close() => Kind switch
        {
            "text" => new TextBlock(Text),
            "reasoning" => new ReasoningBlock(Text),
            "tool-call" => new ToolCallBlock(
                ToolCallId.Create(CallId ?? ""),
                Name ?? "",
                DeltaJson.Length > 0 ? DeltaJson : InitialJson),
            _ => throw new InvalidOperationException($"cannot close block of kind \"{Kind}\""),
        };
    }

    private sealed class MutableUsage
    {
        public double UncachedInput;
        public double Output;
        public double? CacheRead;
        public double? CacheWrite;

        public TokenUsage Snapshot()
        {
            var input = UncachedInput + (CacheRead ?? 0) + (CacheWrite ?? 0);
            var total = input + Output;
            return new TokenUsage(input, Output, total, CacheRead, CacheWrite);
        }
    }

    public static async IAsyncEnumerable<StreamChunk> Translate(
        IAsyncEnumerable<SseFrame> frames,
        string model,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var blocks = new Dictionary<int, BlockState>();
        var order = new List<BlockState>();
        var usage = new MutableUsage();
        var started = false;
        FinishReason? reason = null;
        LlmException? refused = null;

        await foreach (var frame in frames.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (frame.Event == "ping")
                continue;
            if (frame.Data.Length == 0 && frame.Event != MessageStopEvent)
                continue;

            JsonElement root = default;
            var type = frame.Event;
            if (frame.Data.Length > 0)
            {
                root = ParseFrame(frame.Data);
                if (root.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
                    type = typeProp.GetString();
            }

            if (type == "error")
                throw new LlmException(BuildError(frame.Data, status: null, headers: null));
            if (type == "ping")
                continue;

            if (type == "message_start")
            {
                if (started)
                    throw Malformed("duplicate message_start");
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                    throw Malformed("message_start missing message");
                if (message.TryGetProperty("usage", out var startUsage) && startUsage.ValueKind != JsonValueKind.Undefined)
                    UpdateUsage(usage, startUsage);
                started = true;
                continue;
            }

            if (type is not ("content_block_start" or "content_block_delta" or "content_block_stop" or "message_delta" or MessageStopEvent))
                continue;
            if (!started)
                throw Malformed("event precedes message_start");

            switch (type)
            {
                case "content_block_start":
                    {
                        var wireIndex = IndexOf(root);
                        if (blocks.ContainsKey(wireIndex) || reason is not null || refused is not null)
                            throw Malformed("block starts after settlement or repeats an index");
                        var state = StartBlock(root, order.Count);
                        blocks[wireIndex] = state;
                        order.Add(state);
                        yield return new StreamChunk.BlockStart(state.Index, state.Kind);
                        if (state.Kind == "text" && state.Text.Length > 0)
                            yield return new StreamChunk.TextDelta(state.Index, state.Text);
                        else if (state.Kind == "reasoning" && state.Text.Length > 0)
                            yield return new StreamChunk.ReasoningDelta(state.Index, state.Text);
                        else if (state.Kind == "tool-call")
                            yield return new StreamChunk.ToolCallDelta(state.Index, ToolCallId.Create(state.CallId!), state.Name, "");
                        break;
                    }
                case "content_block_delta":
                    {
                        var wireIndex = IndexOf(root);
                        if (!blocks.TryGetValue(wireIndex, out var state) || state.Closed)
                            throw Malformed("delta without an open block");
                        if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                            throw Malformed("expected a JSON object delta");
                        if (TranslateDelta(state, delta) is { } chunk)
                            yield return chunk;
                        break;
                    }
                case "content_block_stop":
                    {
                        var wireIndex = IndexOf(root);
                        if (!blocks.TryGetValue(wireIndex, out var state) || state.Closed)
                            throw Malformed("stop without an open block");
                        state.Closed = true;
                        yield return new StreamChunk.BlockEnd(state.Index, state.Close());
                        break;
                    }
                case "message_delta":
                    {
                        if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                            throw Malformed("expected a JSON object delta");
                        if (delta.TryGetProperty("stop_reason", out var stopEl) && stopEl.ValueKind != JsonValueKind.Null && stopEl.ValueKind != JsonValueKind.Undefined)
                        {
                            var rawStop = stopEl.ValueKind == JsonValueKind.String ? stopEl.GetString() : throw Malformed("invalid stop_reason");
                            if (rawStop == "refusal")
                            {
                                delta.TryGetProperty("stop_details", out var stopDetails);
                                refused = BuildRefusal(stopDetails);
                            }
                            else
                            {
                                reason = MapStopReason(rawStop);
                            }
                        }
                        if (root.TryGetProperty("usage", out var deltaUsage) && deltaUsage.ValueKind != JsonValueKind.Undefined)
                            UpdateUsage(usage, deltaUsage);
                        break;
                    }
                case MessageStopEvent:
                    {
                        var snapshot = usage.Snapshot();
                        if (refused is not null)
                        {
                            yield return new StreamChunk.Usage(snapshot);
                            throw refused;
                        }
                        if (reason is null || order.Any(block => !block.Closed))
                            throw Malformed("message_stop without settled blocks and stop reason");
                        if (order.Count == 0 && reason is FinishReason.Stop)
                            throw new LlmException(new LlmFailure("DeepSeek Messages returned no content", LlmFailureCodes.EmptyResponse));
                        if (reason is not FinishReason.MaxTokens)
                        {
                            foreach (var block in order)
                            {
                                if (block.Kind == "tool-call")
                                    ValidateToolArguments(block.Name ?? "", block.Close() as ToolCallBlock);
                            }
                        }
                        yield return new StreamChunk.Usage(snapshot);
                        yield return new StreamChunk.Finish(reason, DeepSeekReplay.Encode(model, [.. order.Select(block => block.ReplayBlock())]));
                        yield break;
                    }
            }
        }

        throw new LlmException(new LlmFailure(
            $"DeepSeek Messages SSE stream ended before {MessageStopEvent}",
            LlmFailureCodes.StreamClosed));
    }

    public static LlmFailure BuildError(string rawJson, int? status, HttpResponseHeaders? headers)
    {
        WireErrorBody? providerError = null;
        var message = $"DeepSeek Messages request failed ({status?.ToString() ?? "stream error"})";
        try
        {
            providerError = JsonSerializer.Deserialize<WireError>(rawJson, DeepSeekJson.Options)?.Error;
            if (!string.IsNullOrEmpty(providerError?.Message))
                message = providerError.Message;
        }
        catch (JsonException)
        {
            // HTTP status remains authoritative when gateway JSON is malformed.
        }

        var errorType = providerError?.Type ?? "";
        var detail = string.Join(' ', new[] { errorType, providerError?.Code, providerError?.Message }
            .Where(part => !string.IsNullOrEmpty(part)));
        var code = ResolveFailureCode(status, errorType, detail);
        var delay = headers is not null && headers.TryGetValues("retry-after", out var values)
            ? RetryAfterHeader.ParseMs(values.FirstOrDefault(), DateTimeOffset.UtcNow)
            : null;
        var requestId = ExtractRequestId(headers);
        return new LlmFailure(message, code, status, delay, requestId);
    }

    public static string ExtractDetail(string rawJson)
    {
        try
        {
            var err = JsonSerializer.Deserialize<WireError>(rawJson, DeepSeekJson.Options)?.Error;
            if (err is null)
                return "";
            return string.Join(' ', new[] { err.Code, err.Type, err.Message }.Where(part => !string.IsNullOrEmpty(part)));
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static string ResolveFailureCode(int? status, string errorType, string detail)
    {
        if (status is 401 or 403 || errorType is "authentication_error" or "permission_error")
            return "AUTH";
        if (LlmFailureClassifiers.IsQuotaExceededError(detail) || status == 402)
            return LlmFailureCodes.Quota;
        if (status == 429 || errorType == "rate_limit_error")
            return LlmFailureCodes.RateLimit;
        if (LlmFailureClassifiers.IsContextWindowExceededError(detail))
            return LlmFailureCodes.ContextWindowExceeded;
        if (status is 400 or 413 || errorType == "invalid_request_error")
            return "INVALID_REQUEST";
        if (status >= 500 || errorType is "api_error" or "overloaded_error")
            return LlmFailureCodes.Server;
        return status is { } code ? $"HTTP_{code}" : LlmFailureCodes.Server;
    }

    private static ProviderRequestId? ExtractRequestId(HttpResponseHeaders? headers)
    {
        if (headers is null)
            return null;
        string[] names = ["request-id", "x-request-id", "x-deepseek-request-id"];
        foreach (var name in names)
        {
            if (headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { Length: > 0 } id)
                return ProviderRequestId.Create(id);
        }
        return null;
    }

    private static JsonElement ParseFrame(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw Malformed("expected a JSON object event");
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new LlmException(new LlmFailure(
                $"malformed SSE payload: {payload[..Math.Min(payload.Length, 120)]}",
                MalformedResponseCode));
        }
    }

    private static int IndexOf(JsonElement frame)
    {
        if (!frame.TryGetProperty("index", out var indexEl)
            || indexEl.ValueKind != JsonValueKind.Number
            || !indexEl.TryGetInt32(out var index)
            || index < 0)
        {
            throw Malformed("invalid block index");
        }
        return index;
    }

    private static BlockState StartBlock(JsonElement root, int localIndex)
    {
        if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object)
            throw Malformed("missing content_block object");
        var wireType = RequiredString(block, "type");
        switch (wireType)
        {
            case "text":
                return new BlockState
                {
                    Index = localIndex,
                    Kind = "text",
                    Text = RequiredString(block, "text"),
                };
            case "thinking":
                return new BlockState
                {
                    Index = localIndex,
                    Kind = "reasoning",
                    Text = RequiredString(block, "thinking"),
                    Signature = block.TryGetProperty("signature", out var sigEl) && sigEl.ValueKind != JsonValueKind.Undefined
                        ? EnsureString(sigEl)
                        : "",
                };
            case "tool_use":
                var id = RequiredString(block, "id");
                var name = RequiredString(block, "name");
                if (id.Length == 0 || name.Length == 0)
                    throw Malformed("empty tool identity");
                if (!block.TryGetProperty("input", out var inputEl) || inputEl.ValueKind != JsonValueKind.Object)
                    throw Malformed("tool_use input must be a JSON object");
                return new BlockState
                {
                    Index = localIndex,
                    Kind = "tool-call",
                    CallId = id,
                    Name = name,
                    InitialJson = inputEl.GetRawText(),
                };
            default:
                throw new LlmException(new LlmFailure(
                    $"DeepSeek Messages does not support response block \"{wireType}\"",
                    UnsupportedContentCode));
        }
    }

    private static StreamChunk? TranslateDelta(BlockState state, JsonElement delta)
    {
        var deltaType = delta.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
            ? typeEl.GetString()
            : null;
        if (deltaType == "text_delta" && state.Kind == "text")
        {
            var text = RequiredString(delta, "text");
            state.Text += text;
            return new StreamChunk.TextDelta(state.Index, text);
        }
        if (deltaType == "thinking_delta" && state.Kind == "reasoning")
        {
            var text = RequiredString(delta, "thinking");
            state.Text += text;
            return new StreamChunk.ReasoningDelta(state.Index, text);
        }
        if (deltaType == "signature_delta" && state.Kind == "reasoning")
        {
            state.Signature += RequiredString(delta, "signature");
            return null;
        }
        if (deltaType == "input_json_delta" && state.Kind == "tool-call")
        {
            var partial = RequiredString(delta, "partial_json");
            state.DeltaJson += partial;
            return new StreamChunk.ToolCallDelta(state.Index, ToolCallId.Create(state.CallId!), state.Name, partial);
        }
        throw Malformed($"unsupported delta \"{deltaType}\" for {state.Kind}");
    }

    private static void UpdateUsage(MutableUsage usage, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Malformed("usage must be a JSON object");
        if (ReadTokenCount(element, "input_tokens") is { } input)
            usage.UncachedInput = input;
        if (ReadTokenCount(element, "output_tokens") is { } output)
            usage.Output = output;
        if (ReadTokenCount(element, "cache_read_input_tokens") is { } cacheRead)
            usage.CacheRead = cacheRead;
        if (ReadTokenCount(element, "cache_creation_input_tokens") is { } cacheWrite)
            usage.CacheWrite = cacheWrite;
    }

    private static double? ReadTokenCount(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Undefined)
            return null;
        if (prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetDouble(out var number)
            || !double.IsFinite(number)
            || !double.IsInteger(number)
            || number < 0)
        {
            throw Malformed($"invalid {name}");
        }
        return number;
    }

    private static FinishReason MapStopReason(string? reason) => reason switch
    {
        "end_turn" or "stop_sequence" => new FinishReason.Stop(),
        "tool_use" => new FinishReason.ToolCalls(),
        "max_tokens" => new FinishReason.MaxTokens(),
        _ => throw Malformed($"unsupported stop reason \"{reason}\""),
    };

    private static LlmException BuildRefusal(JsonElement details)
    {
        var explanation = details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("explanation", out var explanationEl)
            && explanationEl.ValueKind == JsonValueKind.String
                ? explanationEl.GetString()
                : null;
        var detail = string.IsNullOrEmpty(explanation) ? "" : $": {explanation}";
        return new LlmException(new LlmFailure(
            $"DeepSeek refused to answer under its content safety review{detail}",
            LlmFailureCodes.ContentRefused));
    }

    private static void ValidateToolArguments(string name, ToolCallBlock? block)
    {
        if (block is null)
            return;
        var problem = "Tool arguments must be a JSON object";
        try
        {
            using var doc = JsonDocument.Parse(block.Arguments);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                return;
        }
        catch (JsonException error)
        {
            problem = error.Message;
        }
        throw new LlmException(new LlmFailure(
            $"Tool call \"{name}\": {problem}\n\nReceived arguments:\n{block.Arguments}",
            LlmFailureCodes.InvalidToolArguments));
    }

    private static string RequiredString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
            throw Malformed($"missing string field \"{propertyName}\"");
        return EnsureString(prop);
    }

    private static string EnsureString(JsonElement prop)
        => prop.ValueKind == JsonValueKind.String ? prop.GetString()! : throw Malformed("expected a string field");

    private static LlmException Malformed(string detail)
        => new(new LlmFailure($"DeepSeek Messages stream: {detail}", MalformedResponseCode));
}
