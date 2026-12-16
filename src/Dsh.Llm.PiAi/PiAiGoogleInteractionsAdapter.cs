using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.PiAi;

/**
 * Adapter for Google AI Ultra quota Interactions API (`POST /v1beta/interactions:createPerUserQuota`).
 * Uses stateless requests (`store: false`), signed/skipped thought steps, and step-based SSE translation.
 */
public sealed class PiAiGoogleInteractionsAdapter : LlmAdapter
{
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com/v1beta";

    private const string SkipThoughtSignatureSentinel = "skip_thought_signature_validator";

    private static readonly IReadOnlyList<string> GoogleEfforts = ["low", "medium", "high", "max"];

    private readonly string _providerId;
    private readonly string _endpointUrl;
    private readonly IReadOnlyList<ProviderModelSpec> _models;
    private readonly HttpClient _http;
    private readonly ModelsDevReasoningSource _modelsDev;

    public PiAiGoogleInteractionsAdapter(
        string providerId,
        string baseUrl,
        IReadOnlyList<ProviderModelSpec>? models = null,
        HttpClient? httpClient = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        _providerId = providerId;
        var normalized = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim().TrimEnd('/');
        _endpointUrl = normalized.EndsWith(":createPerUserQuota", StringComparison.OrdinalIgnoreCase)
            ? normalized
            : $"{normalized}/interactions:createPerUserQuota";
        _models = models ?? [];
        _http = httpClient ?? new HttpClient();
        _modelsDev = new ModelsDevReasoningSource("google", normalized);
        ProviderInfo = new LlmProviderInfo(providerId, "Google AI Ultra");
    }

    public override LlmProviderInfo ProviderInfo { get; }

    public override ResolvedRetryPolicy ProviderRetryPolicy { get; } = ResolvedRetryPolicy.Resolve(null, "google");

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
        return new LlmResolvedModelInfo(
            _providerId,
            model,
            declared?.Name ?? model,
            null,
            _modelsDev.InputModalitiesFor(model) ?? ["text", "image"],
            declared?.ContextWindow ?? _modelsDev.ContextWindowFor(model) ?? 1_000_000,
            declared?.MaxOutputTokens ?? 65536,
            _modelsDev.ReasoningFor(model) ?? LlmModelReasoningInfo.FromIds(GoogleEfforts));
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

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure("Google Interactions request aborted by caller", "ABORTED"));
        }
        catch (Exception error) when (error is not LlmException)
        {
            throw new LlmException(new LlmFailure(
                $"Google Interactions request failed: {error.Message}",
                LlmFailureCodes.Transport), error);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new LlmException(
                    PiAiOAuthHttp.BuildGoogleHttpFailure(response, raw, "Google API error"),
                    new Exception(raw));
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var chunk in TranslateStreamAsync(stream, cancellationToken).ConfigureAwait(false))
                yield return chunk;
        }
    }

    internal static string BuildRequestJson(GenerateOptions options)
    {
        var body = new JsonObject
        {
            ["model"] = options.Model,
            ["store"] = false,
            ["stream"] = true,
            ["input"] = BuildInputSteps(options),
        };

        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.System))
            systemParts.Add(options.System);
        foreach (var msg in options.Messages.Where(m => m.Role == MessageRole.System))
        {
            var text = string.Concat(msg.Content.OfType<TextBlock>().Select(b => b.Text));
            if (!string.IsNullOrWhiteSpace(text))
                systemParts.Add(text);
        }
        if (systemParts.Count > 0)
            body["system_instruction"] = string.Join("\n\n", systemParts);

        if (options.Tools is { Count: > 0 } tools)
            body["tools"] = BuildTools(tools);

        var genConfig = BuildGenerationConfig(options);
        if (genConfig.Count > 0)
            body["generation_config"] = genConfig;

        return body.ToJsonString();
    }

    private static JsonObject BuildGenerationConfig(GenerateOptions options)
    {
        var config = new JsonObject();
        if (options.ReasoningEffort is { } effort && !string.Equals(effort.Value, "off", StringComparison.OrdinalIgnoreCase))
        {
            config["thinking_level"] = MapThinkingLevel(effort.Value);
            config["thinking_summaries"] = "auto";
        }
        if (options.MaxTokens is { } maxTokens)
            config["max_output_tokens"] = maxTokens;
        if (options.Temperature is { } temperature)
            config["temperature"] = temperature;
        return config;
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
            });
        }
        return array;
    }

    private static JsonArray BuildInputSteps(GenerateOptions options)
    {
        var steps = new JsonArray();
        var toolNamesById = CollectToolNames(options.Messages);
        foreach (var message in ToolResultImages.Relay(options.Messages))
        {
            if (message.Role == MessageRole.System)
                continue;
            if (message.Role == MessageRole.Assistant)
            {
                AppendAssistantSteps(steps, message.Content);
                continue;
            }
            var toolResults = message.Content.OfType<ToolResultBlock>().ToList();
            if (toolResults.Count > 0)
            {
                foreach (var result in toolResults)
                    steps.Add(BuildFunctionResultStep(options, result, toolNamesById));
            }
            else
            {
                steps.Add(new JsonObject
                {
                    ["type"] = "user_input",
                    ["content"] = BuildContentArray(options, message.Content),
                });
            }
        }
        return steps;
    }

    private static void AppendAssistantSteps(JsonArray steps, IReadOnlyList<ContentBlock> blocks)
    {
        var hasSignedThought = false;
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ReasoningBlock reasoning:
                    if (!string.IsNullOrWhiteSpace(reasoning.ProtectedData))
                        hasSignedThought = true;
                    var thought = new JsonObject { ["type"] = "thought" };
                    if (reasoning.ProtectedData is { Length: > 0 } signature)
                        thought["signature"] = signature;
                    if (!string.IsNullOrWhiteSpace(reasoning.Text))
                        thought["summary"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reasoning.Text });
                    steps.Add(thought);
                    break;
                case TextBlock text when text.Text.Length > 0:
                    steps.Add(new JsonObject
                    {
                        ["type"] = "model_output",
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text.Text }),
                    });
                    break;
                case ToolCallBlock call:
                    if (!hasSignedThought)
                    {
                        steps.Add(new JsonObject { ["type"] = "thought", ["signature"] = SkipThoughtSignatureSentinel });
                        hasSignedThought = true;
                    }
                    steps.Add(new JsonObject
                    {
                        ["type"] = "function_call",
                        ["id"] = call.Id.Value,
                        ["name"] = call.Name,
                        ["arguments"] = ParseArgumentsNode(call.Arguments),
                    });
                    break;
            }
        }
    }

    private static JsonObject BuildFunctionResultStep(
        GenerateOptions options,
        ToolResultBlock result,
        IReadOnlyDictionary<string, string> toolNamesById)
    {
        var images = result.Content.OfType<ImageBlock>().ToList();
        var text = string.Join("\n", result.Content.OfType<TextBlock>().Select(b => b.Text));
        JsonNode resultPayload = images.Count > 0
            ? BuildContentArray(options, result.Content)
            : JsonValue.Create(text);

        var step = new JsonObject
        {
            ["type"] = "function_result",
            ["call_id"] = result.ToolCallId.Value,
            ["name"] = toolNamesById.GetValueOrDefault(result.ToolCallId.Value, "tool"),
            ["result"] = resultPayload,
        };
        if (result.IsError is true)
            step["is_error"] = true;
        return step;
    }

    private static JsonArray BuildContentArray(GenerateOptions options, IReadOnlyList<ContentBlock> blocks)
    {
        var array = new JsonArray();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text when text.Text.Length > 0:
                    array.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                    break;
                case ImageBlock image:
                    array.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["mime_type"] = image.Attachment.MediaType,
                        ["data"] = Convert.ToBase64String(AttachmentResolution.Resolve(options, image.Attachment).Span),
                    });
                    break;
            }
        }
        if (array.Count == 0)
            array.Add(new JsonObject { ["type"] = "text", ["text"] = "" });
        return array;
    }

    private static async IAsyncEnumerable<StreamChunk> TranslateStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var state = new InteractionsStreamState();
        await foreach (var frame in SseFrameReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            var data = frame.Data.Trim();
            if (data.Length == 0 || data == "[DONE]")
                continue;
            var root = PiAiOAuthHttp.ParseSseJsonFrame(data, "Malformed Google Interactions SSE frame");
            var eventType = root.TryGetProperty("event_type", out var et) ? et.GetString() : frame.EventName;
            foreach (var chunk in ProcessEvent(eventType, root, state))
                yield return chunk;
            if (eventType == "interaction.completed")
                yield break;
        }
        throw new LlmException(new LlmFailure(
            "Google Interactions stream ended before interaction.completed",
            LlmFailureCodes.StreamClosed));
    }

    private static IEnumerable<StreamChunk> ProcessEvent(
        string? eventType,
        JsonElement root,
        InteractionsStreamState state)
    {
        switch (eventType)
        {
            case "error":
                var errMsg = root.TryGetProperty("error", out var errObj) && errObj.TryGetProperty("message", out var mp)
                    ? mp.GetString() ?? "Google stream error"
                    : "Google stream error";
                throw new LlmException(new LlmFailure(errMsg, LlmFailureCodes.Server));
            case "step.start":
                if (root.TryGetProperty("index", out var si) && root.TryGetProperty("step", out var step))
                {
                    if (state.StartStep(si.GetInt32(), step) is { } opened)
                        yield return new StreamChunk.BlockStart(opened.BlockIndex, opened.Kind);
                }
                break;
            case "step.delta":
                if (root.TryGetProperty("index", out var di) && root.TryGetProperty("delta", out var delta))
                {
                    foreach (var chunk in state.ApplyDelta(di.GetInt32(), delta))
                        yield return chunk;
                }
                break;
            case "step.stop":
                if (root.TryGetProperty("index", out var st) && state.StopStep(st.GetInt32()) is { } closed)
                    yield return closed;
                break;
            case "interaction.completed":
                var interaction = root.GetProperty("interaction");
                if (interaction.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    yield return new StreamChunk.Usage(MapUsage(usage));
                var status = interaction.TryGetProperty("status", out var sp) ? sp.GetString() : null;
                yield return new StreamChunk.Finish(MapStatus(status, state.SawToolCalls));
                break;
        }
    }

    private static FinishReason MapStatus(string? status, bool sawToolCalls) => status switch
    {
        "requires_action" => new FinishReason.ToolCalls(),
        "completed" => sawToolCalls ? new FinishReason.ToolCalls() : new FinishReason.Stop(),
        "incomplete" => new FinishReason.MaxTokens(),
        _ => new FinishReason.Error(new LlmFailure($"Interaction ended with status '{status ?? "unknown"}'", LlmFailureCodes.Server)),
    };

    private static TokenUsage MapUsage(JsonElement usage)
    {
        static double? Num(JsonElement el, string key) => el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
        var cached = Num(usage, "total_cached_tokens");
        var thought = Num(usage, "total_thought_tokens");
        var input = Num(usage, "total_input_tokens") ?? 0;
        var output = Num(usage, "total_output_tokens") ?? 0;
        var total = Num(usage, "total_tokens") ?? input + output;
        return new TokenUsage(input, output, total, cached, null, thought);
    }

    private static string MapThinkingLevel(string effort) => effort.ToLowerInvariant() switch
    {
        "minimal" or "low" => "low",
        "medium" => "medium",
        "high" or "xhigh" or "max" => "high",
        _ => "medium",
    };

    private static Dictionary<string, string> CollectToolNames(IReadOnlyList<Message> messages)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var call in messages.Where(m => m.Role == MessageRole.Assistant).SelectMany(m => m.Content).OfType<ToolCallBlock>())
            map[call.Id.Value] = call.Name;
        return map;
    }

    private static JsonNode ParseArgumentsNode(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return new JsonObject();
        try
        {
            return JsonNode.Parse(arguments) ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private sealed class InteractionsStreamState
    {
        private readonly Dictionary<int, StepBlock> _steps = [];
        private int _nextBlockIndex;

        public bool SawToolCalls { get; private set; }

        public StepBlock? StartStep(int wireIndex, JsonElement step)
        {
            var type = step.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            var block = type switch
            {
                "thought" => new StepBlock(
                    _nextBlockIndex++,
                    "reasoning",
                    signature: step.TryGetProperty("signature", out var sp) ? sp.GetString() : null),
                "model_output" => new StepBlock(_nextBlockIndex++, "text"),
                "function_call" => new StepBlock(
                    _nextBlockIndex++,
                    "tool-call",
                    id: step.TryGetProperty("id", out var id) ? id.GetString() : null,
                    name: step.TryGetProperty("name", out var name) ? name.GetString() : null),
                _ => null,
            };
            if (block is null)
                return null;
            if (block.Kind == "tool-call")
                SawToolCalls = true;
            _steps[wireIndex] = block;
            return block;
        }

        public IEnumerable<StreamChunk> ApplyDelta(int wireIndex, JsonElement delta)
        {
            if (!_steps.TryGetValue(wireIndex, out var block))
                yield break;
            var type = delta.TryGetProperty("type", out var tp) ? tp.GetString() : null;
            if (type == "text" && delta.TryGetProperty("text", out var txt) && txt.GetString() is { Length: > 0 } t)
            {
                block.Text.Append(t);
                yield return new StreamChunk.TextDelta(block.BlockIndex, t);
            }
            else if (type == "thought_summary"
                && delta.TryGetProperty("content", out var tc)
                && tc.TryGetProperty("text", out var rt)
                && rt.GetString() is { Length: > 0 } r)
            {
                block.Text.Append(r);
                yield return new StreamChunk.ReasoningDelta(block.BlockIndex, r);
            }
            else if (type == "thought_signature" && delta.TryGetProperty("signature", out var sig))
            {
                block.Signature += sig.GetString() ?? "";
            }
            else if (type == "arguments_delta" && delta.TryGetProperty("arguments", out var args) && args.GetString() is { Length: > 0 } a)
            {
                block.Text.Append(a);
                yield return new StreamChunk.ToolCallDelta(block.BlockIndex, ToolCallId.Create(block.Id ?? $"call-{block.BlockIndex}"), block.Name, a);
            }
        }

        public StreamChunk.BlockEnd? StopStep(int wireIndex)
        {
            if (!_steps.Remove(wireIndex, out var block))
                return null;
            ContentBlock closed = block.Kind switch
            {
                "text" => new TextBlock(block.Text.ToString()),
                "reasoning" => new ReasoningBlock(block.Text.ToString(), string.IsNullOrEmpty(block.Signature) ? null : block.Signature),
                _ => new ToolCallBlock(ToolCallId.Create(block.Id ?? $"call-{block.BlockIndex}"), block.Name ?? "", block.Text.Length == 0 ? "{}" : block.Text.ToString()),
            };
            return new StreamChunk.BlockEnd(block.BlockIndex, closed);
        }
    }

    private sealed class StepBlock(int blockIndex, string kind, string? id = null, string? name = null, string? signature = null)
    {
        public int BlockIndex { get; } = blockIndex;
        public string Kind { get; } = kind;
        public string? Id { get; } = id;
        public string? Name { get; } = name;
        public string Signature { get; set; } = signature ?? "";
        public StringBuilder Text { get; } = new();
    }
}
