namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript / JavaScript 分析器的发现参数。
 *
 * 默认全自动: node 从 PATH 找, typescript.js 从源码目录上溯的 node_modules 找。
 * 只有自动发现落空时才需要显式指定, 测试也走这条路。
 */
public sealed record TypeScriptOptions(
    bool Enabled = true,
    string NodePath = "node",
    string? CompilerPath = null,
    TimeSpan? Timeout = null);
