namespace Dsh.Lsp.Toolchain;

/** 工具链是从哪一层找到的: 越靠前的越可信, 越靠后的越可能不是项目真正想用的那一个。 */
public enum ToolchainSource
{
    /** 用户在配置里写死的路径。 */
    Explicit,

    /** 项目自己钉住的版本或自带的可执行文件。 */
    Project,

    /** 生态环境变量指向的安装目录。 */
    Environment,

    /** PATH 上的规范命令名。 */
    Path,

    /** 已知的默认安装位置。 */
    WellKnown,
}

/** 来源层的对外写法: 报告里用它, 免得调用方各自翻译枚举。 */
public static class ToolchainSourceNames
{
    public static string Of(ToolchainSource source) => source switch
    {
        ToolchainSource.Explicit => "explicit",
        ToolchainSource.Project => "project",
        ToolchainSource.Environment => "environment",
        ToolchainSource.Path => "path",
        _ => "well-known",
    };
}

/** 一次命中: 可执行文件的绝对路径与来源层。 */
public sealed record ToolchainInstall(string Executable, ToolchainSource Source)
{
    public string SourceName => ToolchainSourceNames.Of(Source);

    /** 由工具自己报出版本; 按可执行文件缓存, 同一个文件不会变版本。 */
    public string? Version => ToolchainVersions.Read(Executable);
}

/**
 * 一次查找: 命令名, 加上允许使用的每一层线索。
 *
 * 显式路径是权威: 给了但无效就返回 null, 不会悄悄换成同名的另一个安装。
 */
public sealed record ToolchainQuery(string Command)
{
    /** 同一类工具的其他命令名, 例如 python 之后还有 python3。 */
    public IReadOnlyList<string> Alternatives { get; init; } = [];

    /** 用户显式指定的路径。 */
    public string? ExplicitPath { get; init; }

    /** 被分析文件所在目录: 项目本地线索从这里向上找。 */
    public string? ProjectDirectory { get; init; }

    /** 相对项目目录的候选路径, 例如 ".venv/Scripts/python.exe"。 */
    public IReadOnlyList<string> ProjectCandidates { get; init; } = [];

    /** 装工具的目录(不是可执行文件), 例如 JAVA_HOME、VIRTUAL_ENV、GOROOT。 */
    public IReadOnlyList<string> EnvironmentHomes { get; init; } = [];

    /** 候选旁边必须存在的同目录命令, 例如 java 旁边的 javac。 */
    public IReadOnlyList<string> RequiredSiblings { get; init; } = [];

    /** 该命令特有的安装位置, 支持环境变量与 * 通配。 */
    public IReadOnlyList<string> WellKnown { get; init; } = [];

    /** 是否再查各生态共享的安装位置(npm 全局、cargo bin、go bin、Programs 下的自装程序)。 */
    public bool SharedDirectories { get; init; } = true;

    public IEnumerable<string> Names => Alternatives.Count == 0 ? [Command] : [Command, .. Alternatives];
}
