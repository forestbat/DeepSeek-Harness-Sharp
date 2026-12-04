namespace Dsh.Lsp.Toolchain;

/**
 * 已知安装位置。
 *
 * 共享位置是各生态装工具的默认落点(npm 全局、cargo bin、go bin、Windows 下 Programs 里的自装程序),
 * 它们经常不在 GUI 进程继承的 PATH 上, 所以只在 PATH 落空之后才查。目录枚举在进程内缓存一次。
 */
public static class ToolchainPlaces
{
    private static readonly Lazy<IReadOnlyList<string>> Shared = new(DiscoverShared);

    /** 各生态共享的安装目录, 已按存在性过滤。 */
    public static IReadOnlyList<string> CommandDirectories => Shared.Value;

    /** 展开环境变量与 * 通配, 只返回真实存在的目录。 */
    public static IEnumerable<string> Expand(string pattern)
    {
        var expanded = ExpandVariables(pattern);
        if (expanded.Length == 0)
            yield break;
        var root = Path.GetPathRoot(expanded) ?? string.Empty;
        var segments = expanded[root.Length..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in Walk(root, segments, 0))
            yield return directory;
    }

    private static IEnumerable<string> Walk(string current, string[] segments, int index)
    {
        if (index == segments.Length)
        {
            if (Directory.Exists(current))
                yield return current;
            yield break;
        }

        var segment = segments[index];
        if (!segment.Contains('*'))
        {
            var next = Path.Combine(current, segment);
            if (index == segments.Length - 1)
            {
                if (Directory.Exists(next))
                    yield return next;
                yield break;
            }

            foreach (var directory in Walk(next, segments, index + 1))
                yield return directory;
            yield break;
        }

        if (!Directory.Exists(current))
            yield break;
        foreach (var child in Directory.EnumerateDirectories(current, segment).OrderByDescending(path => path, VersionOrder.Instance))
        {
            foreach (var directory in Walk(child, segments, index + 1))
                yield return directory;
        }
    }

    /**
     * 通配命中多个目录时的顺序: 版本号按数字比较, 高的在前。
     *
     * 机器上同时装着 jdk-9 与 jdk-25 时, 按字符串排会把 9 排到前面; 用户装了新版本就是要用新的。
     */
    private sealed class VersionOrder : IComparer<string>
    {
        public static readonly VersionOrder Instance = new();

        public int Compare(string? left, string? right)
        {
            if (left is null || right is null)
                return string.CompareOrdinal(left, right);
            var leftName = Path.GetFileName(left);
            var rightName = Path.GetFileName(right);
            var leftParts = Segments(leftName);
            var rightParts = Segments(rightName);
            for (var index = 0; index < Math.Min(leftParts.Count, rightParts.Count); index++)
            {
                var (leftText, leftNumber) = leftParts[index];
                var (rightText, rightNumber) = rightParts[index];
                if (leftNumber is not null && rightNumber is not null)
                {
                    var compared = leftNumber.Value.CompareTo(rightNumber.Value);
                    if (compared != 0)
                        return compared;
                    continue;
                }

                var text = string.CompareOrdinal(leftText, rightText);
                if (text != 0)
                    return text;
            }

            return leftParts.Count.CompareTo(rightParts.Count);
        }

        /** 把名字切成数字段与文字段: "jdk-21.0.13" → [("jdk-", null), ("", 21), (".", null), ("", 0), ...]。 */
        private static List<(string Text, int? Number)> Segments(string name)
        {
            var segments = new List<(string Text, int? Number)>();
            var index = 0;
            while (index < name.Length)
            {
                var start = index;
                if (char.IsDigit(name[index]))
                {
                    while (index < name.Length && char.IsDigit(name[index]))
                        index++;
                    var text = name[start..index];
                    segments.Add((string.Empty, int.TryParse(text, out var number) ? number : null));
                    continue;
                }

                while (index < name.Length && !char.IsDigit(name[index]))
                    index++;
                segments.Add((name[start..index], null));
            }

            return segments;
        }
    }

    /** 环境变量形式(%VAR%、$VAR%)与 ~ 都展开, 不依赖平台写法的分支。 */
    private static string ExpandVariables(string pattern)
    {
        var expanded = Environment.ExpandEnvironmentVariables(pattern).Trim();
        if (!expanded.StartsWith('~'))
            return expanded;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home + expanded[1..];
    }

    private static IReadOnlyList<string> DiscoverShared()
    {
        string[] patterns = OperatingSystem.IsWindows()
            ?
            [
                "%APPDATA%\\npm",
                "%USERPROFILE%\\.cargo\\bin",
                "%USERPROFILE%\\go\\bin",
                "%USERPROFILE%\\sdk\\go*\\bin",
                "%USERPROFILE%\\.dotnet\\tools",
                "%USERPROFILE%\\.local\\bin",
                "%LOCALAPPDATA%\\Programs\\*",
                "%LOCALAPPDATA%\\Programs\\*\\bin",
            ]
            :
            [
                "~/.cargo/bin",
                "~/.local/bin",
                "~/go/bin",
                "/usr/local/bin",
                "/opt/homebrew/bin",
                "/opt/homebrew/opt/llvm/bin",
            ];
        return patterns
            .SelectMany(Expand)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
