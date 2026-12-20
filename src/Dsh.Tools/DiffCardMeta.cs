using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Runtime;

namespace Dsh.Tools;

internal readonly record struct DiffCardEntry(string Path, string? OldText, string? NewText);

internal static class DiffCardMeta
{
    /** Align diff metadata bounds with ToolResultSpillOptions so session history stays bounded. */
    internal const int MaxTotalDiffChars = (int)(ToolResultSpillOptions.DefaultMaxBytes / 2);
    internal const int CompactThresholdChars = ToolResultSpillOptions.DefaultHeadChars;
    private const int MinEntryBudgetChars = 512;
    private const int DefaultContextLines = 3;
    private const int HeadWeight = 4;
    private const int TotalWeight = 5;
    private const int MinMarkerBudgetChars = 64;
    private const int EstimatedMarkerOverheadChars = 48;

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
        var diffs = BuildBoundedDiffs(entries);
        var locationNodes = new JsonArray();
        foreach (var location in locations)
            locationNodes.Add(new JsonObject { ["path"] = location });
        var view = new JsonObject
        {
            ["card"] = ToolCardKinds.Diff,
            ["title"] = title,
            ["diffs"] = diffs,
            ["locations"] = locationNodes,
        };
        return JsonDocument.Parse(view.ToJsonString()).RootElement;
    }

    internal static (string? OldText, string? NewText) CompactAndBoundPair(string? before, string? after, int maxChars)
    {
        if (before is not null && after is not null && before.Length + after.Length > CompactThresholdChars)
            (before, after) = CompactCommonContext(before, after);
        if (maxChars <= 0)
            return (null, null);
        var oldLen = before?.Length ?? 0;
        var newLen = after?.Length ?? 0;
        if (oldLen + newLen <= maxChars)
            return (before, after);
        var (oldBudget, newBudget) = SplitPairBudget(before, after, maxChars);
        return (
            before is null ? null : BoundText(before, oldBudget),
            after is null ? null : BoundText(after, newBudget));
    }

    internal static string BoundText(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;
        if (maxChars <= 0)
            return "";
        if (maxChars < MinMarkerBudgetChars)
            return SliceSurrogateSafe(text, 0, maxChars);
        var tentative = Math.Max(0, maxChars - EstimatedMarkerOverheadChars);
        var initialHead = tentative * HeadWeight / TotalWeight;
        var initialTail = tentative - initialHead;
        var marker = $"\n[... {text.Length - initialHead - initialTail} chars truncated ...]\n";
        var available = Math.Max(0, maxChars - marker.Length);
        var headLength = available * HeadWeight / TotalWeight;
        var tailLength = available - headLength;
        var head = SliceSurrogateSafe(text, 0, headLength);
        var tail = SliceSurrogateSafe(text, text.Length - tailLength, tailLength);
        return $"{head}{marker}{tail}";
    }

    private static JsonArray BuildBoundedDiffs(IReadOnlyList<DiffCardEntry> entries)
    {
        var diffs = new JsonArray();
        var remainingBudget = MaxTotalDiffChars;
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var remainingEntries = entries.Count - index;
            var budget = remainingBudget <= 0
                ? 0
                : Math.Min(remainingBudget, Math.Max(MinEntryBudgetChars, remainingBudget / remainingEntries));
            if (budget == 0)
            {
                diffs.Add(new JsonObject { ["path"] = entry.Path });
                continue;
            }
            var (oldText, newText) = CompactAndBoundPair(entry.OldText, entry.NewText, budget);
            remainingBudget = Math.Max(0, remainingBudget - (oldText?.Length ?? 0) - (newText?.Length ?? 0));
            diffs.Add(new JsonObject { ["path"] = entry.Path, ["oldText"] = oldText, ["newText"] = newText });
        }
        return diffs;
    }

    private static (int OldBudget, int NewBudget) SplitPairBudget(string? before, string? after, int maxChars)
    {
        var oldLen = before?.Length ?? 0;
        var newLen = after?.Length ?? 0;
        if (before is null || oldLen == 0)
            return (0, maxChars);
        if (after is null || newLen == 0)
            return (maxChars, 0);
        var half = maxChars / 2;
        if (oldLen <= half)
            return (oldLen, maxChars - oldLen);
        if (newLen <= half)
            return (maxChars - newLen, newLen);
        return (half, maxChars - half);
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
