namespace Dsh.Lsp.Toolchain;

/**
 * 按固定优先级找可执行文件, 并校验它确实是想要的工具。
 *
 * 顺序是: 显式配置 > 项目本地 > 环境变量 > PATH > 已知安装位置。
 * 显式配置是权威: 给了但无效就返回 null, 不会悄悄换成同名的另一个安装。
 * 每一层命中的候选都要过校验(例如 java 旁边必须有 javac), 校验不过就继续往下找。
 */
public static class ToolchainLocator
{
    public static ToolchainInstall? Locate(ToolchainQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.ExplicitPath))
        {
            return ToolchainFiles.Resolve(query.ExplicitPath) is { } explicitHit
                   && Valid(explicitHit, query)
                ? new ToolchainInstall(explicitHit, ToolchainSource.Explicit)
                : null;
        }

        foreach (var (source, candidate) in Candidates(query))
        {
            if (ToolchainFiles.Resolve(candidate) is { } hit && Valid(hit, query))
                return new ToolchainInstall(hit, source);
        }

        return null;
    }

    /** 依次给出每一层的候选; 顺序就是优先级, 调用方命中第一个合格的就停。 */
    private static IEnumerable<(ToolchainSource Source, string Candidate)> Candidates(ToolchainQuery query)
    {
        foreach (var candidate in ProjectCandidates(query))
            yield return (ToolchainSource.Project, candidate);

        foreach (var home in HomeDirectories(query))
        {
            foreach (var name in query.Names)
            {
                foreach (var candidate in InHome(home, name))
                    yield return (ToolchainSource.Environment, candidate);
            }
        }

        foreach (var name in query.Names)
            yield return (ToolchainSource.Path, name);

        foreach (var directory in PlaceDirectories(query))
        {
            foreach (var name in query.Names)
                yield return (ToolchainSource.WellKnown, Path.Combine(directory, name));
        }
    }

    /** 从被分析文件所在目录向上找项目自带的工具, 例如 .venv/Scripts/python.exe。 */
    private static IEnumerable<string> ProjectCandidates(ToolchainQuery query)
    {
        if (query.ProjectCandidates.Count == 0 || string.IsNullOrWhiteSpace(query.ProjectDirectory))
            yield break;
        foreach (var directory in Ancestors(query.ProjectDirectory))
        {
            foreach (var relative in query.ProjectCandidates)
                yield return Path.Combine(directory, relative);
        }
    }

    private static IEnumerable<string> Ancestors(string directory)
    {
        var current = directory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            yield return current;
            current = Path.GetDirectoryName(current.TrimEnd(Path.DirectorySeparatorChar)) ?? string.Empty;
        }
    }

    /** 环境变量给的是安装目录, 可执行文件可能在它本身、bin 或 Scripts 下。 */
    private static IEnumerable<string> InHome(string home, string name)
    {
        yield return Path.Combine(home, name);
        yield return Path.Combine(home, "bin", name);
        yield return Path.Combine(home, "Scripts", name);
    }

    private static IEnumerable<string> HomeDirectories(ToolchainQuery query)
    {
        foreach (var variable in query.EnvironmentHomes)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value) && Directory.Exists(value))
                yield return value;
        }
    }

    private static IEnumerable<string> PlaceDirectories(ToolchainQuery query)
    {
        foreach (var pattern in query.WellKnown)
        {
            foreach (var directory in ToolchainPlaces.Expand(pattern))
                yield return directory;
        }

        if (!query.SharedDirectories)
            yield break;
        foreach (var directory in ToolchainPlaces.CommandDirectories)
            yield return directory;
    }

    /** 命中的文件旁边必须有的同目录命令; 缺了说明这不是想要的那个工具。 */
    private static bool Valid(string executable, ToolchainQuery query)
    {
        if (query.RequiredSiblings.Count == 0)
            return true;
        var directory = Path.GetDirectoryName(executable);
        if (string.IsNullOrEmpty(directory))
            return false;
        return query.RequiredSiblings.All(sibling => ToolchainFiles.In(directory, sibling) is not null);
    }
}
