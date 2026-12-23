using System.Text.RegularExpressions;

namespace Dsh.Boot;

/** Safe, non-secret metadata describing an installed or configured plugin for mention recall. */
public sealed record InstalledPluginMetadata(
    string Package,
    string? Description,
    bool Enabled,
    string Status,
    string? Form,
    string? Entry,
    string? ArtifactPath,
    string? InstallDirectory,
    string? ManifestPath);

/** Minimal plugin state summary for mention completion without triggering manifest path filesystem probes. */
public sealed record InstalledPluginSummary(
    string Package,
    string? Description,
    bool Enabled);

/** Canonical formatting and parsing for `@[label](dsh-plugin:<package>)` and bare `@<package>` plugin references. */
public static partial class PluginMentionCodec
{
    public const int MaxReferencedPlugins = 8;
    public const string SchemePrefix = "dsh-plugin:";
    private static readonly char[] TrailingPunctuation = ['.', ',', ';', ':', '!', '?', ')', ']', '"', '\''];

    [GeneratedRegex("""@\[(?<label>[^\[\]\r\n]+)\]\(dsh-plugin:(?<package>[^\s()\r\n]+)\)""", RegexOptions.Compiled)]
    private static partial Regex CanonicalPattern();

    [GeneratedRegex("""@(?<token>[^\s@]+)""", RegexOptions.Compiled)]
    private static partial Regex BarePattern();

    /** Formats a safe bracket label without characters that would break markdown link syntax. */
    public static string FormatLabel(string package)
    {
        var cleaned = package.Replace("[", "", StringComparison.Ordinal)
            .Replace("]", "", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return cleaned.Length > 0 ? cleaned : package;
    }

    /** Formats the mention token without the leading `@` for insertion after an active `@` trigger. */
    public static string FormatToken(string package)
        => $"[{FormatLabel(package)}]({SchemePrefix}{package})";

    /** Formats a complete canonical plugin mention token including the leading `@`. */
    public static string FormatMention(string package)
        => $"@{FormatToken(package)}";

    /** Collects character spans `[Index, End)` covered by canonical plugin mentions in `text`. */
    public static IReadOnlyList<(int Index, int End)> CollectCanonicalSpans(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("@[", StringComparison.Ordinal))
            return [];
        List<(int Index, int End)>? spans = null;
        foreach (Match match in CanonicalPattern().Matches(text))
        {
            spans ??= [];
            spans.Add((match.Index, match.Index + match.Length));
        }
        return spans is null ? [] : spans;
    }

    /** Returns true when `atIndex` and `caret` fall inside any pre-collected canonical mention span. */
    public static bool IsInsideCanonicalSpan(IReadOnlyList<(int Index, int End)> spans, int atIndex, int caret)
    {
        for (var i = 0; i < spans.Count; i++)
        {
            var (index, end) = spans[i];
            if (atIndex >= index && atIndex < end && caret <= end)
                return true;
        }
        return false;
    }

    /** Parses unique referenced plugin package names in appearance order from a single text, capped at `maxCount`. */
    public static IReadOnlyList<string> ParseReferences(
        string? text,
        IReadOnlyCollection<string>? knownPackages = null,
        int maxCount = MaxReferencedPlugins)
        => string.IsNullOrWhiteSpace(text)
            ? []
            : ParseReferences([text], knownPackages, maxCount);

    /** Parses unique referenced plugin package names across `texts`, building the known-package lookup once. */
    public static IReadOnlyList<string> ParseReferences(
        IEnumerable<string> texts,
        IReadOnlyCollection<string>? knownPackages = null,
        int maxCount = MaxReferencedPlugins)
    {
        if (maxCount <= 0)
            return [];
        var lookup = knownPackages is { Count: > 0 }
            ? knownPackages.ToDictionary(package => package, StringComparer.OrdinalIgnoreCase)
            : null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(Math.Min(maxCount, MaxReferencedPlugins));
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text) || !text.Contains('@'))
                continue;
            CollectTextReferences(text, lookup, maxCount, seen, ordered);
            if (ordered.Count >= maxCount)
                break;
        }
        return ordered;
    }

    private static void CollectTextReferences(
        string text,
        Dictionary<string, string>? lookup,
        int maxCount,
        HashSet<string> seen,
        List<string> ordered)
    {
        var canonical = CollectCanonicalMatches(text);
        if (lookup is null)
        {
            AddDistinct(canonical.Select(item => item.Package), maxCount, seen, ordered);
            return;
        }
        var entries = new List<(int Index, string Package)>(canonical.Count);
        foreach (var item in canonical)
            entries.Add((item.Index, item.Package));
        CollectBareMatches(text, lookup, canonical, entries);
        entries.Sort((left, right) => left.Index.CompareTo(right.Index));
        AddDistinct(entries.Select(item => item.Package), maxCount, seen, ordered);
    }

    private static List<(int Index, int End, string Package)> CollectCanonicalMatches(string text)
    {
        if (!text.Contains("@[", StringComparison.Ordinal))
            return [];
        var matches = new List<(int Index, int End, string Package)>();
        foreach (Match match in CanonicalPattern().Matches(text))
        {
            var package = match.Groups["package"].Value.Trim();
            if (package.Length > 0)
                matches.Add((match.Index, match.Index + match.Length, package));
        }
        return matches;
    }

    private static void CollectBareMatches(
        string text,
        Dictionary<string, string> lookup,
        IReadOnlyList<(int Index, int End, string Package)> canonical,
        List<(int Index, string Package)> target)
    {
        foreach (Match match in BarePattern().Matches(text))
        {
            if (OverlapsCanonical(match.Index, canonical))
                continue;
            if (ResolveKnownPackage(match.Groups["token"].Value, lookup) is { } matched)
                target.Add((match.Index, matched));
        }
    }

    private static bool OverlapsCanonical(int index, IReadOnlyList<(int Index, int End, string Package)> canonical)
    {
        for (var i = 0; i < canonical.Count; i++)
        {
            var (start, end, _) = canonical[i];
            if (index >= start && index < end)
                return true;
        }
        return false;
    }

    private static string? ResolveKnownPackage(string token, Dictionary<string, string> lookup)
    {
        var candidate = token;
        while (candidate.Length > 0)
        {
            if (lookup.TryGetValue(candidate, out var direct))
                return direct;
            if (!candidate.StartsWith('@') && lookup.TryGetValue($"@{candidate}", out var scoped))
                return scoped;
            if (Array.IndexOf(TrailingPunctuation, candidate[^1]) < 0)
                break;
            candidate = candidate[..^1];
        }
        return null;
    }

    private static void AddDistinct(IEnumerable<string> packages, int maxCount, HashSet<string> seen, List<string> ordered)
    {
        foreach (var package in packages)
        {
            if (ordered.Count >= maxCount)
                break;
            if (seen.Add(package))
                ordered.Add(package);
        }
    }
}
