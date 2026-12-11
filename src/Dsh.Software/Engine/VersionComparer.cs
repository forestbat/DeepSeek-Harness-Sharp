namespace Dsh.Software.Engine;

public enum PackageVersionScheme
{
    Generic,
    Dpkg,
    Rpm,
    Pacman,
}

/** Compares lenient semver and package manager version strings (`dpkg`, `rpm`, `pacman`). */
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

    public static bool IsNewerPackage(string? installed, string? candidate, PackageVersionScheme scheme)
    {
        if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(candidate))
            return false;
        return scheme switch
        {
            PackageVersionScheme.Dpkg => CompareEpochVersionRev(installed, candidate, CompareDpkgSegment) < 0,
            PackageVersionScheme.Rpm => CompareEpochVersionRev(installed, candidate, CompareRpmSegment) < 0,
            PackageVersionScheme.Pacman => ComparePacman(installed, candidate) < 0,
            _ => IsNewer(installed, candidate),
        };
    }

    public static PackageVersionScheme SchemeForMethod(string? via) => via switch
    {
        "apt" => PackageVersionScheme.Dpkg,
        "dnf" or "zypper" => PackageVersionScheme.Rpm,
        "pacman" => PackageVersionScheme.Pacman,
        _ => PackageVersionScheme.Generic,
    };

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

    private static int CompareEpochVersionRev(string left, string right, Func<string, string, int> segmentCmp)
    {
        var (e1, v1, r1) = SplitEpochVersionRev(left);
        var (e2, v2, r2) = SplitEpochVersionRev(right);
        var cmp = e1.CompareTo(e2);
        if (cmp != 0)
            return cmp;
        cmp = segmentCmp(v1, v2);
        return cmp != 0 ? cmp : segmentCmp(r1 ?? "", r2 ?? "");
    }

    private static int ComparePacman(string left, string right)
    {
        var (e1, v1, r1) = SplitEpochVersionRev(left);
        var (e2, v2, r2) = SplitEpochVersionRev(right);
        var cmp = e1.CompareTo(e2);
        if (cmp != 0)
            return cmp;
        cmp = ComparePacmanSegment(v1, v2);
        if (cmp != 0)
            return cmp;
        return r1 is not null && r2 is not null ? ComparePacmanSegment(r1, r2) : 0;
    }

    private static (long Epoch, string Version, string? Revision) SplitEpochVersionRev(string raw)
    {
        long epoch = 0;
        var rest = raw.Trim();
        var colon = rest.IndexOf(':');
        if (colon > 0 && long.TryParse(rest[..colon], out var parsedEpoch))
        {
            epoch = parsedEpoch;
            rest = rest[(colon + 1)..];
        }
        var dash = rest.LastIndexOf('-');
        return dash >= 0 ? (epoch, rest[..dash], rest[(dash + 1)..]) : (epoch, rest, null);
    }

    private static int CompareDpkgSegment(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            while ((i < a.Length && !char.IsAsciiDigit(a[i])) || (j < b.Length && !char.IsAsciiDigit(b[j])))
            {
                var ac = i < a.Length ? DpkgOrder(a[i]) : 0;
                var bc = j < b.Length ? DpkgOrder(b[j]) : 0;
                if (ac != bc)
                    return ac.CompareTo(bc);
                i++;
                j++;
            }
            while (i < a.Length && a[i] == '0') i++;
            while (j < b.Length && b[j] == '0') j++;
            var firstDiff = 0;
            while (i < a.Length && char.IsAsciiDigit(a[i]) && j < b.Length && char.IsAsciiDigit(b[j]))
            {
                if (firstDiff == 0)
                    firstDiff = a[i].CompareTo(b[j]);
                i++;
                j++;
            }
            if (i < a.Length && char.IsAsciiDigit(a[i])) return 1;
            if (j < b.Length && char.IsAsciiDigit(b[j])) return -1;
            if (firstDiff != 0) return firstDiff;
        }
        return 0;
    }

    private static int DpkgOrder(char ch) => ch switch
    {
        '~' => -1,
        _ when char.IsAsciiLetter(ch) => ch,
        _ => ch + 256,
    };

    private static int CompareRpmSegment(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length || j < b.Length)
        {
            while (i < a.Length && !char.IsAsciiLetterOrDigit(a[i]) && a[i] is not ('~' or '^')) i++;
            while (j < b.Length && !char.IsAsciiLetterOrDigit(b[j]) && b[j] is not ('~' or '^')) j++;
            if ((i < a.Length && a[i] == '~') || (j < b.Length && b[j] == '~'))
            {
                if (i >= a.Length || a[i] != '~') return 1;
                if (j >= b.Length || b[j] != '~') return -1;
                i++; j++;
                continue;
            }
            if ((i < a.Length && a[i] == '^') || (j < b.Length && b[j] == '^'))
            {
                if (i >= a.Length) return -1;
                if (j >= b.Length) return 1;
                if (a[i] != '^') return 1;
                if (b[j] != '^') return -1;
                i++; j++;
                continue;
            }
            if (i >= a.Length || j >= b.Length) break;

            var (cmp, nextI, nextJ) = CompareAlphanumericRun(a, b, i, j);
            i = nextI;
            j = nextJ;
            if (cmp != 0) return cmp;
        }
        if (i >= a.Length && j >= b.Length) return 0;
        return i < a.Length ? 1 : -1;
    }

    private static int ComparePacmanSegment(string a, string b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiLetterOrDigit(a[i]) != char.IsAsciiLetterOrDigit(b[j]))
                return char.IsAsciiLetterOrDigit(a[i]) ? 1 : -1;
            if (!char.IsAsciiLetterOrDigit(a[i]))
            {
                int sa = i, sb = j;
                while (i < a.Length && !char.IsAsciiLetterOrDigit(a[i])) i++;
                while (j < b.Length && !char.IsAsciiLetterOrDigit(b[j])) j++;
                if (i - sa != j - sb) return (i - sa).CompareTo(j - sb);
                continue;
            }

            var (cmp, nextI, nextJ) = CompareAlphanumericRun(a, b, i, j);
            i = nextI;
            j = nextJ;
            if (cmp != 0) return cmp;
        }
        if (i >= a.Length && j >= b.Length) return 0;
        if (i < a.Length) return char.IsAsciiDigit(a[i]) ? 1 : -1;
        return char.IsAsciiDigit(b[j]) ? -1 : 1;
    }

    private static (int Cmp, int NextI, int NextJ) CompareAlphanumericRun(string a, string b, int i, int j)
    {
        var isNum = char.IsAsciiDigit(a[i]);
        int startA = i, startB = j;
        if (isNum)
        {
            while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
            while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
            if (j == startB) return (1, i, j);
            var segA = a.AsSpan(startA, i - startA).TrimStart('0');
            var segB = b.AsSpan(startB, j - startB).TrimStart('0');
            if (segA.Length != segB.Length) return (segA.Length.CompareTo(segB.Length), i, j);
            return (segA.SequenceCompareTo(segB), i, j);
        }

        while (i < a.Length && char.IsAsciiLetter(a[i])) i++;
        while (j < b.Length && char.IsAsciiLetter(b[j])) j++;
        if (j == startB) return (-1, i, j);
        return (a.AsSpan(startA, i - startA).SequenceCompareTo(b.AsSpan(startB, j - startB)), i, j);
    }
}
