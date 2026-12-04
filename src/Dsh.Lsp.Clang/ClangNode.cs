using System.Text.Json;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Clang;

/**
 * clang 的 AST 节点: 只保留判断位置、类型与引用需要的字段。
 *
 * clang 的 JSON 会省略与上一个位置相同的行号, 但 offset 总是给的,
 * 所以位置一律按文件里的字节偏移走, 不依赖 loc.line。
 */
public sealed record ClangNode(
    string Kind,
    string? Name,
    string? Id,
    string? ReferencedId,
    string? Type,
    string? DesugaredType,
    string? Access,
    bool IsImplicit,
    int? Offset,
    int? EndOffset,
    IReadOnlyList<ClangNode> Children)
{
    public static ClangNode Parse(JsonElement element)
    {
        var loc = LspJson.Property(element, "loc");
        var range = LspJson.Property(element, "range");
        var begin = range is null ? null : LspJson.Property(range, "begin");
        var type = LspJson.Property(element, "type");
        return new ClangNode(
            LspJson.String(element, "kind") ?? "unknown",
            LspJson.String(element, "name"),
            LspJson.String(element, "id"),
            Referenced(element),
            type is null ? null : LspJson.String(type, "qualType"),
            type is null ? null : LspJson.String(type, "desugaredQualType"),
            LspJson.String(element, "access"),
            LspJson.Boolean(element, "isImplicit"),
            // 分句与块往往只有 range 没有 loc, 所以起止位置一律优先取 range。
            ReadOffset(begin) ?? ReadOffset(loc),
            ReadOffset(range is null ? null : LspJson.Property(range, "end")),
            ParseChildren(element));
    }

    private static string? Referenced(JsonElement element)
        => LspJson.Property(element, "referencedDecl") is { } referenced
            ? LspJson.String(referenced, "id")
            : null;

    private static int? ReadOffset(JsonElement? element)
        => element is { } value ? LspJson.Int32(value, "offset") : null;

    private static IReadOnlyList<ClangNode> ParseChildren(JsonElement element)
        => LspJson.Property(element, "inner") is { } inner
            ? LspJson.Items(inner).Select(Parse).ToArray()
            : [];
}
