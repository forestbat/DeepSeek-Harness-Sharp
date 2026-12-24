using System.Text.RegularExpressions;
using Dsh.Plugins;

namespace Dsh.Boot;

/** Safe, non-secret metadata describing an installed or configured plugin for mention recall. */
public sealed record InstalledPluginMetadata(
    string Package,
    bool Installed,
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
    PluginExecution? Execution = null,
    bool Installed = true);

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
        var scoped = candidate.StartsWith('@') ? null : $"@{candidate}";
        if (_exact.TryGetValue(candidate, out var exact))
            return exact;
        if (scoped is not null && _exact.TryGetValue(scoped, out var exactScoped))
            return exactScoped;
        if (_ignoreCase.TryGetValue(candidate, out var matched))
            return matched;
        return scoped is not null && _ignoreCase.TryGetValue(scoped, out var matchedScoped) ? matchedScoped : null;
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

    public static IReadOnlyList<(int Index, int End, string Package)> CollectCanonicalSpans(string text)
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

    public static bool IsInsideCanonicalSpan(IReadOnlyList<(int Index, int End, string Package)> spans, int index)
    {
        for (var i = 0; i < spans.Count; i++)
        {
            if (index >= spans[i].Index && index < spans[i].End)
                return true;
        }
        return false;
    }

    public static IReadOnlyList<string> ParseReferences(string? text, PluginMentionLookup? lookup)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('@'))
            return [];
        var canonical = CollectCanonicalSpans(text);
        var entries = new List<(int Index, string Package)>(canonical.Count);
        foreach (var item in canonical)
            entries.Add((item.Index, lookup?.Resolve(item.Package) ?? item.Package));
        if (lookup is not null)
        {
            foreach (Match match in BarePattern().Matches(text))
            {
                if (!IsInsideCanonicalSpan(canonical, match.Index) && ResolveKnownPackage(match.Groups["token"].Value, lookup) is { } matched)
                    entries.Add((match.Index, matched));
            }
            entries.Sort((left, right) => left.Index.CompareTo(right.Index));
        }
        var seen = new HashSet<string>(lookup is null ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var ordered = new List<string>(Math.Min(entries.Count, MaxReferencedPlugins));
        foreach (var (_, package) in entries)
        {
            if (ordered.Count >= MaxReferencedPlugins)
                break;
            if (seen.Add(package))
                ordered.Add(package);
        }
        return ordered;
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
}
