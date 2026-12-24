using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.DeepSeek;

public sealed record RequestDefaults(string? Thinking = null, string? ReasoningEffort = null);

/**
 * Serializes Harness conversations to DeepSeek Anthropic Messages requests.
 */
public static class WireSerialize
{
    private const string UnsupportedEffortCode = "UNSUPPORTED_REASONING_EFFORT";

    private static string ResolveEffort(GenerateOptions options, RequestDefaults defaults)
    {
        if (options.Purpose is GeneratePurpose.SessionTitle)
            return "off";
        var effort = options.ReasoningEffort?.Value
            ?? defaults.ReasoningEffort
            ?? (defaults.Thinking == "disabled" ? "off" : "high");
        if (effort is not ("off" or "low" or "high" or "max"))
        {
            throw new LlmException(new LlmFailure(
                $"DeepSeek Messages does not support reasoning effort \"{effort}\"",
                UnsupportedEffortCode));
        }
        if (defaults.Thinking == "disabled" && effort != "off")
        {
            throw new LlmException(new LlmFailure(
                $"DeepSeek deployment does not support reasoning effort \"{effort}\"",
                UnsupportedEffortCode));
        }
        return effort;
    }

    public static JsonNode ParseHistoricalToolInput(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return new JsonObject();
        try
        {
            var node = JsonNode.Parse(arguments);
            return node is JsonObject obj ? obj : new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static (IReadOnlyList<WireMessage> Messages, string? HistorySystem, bool HasToolChanges) SerializeMessagesCore(
        GenerateOptions options,
        bool inHistory,
        Action<string>? onReplayDegrade,
        IReadOnlyDictionary<string, string>? fileIds = null,
        Action<ImageAttachmentRef, string, ImageWireLocation>? onFileImage = null)
    {
        var messages = new List<WireMessage>();
        var systemParts = new List<string>();
        var systemUpdates = new List<WireMessage>();
        var hasToolChanges = false;
        var trackedFileNodes = onFileImage is null
            ? null
            : new Dictionary<JsonNode, (ImageAttachmentRef Attachment, string FileId)>(ReferenceEqualityComparer.Instance);

        void FlushSystemUpdates()
        {
            if (systemUpdates.Count == 0)
                return;
            if (messages.Count == 0 || messages[^1].Role != "user")
            {
                throw new LlmException(new LlmFailure(
                    "DeepSeek Messages system update without a preceding user or tool-result turn",
                    LlmFailureCodes.UnsupportedContent));
            }
            messages.AddRange(systemUpdates);
            systemUpdates.Clear();
        }

        foreach (var message in options.Messages)
        {
            if (message.Role == MessageRole.Developer)
            {
                var (content, devToolChanges) = SerializeDeveloperBlocks(message.Content);
                if (content.Count > 0)
                {
                    systemUpdates.Add(new WireMessage("system", content));
                    hasToolChanges |= devToolChanges;
                }
                continue;
            }
            if (message.Role == MessageRole.System)
            {
                if (message.Content.Any(block => block is not TextBlock))
                {
                    var bad = message.Content.First(block => block is not TextBlock);
                    throw new LlmException(new LlmFailure(
                        $"DeepSeek Messages cannot represent system content \"{bad.Type}\"",
                        LlmFailureCodes.UnsupportedContent));
                }
                var text = string.Join("\n\n", message.Content.OfType<TextBlock>().Select(block => block.Text)).Trim();
                if (text.Length == 0)
                    continue;
                if (inHistory && messages.Count > 0)
                {
                    var updateContent = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } };
                    systemUpdates.Add(new WireMessage("system", updateContent));
                }
                else
                {
                    systemParts.Add(text);
                }
                continue;
            }

            if (message.Role == MessageRole.Assistant)
            {
                var content = SerializeAssistantBlocks(message, options.Model, onReplayDegrade);
                if (content.Count == 0)
                    continue;
                FlushSystemUpdates();
                AppendMerged(messages, "assistant", content);
                continue;
            }

            var userContent = SerializeUserTurnBlocks(options, message.Content, fileIds, trackedFileNodes);
            if (userContent.Count == 0)
                continue;
            AppendMerged(messages, "user", userContent);
        }

        FlushSystemUpdates();
        ReorderUserToolResults(messages);
        if (trackedFileNodes is { Count: > 0 } && onFileImage is not null)
            EmitWireImageLocations(messages, trackedFileNodes, onFileImage);
        var historySystem = systemParts.Count == 0 ? null : string.Join("\n\n", systemParts);
        return (messages, historySystem, hasToolChanges);
    }

    private static void EmitWireImageLocations(
        IReadOnlyList<WireMessage> messages,
        Dictionary<JsonNode, (ImageAttachmentRef Attachment, string FileId)> trackedFileNodes,
        Action<ImageAttachmentRef, string, ImageWireLocation> onFileImage)
    {
        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
            _ = ScanWireNodes(messages[messageIndex].Content, messageIndex + 1, 0);

        int ScanWireNodes(JsonArray nodes, int messageNumber, int imageCounter)
        {
            foreach (var node in nodes)
            {
                if (node is not JsonObject obj)
                    continue;
                var type = obj["type"]?.GetValue<string>();
                if (type == "image")
                {
                    imageCounter += 1;
                    if (trackedFileNodes.TryGetValue(obj, out var entry))
                        onFileImage(entry.Attachment, entry.FileId, new ImageWireLocation(messageNumber, imageCounter));
                }
                else if (type == "tool_result" && obj["content"] is JsonArray inner)
                {
                    imageCounter = ScanWireNodes(inner, messageNumber, imageCounter);
                }
            }
            return imageCounter;
        }
    }

    public static IReadOnlyList<WireMessage> SerializeMessages(GenerateOptions options)
        => SerializeMessagesCore(options, inHistory: true, onReplayDegrade: null).Messages;

    public static WireRequest SerializeRequest(
        GenerateOptions options,
        RequestDefaults defaults,
        int defaultMaxTokens = DeepSeekConnectionOptions.DefaultMaxTokens,
        bool inHistory = true,
        Action<string>? onReplayDegrade = null,
        IReadOnlyDictionary<string, string>? fileIds = null,
        Action<ImageAttachmentRef, string, ImageWireLocation>? onFileImage = null)
    {
        var (messages, historySystem, hasToolChanges) = SerializeMessagesCore(options, inHistory, onReplayDegrade, fileIds, onFileImage);
        ValidateToolTurns(messages);
        var effort = ResolveEffort(options, defaults);

        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.System))
            systemParts.Add(options.System);
        if (!string.IsNullOrWhiteSpace(historySystem))
            systemParts.Add(historySystem);

        return new WireRequest
        {
            Model = options.Model,
            Messages = messages,
            MaxTokens = options.MaxTokens ?? defaultMaxTokens,
            Thinking = new WireThinking(effort == "off" ? "disabled" : "enabled"),
            OutputConfig = effort == "off" ? null : new WireOutputConfig(effort),
            System = systemParts.Count == 0 ? null : string.Join("\n\n", systemParts),
            Tools = options.Tools is { Count: > 0 } tools
                ? [.. tools.Select(tool => new WireTool(tool.Name, tool.Description, tool.Parameters, tool.DeferLoading == true ? true : null))]
                : null,
            Temperature = options.Temperature,
            StopSequences = options.Stop,
            HasToolChanges = hasToolChanges,
        };
    }

    private static (JsonArray Content, bool HasToolChanges) SerializeDeveloperBlocks(IReadOnlyList<ContentBlock> blocks)
    {
        var content = new JsonArray();
        var hasToolChanges = false;
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock text when text.Text.Length > 0:
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                    break;
                case TextBlock:
                    break;
                case ToolAdditionBlock addition:
                    hasToolChanges = true;
                    content.Add(new JsonObject
                    {
                        ["type"] = "tool_addition",
                        ["tool"] = new JsonObject
                        {
                            ["type"] = "tool_reference",
                            ["name"] = addition.ToolName,
                        },
                    });
                    break;
                case ToolRemovalBlock removal:
                    hasToolChanges = true;
                    content.Add(new JsonObject
                    {
                        ["type"] = "tool_removal",
                        ["tool"] = new JsonObject
                        {
                            ["type"] = "tool_reference",
                            ["name"] = removal.ToolName,
                        },
                    });
                    break;
                default:
                    throw new LlmException(new LlmFailure(
                        $"DeepSeek Messages cannot represent developer content \"{block.Type}\"",
                        LlmFailureCodes.UnsupportedContent));
            }
        }
        return (content, hasToolChanges);
    }

    private static JsonArray SerializeAssistantBlocks(
        Message message,
        string targetModel,
        Action<string>? onReplayDegrade)
    {
        var replay = DeepSeekReplay.Read(message, targetModel, onReplayDegrade);
        var content = new JsonArray();
        for (var index = 0; index < message.Content.Count; index++)
        {
            var block = message.Content[index];
            switch (block)
            {
                case TextBlock text when text.Text.Length > 0:
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                    break;
                case TextBlock:
                    break;
                case ReasoningBlock reasoning:
                    var thinking = new JsonObject { ["type"] = "thinking", ["thinking"] = reasoning.Text };
                    if (replay is not null && index < replay.Count && replay[index].Signature is { } signature)
                        thinking["signature"] = signature;
                    content.Add(thinking);
                    break;
                case ToolCallBlock call:
                    content.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = call.Id.Value,
                        ["name"] = call.Name,
                        ["input"] = ParseHistoricalToolInput(call.Arguments),
                    });
                    break;
                default:
                    throw new LlmException(new LlmFailure(
                        $"DeepSeek Messages cannot represent assistant content \"{block.Type}\"",
                        LlmFailureCodes.UnsupportedContent));
            }
        }
        return content;
    }

    private static JsonArray SerializeUserTurnBlocks(
        GenerateOptions options,
        IReadOnlyList<ContentBlock> blocks,
        IReadOnlyDictionary<string, string>? fileIds,
        Dictionary<JsonNode, (ImageAttachmentRef Attachment, string FileId)>? trackedFileNodes)
    {
        var content = new JsonArray();
        foreach (var block in blocks)
        {
            if (block is ToolResultBlock result)
            {
                var inner = new JsonArray();
                AppendUserBlocks(inner, options, result.Content, fileIds, trackedFileNodes);
                var obj = new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = result.ToolCallId.Value,
                    ["content"] = inner,
                };
                if (result.IsError is { } isError)
                    obj["is_error"] = isError;
                content.Add(obj);
                continue;
            }
            AppendUserBlock(content, options, block, fileIds, trackedFileNodes);
        }
        return content;
    }

    private static void AppendUserBlocks(
        JsonArray target,
        GenerateOptions options,
        IReadOnlyList<ContentBlock> blocks,
        IReadOnlyDictionary<string, string>? fileIds,
        Dictionary<JsonNode, (ImageAttachmentRef Attachment, string FileId)>? trackedFileNodes)
    {
        foreach (var block in blocks)
            AppendUserBlock(target, options, block, fileIds, trackedFileNodes);
    }

    private static void AppendUserBlock(
        JsonArray target,
        GenerateOptions options,
        ContentBlock block,
        IReadOnlyDictionary<string, string>? fileIds,
        Dictionary<JsonNode, (ImageAttachmentRef Attachment, string FileId)>? trackedFileNodes)
    {
        switch (block)
        {
            case TextBlock text when text.Text.Length > 0:
                target.Add(new JsonObject { ["type"] = "text", ["text"] = text.Text });
                break;
            case TextBlock:
            case ReasoningBlock:
            case ToolCallBlock:
                break;
            case ImageBlock image when fileIds is not null && fileIds.TryGetValue(image.Attachment.AttachmentId, out var fileId):
                var imageObj = new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "file",
                        ["file_id"] = fileId,
                    },
                };
                trackedFileNodes?.Add(imageObj, (image.Attachment, fileId));
                target.Add(imageObj);
                break;
            case ImageBlock image:
                var data = Convert.ToBase64String(AttachmentResolution.Resolve(options, image.Attachment).Span);
                target.Add(new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = image.Attachment.MediaType,
                        ["data"] = data,
                    },
                });
                break;
            default:
                throw new LlmException(new LlmFailure(
                    $"DeepSeek Messages cannot represent user/tool-result content \"{block.Type}\"",
                    LlmFailureCodes.UnsupportedContent));
        }
    }

    private static void AppendMerged(List<WireMessage> messages, string role, JsonArray blocks)
    {
        if (messages.Count > 0 && messages[^1].Role == role)
        {
            var target = messages[^1].Content;
            var moved = new JsonNode?[blocks.Count];
            for (var index = 0; index < blocks.Count; index++)
                moved[index] = blocks[index];
            blocks.Clear();
            foreach (var item in moved)
            {
                if (item is not null)
                    target.Add(item);
            }
            return;
        }
        messages.Add(new WireMessage(role, blocks));
    }

    private static void ReorderUserToolResults(List<WireMessage> messages)
    {
        foreach (var message in messages)
        {
            if (message.Role != "user" || message.Content.Count <= 1)
                continue;
            var results = new List<JsonNode>();
            var others = new List<JsonNode>();
            foreach (var node in message.Content)
            {
                if (node is null)
                    continue;
                if (node["type"]?.GetValue<string>() == "tool_result")
                    results.Add(node);
                else
                    others.Add(node);
            }
            if (results.Count == 0 || others.Count == 0)
                continue;
            message.Content.Clear();
            foreach (var result in results)
                message.Content.Add(result);
            foreach (var other in others)
                message.Content.Add(other);
        }
    }

    private static void ValidateToolTurns(IReadOnlyList<WireMessage> messages)
    {
        var pending = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == "assistant")
            {
                var callCount = 0;
                pending.Clear();
                foreach (var block in message.Content)
                {
                    if (block?["type"]?.GetValue<string>() != "tool_use")
                        continue;
                    callCount++;
                    var id = block["id"]?.GetValue<string>() ?? "";
                    pending.Add(id);
                }
                if (pending.Count != callCount)
                    throw new LlmException(new LlmFailure("DeepSeek Messages duplicate tool call id", LlmFailureCodes.InvalidRequest));
            }
            else if (message.Role == "user")
            {
                foreach (var block in message.Content)
                {
                    if (block?["type"]?.GetValue<string>() != "tool_result")
                        continue;
                    var id = block["tool_use_id"]?.GetValue<string>() ?? "";
                    if (!pending.Remove(id))
                        throw new LlmException(new LlmFailure("DeepSeek Messages tool result has no matching call", LlmFailureCodes.InvalidRequest));
                }
                if (pending.Count > 0)
                    throw new LlmException(new LlmFailure("DeepSeek Messages tool calls need immediate results", LlmFailureCodes.InvalidRequest));
            }
        }
        if (pending.Count > 0)
            throw new LlmException(new LlmFailure("DeepSeek Messages history ends with unresolved tools", LlmFailureCodes.InvalidRequest));
    }
}
