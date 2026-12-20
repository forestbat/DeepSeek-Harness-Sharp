using System.Text;
using Dsh.Agent;
using Dsh.Llm;

namespace Dsh.Tools;

/** Applies parsed V4A update chunks in memory using 4-pass fuzzy sequence matching. */
public static class PatchApplier
{
    private readonly record struct Replacement(int StartIndex, int RemoveCount, IReadOnlyList<string> InsertLines);

    public static string Apply(string originalText, IReadOnlyList<PatchUpdateChunk> chunks, string displayPath)
    {
        if (chunks.Count == 0)
            return originalText;

        var lineEnding = DetectLineEnding(originalText);
        var hadTrailingNewline = originalText.EndsWith('\n');
        var originalLines = SplitLinesPreservingEmptyTail(originalText);
        var replacements = ComputeReplacements(originalLines, chunks, displayPath);
        var updatedLines = ApplyReplacements(originalLines, replacements);
        if (updatedLines.Count == 0)
            return "";
        var joined = string.Join(lineEnding, updatedLines);
        var keepTrailingNewline = hadTrailingNewline || originalText.Length == 0;
        return keepTrailingNewline ? $"{joined}{lineEnding}" : joined;
    }

    public static int? SeekSequence(
        IReadOnlyList<string> lines,
        IReadOnlyList<string> pattern,
        int start,
        bool eof = false)
    {
        if (pattern.Count == 0)
            return eof ? lines.Count : start;
        if (pattern.Count > lines.Count)
            return null;

        var searchStart = eof ? Math.Max(start, lines.Count - pattern.Count) : start;
        var maxStart = lines.Count - pattern.Count;
        if (searchStart > maxStart)
            return null;

        return FindFirstMatch(lines, pattern, searchStart, maxStart, static (left, right) => string.Equals(left, right, StringComparison.Ordinal))
            ?? FindFirstMatch(lines, pattern, searchStart, maxStart, static (left, right) => string.Equals(left.TrimEnd(), right.TrimEnd(), StringComparison.Ordinal))
            ?? FindFirstMatch(lines, pattern, searchStart, maxStart, static (left, right) => string.Equals(left.Trim(), right.Trim(), StringComparison.Ordinal))
            ?? FindFirstMatch(lines, pattern, searchStart, maxStart, static (left, right) => string.Equals(NormalizeFuzzy(left), NormalizeFuzzy(right), StringComparison.Ordinal));
    }

    private static int? FindFirstMatch(
        IReadOnlyList<string> lines,
        IReadOnlyList<string> pattern,
        int searchStart,
        int maxStart,
        Func<string, string, bool> equals)
    {
        for (var i = searchStart; i <= maxStart; i++)
        {
            var matched = true;
            for (var j = 0; j < pattern.Count; j++)
            {
                if (!equals(lines[i + j], pattern[j]))
                {
                    matched = false;
                    break;
                }
            }
            if (matched)
                return i;
        }
        return null;
    }

    private static List<Replacement> ComputeReplacements(
        List<string> originalLines,
        IReadOnlyList<PatchUpdateChunk> chunks,
        string displayPath)
    {
        var replacements = new List<Replacement>(chunks.Count);
        var cursor = 0;
        foreach (var chunk in chunks)
        {
            if (chunk.ChangeContext is { } contextLine)
            {
                var contextIndex = SeekSequence(originalLines, [contextLine], cursor, eof: false)
                    ?? throw new HarnessException($"Failed to find context '{contextLine}' in {displayPath}", "PATCH_CONTEXT_NOT_FOUND");
                cursor = contextIndex + 1;
            }

            if (chunk.OldLines.Count == 0)
            {
                var insertIndex = chunk.IsEndOfFile ? originalLines.Count : cursor;
                replacements.Add(new Replacement(insertIndex, 0, chunk.NewLines));
                cursor = insertIndex;
                continue;
            }

            var pattern = chunk.OldLines;
            var replacement = chunk.NewLines;
            var matchIndex = SeekSequence(originalLines, pattern, cursor, chunk.IsEndOfFile);
            if (matchIndex is null && pattern[^1].Length == 0)
            {
                var trimmedPattern = pattern.Take(pattern.Count - 1).ToArray();
                if (trimmedPattern.Length > 0)
                {
                    matchIndex = SeekSequence(originalLines, trimmedPattern, cursor, chunk.IsEndOfFile);
                    if (matchIndex is not null)
                    {
                        pattern = trimmedPattern;
                        if (replacement.Count > 0 && replacement[^1].Length == 0)
                            replacement = replacement.Take(replacement.Count - 1).ToArray();
                    }
                }
            }
            if (matchIndex is null)
                throw new HarnessException($"Failed to find expected lines in {displayPath}", "PATCH_CONTEXT_NOT_FOUND");

            replacements.Add(new Replacement(matchIndex.Value, pattern.Count, replacement));
            cursor = matchIndex.Value + pattern.Count;
        }
        return replacements;
    }

    private static List<string> ApplyReplacements(List<string> originalLines, List<Replacement> replacements)
    {
        var result = new List<string>(originalLines);
        replacements.Sort(static (left, right) => left.StartIndex.CompareTo(right.StartIndex));
        for (var i = 1; i < replacements.Count; i++)
        {
            var previousEnd = replacements[i - 1].StartIndex + replacements[i - 1].RemoveCount;
            if (previousEnd > replacements[i].StartIndex)
                throw new HarnessException("overlapping patch hunks target the same lines", "PATCH_CONFLICT");
        }
        for (var i = replacements.Count - 1; i >= 0; i--)
        {
            var replacement = replacements[i];
            if (replacement.RemoveCount > 0)
                result.RemoveRange(replacement.StartIndex, replacement.RemoveCount);
            if (replacement.InsertLines.Count > 0)
                result.InsertRange(replacement.StartIndex, replacement.InsertLines);
        }
        return result;
    }

    private static List<string> SplitLinesPreservingEmptyTail(string text)
    {
        if (text.Length == 0)
            return [];
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var list = new List<string>(normalized.Split('\n'));
        if (list.Count > 0 && list[^1].Length == 0)
            list.RemoveAt(list.Count - 1);
        return list;
    }

    private static string DetectLineEnding(string text)
    {
        var crlf = text.IndexOf("\r\n", StringComparison.Ordinal);
        if (crlf < 0)
            return "\n";
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                return "\n";
        }
        return "\r\n";
    }

    private static string NormalizeFuzzy(string value)
    {
        var trimmed = value.Trim().Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            builder.Append(ch switch
            {
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => '-',
                '\u2018' or '\u2019' or '\u201A' or '\u201B' => '\'',
                '\u201C' or '\u201D' or '\u201E' or '\u201F' => '"',
                '\u00A0' or (>= '\u2002' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000' => ' ',
                _ => ch,
            });
        }
        return builder.ToString();
    }
}
