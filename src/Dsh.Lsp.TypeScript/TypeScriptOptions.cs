using Dsh.Lsp.Configuration;

namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript / JavaScript 分析器的发现参数。
 *
 * 默认全自动: node 走发现链(项目 > NODE_HOME > PATH > 已知安装位置),
 * typescript.js 从源码目录上溯的 node_modules 开始找。
 * 只有自动发现落空时才需要显式指定, 测试也走这条路。
 */
public sealed record TypeScriptOptions(
    bool Enabled = true,
    string? NodePath = null,
    string? CompilerPath = null,
    TimeSpan? Timeout = null)
{
    public static TypeScriptOptions Resolve(object? config)
        => config is not IReadOnlyDictionary<string, object?> map
            ? new TypeScriptOptions()
            : new TypeScriptOptions(
                AdapterSettings.Bool(map, "enabled", true),
                AdapterSettings.Path(map, "nodePath"),
                AdapterSettings.Path(map, "compilerPath"),
                AdapterSettings.Seconds(map, "timeoutSeconds"));
}
