using System.Text.RegularExpressions;
using Dsh.Plugins;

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

/** Minimal plugin state summary for mention completion and remote listing without filesystem manifest probes. */
public sealed record InstalledPluginSummary(
    string Package,
    string? Description,
    bool Enabled,
    PluginPermissions? Permissions = null,
    PluginExecution? Execution = null);

/** Case-aware package lookup that resolves exact casing first and safely ignores case collisions. */
public sealed class PluginMentionLookup
{
    private readonly HashSet<string> _exact = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _ignoreCase = new(StringComparer.OrdinalIgnoreCase);

    internal PluginMentionLookup(IEnumerable<string> knownPackages)
    {
        foreach (var package in knownPackages)
        {
            if (string.IsNullOrWhiteSpace(package))
                continue;
            _exact.Add(package);
            _ignoreCase.TryAdd(package, package);
        }
    }

    internal string? Resolve(string candidate)
    {
        if (_exact.TryGetValue(candidate, out var exact))
            return exact;
        if (!candidate.StartsWith('@') && _exact.TryGetValue($"@{candidate}", out var exactScoped))
            return exactScoped;
        if (_ignoreCase.TryGetValue(candidate, out var matched))
            return matched;
        if (!candidate.StartsWith('@') && _ignoreCase.TryGetValue($"@{candidate}", out var matchedScoped))
            return matchedScoped;
        return null;
    }
}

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

    public static PluginMentionLookup? CreateLookup(IReadOnlyCollection<string>? knownPackages)
        => knownPackages is { Count: > 0 } ? new PluginMentionLookup(knownPackages) : null;

    public static string FormatLabel(string package)
    {
        var cleaned = package.Replace("[", "", StringComparison.Ordinal).Replace("]", "", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return cleaned.Length > 0 ? cleaned : package;
    }

    public static string FormatToken(string package) => $"[{FormatLabel(package)}]({SchemePrefix}{package})";

    public static string FormatMention(string package) => $"@{FormatToken(package)}";

    public static IReadOnlyList<(int Index, int End)> CollectCanonicalSpans(string text)
        => CollectCanonicalMatches(text) is { Count: > 0 } matches ? [.. matches.Select(m => (m.Index, m.End))] : [];

    public static bool IsInsideCanonicalSpan(IReadOnlyList<(int Index, int End)> spans, int atIndex, int caret)
        => spans.Any(span => atIndex >= span.Index && atIndex < span.End && caret <= span.End);

    public static IReadOnlyList<string> ParseReferences(
        string? text,
        IReadOnlyCollection<string>? knownPackages = null,
        int maxCount = MaxReferencedPlugins)
        => string.IsNullOrWhiteSpace(text) ? [] : ParseReferences(text, CreateLookup(knownPackages), maxCount);

    public static IReadOnlyList<string> ParseReferences(
        string? text,
        PluginMentionLookup? lookup,
        int maxCount = MaxReferencedPlugins)
    {
        if (maxCount <= 0 || string.IsNullOrWhiteSpace(text) || !text.Contains('@'))
            return [];
        var seen = new HashSet<string>(lookup is null ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ordered = new List<string>(Math.Min(maxCount, MaxReferencedPlugins));
        CollectTextReferences(text, lookup, maxCount, seen, ordered);
        return ordered;
    }

    public static IReadOnlyList<string> ParseReferences(
        IEnumerable<string> texts,
        IReadOnlyCollection<string>? knownPackages = null,
        int maxCount = MaxReferencedPlugins)
    {
        if (maxCount <= 0)
            return [];
        var lookup = CreateLookup(knownPackages);
        var seen = new HashSet<string>(lookup is null ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ordered = new List<string>(Math.Min(maxCount, MaxReferencedPlugins));
        foreach (var text in texts)
        {
            if (!string.IsNullOrWhiteSpace(text) && text.Contains('@'))
                CollectTextReferences(text, lookup, maxCount, seen, ordered);
            if (ordered.Count >= maxCount)
                break;
        }
        return ordered;
    }

    private static void CollectTextReferences(
        string text,
        PluginMentionLookup? lookup,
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
            entries.Add((item.Index, lookup.Resolve(item.Package) ?? item.Package));
        CollectBareMatches(text, lookup, canonical, entries);
        entries.Sort((left, right) => left.Index.CompareTo(right.Index));
        AddDistinct(entries.Select(item => item.Package), maxCount, seen, ordered);
    }

    private static IReadOnlyList<(int Index, int End, string Package)> CollectCanonicalMatches(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("@[", StringComparison.Ordinal))
            return [];
        List<(int Index, int End, string Package)>? matches = null;
        foreach (Match match in CanonicalPattern().Matches(text))
        {
            var package = match.Groups["package"].Value.Trim();
            if (package.Length > 0)
            {
                matches ??= [];
                matches.Add((match.Index, match.Index + match.Length, package));
            }
        }
        return matches ?? (IReadOnlyList<(int Index, int End, string Package)>)[];
    }

    private static void CollectBareMatches(
        string text,
        PluginMentionLookup lookup,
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

    private static string? ResolveKnownPackage(string token, PluginMentionLookup lookup)
    {
        var candidate = token;
        while (candidate.Length > 0)
        {
            if (lookup.Resolve(candidate) is { } matched)
                return matched;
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
