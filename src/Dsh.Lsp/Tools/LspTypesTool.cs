using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T6 (I4 + I6 批量): 整个文件的类型表, 含推断/声明区分、可空、成员、转换与重载。 */
internal static class LspTypesTool
{
    public const string Name = "types";

    private const int DefaultLimit = 200;

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the type table for a file or range: structured type expressions, declared versus inferred, nullability, members, conversions and overloads. "
                + "Give line and character to ask about the one symbol at that position instead of extracting the whole file. "
                + "ready=false means the server is still loading; pass wait_ms to wait for it.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter("1-based first line; omit for the whole file."),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                    ["end_character"] = LspToolSupport.CharacterParameter(),
                    ["wait_ms"] = LspToolSupport.NumberParameter("Wait up to this many milliseconds for the server to finish loading before answering."),
                    ["include_inlay"] = LspToolSupport.BooleanParameter("Include inlay hints, default true.", true),
                    ["include_signatures"] = LspToolSupport.BooleanParameter("Include signatures, default true.", true),
                    ["kinds"] = LspToolSupport.StringArrayParameter("Only return these type kinds."),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size for the fact list (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "path"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        var (workspace, _) = session.Resolve(args, call);
        // 先起会话并拿到快照: 冷启动时还没有 progress 可等, 先等就会立刻返回 ready=false。
        var snapshot = await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false);
        var waitMs = Math.Max(0, LspToolSupport.Int(args, "wait_ms", 0));
        var deadline = Environment.TickCount64 + waitMs;
        while (waitMs > 0 && Environment.TickCount64 < deadline)
        {
            await workspace.WaitForPendingAsync(path, LspToolSupport.Remaining(deadline), call.Signal).ConfigureAwait(false);
            snapshot = await workspace.RefreshSnapshotAsync(path, call.Signal).ConfigureAwait(false);
            // 刚打开文件时 progress 可能还没到; 刷新快照这一轮往返之后已能看到 pending, 继续等余下的预算。
            if (workspace.PendingWork(path) is null)
                break;
        }
        var range = LspToolSupport.Window(args, snapshot.Document);
        // 点了位置就只抽那一个节点的类型: 整文件抽取在 93 个项目的方案上会把一次调用拖成几十秒。
        var types = range is { } window
            ? await workspace.GetTypesAtAsync(path, window.Start, null, call.Signal).ConfigureAwait(false)
            : await workspace.GetTypesAsync(path, null, call.Signal).ConfigureAwait(false);
        var kinds = LspToolSupport.Strings(args, "kinds");
        var facts = types.Facts
            .Where(fact => range is not { } limit || fact.Range is { } factRange && limit.Overlaps(factRange))
            .Where(fact => kinds.Count == 0 || fact.Expression is { } expression && kinds.Contains(expression.Kind.ToString()))
            .ToArray();
        var fromHoverOnly = facts.Length > 0
            && facts.All(fact => fact.Expression is null && fact.SourceMethod == "textDocument/hover");
        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var (page, more) = LspToolSupport.Page(facts, limit, cursor);
        var pending = workspace.PendingWork(path);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["ready"] = pending is null,
            ["metadata"] = LspToolSupport.Metadata(
                facts.Length == 0 ? snapshot.Syntax.SourceKind : facts[0].SourceMethod,
                pending,
                truncated: more,
                failure: pending is not null
                    ? null
                    : facts.Length == 0
                        ? "no type provider produced facts for this range"
                        : fromHoverOnly ? "types came from hover text, not a structured provider" : null),
            ["derived"] = fromHoverOnly ? LspToolSupport.Derived("evidence") : null,
            ["facts"] = new JsonArray(page.Select(fact => (JsonNode?)LspTypeRenderer.Fact(fact)).ToArray()),
            ["total"] = facts.Length,
            ["more"] = more,
            ["next"] = more ? cursor + page.Count : null,
            ["signatures"] = LspToolSupport.Bool(args, "include_signatures", true)
                ? new JsonArray(types.Signatures.Select(signature => (JsonNode?)LspTypeRenderer.Signature(signature)).ToArray())
                : null,
            ["hints"] = LspToolSupport.Bool(args, "include_inlay", true)
                ? new JsonArray(types.Hints.Select(hint => (JsonNode?)new JsonObject
                {
                    ["label"] = hint.Label,
                    ["range"] = LspToolSupport.Range(hint.Range),
                    ["tooltip"] = hint.Tooltip,
                    ["paddingLeft"] = hint.PaddingLeft,
                    ["paddingRight"] = hint.PaddingRight,
                }).ToArray())
                : null,
        };
    }
}
