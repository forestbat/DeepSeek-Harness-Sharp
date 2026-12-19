using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/**
 * LSP 工具面的一项: 名字、说明、入参 schema 与执行体。
 *
 * 工具由 dsh-lsp 的 MCP server 暴露, 客户端(harness)注册时会加上自己的前缀,
 * 所以这里用 "outline" 这类短名, 不再自带 "lsp_" 一层。
 */
public sealed record LspTool
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    public required JsonObject Parameters { get; init; }

    public required Func<JsonElement, LspToolCall, Task<object?>> Execute { get; init; }
}

/** 一次工具调用的上下文: 只有取消信号与工作目录, 没有会话; root 参数缺省时用它兜底。 */
public readonly record struct LspToolCall(string WorkingDirectory, CancellationToken Signal)
{
    public string Root(JsonElement args)
        => Path.GetFullPath(LspJson.String(args, "root") ?? WorkingDirectory);

    /** 必填路径: 缺参数就报参数名, 拼出来的路径不存在就指出用的是哪个 root。 */
    public string Resolve(JsonElement args, string name)
        => ResolveOptional(args, name) ?? throw new ArgumentException($"{name} is required");

    /** 可选锚点: 没给就返回 null; 相对路径按 root 展开。 */
    public string? ResolveOptional(JsonElement args, string name)
        => LspJson.String(args, name) is { Length: > 0 } value ? ResolveUnder(Root(args), value) : null;

    /** 把调用方给的路径按 root 展开; 批量工具逐条解析 paths 时也用这一条。 */
    public static string ResolveUnder(string root, string value)
    {
        var fullPath = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
        // 相对路径拼到不属于该仓库的工作区根上时, 报错只说"文件不存在", 排查方向会被引到文件本身。
        return Path.IsPathRooted(value) || File.Exists(fullPath) || Directory.Exists(fullPath)
            ? fullPath
            : throw new FileNotFoundException(MissingUnder(root, value, fullPath), fullPath);
    }

    private static string MissingUnder(string root, string path, string fullPath)
        => $"{path} does not exist under root '{root}' (resolved to {fullPath}). "
            + "A relative path is resolved against root, which defaults to the LSP endpoint process working directory rather than the caller's; "
            + "pass root (or an absolute path) when they differ.";
}
