#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using OpenAiAssistantChatMessage = OpenAI.Chat.AssistantChatMessage;
using OpenAiChatToolCall = OpenAI.Chat.ChatToolCall;

namespace Dsh.Llm.OpenAi;

public sealed class OpenAiCompatibleAdapter : LlmAdapter
{
    private static readonly IReadOnlyList<string> ReasoningKeys = ["reasoning", "reasoning_content", "thinking"];

    /** MEAI 在 TextReasoningContent 上保存 reasoning item id 的键名(与 Responses 客户端出站时读取的键一致)。 */
    private const string ReasoningItemIdKey = "reasoningItemId";

    /** 探测端点是否接受 reasoning_effort 时用的档位与输出上限: 只要端点表态, 不需要真的生成内容。 */
    private const string ProbeEffort = "low";
    private const int ProbeMaxTokens = 16;

    /** 端点只证明了"接受 reasoning_effort"时给的档位: openai 兼容族的通用取值(端点拒绝哪个就在缓存里改哪个)。 */
    private static readonly IReadOnlyList<string> StandardEfforts = ["low", "medium", "high", "max"];
    private static readonly TimeSpan ProbeRetryCooldown = TimeSpan.FromMinutes(5);

    private readonly string _providerId;
    private readonly string _baseUrl;
    private readonly string? _apiKey;
    private readonly Func<CancellationToken, Task<LlmCredential>>? _resolveCredential;
    private readonly System.Text.Json.Nodes.JsonObject? _requestBody;
    private readonly IReadOnlyList<ProviderModelSpec> _models;
    private readonly ModelsDevReasoningSource _modelsDev;
    private readonly IModelReasoningSource _metadata;
    private readonly ModelMetadataReasoningSource? _discoveredModels;
    private readonly ReasoningEffortsCache _effortsCache;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BackgroundRefreshGate> _probeGates =
        new(StringComparer.Ordinal);
    private readonly OpenAIClient _openAi;
    private readonly bool _useResponses;
    private readonly bool _modelsOnly;

    public OpenAiCompatibleAdapter(
        string providerId,
        string baseUrl,
        string? apiKey,
        IReadOnlyList<ProviderModelSpec>? models = null,
        HttpClient? httpClient = null,
        bool useResponses = false,
        IModelReasoningSource? metadataSource = null,
        ReasoningEffortsCache? reasoningEfforts = null,
        System.Text.Json.Nodes.JsonObject? requestBody = null,
        HttpMessageHandler? httpMessageHandler = null,
        bool modelsOnly = false,
        Func<CancellationToken, Task<LlmCredential>>? resolveCredential = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        // 有按需解析器(OAuth 订阅)时静态 apiKey 可以为空: 真实令牌由解析器/传输层注入,
        // 绝不拿占位符冒充凭据对外暴露(Connection 必须返回解析出的真实凭据)。
        if (resolveCredential is null)
            ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        _providerId = providerId;
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _resolveCredential = resolveCredential;
        _requestBody = requestBody;
        _effortsCache = reasoningEfforts ?? new ReasoningEffortsCache(null);
        ProviderInfo = new LlmProviderInfo(providerId, "OpenAI-Compatible");
        _models = models ?? [];
        _modelsDev = new ModelsDevReasoningSource(baseUrl: baseUrl);
        _useResponses = useResponses;
        _modelsOnly = modelsOnly;

        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(baseUrl),
        };
        var openRouter = Endpoint.IsOpenRouter(baseUrl);
        var routing = openRouter ? OpenRouterProviderRouting.FromRequestBody(requestBody) : null;
        var transportClient = httpClient ?? CreateClient(httpMessageHandler, requestBody, useResponses, openRouter);
        options.Transport = new HttpClientPipelineTransport(transportClient);
        // OpenAI SDK 要求构造时给一个非空 key; OAuth 路径的真实令牌由传输层
        // (OAuthHttpDelegatingHandler)逐请求注入并剥掉这里的 Authorization 头,
        // 这个占位值不会出现在 Connection 返回值里, 也不会发到线上。
        _openAi = new OpenAIClient(new ApiKeyCredential(string.IsNullOrWhiteSpace(apiKey) ? "oauth" : apiKey), options);
        if (metadataSource is not null)
        {
            _metadata = metadataSource;
        }
        else
        {
            var source = new ModelMetadataReasoningSource(baseUrl, apiKey, transportClient, routing, resolveCredential);
            _metadata = source;
            _discoveredModels = source;
            source.RequestRefresh();
            foreach (var model in _models)
                source.RequestEndpointRefresh(model.Id);
        }
    }

    private static HttpClient CreateClient(
        HttpMessageHandler? handler,
        System.Text.Json.Nodes.JsonObject? requestBody,
        bool useResponses,
        bool openRouter)
    {
        HttpMessageHandler inner = new FinishReasonNormalizingHandler(handler ?? new HttpClientHandler());
        if (useResponses && openRouter)
            inner = new ResponsesReasoningContentHandler(inner);
        if (requestBody is { Count: > 0 })
            inner = new JsonRequestBodyHandler(inner, requestBody);
        return new HttpClient(inner);
    }

    public override LlmProviderInfo ProviderInfo { get; }

    public override ResolvedRetryPolicy ProviderRetryPolicy { get; } = ResolvedRetryPolicy.Resolve(null, "openai-compatible");

    public override LlmProviderConnection? Connection => new(
        ProviderTypes.OpenAiCompatible,
        _baseUrl,
        ConnectionCredentialAsync,
        _useResponses ? ProviderApiStyles.Responses : ProviderApiStyles.ChatCompletions,
        _requestBody);

    /** 连接凭据与模型请求同源: OAuth 路径走解析器拿真实令牌, 静态 key 路径返回配置的 key。 */
    private async Task<LlmCredential> ConnectionCredentialAsync(CancellationToken cancellationToken)
        => _resolveCredential is { } resolve
            ? await resolve(cancellationToken).ConfigureAwait(false)
            : new LlmCredential(_apiKey ?? "", LlmCredentialScheme.Bearer);

    /**
     * 可列出的模型 = settings 声明/models.dev 目录(带显示名与模态) ∪ 端点 /models 自报的(只有 id)。
     * 中转站的端点不在目录里, 少了后者它的模型就一个都选不到。
     */
    public override IReadOnlyList<LlmModelInfo> ListModels()
    {
        if (_modelsOnly)
            return [.. _models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Select(Describe)];
        // 端点清单是后台拉取的: 之前没成功就在这次重算里再试一次(有冷却), 选单因此能自己恢复。
        _discoveredModels?.RequestRefresh();
        return [.. _models
            .Select(model => model.Id)
            .Concat(_discoveredModels?.ModelIds ?? [])
            .Distinct(StringComparer.Ordinal)
            .Select(Describe)];
    }

    private LlmModelInfo Describe(string id)
    {
        var declared = _models.FirstOrDefault(model => model.Id == id);
        return new LlmModelInfo(_providerId, id, declared?.Name ?? id, null, InputModalitiesFor(id));
    }

    private IReadOnlyList<string>? InputModalitiesFor(string model)
        => _modelsDev.InputModalitiesFor(model) ?? _discoveredModels?.InputModalitiesFor(model);

    /**
     * 推理强度解析顺序: 端点 /models 的实时元数据 → 内置 models.dev 快照(baseUrl 主机名命中 provider) → 端点探测结果。
     * 上下文窗口解析顺序: settings 手填(providers.<id>.models.<model>.context_window) → models.dev 快照。
     * 目录(models.dev)没有这个模型时(自建中转站常见), 用端点 /models 自报的上下文窗口兜底。
     */
    public override Task<int?> ProbeContextWindowAsync(string model, CancellationToken cancellationToken)
    {
        if (DeclaredContextWindow(model) is { } declared)
            return Task.FromResult<int?>(declared);
        return _discoveredModels is { } source
            ? source.EnsureContextWindowAsync(model, cancellationToken)
            : Task.FromResult<int?>(null);
    }

    private int? DeclaredContextWindow(string model) => _models.FirstOrDefault(spec => spec.Id == model)?.ContextWindow;

    public override LlmResolvedModelInfo ResolveModel(string model)
    {
        _discoveredModels?.RequestEndpointRefresh(model);
        var reasoning = _metadata.ReasoningFor(model) ?? _modelsDev.ReasoningFor(model) ?? ReasoningForUnknownModel(model);
        var declared = _models.FirstOrDefault(spec => spec.Id == model);
        return new LlmResolvedModelInfo(
            _providerId,
            model,
            model,
            null,
            InputModalitiesFor(model),
            // 手填的窗口优先于目录: 中转站上同名模型的窗口和上游不一样, 只有用户知道。
            declared?.ContextWindow ?? _modelsDev.ContextWindowFor(model) ?? _discoveredModels?.ContextWindowFor(model),
            // 输出上限: 手填 → 廉价探测从报错里读到的 → 目录。
            declared?.MaxOutputTokens ?? _discoveredModels?.OutputLimitFor(model),
            reasoning);
    }

    /**
     * 端点与目录都没声明推理强度时的退路: 用探测过的结论, 还没探测过就后台问一次。
     * 目录明确收录了该模型(哪怕"不支持推理")时以目录为准, 不去打扰端点。
     */
    private LlmModelReasoningInfo? ReasoningForUnknownModel(string model)
    {
        if (_modelsDev.Knows(model))
            return null;
        if (_effortsCache.TryGet(EffortsKey(model), out var efforts))
            return efforts.Count == 0 ? null : LlmModelReasoningInfo.FromIds(efforts);
        StartReasoningProbe(model);
        return null;
    }

    private string EffortsKey(string model) => ReasoningEffortsCache.Key("openai-compatible", _baseUrl, model);

    /** 每个模型最多同时跑一次探测; 失败(端点抖动/网络不通)按冷却重试, 结论由缓存负责复用。 */
    private void StartReasoningProbe(string model)
    {
        var gate = _probeGates.GetOrAdd(model, _ => new BackgroundRefreshGate(ProbeRetryCooldown));
        if (!gate.TryBegin())
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await ProbeReasoningEffortAsync(model).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                gate.End();
            }
        });
    }

    /**
     * 一次最小请求问端点认不认 reasoning_effort: 200 记下通用档位, 端点明确拒绝就记空清单,
     * 其余失败(断网/限流)不留结论, 冷却后再试。答案落盘, 重启不再重复问。
     */
    private async Task ProbeReasoningEffortAsync(string model)
    {
        var options = new GenerateOptions
        {
            Provider = _providerId,
            Model = model,
            Messages = [MessageFactory.CreateUserText("ping")],
            ReasoningEffort = ReasoningEffortId.Create(ProbeEffort),
            MaxTokens = ProbeMaxTokens,
        };
        try
        {
            await foreach (var _ in Stream(options, CancellationToken.None).ConfigureAwait(false))
            {
            }
            _effortsCache.Save(EffortsKey(model), StandardEfforts);
        }
        catch (LlmException error) when (RejectsReasoningEffort(error))
        {
            _effortsCache.Save(EffortsKey(model), []);
        }
    }

    /** 端点/网关对带 reasoning_effort 的请求报错(400/422/500 的正文里通常带 "reasoning effort")。 */
    private static bool RejectsReasoningEffort(LlmException error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("reasoning", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
        => StreamStandard(options, cancellationToken);

    private async IAsyncEnumerable<StreamChunk> StreamStandard(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = _useResponses
            ? _openAi.GetResponsesClient().AsIChatClient(options.Model)
            : _openAi.GetChatClient(options.Model).AsIChatClient();

        IAsyncEnumerable<ChatResponseUpdate> updates;
        try
        {
            updates = client.GetStreamingResponseAsync(ToChatMessages(options), ToChatOptions(options), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure("OpenAI-compatible request aborted by caller", "ABORTED"));
        }
        catch (Exception error)
        {
            throw new LlmException(new LlmFailure(
                $"OpenAI-compatible API request to {_openAi.Endpoint} failed: {error.Message}",
                LlmFailureCodes.Transport), error);
        }

        await using var iterator = Translate(updates, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            bool moved;
            StreamChunk? current = null;
            LlmException? failure = null;
            try
            {
                moved = await iterator.MoveNextAsync();
                if (moved)
                    current = iterator.Current;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                failure = new LlmException(new LlmFailure("OpenAI-compatible request aborted by caller", "ABORTED"));
                moved = false;
            }
            catch (Exception error)
            {
                // 保留适配器已经分类好的 LlmException(如缺终止符的 STREAM_CLOSED), 不要一律降级成 Transport。
                failure = error as LlmException ?? new LlmException(new LlmFailure(
                    $"OpenAI-compatible API stream from {_openAi.Endpoint} failed: {error.Message}",
                    LlmFailureCodes.Transport), error);
                moved = false;
            }
            if (failure is not null)
                throw failure;
            if (!moved)
                yield break;
            yield return current!;
        }
    }

    private static async IAsyncEnumerable<StreamChunk> Translate(
        IAsyncEnumerable<ChatResponseUpdate> updates,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var nextIndex = 0;
        OpenBlock? textBlock = null;
        OpenBlock? reasoningBlock = null;
        var toolBlocks = new Dictionary<string, OpenBlock>();
        var blocks = new List<OpenBlock>();
        FinishReason? pendingFinish = null;
        TokenUsage? pendingUsage = null;

        OpenBlock Open(string kind)
        {
            var block = new OpenBlock { Index = nextIndex++, Kind = kind };
            blocks.Add(block);
            return block;
        }

        await foreach (var update in updates.WithCancellation(cancellationToken))
        {
            if (update.FinishReason is { } finishReason)
                pendingFinish = MapFinishReason(finishReason);

            // Responses 通道把"输出被截断/被过滤"报成 response.incomplete 事件, 全程不带 finish_reason:
            // 截断是正常收尾(长度用尽), 不是流中断, 不能按 STREAM_CLOSED 把这一轮回复整段丢掉。
            if (update.RawRepresentation is StreamingResponseIncompleteUpdate incomplete)
                pendingFinish = IncompleteFinish(incomplete);

            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent text when text.Text.Length > 0:
                        {
                            textBlock ??= Open("text");
                            if (textBlock.Text.Length == 0)
                                yield return new StreamChunk.BlockStart(textBlock.Index, "text");
                            textBlock.Text += text.Text;
                            yield return new StreamChunk.TextDelta(textBlock.Index, text.Text);
                            break;
                        }
                    case TextReasoningContent reasoning when reasoning.Text.Length > 0
                                                            || reasoning.ProtectedData?.Length > 0
                                                            || ReasoningItemId(reasoning) is not null:
                        {
                            reasoningBlock ??= Open("reasoning");
                            CaptureReasoningCredentials(reasoningBlock, reasoning);
                            if (reasoning.Text.Length == 0)
                                break;
                            if (reasoningBlock.Text.Length == 0)
                                yield return new StreamChunk.BlockStart(reasoningBlock.Index, "reasoning");
                            reasoningBlock.Text += reasoning.Text;
                            yield return new StreamChunk.ReasoningDelta(reasoningBlock.Index, reasoning.Text);
                            break;
                        }
                    case FunctionCallContent call:
                        {
                            var key = call.CallId;
                            if (!toolBlocks.TryGetValue(key, out var block))
                            {
                                block = Open("tool-call");
                                toolBlocks[key] = block;
                                yield return new StreamChunk.BlockStart(block.Index, "tool-call");
                            }
                            if (!string.IsNullOrEmpty(call.CallId))
                                block.CallId = ToolCallId.Create(call.CallId);
                            if (!string.IsNullOrEmpty(call.Name))
                                block.Name = call.Name;
                            var arguments = JsonSerializer.Serialize(call.Arguments);
                            block.Arguments += arguments;
                            yield return new StreamChunk.ToolCallDelta(
                                block.Index,
                                block.CallId,
                                block.Name,
                                arguments);
                            break;
                        }
                    case UsageContent usage:
                        pendingUsage = ToTokenUsage(usage.Details);
                        break;
                }
            }

            if (update.AdditionalProperties is { } properties)
            {
                foreach (var key in ReasoningKeys)
                {
                    if (!properties.TryGetValue(key, out var value))
                        continue;
                    var reasoning = value switch
                    {
                        string text => text,
                        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                        _ => null,
                    };
                    if (string.IsNullOrEmpty(reasoning))
                        continue;
                    reasoningBlock ??= Open("reasoning");
                    if (reasoningBlock.Text.Length == 0)
                        yield return new StreamChunk.BlockStart(reasoningBlock.Index, "reasoning");
                    reasoningBlock.Text += reasoning;
                    yield return new StreamChunk.ReasoningDelta(reasoningBlock.Index, reasoning);
                }
            }
        }

        foreach (var block in blocks)
            yield return new StreamChunk.BlockEnd(block.Index, CloseBlock(block));
        if (pendingUsage is not null)
            yield return new StreamChunk.Usage(pendingUsage);
        // 只有供应商给出了明确的 finish_reason 才算正常结束; 流尾缺终止符视为中断, 交给上层重试。
        if (pendingFinish is null)
            throw new LlmException(new LlmFailure(
                "OpenAI-compatible stream ended without a finish reason", LlmFailureCodes.StreamClosed));
        yield return new StreamChunk.Finish(pendingFinish);
    }

    private IReadOnlyList<ChatMessage> ToChatMessages(GenerateOptions options)
    {
        var messages = new List<ChatMessage>();
        foreach (var message in ToolResultImages.Relay(options.Messages))
        {
            switch (message.Role)
            {
                case MessageRole.System:
                    messages.Add(new ChatMessage(ChatRole.System, FlattenText(message.Content)));
                    break;
                case MessageRole.Developer:
                    break;
                case MessageRole.Assistant:
                    messages.Add(ToAssistantMessage(message.Content));
                    break;
                default:
                    {
                        var toolResults = message.Content.OfType<ToolResultBlock>().ToList();
                        if (toolResults.Count > 0)
                        {
                            foreach (var result in toolResults)
                            {
                                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(
                                result.ToolCallId.Value,
                                FlattenText(result.Content))]));
                            }
                            break;
                        }
                        messages.Add(new ChatMessage(ChatRole.User, ToUserContents(options, message.Content)));
                        break;
                    }
            }
        }
        return messages;
    }

    private static IList<AIContent> ToUserContents(GenerateOptions options, IReadOnlyList<ContentBlock> blocks)
    {
        var contents = new List<AIContent>();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text when text.Text.Length > 0:
                    contents.Add(new TextContent(text.Text));
                    break;
                case ImageBlock image:
                    contents.Add(new DataContent(
                        AttachmentResolution.Resolve(options, image.Attachment),
                        image.Attachment.MediaType));
                    break;
            }
        }
        if (contents.Count == 0)
            contents.Add(new TextContent(FlattenText(blocks)));
        return contents;
    }

    private static IList<AIContent> ToAssistantContents(IReadOnlyList<ContentBlock> blocks)
    {
        var contents = new List<AIContent>();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text:
                    contents.Add(new TextContent(text.Text));
                    break;
                case ReasoningBlock reasoning:
                    contents.Add(ToReasoningContent(reasoning));
                    break;
                case ToolCallBlock call:
                    contents.Add(new FunctionCallContent(call.Id.Value, call.Name, ParseArguments(call.Arguments)));
                    break;
            }
        }
        return contents;
    }

    private ChatMessage ToAssistantMessage(IReadOnlyList<ContentBlock> blocks)
    {
        var content = ToAssistantContents(blocks);
        if (_useResponses)
            return new ChatMessage(ChatRole.Assistant, content);
        // MEAI 的 Chat Completions 客户端会原样转发 RawRepresentation, 这是把 DeepSeek 的
        // reasoning_content 放进历史 assistant 消息的唯一入口(MEAI 自身不序列化 TextReasoningContent)。
        var text = string.Concat(blocks.OfType<TextBlock>().Select(block => block.Text));
        var calls = blocks.OfType<ToolCallBlock>()
            .Select(call => OpenAiChatToolCall.CreateFunctionToolCall(
                call.Id.Value,
                call.Name,
                BinaryData.FromString(call.Arguments)))
            .ToList();
        // 工具调用轮次发 content:null; 空字符串会让模型把这一轮当成一次空的文本回复。
        OpenAiAssistantChatMessage raw = text.Length == 0 && calls.Count > 0
            ? new OpenAiAssistantChatMessage(calls)
            : new OpenAiAssistantChatMessage(text);
        if (text.Length > 0)
        {
            foreach (var call in calls)
                raw.ToolCalls.Add(call);
        }
        var reasoning = string.Concat(blocks.OfType<ReasoningBlock>().Select(block => block.Text));
        if (reasoning.Length > 0)
            raw.Patch.Set("$.reasoning_content"u8, reasoning);
        return new ChatMessage(ChatRole.Assistant, content) { RawRepresentation = raw };
    }

    /** 还原推理凭据: Responses 客户端会据此重建带 id/加密内容的 reasoning item, 缺凭据项会被服务端拒绝。 */
    private static TextReasoningContent ToReasoningContent(ReasoningBlock reasoning)
    {
        var content = new TextReasoningContent(reasoning.Text) { ProtectedData = reasoning.ProtectedData };
        if (reasoning.ItemId is { } itemId)
            (content.AdditionalProperties ??= [])[ReasoningItemIdKey] = itemId;
        return content;
    }

    private static ChatOptions ToChatOptions(GenerateOptions options)
    {
        var chatOptions = new ChatOptions
        {
            ModelId = options.Model,
            Temperature = options.Temperature is { } temperature ? (float)temperature : null,
            MaxOutputTokens = options.MaxTokens,
            StopSequences = options.Stop is { Count: > 0 } stop ? [.. stop] : null,
            Tools = options.Tools is { Count: > 0 } tools
                ? tools.Select(tool => AIFunctionFactory.CreateDeclaration(
                    tool.Name,
                    tool.Description,
                    JsonSerializer.SerializeToElement(tool.Parameters))).ToList<AITool>()
                : null,
            Instructions = options.System,
        };
        if (options.ReasoningEffort is { } effort)
            chatOptions.Reasoning = new ReasoningOptions { Effort = MapReasoningEffort(effort) };
        return chatOptions;
    }

    private static IDictionary<string, object?> ParseArguments(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, object?>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, object?>();
        }
    }

    private static string FlattenText(IReadOnlyList<ContentBlock> blocks)
        => string.Concat(blocks.OfType<TextBlock>().Select(block => block.Text));

    private static ReasoningEffort MapReasoningEffort(ReasoningEffortId effort) => effort.Value switch
    {
        "off" => ReasoningEffort.None,
        "low" => ReasoningEffort.Low,
        "medium" => ReasoningEffort.Medium,
        "high" => ReasoningEffort.High,
        "max" => ReasoningEffort.ExtraHigh,
        _ => throw new LlmException(new LlmFailure(
            $"OpenAI-compatible provider does not support reasoning effort \"{effort}\"",
            "UNSUPPORTED_REASONING_EFFORT")),
    };

    /** response.incomplete 的收尾原因: 内容被过滤仍算失败, 其余(输出长度用尽)按正常截断处理。 */
    private static FinishReason IncompleteFinish(StreamingResponseIncompleteUpdate incomplete)
        => incomplete.Response.IncompleteStatusDetails is { Reason: { } reason }
           && reason == ResponseIncompleteStatusReason.ContentFilter
            ? new FinishReason.Error(new LlmFailure("content filtered", "CONTENT_FILTER"))
            : new FinishReason.MaxTokens();

    private static FinishReason MapFinishReason(ChatFinishReason reason) => reason.Value switch
    {
        "stop" => new FinishReason.Stop(),
        "tool_calls" => new FinishReason.ToolCalls(),
        "length" => new FinishReason.MaxTokens(),
        "content_filter" => new FinishReason.Error(new LlmFailure("content filtered", "CONTENT_FILTER")),
        _ => new FinishReason.Unknown(reason.Value, JsonSerializer.SerializeToElement(reason.Value)),
    };

    private static TokenUsage ToTokenUsage(UsageDetails details)
        => new(
            details.InputTokenCount ?? 0,
            details.OutputTokenCount ?? 0,
            details.TotalTokenCount,
            details.CachedInputTokenCount,
            null,
            details.ReasoningTokenCount);

    /** 读取 MEAI 挂在 reasoning 内容上的 item id; 兼容进程内 string 与会话回放后的 JsonElement。 */
    private static string? ReasoningItemId(TextReasoningContent content)
        => content.AdditionalProperties is { } properties
            && properties.TryGetValue(ReasoningItemIdKey, out var value)
                ? value switch
                {
                    string text when text.Length > 0 => text,
                    JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                    _ => null,
                }
                : null;

    /** 记住服务端要求原样回传的推理凭据; 后续回合只发文本、不发凭据时, 保留先到的凭据。 */
    private static void CaptureReasoningCredentials(OpenBlock block, TextReasoningContent content)
    {
        if (content.ProtectedData is { Length: > 0 } protectedData)
            block.ProtectedData = protectedData;
        if (ReasoningItemId(content) is { } itemId)
            block.ItemId = itemId;
    }

    private static ContentBlock CloseBlock(OpenBlock block) => block.Kind switch
    {
        "text" => new TextBlock(block.Text),
        "reasoning" => new ReasoningBlock(block.Text, block.ProtectedData, block.ItemId),
        "tool-call" => new ToolCallBlock(
            block.CallId,
            block.Name ?? "",
            block.Arguments),
        _ => throw new InvalidOperationException($"cannot close block of kind \"{block.Kind}\""),
    };

    private sealed class OpenBlock
    {
        public required int Index;
        public required string Kind;
        public string Text = "";
        public ToolCallId CallId;
        public string? Name;
        public string Arguments = "";
        public string? ProtectedData;
        public string? ItemId;
    }
}
