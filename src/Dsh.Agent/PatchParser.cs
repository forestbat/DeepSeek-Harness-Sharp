using System.Text.RegularExpressions;
using Dsh.Llm;

namespace Dsh.Agent;

public abstract record PatchHunk(string Path);

public sealed record PatchAddFile(string Path, string Contents) : PatchHunk(Path);

public sealed record PatchDeleteFile(string Path) : PatchHunk(Path);

public sealed record PatchUpdateChunk(
    string? ChangeContext,
    IReadOnlyList<string> OldLines,
    IReadOnlyList<string> NewLines,
    bool IsEndOfFile);

public sealed record PatchUpdateFile(
    string Path,
    string? MovePath,
    IReadOnlyList<PatchUpdateChunk> Chunks) : PatchHunk(Path);

/** Parses Codex-style V4A `*** Begin Patch` / `*** End Patch` envelopes and file hunks. */
public static partial class PatchParser
{
    public const string DirectivePrefix = "*** ";
    public const string BeginPatchMarker = "*** Begin Patch";
    public const string EndPatchMarker = "*** End Patch";
    public const string AddFileMarker = "*** Add File: ";
    public const string DeleteFileMarker = "*** Delete File: ";
    public const string UpdateFileMarker = "*** Update File: ";
    public const string MoveToMarker = "*** Move to: ";
    public const string EndOfFileMarker = "*** End of File";
    public const string EnvironmentIdMarker = "*** Environment ID:";

    [GeneratedRegex("""\A<<[-~]?\s*(?:'([A-Za-z0-9_]+)'|"([A-Za-z0-9_]+)"|([A-Za-z0-9_]+))\z""")]
    private static partial Regex HeredocStartRegex();

    public static IReadOnlyList<PatchHunk> Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new HarnessException("patch input must not be empty", "PATCH_INVALID");

        var lines = UnwrapHeredoc(SplitLines(input));
        var (start, end) = LocateEnvelope(lines);
        var hunks = new List<PatchHunk>();
        var index = start + 1;
        while (index < end)
        {
            var line = lines[index];
            RejectUnsupportedDirective(line, index + 1);
            if (line.Length == 0)
            {
                index++;
                continue;
            }
            if (line.StartsWith(AddFileMarker, StringComparison.Ordinal))
            {
                var (hunk, nextIndex) = ParseAddFile(lines, index, end);
                hunks.Add(hunk);
                index = nextIndex;
                continue;
            }
            if (line.StartsWith(DeleteFileMarker, StringComparison.Ordinal))
            {
                var path = RequirePath(line[DeleteFileMarker.Length..], index + 1, "delete");
                hunks.Add(new PatchDeleteFile(path));
                index++;
                continue;
            }
            if (line.StartsWith(UpdateFileMarker, StringComparison.Ordinal))
            {
                var (hunk, nextIndex) = ParseUpdateFile(lines, index, end);
                hunks.Add(hunk);
                index = nextIndex;
                continue;
            }
            throw new HarnessException($"unexpected patch line {index + 1}: {line}", "PATCH_INVALID");
        }
        if (hunks.Count == 0)
            throw new HarnessException("patch contains no file operations", "PATCH_EMPTY");
        return hunks;
    }

    private static string[] SplitLines(string input)
    {
        var normalized = input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    private static string[] UnwrapHeredoc(string[] lines)
    {
        var first = 0;
        var last = lines.Length - 1;
        while (first <= last && string.IsNullOrWhiteSpace(lines[first]))
            first++;
        while (last >= first && string.IsNullOrWhiteSpace(lines[last]))
            last--;
        if (first >= last)
            return lines;

        var match = HeredocStartRegex().Match(lines[first].Trim());
        if (!match.Success)
            return lines;
        var delimiter = match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Groups[2].Success
                ? match.Groups[2].Value
                : match.Groups[3].Value;
        return string.Equals(lines[last].Trim(), delimiter, StringComparison.Ordinal)
            ? lines[(first + 1)..last]
            : lines;
    }

    private static (int Start, int End) LocateEnvelope(string[] lines)
    {
        foreach (var line in lines)
            RejectUnsupportedDirective(line, 0);

        var start = -1;
        var end = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (start < 0)
            {
                if (trimmed.Length == 0)
                    continue;
                if (string.Equals(trimmed, BeginPatchMarker, StringComparison.Ordinal))
                {
                    start = i;
                    continue;
                }
                throw new HarnessException($"expected '{BeginPatchMarker}' at line {i + 1}", "PATCH_INVALID");
            }
            if (string.Equals(trimmed, EndPatchMarker, StringComparison.Ordinal))
            {
                end = i;
                for (var tail = i + 1; tail < lines.Length; tail++)
                {
                    if (!string.IsNullOrWhiteSpace(lines[tail]))
                        throw new HarnessException($"unexpected trailing content after '{EndPatchMarker}' at line {tail + 1}", "PATCH_INVALID");
                }
                break;
            }
        }
        if (start < 0)
            throw new HarnessException($"missing '{BeginPatchMarker}' marker", "PATCH_INVALID");
        if (end < 0)
            throw new HarnessException($"missing '{EndPatchMarker}' marker", "PATCH_INVALID");
        return (start, end);
    }

    private static (PatchAddFile Hunk, int NextIndex) ParseAddFile(string[] lines, int headerIndex, int end)
    {
        var path = RequirePath(lines[headerIndex][AddFileMarker.Length..], headerIndex + 1, "add");
        var added = new List<string>();
        var index = headerIndex + 1;
        while (index < end)
        {
            var line = lines[index];
            RejectUnsupportedDirective(line, index + 1);
            if (IsSectionMarker(line))
                break;
            if (!line.StartsWith('+'))
                throw new HarnessException($"invalid add-file line {index + 1}; expected '+' prefix", "PATCH_INVALID");
            added.Add(line[1..]);
            index++;
        }
        var contents = added.Count == 0 ? "" : $"{string.Join('\n', added)}\n";
        return (new PatchAddFile(path, contents), index);
    }

    private static (PatchUpdateFile Hunk, int NextIndex) ParseUpdateFile(string[] lines, int headerIndex, int end)
    {
        var path = RequirePath(lines[headerIndex][UpdateFileMarker.Length..], headerIndex + 1, "update");
        var index = headerIndex + 1;
        string? movePath = null;
        if (index < end && lines[index].StartsWith(MoveToMarker, StringComparison.Ordinal))
        {
            movePath = RequirePath(lines[index][MoveToMarker.Length..], index + 1, "move destination");
            index++;
        }

        var chunks = new List<PatchUpdateChunk>();
        while (index < end)
        {
            var line = lines[index];
            RejectUnsupportedDirective(line, index + 1);
            if (IsFileHeaderMarker(line))
                break;
            if (line.Length == 0 && !CanStartChunkWithoutHeader(lines, index + 1, end))
            {
                index++;
                continue;
            }
            var (chunk, nextIndex) = ParseUpdateChunk(lines, index, end, allowMissingHeader: chunks.Count == 0);
            chunks.Add(chunk);
            index = nextIndex;
        }
        if (chunks.Count == 0 && movePath is null)
            throw new HarnessException($"update hunk for '{path}' has no diff chunks", "PATCH_INVALID");
        return (new PatchUpdateFile(path, movePath, chunks), index);
    }

    private static (PatchUpdateChunk Chunk, int NextIndex) ParseUpdateChunk(
        string[] lines,
        int startIndex,
        int end,
        bool allowMissingHeader)
    {
        string? changeContext = null;
        var index = startIndex;
        var first = lines[index];
        if (string.Equals(first, "@@", StringComparison.Ordinal))
        {
            index++;
        }
        else if (first.StartsWith("@@ ", StringComparison.Ordinal))
        {
            var rawContext = first["@@ ".Length..].Trim();
            changeContext = rawContext.Length > 0 ? rawContext : null;
            index++;
        }
        else if (!allowMissingHeader)
        {
            throw new HarnessException($"expected '@@' chunk header at line {index + 1}", "PATCH_INVALID");
        }

        var oldLines = new List<string>();
        var newLines = new List<string>();
        var isEndOfFile = false;
        while (index < end)
        {
            var line = lines[index];
            RejectUnsupportedDirective(line, index + 1);
            if (string.Equals(line, EndOfFileMarker, StringComparison.Ordinal))
            {
                isEndOfFile = true;
                index++;
                break;
            }
            if (line.StartsWith("@@", StringComparison.Ordinal) || IsSectionMarker(line))
                break;
            if (line.Length == 0)
            {
                oldLines.Add("");
                newLines.Add("");
                index++;
                continue;
            }
            switch (line[0])
            {
                case ' ':
                    oldLines.Add(line[1..]);
                    newLines.Add(line[1..]);
                    break;
                case '-':
                    oldLines.Add(line[1..]);
                    break;
                case '+':
                    newLines.Add(line[1..]);
                    break;
                default:
                    throw new HarnessException($"unexpected line {index + 1} in update chunk: {line}", "PATCH_INVALID");
            }
            index++;
        }
        if (oldLines.Count == 0 && newLines.Count == 0)
            throw new HarnessException($"empty diff chunk starting at line {startIndex + 1}", "PATCH_INVALID");
        return (new PatchUpdateChunk(changeContext, oldLines, newLines, isEndOfFile), index);
    }

    private static bool CanStartChunkWithoutHeader(string[] lines, int index, int end)
        => index < end && lines[index] is { Length: > 0 } next && (next[0] is ' ' or '+' or '-' or '@');

    private static bool IsFileHeaderMarker(string line)
        => line.StartsWith(AddFileMarker, StringComparison.Ordinal)
            || line.StartsWith(DeleteFileMarker, StringComparison.Ordinal)
            || line.StartsWith(UpdateFileMarker, StringComparison.Ordinal);

    private static bool IsSectionMarker(string line)
        => IsFileHeaderMarker(line)
            || line.StartsWith(MoveToMarker, StringComparison.Ordinal)
            || string.Equals(line, EndOfFileMarker, StringComparison.Ordinal)
            || string.Equals(line, BeginPatchMarker, StringComparison.Ordinal)
            || string.Equals(line, EndPatchMarker, StringComparison.Ordinal);

    private static void RejectUnsupportedDirective(string line, int lineNumber)
    {
        if (line.StartsWith(EnvironmentIdMarker, StringComparison.Ordinal))
        {
            var suffix = lineNumber > 0 ? $" at line {lineNumber}" : "";
            throw new HarnessException($"unsupported patch directive '{EnvironmentIdMarker}'{suffix}", "PATCH_INVALID");
        }
    }

    private static string RequirePath(string raw, int lineNumber, string kind)
    {
        var path = raw.Trim();
        if (path.Length == 0 || path.Contains('\0'))
            throw new HarnessException($"missing or invalid {kind} file path at line {lineNumber}", "PATCH_INVALID");
        return path;
    }
}
