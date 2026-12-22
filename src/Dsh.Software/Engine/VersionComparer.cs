namespace Dsh.Software.Engine;

/** Compares lenient numeric semver strings for installed vs upstream latest versions. */
public static class VersionComparer
{
    public static int? CompareLenient(string? leftRaw, string? rightRaw)
    {
        if (!TryParseNumericParts(leftRaw, out var left) || !TryParseNumericParts(rightRaw, out var right))
            return null;

        var count = Math.Max(left.Count, right.Count);
        for (var i = 0; i < count; i++)
        {
            var a = i < left.Count ? left[i] : 0L;
            var b = i < right.Count ? right[i] : 0L;
            var cmp = a.CompareTo(b);
            if (cmp != 0)
                return cmp;
        }
        return 0;
    }

    public static bool IsNewer(string? installed, string? candidate)
        => CompareLenient(installed, candidate) is < 0;

    private static bool TryParseNumericParts(string? raw, out List<long> parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];
        foreach (var piece in trimmed.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
        {
            var digitsLen = 0;
            while (digitsLen < piece.Length && char.IsAsciiDigit(piece[digitsLen]))
                digitsLen++;
            if (digitsLen == 0)
                break;
            if (!long.TryParse(piece[..digitsLen], out var value))
                return false;
            parts.Add(value);
        }
        return parts.Count > 0;
    }
}
