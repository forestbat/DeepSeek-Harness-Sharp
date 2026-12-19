using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Model;

namespace Dsh.Lsp.Tools;

/**
 * T2 (I1): 文件结构树。
 *
 * 默认给一行一条的声明清单: 646 行的文件也只需几 KB, 够回答"这个文件里有什么"。
 * 需要范围、选择范围、标签、折叠区间时传 verbose, 拿完整的节点树。
 */
internal static class LspOutlineTool
{
    public const string Name = "outline";

    private const int DefaultDepth = 0;
    private const int UnlimitedDepth = 0;
    private const int DefaultLimit = 200;

    /** 默认列出的声明形状: 类型与可调用成员; field/property/constant 属于成员细节, 由 kinds 或 verbose 取。 */
    private static readonly HashSet<string> DeclarationKinds = new(StringComparer.Ordinal)
    {
        "namespace", "class", "interface", "struct", "record", "enum", "delegate",
        "method", "constructor", "function", "module", "extension",
    };

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "List the declarations of one file, one line each: line range, kind and name. "
                + "Pass verbose for the full node tree (ranges, selection ranges, details, tags, folding ranges); "
                + "pass kinds to widen the list beyond types and methods. "
                + LspToolSupport.CoordinateDescription,
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["depth"] = LspToolSupport.NumberParameter($"Nesting levels to return; {DefaultDepth} means all."),
                    ["kinds"] = LspToolSupport.StringArrayParameter("Only return these symbol kinds, such as class, method, property."),
                    ["include_trivia"] = LspToolSupport.BooleanParameter("Include comments and other extra nodes from the parser CST."),
                    ["verbose"] = LspToolSupport.BooleanParameter("Return the full node tree instead of the declaration list."),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size for the declaration list (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "path"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        // 真实调用命中某语言, 就把该语言的会话预热提到队首。
        session.Promote(LspToolSession.LanguageOf(path));
        var (workspace, _) = session.Resolve(args, call);
        var snapshot = await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false);
        var kinds = LspToolSupport.Strings(args, "kinds");
        var depth = LspToolSupport.Int(args, "depth", DefaultDepth);
        // 服务器还在加载时它还没有符号表: 空清单是状态, 不是"这个文件没有声明"。
        var pending = workspace.PendingWork(path);
        var metadata = LspToolSupport.Metadata(
            snapshot.Syntax.SourceKind,
            pending,
            snapshot.Syntax.IsPartial && pending is null,
            pending is null && snapshot.Syntax.IsPartial ? "the parser could not cover the whole file" : null);
        return LspToolSupport.Bool(args, "verbose")
            ? await FullAsync(args, workspace, snapshot, kinds, depth, call, metadata).ConfigureAwait(false)
            : Compact(args, snapshot, kinds, depth, metadata);
    }

    private static async Task<object?> FullAsync(
        JsonElement args,
        Workspace.LspWorkspace workspace,
        DocumentSnapshot snapshot,
        HashSet<string> kinds,
        int depth,
        LspToolCall call,
        JsonObject metadata)
    {
        var cst = LspToolSupport.Bool(args, "include_trivia")
            ? await workspace.GetCstAsync(call.Resolve(args, "path"), null, call.Signal).ConfigureAwait(false)
            : null;
        return new JsonObject
        {
            ["document"] = Document(snapshot),
            ["metadata"] = metadata,
            ["roots"] = Nodes(snapshot.Syntax.Roots, kinds, depth),
            ["foldingRanges"] = FoldingRanges(snapshot.Syntax.FoldingRanges),
            ["trivia"] = cst is null ? null : Trivia(cst),
        };
    }

    /** 默认视图: 每个声明一行; 被默认过滤掉的种类给出计数, 调用方据此决定用 kinds 还是 verbose。 */
    private static JsonObject Compact(
        JsonElement args,
        DocumentSnapshot snapshot,
        HashSet<string> kinds,
        int depth,
        JsonObject metadata)
    {
        var (declarations, hidden) = Summarize(snapshot.Syntax.Roots, kinds, depth);
        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var (page, more) = LspToolSupport.Page(declarations, limit, cursor);
        if (more)
        {
            metadata["truncated"] = true;
            metadata["partial"] = true;
            metadata["missing"] ??= LspToolSupport.TruncatedReason;
        }
        return new JsonObject
        {
            ["document"] = new JsonObject
            {
                ["languageId"] = snapshot.Document.LanguageId,
                ["version"] = snapshot.Document.Version,
            },
            ["metadata"] = metadata,
            ["declarations"] = new JsonArray(page.Select(line => (JsonNode?)line).ToArray()),
            ["total"] = declarations.Length,
            ["more"] = more,
            ["next"] = more ? cursor + page.Count : null,
            ["hidden"] = kinds.Count > 0 || hidden.Count == 0 ? null : Counts(hidden),
        };
    }

    /** 一行一条的声明清单: 默认只留类型与可调用成员, 其余只按种类计数。 */
    internal static (string[] Declarations, Dictionary<string, int> Hidden) Summarize(
        IReadOnlyList<SyntaxNode> roots,
        HashSet<string> kinds,
        int depth)
    {
        var visible = kinds.Count > 0 ? kinds : DeclarationKinds;
        var declarations = new List<string>();
        var hidden = new Dictionary<string, int>(StringComparer.Ordinal);
        Walk(roots, depth, visible, declarations, hidden);
        return ([.. declarations], hidden);
    }

    private static void Walk(
        IReadOnlyList<SyntaxNode> nodes,
        int depth,
        HashSet<string> visible,
        List<string> declarations,
        Dictionary<string, int> hidden)
    {
        foreach (var node in nodes)
        {
            if (visible.Contains(node.Kind))
                declarations.Add(Line(node));
            else
                hidden[node.Kind] = hidden.GetValueOrDefault(node.Kind) + 1;
            if (depth == UnlimitedDepth || depth > 1)
                Walk(node.Children, depth == UnlimitedDepth ? UnlimitedDepth : depth - 1, visible, declarations, hidden);
        }
    }

    /** 行号与入参同一套 1-based 基准: 这一行写完就能直接拿去调 references 或 symbol。 */
    private static string Line(SyntaxNode node)
    {
        var start = node.Range.Start.Line + 1;
        var end = node.Range.End.Line + 1;
        return start == end
            ? $"L{start} {node.Kind} {node.Name}"
            : $"L{start}-{end} {node.Kind} {node.Name}";
    }

    private static JsonObject Counts(Dictionary<string, int> counts)
        => new(counts.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));

    internal static JsonObject Document(DocumentSnapshot snapshot)
        => new()
        {
            ["uri"] = snapshot.Document.Uri,
            ["version"] = snapshot.Document.Version,
            ["languageId"] = snapshot.Document.LanguageId,
        };

    /** depth 每下一层减一, 减到 1 就停; 0 表示不限。 */
    internal static JsonArray Nodes(IReadOnlyList<SyntaxNode> nodes, HashSet<string> kinds, int depth)
        => new(nodes
            .Where(node => kinds.Count == 0 || kinds.Contains(node.Kind))
            .Select(node => (JsonNode?)Node(node, kinds, depth))
            .ToArray());

    internal static JsonObject Node(SyntaxNode node, HashSet<string> kinds, int depth)
        => new()
        {
            ["id"] = node.Id,
            ["name"] = node.Name,
            ["kind"] = node.Kind,
            ["detail"] = node.Detail,
            ["role"] = node.Role,
            ["isError"] = node.IsError,
            ["tags"] = node.Tags.Count == 0 ? null : new JsonArray(node.Tags.Select(tag => (JsonNode?)tag).ToArray()),
            ["range"] = LspToolSupport.Range(node.Range),
            ["selectionRange"] = LspToolSupport.Range(node.SelectionRange),
            ["version"] = node.DocumentVersion,
            ["source"] = node.Provenance,
            ["children"] = depth == 0 || depth > 1
                ? Nodes(node.Children, kinds, depth == UnlimitedDepth ? UnlimitedDepth : depth - 1)
                : null,
        };

    /** 折叠区间按入参的 1-based 基准输出, 与节点 range 同一套坐标; 没给列号的就保持缺省。 */
    private static JsonArray FoldingRanges(IReadOnlyList<FoldingRange> ranges)
        => new(ranges.Select(range => (JsonNode?)new JsonObject
        {
            ["startLine"] = range.StartLine + 1,
            ["startCharacter"] = range.StartCharacter + 1,
            ["endLine"] = range.EndLine + 1,
            ["endCharacter"] = range.EndCharacter + 1,
            ["kind"] = range.Kind,
        }).ToArray());

    private static JsonArray Trivia(SyntaxSnapshot cst)
        => new(cst.TriviaNodes.Select(node => (JsonNode?)new JsonObject
        {
            ["type"] = node.Type,
            ["range"] = LspToolSupport.Range(node.Range),
        }).ToArray());
}
