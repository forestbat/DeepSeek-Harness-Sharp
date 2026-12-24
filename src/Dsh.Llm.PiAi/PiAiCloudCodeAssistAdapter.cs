using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.PiAi;

/**
 * Adapter for Google Antigravity and Gemini CLI Cloud Code Assist endpoints (`v1internal:streamGenerateContent?alt=sse`).
 * Supports multi-model Gemini and Claude envelopes via Cloud Code Assist and preserves thought signatures.
 */
public sealed class PiAiCloudCodeAssistAdapter : LlmAdapter
{
    private const string SkipThoughtSignatureSentinel = "skip_thought_signature_validator";

    private static readonly IReadOnlyList<string> StandardEfforts = ["low", "medium", "high"];

    private readonly string _providerId;
    private readonly string _endpointUrl;
    private readonly string _clientUserAgent;
    private readonly IReadOnlyList<ProviderModelSpec> _models;
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<OAuthAccountSlot>>? _resolveSlot;

    public PiAiCloudCodeAssistAdapter(
        string providerId,
        string displayName,
        string baseUrl,
        string clientUserAgent,
        IReadOnlyList<ProviderModelSpec>? models = null,
        HttpClient? httpClient = null,
        Func<CancellationToken, Task<OAuthAccountSlot>>? resolveSlot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        _providerId = providerId;
        var root = string.IsNullOrWhiteSpace(baseUrl)
            ? GoogleCloudCodeAssistOAuthProvider.DefaultLoadEndpoint
            : baseUrl.Trim().TrimEnd('/');
        _endpointUrl = root.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase)
            ? root
            : $"{root}/v1internal:streamGenerateContent?alt=sse";
        _clientUserAgent = clientUserAgent;
        _models = models ?? [];
        _http = httpClient ?? new HttpClient();
        _resolveSlot = resolveSlot;
        ProviderInfo = new LlmProviderInfo(providerId, displayName);
    }

    public override LlmProviderInfo ProviderInfo { get; }

    public override ResolvedRetryPolicy ProviderRetryPolicy { get; } = ResolvedRetryPolicy.Resolve(null, "google");

    public override IReadOnlyList<LlmModelInfo> ListModels()
        => [.. _models.Select(spec => new LlmModelInfo(
            _providerId,
            spec.Id,
            spec.Name ?? spec.Id,
            null,
            ["text", "image"]))];

    public override LlmResolvedModelInfo ResolveModel(string model)
    {
        var declared = _models.FirstOrDefault(spec => spec.Id == model);
        return new LlmResolvedModelInfo(
            _providerId,
            model,
            declared?.Name ?? model,
            null,
            ["text", "image"],
            declared?.ContextWindow ?? 1_000_000,
            declared?.MaxOutputTokens ?? 65536,
            LlmModelReasoningInfo.FromIds(StandardEfforts));
    }

    public override async IAsyncEnumerable<StreamChunk> Stream(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var slot = _resolveSlot is not null
            ? await _resolveSlot(cancellationToken).ConfigureAwait(false)
            : null;
        var projectId = slot?.ProjectId;
        var payload = BuildRequestJson(options, projectId, _clientUserAgent);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpointUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation("User-Agent", _clientUserAgent);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure("Cloud Code Assist request aborted by caller", "ABORTED"));
        }
        catch (Exception error) when (error is not LlmException)
        {
            throw new LlmException(new LlmFailure(
                $"Cloud Code Assist request failed: {error.Message}",
                LlmFailureCodes.Transport), error);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new LlmException(
                    PiAiOAuthHttp.BuildGoogleHttpFailure(response, raw, "Cloud Code Assist error"),
                    new Exception(raw));
            }
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var chunk in TranslateStreamAsync(stream, cancellationToken).ConfigureAwait(false))
                yield return chunk;
        }
    }

    internal static string BuildRequestJson(GenerateOptions options, string? projectId, string userAgent)
    {
        var innerRequest = new JsonObject
        {
            ["contents"] = BuildContents(options),
        };
        var sysText = BuildSystemText(options);
        if (!string.IsNullOrWhiteSpace(sysText))
        {
            innerRequest["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = sysText }),
            };
        }
        if (options.Tools is { Count: > 0 } tools)
            innerRequest["tools"] = BuildTools(tools);

        var genConfig = BuildGenerationConfig(options);
        if (genConfig.Count > 0)
            innerRequest["generationConfig"] = genConfig;

        var envelope = new JsonObject
        {
            ["model"] = options.Model,
            ["userAgent"] = userAgent,
            ["requestId"] = $"dsh-{Guid.NewGuid():N}",
            ["request"] = innerRequest,
        };
        if (!string.IsNullOrWhiteSpace(projectId))
            envelope["project"] = projectId;
        return envelope.ToJsonString();
    }

    private static JsonObject BuildGenerationConfig(GenerateOptions options)
    {
        var config = new JsonObject();
        if (options.Temperature is { } temp)
            config["temperature"] = temp;
        if (options.MaxTokens is { } maxTokens)
            config["maxOutputTokens"] = maxTokens;
        if (options.ReasoningEffort is { } effort && !string.Equals(effort.Value, "off", StringComparison.OrdinalIgnoreCase))
        {
            var budget = effort.Value.ToLowerInvariant() switch
            {
                "minimal" or "low" => 2048,
                "medium" => 8192,
                _ => 16384,
            };
            config["thinkingConfig"] = new JsonObject
            {
                ["includeThoughts"] = true,
                ["thinkingBudget"] = budget,
            };
        }
        return config;
    }

    private static string? BuildSystemText(GenerateOptions options)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.System))
            parts.Add(options.System);
        foreach (var msg in options.Messages.Where(m => m.Role == MessageRole.System))
        {
            var text = string.Concat(msg.Content.OfType<TextBlock>().Select(b => b.Text));
            if (!string.IsNullOrWhiteSpace(text))
                parts.Add(text);
        }
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    private static JsonArray BuildTools(IReadOnlyList<ToolSchema> tools)
    {
        var declarations = new JsonArray();
        foreach (var tool in tools)
        {
            declarations.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = tool.Parameters.DeepClone(),
            });
        }
        return new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });
    }

    private static JsonArray BuildContents(GenerateOptions options)
    {
        var contents = new JsonArray();
        var toolNamesById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var call in options.Messages.Where(m => m.Role == MessageRole.Assistant).SelectMany(m => m.Content).OfType<ToolCallBlock>())
            toolNamesById[call.Id.Value] = call.Name;

        foreach (var message in ToolResultImages.Relay(options.Messages))
        {
            if (message.Role == MessageRole.System)
                continue;
            if (message.Role == MessageRole.Assistant)
            {
                contents.Add(new JsonObject
                {
                    ["role"] = "model",
                    ["parts"] = BuildModelParts(message.Content),
                });
                continue;
            }
            var toolResults = message.Content.OfType<ToolResultBlock>().ToList();
            if (toolResults.Count > 0)
            {
                var parts = new JsonArray();
                foreach (var result in toolResults)
                {
                    var text = string.Join("\n", result.Content.OfType<TextBlock>().Select(b => b.Text));
                    parts.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject
                        {
                            ["id"] = result.ToolCallId.Value,
                            ["name"] = toolNamesById.GetValueOrDefault(result.ToolCallId.Value, "tool"),
                            ["response"] = new JsonObject
                            {
                                [result.IsError is true ? "error" : "output"] = text,
                            },
                        },
                    });
                }
                contents.Add(new JsonObject { ["role"] = "user", ["parts"] = parts });
            }
            else
            {
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = BuildUserParts(options, message.Content),
                });
            }
        }
        return contents;
    }

    private static JsonArray BuildUserParts(GenerateOptions options, IReadOnlyList<ContentBlock> blocks)
    {
        var parts = new JsonArray();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text when text.Text.Length > 0:
                    parts.Add(new JsonObject { ["text"] = text.Text });
                    break;
                case ImageBlock image:
                    parts.Add(new JsonObject
                    {
                        ["inlineData"] = new JsonObject
                        {
                            ["mimeType"] = image.Attachment.MediaType,
                            ["data"] = Convert.ToBase64String(AttachmentResolution.Resolve(options, image.Attachment).Span),
                        },
                    });
                    break;
            }
        }
        if (parts.Count == 0)
            parts.Add(new JsonObject { ["text"] = "" });
        return parts;
    }

    private static JsonArray BuildModelParts(IReadOnlyList<ContentBlock> blocks)
    {
        var parts = new JsonArray();
        string? latestThoughtSignature = null;
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ReasoningBlock reasoning:
                    if (reasoning.ProtectedData is { Length: > 0 })
                        latestThoughtSignature = reasoning.ProtectedData;
                    var part = new JsonObject { ["thought"] = true, ["text"] = reasoning.Text };
                    if (reasoning.ProtectedData is { Length: > 0 })
                        part["thoughtSignature"] = reasoning.ProtectedData;
                    parts.Add(part);
                    break;
                case TextBlock text when text.Text.Length > 0:
                    parts.Add(new JsonObject { ["text"] = text.Text });
                    break;
                case ToolCallBlock call:
                    JsonNode? args = null;
                    if (!string.IsNullOrWhiteSpace(call.Arguments))
                    {
                        try
                        {
                            args = JsonNode.Parse(call.Arguments);
                        }
                        catch (JsonException)
                        {
                        }
                    }
                    var callPart = new JsonObject
                    {
                        ["functionCall"] = new JsonObject
                        {
                            ["id"] = call.Id.Value,
                            ["name"] = call.Name,
                            ["args"] = args ?? new JsonObject(),
                        },
                        ["thoughtSignature"] = latestThoughtSignature ?? SkipThoughtSignatureSentinel,
                    };
                    parts.Add(callPart);
                    break;
            }
        }
        return parts;
    }

    private static async IAsyncEnumerable<StreamChunk> TranslateStreamAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var nextIndex = 0;
        var textIndex = -1;
        var textBuilder = new StringBuilder();
        var reasoningIndex = -1;
        var reasoningBuilder = new StringBuilder();
        string? thoughtSignature = null;
        var sawToolCall = false;
        string? finishReason = null;
        TokenUsage? lastUsage = null;

        await foreach (var frame in SseFrameReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            var data = frame.Data.Trim();
            if (data.Length == 0 || data == "[DONE]")
                continue;
            var root = PiAiOAuthHttp.ParseSseJsonFrame(data, "Malformed Cloud Code Assist SSE payload");
            var response = root.TryGetProperty("response", out var respEl) && respEl.ValueKind == JsonValueKind.Object
                ? respEl
                : root;

            if (response.TryGetProperty("usageMetadata", out var usage) && usage.ValueKind == JsonValueKind.Object)
                lastUsage = MapUsage(usage);

            if (!response.TryGetProperty("candidates", out var candidates)
                || candidates.ValueKind != JsonValueKind.Array
                || candidates.GetArrayLength() == 0)
            {
                continue;
            }
            var candidate = candidates[0];
            if (candidate.TryGetProperty("finishReason", out var fr) && fr.ValueKind == JsonValueKind.String)
                finishReason = fr.GetString();

            if (!candidate.TryGetProperty("content", out var content)
                || !content.TryGetProperty("parts", out var parts)
                || parts.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in parts.EnumerateArray())
            {
                if (part.TryGetProperty("thoughtSignature", out var ts) && ts.ValueKind == JsonValueKind.String)
                    thoughtSignature = ts.GetString();

                var isThought = part.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True;
                if (part.TryGetProperty("text", out var txtEl) && txtEl.GetString() is { Length: > 0 } text)
                {
                    if (isThought)
                    {
                        if (reasoningIndex < 0)
                        {
                            reasoningIndex = nextIndex++;
                            yield return new StreamChunk.BlockStart(reasoningIndex, "reasoning");
                        }
                        reasoningBuilder.Append(text);
                        yield return new StreamChunk.ReasoningDelta(reasoningIndex, text);
                    }
                    else
                    {
                        if (textIndex < 0)
                        {
                            textIndex = nextIndex++;
                            yield return new StreamChunk.BlockStart(textIndex, "text");
                        }
                        textBuilder.Append(text);
                        yield return new StreamChunk.TextDelta(textIndex, text);
                    }
                }
                else if (part.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
                {
                    sawToolCall = true;
                    var blockIndex = nextIndex++;
                    var callId = ToolCallId.Create(fc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()!
                        : $"call_{Guid.NewGuid():N}"[..16]);
                    var name = fc.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    var argsJson = fc.TryGetProperty("args", out var ap) ? ap.GetRawText() : "{}";
                    yield return new StreamChunk.BlockStart(blockIndex, "tool-call");
                    yield return new StreamChunk.ToolCallDelta(blockIndex, callId, name, argsJson);
                    yield return new StreamChunk.BlockEnd(blockIndex, new ToolCallBlock(callId, name, argsJson));
                }
            }
        }

        if (reasoningIndex >= 0)
            yield return new StreamChunk.BlockEnd(reasoningIndex, new ReasoningBlock(reasoningBuilder.ToString(), thoughtSignature));
        if (textIndex >= 0)
            yield return new StreamChunk.BlockEnd(textIndex, new TextBlock(textBuilder.ToString()));
        if (lastUsage is not null)
            yield return new StreamChunk.Usage(lastUsage);

        FinishReason final = finishReason switch
        {
            "MAX_TOKENS" => new FinishReason.MaxTokens(),
            "SAFETY" or "RECITATION" => new FinishReason.Error(new LlmFailure($"Generation stopped: {finishReason}", "CONTENT_FILTER")),
            _ => sawToolCall ? new FinishReason.ToolCalls() : new FinishReason.Stop(),
        };
        yield return new StreamChunk.Finish(final);
    }

    private static TokenUsage MapUsage(JsonElement usage)
    {
        static double? Num(JsonElement el, string key) => el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : null;
        var input = Num(usage, "promptTokenCount") ?? 0;
        var output = Num(usage, "candidatesTokenCount") ?? 0;
        var thought = Num(usage, "thoughtsTokenCount");
        var cached = Num(usage, "cachedContentTokenCount");
        var total = Num(usage, "totalTokenCount") ?? input + output;
        return new TokenUsage(input, output + (thought ?? 0), total, cached, null, thought);
    }
}
