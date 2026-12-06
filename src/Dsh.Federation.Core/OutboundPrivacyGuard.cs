using System.Text.RegularExpressions;
using Dsh.Boot;

namespace Dsh.Federation.Core;

/** Guards outbound federated/decentralized payloads against leaking local paths, credentials, or Fabric invite tickets. */
public static partial class OutboundPrivacyGuard
{
    private static readonly string[] ForbiddenLiterals =
    [
        "nsec1",
        "-----BEGIN ",
        "fabric-inv1.",
    ];

    [GeneratedRegex("""(^|[\s"'=,:(\[])(/home/[^/\s"']+|/Users/[^/\s"']+|/root/[^/\s"']+|[A-Za-z]:\\{1,2}Users\\{1,2}[^\\\s"']+|[A-Za-z]:/Users/[^/\s"']+)""", RegexOptions.IgnoreCase)]
    private static partial Regex HomePathRegex();

    [GeneratedRegex("""\b(sk-[A-Za-z0-9_-]{16,}|gh[pous]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9-]{16,}|AKIA[0-9A-Z]{16}|Bearer\s+[A-Za-z0-9._-]{16,})""", RegexOptions.IgnoreCase)]
    private static partial Regex SecretTokenRegex();

    public static void ValidateText(string? value, HarnessHome? home = null, bool allowFabricInvite = false)
    {
        if (string.IsNullOrEmpty(value))
            return;

        if (home is not null && !string.IsNullOrWhiteSpace(home.Root))
        {
            var normalizedRoot = home.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var slashRoot = normalizedRoot.Replace('\\', '/');
            var escapedBackslashRoot = normalizedRoot.Replace("\\", "\\\\");
            if (value.Contains(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || value.Contains(slashRoot, StringComparison.OrdinalIgnoreCase)
                || value.Contains(escapedBackslashRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Outbound public payload blocked: contains local HarnessHome path.");
            }
        }

        foreach (var literal in ForbiddenLiterals)
        {
            if (allowFabricInvite && string.Equals(literal, "fabric-inv1.", StringComparison.OrdinalIgnoreCase))
                continue;
            if (value.Contains(literal, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Outbound public payload blocked: contains restricted token '{literal}'.");
        }

        if (HomePathRegex().IsMatch(value))
            throw new InvalidOperationException("Outbound public payload blocked: contains local user home path.");
        if (SecretTokenRegex().IsMatch(value))
            throw new InvalidOperationException("Outbound public payload blocked: contains credential-like token.");
    }

    public static void ValidateFields(IEnumerable<string?> values, HarnessHome? home = null, bool allowFabricInvite = false)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var value in values)
            ValidateText(value, home, allowFabricInvite);
    }
}
