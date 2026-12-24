using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.PiAi;

/**
 * NativeAOT-safe OpenAI Codex Responses adapter targeting https://chatgpt.com/backend-api/codex/responses.
 * Emits store=false developer-anchored prompts with encrypted reasoning replay and parses Responses SSE streams.
 */
public sealed class PiAiCodexResponsesAdapter : LlmAdapter
{
    public const string DefaultBaseUrl = "https://chatgpt.com/backend-api";

    private const int MinOutputTokens = 16;

    private static readonly IReadOnlyList<string> StandardEfforts = ["low", "medium", "high", "xhigh"];

    private readonly string _providerId;
    private readonly string _endpointUrl;
    private readonly IReadOnlyList<ProviderModelSpec> _models;
    private readonly HttpClient _http;
    private readonly ModelsDevReasoningSource _modelsDev;

    public PiAiCodexResponsesAdapter(
        string providerId,
        string baseUrl,
        IReadOnlyList<ProviderModelSpec>? models = null,
        HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        _providerId = providerId;
        _endpointUrl = ResolveCodexUrl(baseUrl);
        _models = models ?? [];
        _http = httpClient ?? new HttpClient();
        _modelsDev = new ModelsDevReasoningSource("openai", baseUrl);
        ProviderInfo = new LlmProviderInfo(providerId, "OpenAI Codex (ChatGPT Subscription)");
    }

    public override LlmProviderInfo ProviderInfo { get; }

    public override ResolvedRetryPolicy ProviderRetryPolicy { get; } = ResolvedRetryPolicy.Resolve(null, "openai-compatible");

    public override IReadOnlyList<LlmModelInfo> ListModels()
        => [.. _models.Select(spec => new LlmModelInfo(
            _providerId,
            spec.Id,
            spec.Name ?? spec.Id,
            null,
            _modelsDev.InputModalitiesFor(spec.Id) ?? ["text", "image"]))];

    public override LlmResolvedModelInfo ResolveModel(string model)
    {
        var declared = _models.FirstOrDefault(spec => spec.Id == model);
        var reasoning = _modelsDev.ReasoningFor(model) ?? LlmModelReasoningInfo.FromIds(StandardEfforts);
        return new LlmResolvedModelInfo(
            _providerId,
            model,
            declared?.Name ?? model,
            null,
            _modelsDev.InputModalitiesFor(model) ?? ["text", "image"],
            declared?.ContextWindow ?? _modelsDev.ContextWindowFor(model) ?? 272000,
            declared?.MaxOutputTokens ?? 128000,
            reasoning);
    }

    public override async IAsyncEnumerable<StreamChunk> Stream(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var payload = BuildRequestJson(options);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (options.SessionId?.Value is { Length: > 0 } sessionId)
        {
            var clamped = ClampCacheKey(sessionId);
            request.Headers.TryAddWithoutValidation("session-id", clamped);
            request.Headers.TryAddWithoutValidation("x-client-request-id", clamped);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure("Codex request aborted by caller", "ABORTED"));
        }
        catch (Exception error) when (error is not LlmException)
        {
            throw new LlmException(new LlmFailure(
                $"Codex Responses request failed: {error.Message}",
                LlmFailureCodes.Transport), error);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new LlmException(BuildHttpFailure(response, raw), new Exception(raw));
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var chunk in TranslateStreamAsync(stream, cancellationToken).ConfigureAwait(false))
                yield return chunk;
        }
    }

    public static string ResolveCodexUrl(string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        if (raw.EndsWith("/codex/responses", StringComparison.OrdinalIgnoreCase))
            return raw;
        if (raw.EndsWith("/codex", StringComparison.OrdinalIgnoreCase))
            return $"{raw}/responses";
        return $"{raw}/codex/responses";
    }

    internal static string BuildRequestJson(GenerateOptions options)
    {
        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["store"] = false,
            ["stream"] = true,
            ["input"] = BuildInputItems(options),
            ["text"] = new JsonObject { ["verbosity"] = "low" },
            ["include"] = new JsonArray("reasoning.encrypted_content"),
            ["tool_choice"] = "auto",
            ["parallel_tool_calls"] = true,
        };
        if (options.SessionId?.Value is { Length: > 0 } sessionId)
            body["prompt_cache_key"] = ClampCacheKey(sessionId);
        if (options.MaxTokens is { } maxTokens)
            body["max_output_tokens"] = Math.Max(maxTokens, MinOutputTokens);
        if (options.Temperature is { } temperature)
            body["temperature"] = temperature;
        if (options.Tools is { Count: > 0 } tools)
            body["tools"] = BuildTools(tools);
        if (options.ReasoningEffort is { } effort)
        {
            body["reasoning"] = new JsonObject
            {
                ["effort"] = MapEffort(effort.Value),
                ["summary"] = "auto",
            };
        }
        return body.ToJsonString();
    }

    private static JsonArray BuildInputItems(GenerateOptions options)
    {
        var items = new JsonArray();
        if (!string.IsNullOrWhiteSpace(options.System))
            items.Add(new JsonObject { ["role"] = "developer", ["content"] = options.System });

        foreach (var message in ToolResultImages.Relay(options.Messages))
        {
            switch (message.Role)
            {
                case MessageRole.System:
                    var sysText = string.Concat(message.Content.OfType<TextBlock>().Select(b => b.Text));
                    if (!string.IsNullOrWhiteSpace(sysText))
                        items.Add(new JsonObject { ["role"] = "developer", ["content"] = sysText });
                    break;
                case MessageRole.Assistant:
                    AppendAssistantItems(items, message.Content);
                    break;
                default:
                    var toolResults = message.Content.OfType<ToolResultBlock>().ToList();
                    if (toolResults.Count > 0)
                    {
                        foreach (var result in toolResults)
                            items.Add(BuildToolResultItem(options, result));
                    }
                    else
                    {
                        items.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = BuildUserContent(options, message.Content),
                        });
                    }
                    break;
            }
        }
        return items;
    }

    private static JsonArray BuildUserContent(GenerateOptions options, IReadOnlyList<ContentBlock> blocks)
    {
        var content = new JsonArray();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text when text.Text.Length > 0:
                    content.Add(new JsonObject { ["type"] = "input_text", ["text"] = text.Text });
                    break;
                case ImageBlock image:
                    var data = Convert.ToBase64String(AttachmentResolution.Resolve(options, image.Attachment).Span);
                    content.Add(new JsonObject
                    {
                        ["type"] = "input_image",
                        ["detail"] = "auto",
                        ["image_url"] = $"data:{image.Attachment.MediaType};base64,{data}",
                    });
                    break;
            }
        }
        if (content.Count == 0)
            content.Add(new JsonObject { ["type"] = "input_text", ["text"] = "" });
        return content;
    }

    private static void AppendAssistantItems(JsonArray items, IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ReasoningBlock reasoning when reasoning.ProtectedData is { Length: > 0 } || reasoning.ItemId is { Length: > 0 }:
                    var item = new JsonObject { ["type"] = "reasoning" };
                    if (reasoning.ItemId is { Length: > 0 })
                        item["id"] = reasoning.ItemId;
                    if (reasoning.ProtectedData is { Length: > 0 })
                        item["encrypted_content"] = reasoning.ProtectedData;
                    if (reasoning.Text.Length > 0)
                        item["summary"] = new JsonArray(new JsonObject { ["type"] = "summary_text", ["text"] = reasoning.Text });
                    items.Add(item);
                    break;
                case TextBlock text when text.Text.Length > 0:
                    items.Add(new JsonObject
                    {
                        ["type"] = "message",
                        ["role"] = "assistant",
                        ["status"] = "completed",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "output_text",
                            ["text"] = text.Text,
                            ["annotations"] = new JsonArray(),
                        }),
                    });
                    break;
                case ToolCallBlock call:
                    var (callId, itemId) = SplitToolCallId(call.Id.Value);
                    var callObj = new JsonObject
                    {
                        ["type"] = "function_call",
                        ["call_id"] = callId,
                        ["name"] = call.Name,
                        ["arguments"] = string.IsNullOrWhiteSpace(call.Arguments) ? "{}" : call.Arguments,
                    };
                    if (itemId is { Length: > 0 })
                        callObj["id"] = itemId;
                    items.Add(callObj);
                    break;
            }
        }
    }

    private static JsonObject BuildToolResultItem(GenerateOptions options, ToolResultBlock result)
    {
        var (callId, _) = SplitToolCallId(result.ToolCallId.Value);
        var text = string.Join("\n", result.Content.OfType<TextBlock>().Select(b => b.Text));
        var images = result.Content.OfType<ImageBlock>().ToList();
        JsonNode output;
        if (images.Count == 0)
        {
            output = JsonValue.Create(text.Length > 0 ? text : "(no tool output)");
        }
        else
        {
            var array = new JsonArray();
            if (text.Length > 0)
                array.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
            foreach (var image in images)
            {
                var data = Convert.ToBase64String(AttachmentResolution.Resolve(options, image.Attachment).Span);
                array.Add(new JsonObject
                {
                    ["type"] = "input_image",
                    ["detail"] = "auto",
                    ["image_url"] = $"data:{image.Attachment.MediaType};base64,{data}",
                });
            }
            output = array;
        }
        return new JsonObject
        {
            ["type"] = "function_call_output",
            ["call_id"] = callId,
            ["output"] = output,
        };
    }

    private static JsonArray BuildTools(IReadOnlyList<ToolSchema> tools)
    {
        var array = new JsonArray();
        foreach (var tool in tools)
        {
            array.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters.DeepClone(),
                ["strict"] = false,
            });
        }
        return array;
    }

    private static async IAsyncEnumerable<StreamChunk> TranslateStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var state = new CodexStreamState();
        await foreach (var frame in SseFrameReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            var data = frame.Data.Trim();
            if (data.Length == 0 || data == "[DONE]")
                continue;
            var root = ParseEvent(data);
            var type = root.TryGetProperty("type", out var tp) ? tp.GetString() : frame.EventName;
            foreach (var chunk in ProcessEvent(type, root, state))
                yield return chunk;
            if (type is "response.completed" or "response.done" or "response.incomplete")
                yield break;
        }
        throw new LlmException(new LlmFailure("Codex stream ended without response completion", LlmFailureCodes.StreamClosed));
    }

    private static IEnumerable<StreamChunk> ProcessEvent(string? type, JsonElement root, CodexStreamState state)
    {
        switch (type)
        {
            case "error":
            case "response.failed":
                throw BuildStreamFailure(type, root);
            case "response.output_item.added":
                if (root.TryGetProperty("item", out var added))
                {
                    var opened = state.OpenItem(added);
                    if (opened is not null)
                        yield return new StreamChunk.BlockStart(opened.Index, opened.Kind);
                }
                break;
            case "response.output_text.delta":
                if (root.TryGetProperty("delta", out var textDeltaEl) && textDeltaEl.GetString() is { Length: > 0 } td)
                {
                    var block = state.EnsureTextBlock(out var started);
                    if (started)
                        yield return new StreamChunk.BlockStart(block.Index, "text");
                    block.Text.Append(td);
                    yield return new StreamChunk.TextDelta(block.Index, td);
                }
                break;
            case "response.reasoning_summary_text.delta":
            case "response.reasoning_text.delta":
                if (root.TryGetProperty("delta", out var reasonDeltaEl) && reasonDeltaEl.GetString() is { Length: > 0 } rd)
                {
                    var block = state.EnsureReasoningBlock(out var started);
                    if (started)
                        yield return new StreamChunk.BlockStart(block.Index, "reasoning");
                    block.Text.Append(rd);
                    yield return new StreamChunk.ReasoningDelta(block.Index, rd);
                }
                break;
            case "response.function_call_arguments.delta":
                if (root.TryGetProperty("delta", out var argDeltaEl) && argDeltaEl.GetString() is { Length: > 0 } ad)
                {
                    var itemId = root.TryGetProperty("item_id", out var iid) ? iid.GetString() : null;
                    var block = state.FindToolBlock(itemId);
                    if (block is not null)
                    {
                        block.Arguments.Append(ad);
                        yield return new StreamChunk.ToolCallDelta(block.Index, ToolCallId.Create(block.CallId!), block.Name, ad);
                    }
                }
                break;
            case "response.output_item.done":
                if (root.TryGetProperty("item", out var doneItem))
                {
                    foreach (var chunk in state.CloseItem(doneItem))
                        yield return chunk;
                }
                break;
            case "response.completed":
            case "response.done":
            case "response.incomplete":
                foreach (var remaining in state.FlushOpenBlocks())
                    yield return remaining;
                if (root.TryGetProperty("response", out var resp))
                {
                    if (TryExtractUsage(resp) is { } usage)
                        yield return new StreamChunk.Usage(usage);
                }
                var isIncomplete = type == "response.incomplete";
                FinishReason finish = isIncomplete
                    ? new FinishReason.MaxTokens()
                    : state.SawToolCalls ? new FinishReason.ToolCalls() : new FinishReason.Stop();
                yield return new StreamChunk.Finish(finish);
                break;
        }
    }

    private static TokenUsage? TryExtractUsage(JsonElement response)
    {
        if (!response.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;
        static double? Num(JsonElement el, string key) => el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
        var input = Num(usage, "input_tokens") ?? 0;
        var output = Num(usage, "output_tokens") ?? 0;
        var total = Num(usage, "total_tokens") ?? input + output;
        double? cached = null;
        if (usage.TryGetProperty("input_tokens_details", out var inDetails))
            cached = Num(inDetails, "cached_tokens");
        double? reasoning = null;
        if (usage.TryGetProperty("output_tokens_details", out var outDetails))
            reasoning = Num(outDetails, "reasoning_tokens");
        return new TokenUsage(input, output, total, cached, null, reasoning);
    }

    private static LlmException BuildStreamFailure(string type, JsonElement root)
    {
        var message = "Codex stream failed";
        string? code = null;
        if (root.TryGetProperty("response", out var resp) && resp.TryGetProperty("error", out var rErr))
        {
            message = rErr.TryGetProperty("message", out var mp) ? mp.GetString() ?? message : message;
            code = rErr.TryGetProperty("code", out var cp) ? cp.GetString() : null;
        }
        else if (root.TryGetProperty("error", out var err))
        {
            message = err.TryGetProperty("message", out var mp) ? mp.GetString() ?? message : message;
            code = err.TryGetProperty("code", out var cp) ? cp.GetString() : null;
        }
        else if (root.TryGetProperty("message", out var msgProp))
        {
            message = msgProp.GetString() ?? message;
        }
        return new LlmException(new LlmFailure(message, MapErrorCode(0, code, message)));
    }

    private static LlmFailure BuildHttpFailure(HttpResponseMessage response, string raw)
    {
        var status = (int)response.StatusCode;
        var message = $"Codex API error (HTTP {status})";
        string? code = null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                message = err.TryGetProperty("message", out var m) ? m.GetString() ?? message : message;
                code = err.TryGetProperty("code", out var c) ? c.GetString() : null;
            }
            else if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
            {
                message = detail.GetString() ?? message;
            }
        }
        catch (JsonException)
        {
        }
        var delay = RetryAfterHeader.ParseMs(
            response.Headers.TryGetValues("retry-after", out var vals) ? vals.FirstOrDefault() : null,
            DateTimeOffset.UtcNow);
        return new LlmFailure(message, MapErrorCode(status, code, message), status, delay);
    }

    private static string MapErrorCode(int status, string? code, string message)
    {
        if (status is 401 or 403)
            return LlmFailureCodes.InvalidCredential;
        if (LlmFailureClassifiers.IsQuotaExceededError($"{code} {message}"))
            return LlmFailureCodes.Quota;
        if (status == 429)
            return LlmFailureCodes.RateLimit;
        if (LlmFailureClassifiers.IsContextWindowExceededError($"{code} {message}"))
            return LlmFailureCodes.ContextWindowExceeded;
        if (status >= 500)
            return LlmFailureCodes.Server;
        return status > 0 ? $"HTTP_{status}" : LlmFailureCodes.Server;
    }

    private static string MapEffort(string effort) => effort switch
    {
        "off" => "none",
        "max" => "xhigh",
        _ => effort,
    };

    private static string ClampCacheKey(string sessionId)
        => sessionId.Length <= 64 ? sessionId : sessionId[..64];

    private static (string CallId, string? ItemId) SplitToolCallId(string id)
    {
        var sep = id.IndexOf('|');
        return sep > 0 ? (id[..sep], id[(sep + 1)..]) : (id, null);
    }

    private static JsonElement ParseEvent(string data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new LlmException(new LlmFailure("Malformed Codex SSE payload", "MALFORMED_RESPONSE"));
        }
    }

    private sealed class CodexStreamState
    {
        private readonly List<OpenCodexBlock> _open = [];
        private int _nextIndex;
        private OpenCodexBlock? _text;
        private OpenCodexBlock? _reasoning;

        public bool SawToolCalls { get; private set; }

        public OpenCodexBlock? OpenItem(JsonElement item)
        {
            var type = item.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            var itemId = item.TryGetProperty("id", out var ip) ? ip.GetString() : null;
            if (type == "function_call")
            {
                SawToolCalls = true;
                var callId = item.TryGetProperty("call_id", out var cid) ? cid.GetString() : itemId;
                var name = item.TryGetProperty("name", out var np) ? np.GetString() : null;
                var combined = itemId is { Length: > 0 } && callId != itemId ? $"{callId}|{itemId}" : callId ?? $"call-{_nextIndex}";
                var block = new OpenCodexBlock(_nextIndex++, "tool-call", itemId, combined, name);
                _open.Add(block);
                return block;
            }
            if (type == "reasoning")
            {
                _reasoning = new OpenCodexBlock(_nextIndex++, "reasoning", itemId);
                _open.Add(_reasoning);
                return _reasoning;
            }
            return null;
        }

        public OpenCodexBlock EnsureTextBlock(out bool started)
        {
            if (_text is not null)
            {
                started = false;
                return _text;
            }
            _text = new OpenCodexBlock(_nextIndex++, "text", null);
            _open.Add(_text);
            started = true;
            return _text;
        }

        public OpenCodexBlock EnsureReasoningBlock(out bool started)
        {
            if (_reasoning is not null)
            {
                started = false;
                return _reasoning;
            }
            _reasoning = new OpenCodexBlock(_nextIndex++, "reasoning", null);
            _open.Add(_reasoning);
            started = true;
            return _reasoning;
        }

        public OpenCodexBlock? FindToolBlock(string? itemId)
            => itemId is null ? null : _open.LastOrDefault(b => b.Kind == "tool-call" && b.ItemId == itemId);

        public IEnumerable<StreamChunk> CloseItem(JsonElement item)
        {
            var type = item.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            var itemId = item.TryGetProperty("id", out var ip) ? ip.GetString() : null;
            if (type == "reasoning" && _reasoning is { } reasoning)
            {
                if (itemId is { Length: > 0 })
                    reasoning.ItemId = itemId;
                if (item.TryGetProperty("encrypted_content", out var enc) && enc.ValueKind == JsonValueKind.String)
                    reasoning.ProtectedData = enc.GetString();
                _open.Remove(reasoning);
                _reasoning = null;
                yield return new StreamChunk.BlockEnd(reasoning.Index, new ReasoningBlock(reasoning.Text.ToString(), reasoning.ProtectedData, reasoning.ItemId));
                yield break;
            }
            if (type == "function_call" && FindToolBlock(itemId) is { } tool)
            {
                if (tool.Arguments.Length == 0 && item.TryGetProperty("arguments", out var args) && args.GetString() is { Length: > 0 } argText)
                {
                    tool.Arguments.Append(argText);
                    yield return new StreamChunk.ToolCallDelta(tool.Index, ToolCallId.Create(tool.CallId!), tool.Name, argText);
                }
                _open.Remove(tool);
                yield return new StreamChunk.BlockEnd(tool.Index, new ToolCallBlock(ToolCallId.Create(tool.CallId!), tool.Name ?? "", tool.Arguments.ToString()));
                yield break;
            }
            if (type == "message" && _text is { } text)
            {
                _open.Remove(text);
                _text = null;
                yield return new StreamChunk.BlockEnd(text.Index, new TextBlock(text.Text.ToString()));
            }
        }

        public IEnumerable<StreamChunk> FlushOpenBlocks()
        {
            var snapshot = _open.ToList();
            _open.Clear();
            _text = null;
            _reasoning = null;
            foreach (var block in snapshot)
            {
                ContentBlock closed = block.Kind switch
                {
                    "text" => new TextBlock(block.Text.ToString()),
                    "reasoning" => new ReasoningBlock(block.Text.ToString(), block.ProtectedData, block.ItemId),
                    _ => new ToolCallBlock(ToolCallId.Create(block.CallId!), block.Name ?? "", block.Arguments.ToString()),
                };
                yield return new StreamChunk.BlockEnd(block.Index, closed);
            }
        }
    }

    private sealed class OpenCodexBlock(
        int index,
        string kind,
        string? itemId,
        string? callId = null,
        string? name = null)
    {
        public int Index { get; } = index;
        public string Kind { get; } = kind;
        public string? ItemId { get; set; } = itemId;
        public string? CallId { get; } = callId;
        public string? Name { get; } = name;
        public string? ProtectedData { get; set; }
        public StringBuilder Text { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }
}
