namespace Dsh.Lsp.Toolchain;

/** 可执行文件的定位原语: 后缀补齐、PATH 查找、同目录命令。 */
public static class ToolchainFiles
{
    /**
     * 按平台习惯补齐可执行后缀: 已经有后缀的原样返回。
     *
     * Windows 上先试 PATHEXT 里的后缀再试原名: npm 的 .cmd 包装旁边还有一份同名的 sh 脚本,
     * 先命中 sh 脚本会启动不起来。
     */
    public static IEnumerable<string> WithSuffixes(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            yield break;
        if (Path.HasExtension(trimmed) && !trimmed.EndsWith('.'))
        {
            yield return trimmed;
            yield break;
        }

        if (OperatingSystem.IsWindows())
        {
            yield return $"{trimmed}.exe";
            yield return $"{trimmed}.cmd";
            yield return $"{trimmed}.bat";
        }

        yield return trimmed;
    }

    /** 裸命令名只按 PATH 查; 带目录的路径只按文件系统查。 */
    public static string? Resolve(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;
        return HasDirectory(candidate) ? Existing(candidate) : OnPath(candidate);
    }

    /** PATH 查找: Windows 上按 PATHEXT 补后缀。 */
    public static string? OnPath(string name) => In(PathDirectories(), name);

    /** 目录里的可执行文件; name 是裸名字, 后缀由本机规则补齐。 */
    public static string? In(string directory, string name)
        => string.IsNullOrWhiteSpace(directory) ? null : In([directory], name);

    /** 一组目录里的可执行文件, 按给定顺序。 */
    public static string? In(IEnumerable<string> directories, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var extensions = Extensions();
        foreach (var directory in directories)
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, name + extension);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    /** 绝对路径原样返回(规范化), 带目录的相对路径按当前目录解析。 */
    public static string? Existing(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        foreach (var candidate in WithSuffixes(path))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /**
     * 子进程要用的 PATH: 把可执行文件所在目录放到最前。
     *
     * 工具是从非 PATH 目录找到的(例如 ~/.cargo/bin), 它自己要唤起同目录的兄弟工具(cargo、node)时,
     * 只看继承来的 PATH 会失败。
     */
    public static string ChildPath(string? directory)
    {
        var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(directory))
            return current;
        var present = current
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(entry => string.Equals(entry.Trim(), directory, StringComparison.OrdinalIgnoreCase));
        if (present)
            return current;
        return current.Length == 0 ? directory : $"{directory}{Path.PathSeparator}{current}";
    }

    private static IEnumerable<string> Extensions()
    {
        if (!OperatingSystem.IsWindows())
        {
            yield return string.Empty;
            yield break;
        }

        var declared = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var extension in declared)
            yield return extension;
        yield return string.Empty;
    }

    private static IEnumerable<string> PathDirectories()
        => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Directory.Exists);

    private static bool HasDirectory(string value)
        => Path.IsPathRooted(value)
            || value.Contains(Path.DirectorySeparatorChar)
            || value.Contains(Path.AltDirectorySeparatorChar);
}
