using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.DeepSeek;

public sealed record DeepSeekReplayBlock(string Type, string? Signature = null);

/**
 * Validates and encodes versioned Messages replay metadata for assistant turns.
 */
public static class DeepSeekReplay
{
    public const string Kind = "deepseek-messages";
    public const int Version = 1;

    public static ReplayEnvelope Encode(string model, IReadOnlyList<DeepSeekReplayBlock> blocks)
    {
        var wireBlocks = new JsonArray();
        foreach (var block in blocks)
        {
            var obj = new JsonObject { ["type"] = block.Type };
            if (block.Signature is not null)
                obj["signature"] = block.Signature;
            wireBlocks.Add(obj);
        }
        var envelope = new JsonObject
        {
            ["response"] = new JsonObject
            {
                ["kind"] = Kind,
                ["version"] = Version,
                ["model"] = model,
            },
            ["blocks"] = wireBlocks,
        };
        using var document = JsonDocument.Parse(envelope.ToJsonString());
        return new ReplayEnvelope(document.RootElement.Clone());
    }

    public static IReadOnlyList<DeepSeekReplayBlock>? Read(Message message, string targetModel, Action<string>? onDegrade = null)
    {
        if (message.Source is not ModelMessageSource { ReplayState: { ValueKind: JsonValueKind.Object } state } source)
            return null;
        return Validate(message, source, state, targetModel, onDegrade);
    }

    private static IReadOnlyList<DeepSeekReplayBlock>? Validate(
        Message message,
        ModelMessageSource source,
        JsonElement state,
        string targetModel,
        Action<string>? onDegrade)
    {
        if (!state.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            return Degrade("missing response header", onDegrade);
        if (!response.TryGetProperty("kind", out var kind) || kind.GetString() != Kind
            || !response.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var versionNumber) || versionNumber != Version)
        {
            return Degrade("unsupported kind or version", onDegrade);
        }
        if (!response.TryGetProperty("model", out var responseModel) || responseModel.GetString() != source.Model)
            return Degrade("model does not match assistant source model", onDegrade);
        if (!state.TryGetProperty("blocks", out var rawBlocks) || rawBlocks.ValueKind != JsonValueKind.Array
            || rawBlocks.GetArrayLength() != message.Content.Count)
        {
            return Degrade("block count mismatch", onDegrade);
        }

        var blocks = new List<DeepSeekReplayBlock>(message.Content.Count);
        var index = 0;
        foreach (var rawBlock in rawBlocks.EnumerateArray())
        {
            if (rawBlock.ValueKind != JsonValueKind.Object
                || !rawBlock.TryGetProperty("type", out var rawType)
                || rawType.ValueKind != JsonValueKind.String)
            {
                return Degrade("invalid replay block", onDegrade);
            }
            var blockType = rawType.GetString()!;
            if (blockType != message.Content[index].Type
                || blockType is not ("text" or "reasoning" or "tool-call"))
            {
                return Degrade("block type mismatch", onDegrade);
            }
            string? signature = null;
            if (rawBlock.TryGetProperty("signature", out var rawSig) && rawSig.ValueKind != JsonValueKind.Undefined)
            {
                if (blockType != "reasoning" || rawSig.ValueKind != JsonValueKind.String)
                    return Degrade("invalid signature", onDegrade);
                signature = rawSig.GetString();
            }
            blocks.Add(new DeepSeekReplayBlock(blockType, signature));
            index++;
        }

        return string.Equals(source.Model, targetModel, StringComparison.Ordinal) ? blocks : null;
    }

    private static IReadOnlyList<DeepSeekReplayBlock>? Degrade(string reason, Action<string>? onDegrade)
    {
        onDegrade?.Invoke($"DeepSeek Messages replay: {reason}");
        return null;
    }
}
