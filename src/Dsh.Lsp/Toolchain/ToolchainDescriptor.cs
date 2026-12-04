using System.Text.Json.Nodes;

namespace Dsh.Lsp.Toolchain;

/**
 * 一个语言分析器用的工具链对用户的交代: 找到的是哪一份、从哪一层找到的, 或者为什么没有。
 *
 * Role 与 provider 注册用的名字一致, 这样能力报告能直接对上「哪一层语义由谁提供」。
 * Location 一般是可执行文件, 也可能是一个目录(例如 Roslyn 程序集所在的 bincore)。
 */
public sealed record ToolchainDescriptor(
    string Role,
    IReadOnlyList<string> LanguageIds,
    string? Location = null,
    ToolchainSource Source = ToolchainSource.WellKnown,
    string? Missing = null)
{
    public bool Available => Location is not null;

    /** 从查找结果与缺失原因构造: 命中就报路径与来源, 未命中只报原因。 */
    public static ToolchainDescriptor For(
        string role,
        IReadOnlyList<string> languageIds,
        ToolchainInstall? install,
        string? missing)
        => install is null
            ? new ToolchainDescriptor(role, languageIds, Missing: missing)
            : new ToolchainDescriptor(role, languageIds, install.Executable, install.Source);
}

/** 工具链的对外形状: 可用时报路径/来源/版本, 不可用时只报原因。 */
public static class ToolchainReport
{
    public static JsonObject Json(ToolchainDescriptor descriptor)
        => new()
        {
            ["role"] = descriptor.Role,
            ["available"] = descriptor.Available,
            ["location"] = descriptor.Location,
            ["source"] = descriptor.Available ? ToolchainSourceNames.Of(descriptor.Source) : null,
            ["version"] = Version(descriptor.Location),
            ["missing"] = descriptor.Missing,
        };

    /** 只有可执行文件才有版本: 目录(例如 Roslyn 程序集目录)不探测。 */
    private static string? Version(string? location)
        => location is not null && File.Exists(location) ? ToolchainVersions.Read(location) : null;
}
