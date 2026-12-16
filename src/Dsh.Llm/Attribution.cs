using System.Reflection;
using System.Text.RegularExpressions;

namespace Dsh.Llm;

public sealed partial record AppIdentity(string Product, string Version, string Url, string? Suffix = null)
{
    [GeneratedRegex("""^[!#$%&'*+.^_`|~0-9A-Za-z-]+(?:/[!#$%&'*+.^_`|~0-9A-Za-z-]+)?$""")]
    private static partial Regex ProductTokenPattern();

    public static readonly AppIdentity Default = new(
        "deepseek-harness",
        ResolveVersion(),
        "https://github.com/deepseek-ai/deepseek-harness");

    public string UserAgent
        => ValidateSuffix(Suffix) is { } suffix
            ? $"{Product}/{Version} (+{Url}) {suffix}"
            : $"{Product}/{Version} (+{Url})";

    public AppIdentity WithSuffix(string? suffix) => this with { Suffix = ValidateSuffix(suffix) };

    public static string? ValidateSuffix(string? suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix))
            return null;
        var trimmed = suffix.Trim();
        return ProductTokenPattern().IsMatch(trimmed) ? trimmed : null;
    }

    private static string ResolveVersion()
    {
        var raw = typeof(AppIdentity).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "0.0.0";
        var plus = raw.IndexOf('+');
        return plus >= 0 ? raw[..plus] : raw;
    }
}

public static class ApiKey
{
    public static bool Normalize(string raw, out string value, out string? rejection)
    {
        value = raw.Trim();
        if (value.Length == 0)
        {
            rejection = "empty";
            return false;
        }
        foreach (var ch in value)
        {
            if (ch is < '\x21' or > '\x7E')
            {
                rejection = "illegalCharacters";
                return false;
            }
        }
        rejection = null;
        return true;
    }
}
