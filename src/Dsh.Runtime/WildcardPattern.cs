namespace Dsh.Runtime;

/** Matches simple glob patterns (* and ?) against strings without regex allocation. */
public static class WildcardPattern
{
    public static bool Matches(string pattern, string input, bool ignoreCase = true)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(input);

        var p = 0;
        var s = 0;
        var starIndex = -1;
        var matchIndex = 0;

        while (s < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || CharsEqual(pattern[p], input[s], ignoreCase)))
            {
                p++;
                s++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starIndex = p;
                matchIndex = s;
                p++;
            }
            else if (starIndex != -1)
            {
                p = starIndex + 1;
                matchIndex++;
                s = matchIndex;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }

    private static bool CharsEqual(char left, char right, bool ignoreCase)
        => ignoreCase
            ? char.ToUpperInvariant(left) == char.ToUpperInvariant(right)
            : left == right;
}
