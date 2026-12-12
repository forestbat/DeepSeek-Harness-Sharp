using System.Text;
using System.Text.RegularExpressions;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;

namespace Dsh.Software.Catalog;

public enum ExpandContext
{
    Shell,
    Regex,
    Url,
    Raw,
}

public sealed class TemplateVariantException(string message) : InvalidOperationException(message);

public sealed record TemplateVariables(
    SoftwareFacts Facts,
    string BinDir,
    string Id,
    string Bin,
    IReadOnlyDictionary<string, CatalogValue>? Params = null)
{
    public static TemplateVariables Identity(SoftwareFacts facts, string binDir, string id, string bin,
        IReadOnlyDictionary<string, CatalogValue>? parameters = null)
        => new(facts, binDir, id, bin, parameters);
}

/** Parses and evaluates `when` predicates and renders `{placeholder}` templates. */
public static class CatalogTemplate
{
    public static readonly IReadOnlySet<string> Builtins = new HashSet<string>(StringComparer.Ordinal)
    {
        "arch",
        "home",
        "user",
        "bin_dir",
        "id",
        "bin",
    };

    public static void ValidatePredicate(string predicate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(predicate);
        var core = predicate.StartsWith('!') ? predicate[1..] : predicate;
        if (core.Length == 0)
            throw new FormatException($"Empty predicate '{predicate}'.");

        if (core is "gpu" or "container" or "wsl" or "root" or "admin")
            return;

        var colon = core.IndexOf(':');
        if (colon <= 0 || colon == core.Length - 1)
            throw new FormatException($"Unknown predicate '{predicate}'.");

        var prefix = core[..colon];
        if (prefix is not ("distro" or "family" or "arch" or "shell" or "os" or "has"))
            throw new FormatException($"Unknown predicate '{predicate}'.");
    }

    public static bool EvaluatePredicates(IReadOnlyList<string> predicates, SoftwareFacts facts)
        => predicates.All(predicate => EvaluatePredicate(predicate, facts));

    public static bool EvaluatePredicate(string predicate, SoftwareFacts facts)
    {
        var negated = predicate.StartsWith('!');
        var core = negated ? predicate[1..] : predicate;
        var matched = core switch
        {
            "gpu" => facts.Gpu,
            "container" => facts.Container,
            "wsl" => facts.Wsl,
            "root" => facts.IsRoot,
            "admin" => facts.Privilege is PrivilegeKind.Admin or PrivilegeKind.Root,
            _ => EvaluateTaggedPredicate(core, facts),
        };
        return negated ? !matched : matched;
    }

    private static bool EvaluateTaggedPredicate(string core, SoftwareFacts facts)
    {
        var colon = core.IndexOf(':');
        if (colon <= 0 || colon == core.Length - 1)
            return false;
        var prefix = core[..colon];
        var value = core[(colon + 1)..];
        return prefix switch
        {
            "distro" => string.Equals(facts.DistroId, value, StringComparison.OrdinalIgnoreCase),
            "family" => facts.Families.Any(family => string.Equals(family, value, StringComparison.OrdinalIgnoreCase)),
            "arch" => string.Equals(facts.Arch, value, StringComparison.OrdinalIgnoreCase),
            "shell" => facts.Shells.Any(shell => string.Equals(shell, value, StringComparison.OrdinalIgnoreCase)),
            "os" => string.Equals(facts.Os, value, StringComparison.OrdinalIgnoreCase),
            "has" => facts.HasCommand(value),
            _ => false,
        };
    }

    public static IReadOnlyList<string> ReferencedPlaceholders(string template)
    {
        List<string> names = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        ScanTokens(template, null, token =>
        {
            if (IsIdentifier(token) && seen.Add(token))
                names.Add(token);
            return null;
        });
        return names;
    }

    public static string Expand(string template, TemplateVariables vars, ExpandContext context)
    {
        StringBuilder sb = new(template.Length);
        ScanTokens(template, sb, token => IsIdentifier(token) ? ResolvePlaceholder(token, vars, context) : null);
        return sb.ToString();
    }

    public static QuerySpec ExpandQuery(QuerySpec query, TemplateVariables vars) => new(
        Cmd: query.Cmd is null ? null : Expand(query.Cmd, vars, ExpandContext.Shell),
        Http: query.Http is null ? null : Expand(query.Http, vars, ExpandContext.Url),
        Json: query.Json,
        Regex: query.Regex is null ? null : Expand(query.Regex, vars, ExpandContext.Regex));

    private static string ExpandBuiltinsOnly(string raw, TemplateVariables vars)
    {
        StringBuilder sb = new(raw.Length);
        ScanTokens(raw, sb, token => Builtins.Contains(token) ? ResolveBuiltin(token, vars) : null);
        return sb.ToString();
    }

    private static void ScanTokens(string template, StringBuilder? output, Func<string, string?> onToken)
    {
        var i = 0;
        while (i < template.Length)
        {
            var ch = template[i];
            if (ch == '$' && i + 1 < template.Length && template[i + 1] == '{')
            {
                var end = template.IndexOf('}', i + 2);
                if (end >= 0)
                {
                    output?.Append(template, i, end - i + 1);
                    i = end + 1;
                    continue;
                }
            }
            if (ch == '{' && i + 1 < template.Length && template[i + 1] == '{')
            {
                output?.Append('{');
                i += 2;
                continue;
            }
            if (ch == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                output?.Append('}');
                i += 2;
                continue;
            }
            if (ch == '{')
            {
                var end = template.IndexOf('}', i + 1);
                if (end > i + 1)
                {
                    var token = template[(i + 1)..end];
                    var replacement = onToken(token);
                    if (replacement is not null)
                    {
                        output?.Append(replacement);
                        i = end + 1;
                        continue;
                    }
                    if (output is null && IsIdentifier(token))
                    {
                        i = end + 1;
                        continue;
                    }
                }
            }
            output?.Append(ch);
            i++;
        }
    }

    private static string ResolvePlaceholder(string name, TemplateVariables vars, ExpandContext context)
    {
        if (vars.Params is null || !vars.Params.TryGetValue(name, out var raw))
        {
            if (Builtins.Contains(name))
                return FormatWords([ResolveBuiltin(name, vars)], vars.Facts.Os, context);
            throw new KeyNotFoundException($"Missing template placeholder '{{{name}}}'.");
        }

        var selected = SelectPlatformVariant(raw, name, vars.Facts);
        var words = ExpandParamValue(selected, vars);
        return FormatWords(words, vars.Facts.Os, context);
    }

    private static string ResolveBuiltin(string name, TemplateVariables vars) => name switch
    {
        "arch" => vars.Facts.Arch,
        "home" => vars.Facts.HomeDir,
        "user" => vars.Facts.User,
        "bin_dir" => vars.BinDir,
        "id" => vars.Id,
        "bin" => vars.Bin,
        _ => throw new KeyNotFoundException($"Unknown builtin '{{{name}}}'.")
    };

    private static CatalogValue SelectPlatformVariant(CatalogValue value, string paramName, SoftwareFacts facts)
    {
        if (value is not CatalogMapValue table)
            return value;
        var key = facts.VariantKey;
        if (table.Entries.TryGetValue(key, out var variant))
            return variant;
        throw new TemplateVariantException($"Parameter '{paramName}' has no entry for platform '{key}'.");
    }

    private static List<string> ExpandParamValue(CatalogValue value, TemplateVariables vars) => value switch
    {
        CatalogArrayValue arr => [.. arr.Items.Select(item => ExpandScalar(item.AsScalarString(), vars))],
        _ => [ExpandScalar(value.AsScalarString(), vars)],
    };

    private static string ExpandScalar(string raw, TemplateVariables vars)
        => SoftwareShell.ExpandHome(ExpandBuiltinsOnly(raw, vars), vars.Facts.HomeDir);

    private static string FormatWords(IReadOnlyList<string> words, string os, ExpandContext context)
    {
        return context switch
        {
            ExpandContext.Shell => string.Join(' ', words.Select(w => SoftwareShell.Quote(w, os))),
            ExpandContext.Regex => string.Join('|', words.Select(Regex.Escape)),
            ExpandContext.Url => words.Count == 1 && !words[0].Any(char.IsWhiteSpace)
                ? words[0]
                : throw new InvalidOperationException("URL template parameter must resolve to a single whitespace-free value."),
            ExpandContext.Raw => string.Join(' ', words),
            _ => string.Join(' ', words),
        };
    }

    public static bool IsIdentifier(string token)
    {
        if (token.Length == 0)
            return false;
        foreach (var ch in token)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                return false;
        }
        return true;
    }
}
