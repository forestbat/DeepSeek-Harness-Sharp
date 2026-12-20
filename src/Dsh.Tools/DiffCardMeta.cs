using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Runtime;

namespace Dsh.Tools;

internal readonly record struct DiffCardEntry(string Path, string? OldText, string? NewText);

internal static class DiffCardMeta
{
    /** Align diff metadata bounds with ToolResultSpillOptions UTF-8 byte limits so serialized session history stays bounded. */
    internal const int MaxMetaBytes = (int)ToolResultSpillOptions.DefaultMaxBytes;
    internal const int MaxTotalDiffBytes = (int)(ToolResultSpillOptions.DefaultMaxBytes / 2);
    internal const int CompactThresholdChars = ToolResultSpillOptions.DefaultHeadChars;
    internal const int MinEntryBudgetBytes = 512;
    private const int DefaultContextLines = 3;
    private const int HeadWeight = 4;
    private const int TotalWeight = 5;
    private const int MinMarkerBudgetBytes = 96;
    private const int MaxUtf8JsonCharExpansion = 6;
    private const int PerEntryJsonOverheadBytes = 64;

    internal static int EncodedJsonBytes(string? text)
        => string.IsNullOrEmpty(text) ? 0 : JsonEncodedText.Encode(text).EncodedUtf8Bytes.Length;

    internal static JsonElement PresentDiffMeta(JsonElement args, JsonElement value, string? verb = null)
    {
        var resultPath = ReadString(value, "path") ?? throw new JsonException("diff result value missing path");
        var operation = verb ?? ReadString(value, "operation") ?? throw new JsonException("diff result value missing operation");
        var path = ReadString(args, "file_path") ?? resultPath;
        return PresentSingle(operation, path, ReadString(value, "before"), ReadString(value, "after"));
    }

    internal static JsonElement PresentSingle(string verb, string path, string? oldText, string? newText)
        => Present($"{verb} {path}", [new DiffCardEntry(path, oldText, newText)], [path]);

    internal static JsonElement Present(string title, IReadOnlyList<DiffCardEntry> entries, IReadOnlyList<string> locations)
    {
        var locationNodes = new JsonArray();
        foreach (var location in locations)
            locationNodes.Add(new JsonObject { ["path"] = location });
        var envelope = new JsonObject
        {
            ["card"] = ToolCardKinds.Diff,
            ["title"] = title,
            ["locations"] = locationNodes,
        };
        var baseEnvelopeBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString());
        var reservedOverhead = baseEnvelopeBytes + (entries.Count * PerEntryJsonOverheadBytes) + 64;
        var diffBudget = Math.Min(MaxTotalDiffBytes, Math.Max(0, MaxMetaBytes - reservedOverhead));

        var diffs = BuildBoundedDiffs(entries, diffBudget);
        var view = new JsonObject
        {
            ["card"] = ToolCardKinds.Diff,
            ["title"] = title,
            ["diffs"] = diffs,
            ["locations"] = JsonNode.Parse(locationNodes.ToJsonString()),
        };
        var json = view.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > MaxMetaBytes)
        {
            view["diffs"] = new JsonArray();
            json = view.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) > MaxMetaBytes)
            {
                view["locations"] = new JsonArray();
                view["title"] = BoundText(title, Math.Max(64, MaxMetaBytes - 128));
                json = view.ToJsonString();
            }
        }
        return JsonDocument.Parse(json).RootElement;
    }

    internal static (string? OldText, string? NewText) CompactAndBoundPair(string? before, string? after, int maxEncodedBytes)
    {
        if (before is not null && after is not null
            && (before.Length + after.Length > CompactThresholdChars
                || !FitsEncodedBudget(before, after, maxEncodedBytes)))
        {
            (before, after) = CompactCommonContext(before, after);
        }
        if (maxEncodedBytes <= 0)
            return (null, null);
        if (FitsEncodedBudget(before, after, maxEncodedBytes))
            return (before, after);
        var (oldBudget, newBudget) = SplitPairBudget(before, after, maxEncodedBytes);
        return (
            before is null ? null : BoundText(before, oldBudget),
            after is null ? null : BoundText(after, newBudget));
    }

    internal static string BoundText(string text, int maxEncodedBytes)
    {
        if (maxEncodedBytes <= 0 || text.Length == 0)
            return "";
        if (text.Length * MaxUtf8JsonCharExpansion <= maxEncodedBytes || EncodedJsonBytes(text) <= maxEncodedBytes)
            return text;
        if (maxEncodedBytes < MinMarkerBudgetBytes)
            return BoundPrefixByBytes(text, maxEncodedBytes);

        var low = 0;
        var high = text.Length;
        string? best = null;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var candidate = BuildTruncatedCandidate(text, mid);
            if (EncodedJsonBytes(candidate) <= maxEncodedBytes)
            {
                best = candidate;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        if (best is not null && EncodedJsonBytes(best) <= maxEncodedBytes)
            return best;
        return BoundPrefixByBytes(text, maxEncodedBytes);
    }

    private static string BuildTruncatedCandidate(string text, int keptChars)
    {
        if (keptChars <= 0)
            return $"\n[... {text.Length} chars truncated ...]\n";
        if (keptChars >= text.Length)
            return text;
        var headLen = keptChars * HeadWeight / TotalWeight;
        var tailLen = keptChars - headLen;
        var head = SliceSurrogateSafe(text, 0, headLen);
        var tailStart = Math.Max(head.Length, text.Length - tailLen);
        var tail = SliceSurrogateSafe(text, tailStart, text.Length - tailStart);
        var omitted = text.Length - head.Length - tail.Length;
        if (omitted <= 0)
            return text;
        return $"{head}\n[... {omitted} chars truncated ...]\n{tail}";
    }

    private static string BoundPrefixByBytes(string text, int maxEncodedBytes)
    {
        var low = 0;
        var high = text.Length;
        var best = "";
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var prefix = SliceSurrogateSafe(text, 0, mid);
            if (EncodedJsonBytes(prefix) <= maxEncodedBytes)
            {
                best = prefix;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }
        return best;
    }

    private static bool FitsEncodedBudget(string? before, string? after, int maxEncodedBytes)
    {
        var rawTotal = (before?.Length ?? 0) + (after?.Length ?? 0);
        if (rawTotal * MaxUtf8JsonCharExpansion <= maxEncodedBytes)
            return true;
        return EncodedJsonBytes(before) + EncodedJsonBytes(after) <= maxEncodedBytes;
    }

    internal static int AllocateEntryBudget(int remainingBudget, int remainingEntries)
        => remainingBudget <= 0 || remainingEntries <= 0
            ? 0
            : Math.Min(remainingBudget, Math.Max(MinEntryBudgetBytes, remainingBudget / remainingEntries));

    private static JsonArray BuildBoundedDiffs(IReadOnlyList<DiffCardEntry> entries, int totalDiffBudgetBytes)
    {
        var diffs = new JsonArray();
        var remainingBudget = totalDiffBudgetBytes;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var budget = AllocateEntryBudget(remainingBudget, entries.Count - index);
            if (budget == 0)
            {
                diffs.Add(new JsonObject { ["path"] = entry.Path });
                continue;
            }
            var (oldText, newText) = CompactAndBoundPair(entry.OldText, entry.NewText, budget);
            remainingBudget = Math.Max(0, remainingBudget - EncodedJsonBytes(oldText) - EncodedJsonBytes(newText));
            diffs.Add(new JsonObject { ["path"] = entry.Path, ["oldText"] = oldText, ["newText"] = newText });
        }
        return diffs;
    }

    private static (int OldBudget, int NewBudget) SplitPairBudget(string? before, string? after, int maxEncodedBytes)
    {
        var oldBytes = EncodedJsonBytes(before);
        var newBytes = EncodedJsonBytes(after);
        if (before is null || oldBytes == 0)
            return (0, maxEncodedBytes);
        if (after is null || newBytes == 0)
            return (maxEncodedBytes, 0);
        var half = maxEncodedBytes / 2;
        if (oldBytes <= half)
            return (oldBytes, maxEncodedBytes - oldBytes);
        if (newBytes <= half)
            return (maxEncodedBytes - newBytes, newBytes);
        return (half, maxEncodedBytes - half);
    }

    private static (string OldText, string NewText) CompactCommonContext(string before, string after)
    {
        var oldLines = SplitLines(before);
        var newLines = SplitLines(after);
        var prefix = CommonPrefixLength(oldLines, newLines);
        var suffix = CommonSuffixLength(oldLines, newLines, prefix);
        if (prefix == oldLines.Length && suffix == 0 && oldLines.Length == newLines.Length)
            return ("", "");
        var start = Math.Max(0, prefix - DefaultContextLines);
        var oldEnd = Math.Min(oldLines.Length, oldLines.Length - suffix + DefaultContextLines);
        var newEnd = Math.Min(newLines.Length, newLines.Length - suffix + DefaultContextLines);
        if (start == 0 && oldEnd == oldLines.Length && newEnd == newLines.Length)
            return (before, after);
        return (string.Join('\n', oldLines[start..oldEnd]), string.Join('\n', newLines[start..newEnd]));
    }

    private static int CommonPrefixLength(string[] oldLines, string[] newLines)
    {
        var prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length
               && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }
        return prefix;
    }

    private static int CommonSuffixLength(string[] oldLines, string[] newLines, int prefix)
    {
        var suffix = 0;
        while (suffix < oldLines.Length - prefix && suffix < newLines.Length - prefix
               && string.Equals(oldLines[^(suffix + 1)], newLines[^(suffix + 1)], StringComparison.Ordinal))
        {
            suffix++;
        }
        return suffix;
    }

    private static string[] SplitLines(string text)
    {
        if (text.Length == 0)
            return [];
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    private static string SliceSurrogateSafe(string text, int start, int length)
    {
        var begin = Math.Clamp(start, 0, text.Length);
        var end = Math.Clamp(begin + length, begin, text.Length);
        if (begin > 0 && char.IsLowSurrogate(text[begin]))
            begin--;
        if (end < text.Length && end > 0 && char.IsLowSurrogate(text[end]))
            end--;
        return text[begin..end];
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
