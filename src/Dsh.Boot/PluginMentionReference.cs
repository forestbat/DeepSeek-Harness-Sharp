using System.Text.RegularExpressions;

namespace Dsh.Boot;

/** Safe, non-secret metadata describing an installed or configured plugin for mention and recall surfaces. */
public sealed record InstalledPluginMetadata(
    string Package,
    string? Name,
    bool Installed,
    bool Enabled,
    string Status,
    string? Form,
    string? Entry,
    string? ArtifactPath,
    string? InstallDirectory,
    string? ManifestPath,
    string? IgnoredClientEntry = null,
    IReadOnlyList<string>? DirectCapabilities = null);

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
    public static string FormatLabel(string package, string? name = null)
    {
        var raw = string.IsNullOrWhiteSpace(name) ? package : name.Trim();
        var cleaned = raw.Replace("[", "", StringComparison.Ordinal)
            .Replace("]", "", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        return cleaned.Length > 0 ? cleaned : package;
    }

    /** Formats the mention token without the leading `@` for insertion after an active `@` trigger. */
    public static string FormatToken(string package, string? name = null)
        => $"[{FormatLabel(package, name)}]({SchemePrefix}{package})";

    /** Formats a complete canonical plugin mention token including the leading `@`. */
    public static string FormatMention(string package, string? name = null)
        => $"@{FormatToken(package, name)}";

    /** Returns true when `atIndex` and `caret` fall inside an already-complete canonical plugin mention. */
    public static bool IsInsideCanonicalMention(string text, int atIndex, int caret)
    {
        foreach (Match match in CanonicalPattern().Matches(text))
        {
            var end = match.Index + match.Length;
            if (atIndex >= match.Index && atIndex < end && caret <= end)
                return true;
        }
        return false;
    }

    /** Parses unique referenced plugin package names in appearance order, capped at `maxCount`. */
    public static IReadOnlyList<string> ParseReferences(
        string? text,
        IReadOnlyCollection<string>? knownPackages = null,
        int maxCount = MaxReferencedPlugins)
    {
        if (string.IsNullOrWhiteSpace(text) || maxCount <= 0)
            return [];
        var canonical = CollectCanonicalMatches(text);
        if (knownPackages is null or { Count: 0 })
            return DistinctCap(canonical.Select(item => item.Package), maxCount);
        var entries = new List<(int Index, string Package)>(canonical.Select(item => (item.Index, item.Package)));
        CollectBareMatches(text, knownPackages, canonical, entries);
        entries.Sort((left, right) => left.Index.CompareTo(right.Index));
        return DistinctCap(entries.Select(item => item.Package), maxCount);
    }

    private static List<(int Index, int End, string Package)> CollectCanonicalMatches(string text)
    {
        var matches = new List<(int Index, int End, string Package)>();
        foreach (Match match in CanonicalPattern().Matches(text))
        {
            var package = match.Groups["package"].Value.Trim();
            if (package.Length > 0)
                matches.Add((match.Index, match.Index + match.Length, package));
        }
        return matches;
    }

    private static List<(int Index, string Package)> CollectBareMatches(
        string text,
        IReadOnlyCollection<string> knownPackages,
        IReadOnlyList<(int Index, int End, string Package)> canonical,
        List<(int Index, string Package)> target)
    {
        var lookup = knownPackages.ToDictionary(package => package, StringComparer.OrdinalIgnoreCase);
        foreach (Match match in BarePattern().Matches(text))
        {
            if (OverlapsCanonical(match.Index, canonical))
                continue;
            if (ResolveKnownPackage(match.Groups["token"].Value, lookup) is { } matched)
                target.Add((match.Index, matched));
        }
        return target;
    }

    private static bool OverlapsCanonical(int index, IReadOnlyList<(int Index, int End, string Package)> canonical)
        => canonical.Any(span => index >= span.Index && index < span.End);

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

    private static IReadOnlyList<string> DistinctCap(IEnumerable<string> packages, int maxCount)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(Math.Min(maxCount, MaxReferencedPlugins));
        foreach (var package in packages)
        {
            if (!seen.Add(package))
                continue;
            result.Add(package);
            if (result.Count >= maxCount)
                break;
        }
        return result;
    }
}
