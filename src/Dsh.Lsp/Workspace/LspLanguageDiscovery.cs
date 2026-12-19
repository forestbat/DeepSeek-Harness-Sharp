using Dsh.Lsp.Catalog;

namespace Dsh.Lsp.Workspace;

/**
 * 工作区里实际用到的语言: 判据是文件存在, 不按占比排名。
 *
 * 构建入口(.csproj/package.json/go.mod/...)所在目录各算一个项目, 项目内的语言排在前面;
 * 其余目录里出现的语言跟在后面。预热按这个顺序起会话, monorepo 由"每个构建入口各算一个项目"覆盖。
 */
internal static class LspLanguageDiscovery
{
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", ".git", ".vs", ".idea", "artifacts", "artifacts020",
        "packages", "dist", "target", "build", "out", "vendor", "third_party", ".dsh-memory", ".scratch",
    };

    private static readonly HashSet<string> BuildEntries = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "go.mod", "Cargo.toml", "pom.xml", "build.gradle", "build.gradle.kts",
        "pyproject.toml", "requirements.txt", "Gemfile", "composer.json", "CMakeLists.txt",
        "Package.swift", "pubspec.yaml",
    };

    /** 扫描预算: 只限制预热扫描的耗时, 不参与"哪门语言重要"的判断。 */
    private const int MaxVisitedEntries = 50_000;

    /** 顶层有构建入口才算项目根: 扫描 bin 目录或仓库根只是白费 CPU。 */
    public static bool HasProjectMarkers(string root)
    {
        if (!Directory.Exists(root))
            return false;
        try
        {
            return Directory.EnumerateFiles(root).Any(path => IsBuildEntry(Path.GetFileName(path)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /** 该语言的第一个源文件: 用语言作锚点时靠它让服务器看见工作区。 */
    public static string? FirstSourceFile(string root, string languageId)
    {
        if (!Directory.Exists(root))
            return null;
        var pending = new Stack<string>([root]);
        var visited = 0;
        while (pending.Count > 0 && visited < MaxVisitedEntries)
        {
            var directory = pending.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var path in children)
            {
                if (++visited >= MaxVisitedEntries)
                    break;
                if (Directory.Exists(path))
                {
                    if (!ExcludedDirectories.Contains(Path.GetFileName(path)))
                        pending.Push(path);
                    continue;
                }

                if (LanguageCatalog.FindByPath(path) is { } profile
                    && profile.Id.Equals(languageId, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
        }

        return null;
    }

    /** 目录下所有能按语言目录认出的源文件: diagnostics 的目录/工程批量模式用它。 */
    public static IReadOnlyList<string> SourceFiles(string root)
    {
        if (!Directory.Exists(root))
            return [];
        var files = new List<string>();
        var pending = new Stack<string>([root]);
        var visited = 0;
        while (pending.Count > 0 && visited < MaxVisitedEntries)
        {
            var directory = pending.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var path in children)
            {
                if (++visited >= MaxVisitedEntries)
                    break;
                if (Directory.Exists(path))
                {
                    if (!ExcludedDirectories.Contains(Path.GetFileName(path)))
                        pending.Push(path);
                    continue;
                }

                if (LanguageCatalog.FindByPath(path) is not null)
                    files.Add(path);
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    public static IReadOnlyList<string> Candidates(string root)
    {
        if (!Directory.Exists(root))
            return [];
        var entries = new List<string>();
        var found = new List<(string Directory, string Language)>();
        var pending = new Stack<string>([root]);
        var visited = 0;
        while (pending.Count > 0 && visited < MaxVisitedEntries)
        {
            var directory = pending.Pop();
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateFileSystemEntries(directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var path in children)
            {
                if (++visited >= MaxVisitedEntries)
                    break;
                if (Directory.Exists(path))
                {
                    if (!ExcludedDirectories.Contains(Path.GetFileName(path)))
                        pending.Push(path);
                    continue;
                }

                if (IsBuildEntry(Path.GetFileName(path)))
                    entries.Add(directory);
                if (LanguageCatalog.FindByPath(path) is { } profile)
                    found.Add((directory, profile.Id));
            }
        }

        return Order(found, entries);
    }

    /** 位于构建入口目录之下的语言先走; 其余保持发现顺序。 */
    private static IReadOnlyList<string> Order(
        List<(string Directory, string Language)> found,
        List<string> entries)
    {
        var anchored = new List<string>();
        var others = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (directory, language) in found)
        {
            var target = entries.Any(entry => directory.StartsWith(entry, StringComparison.OrdinalIgnoreCase))
                ? anchored
                : others;
            if (seen.Add(language))
                target.Add(language);
        }

        return [.. anchored, .. others];
    }

    private static bool IsBuildEntry(string name)
        => BuildEntries.Contains(name)
            || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
}
