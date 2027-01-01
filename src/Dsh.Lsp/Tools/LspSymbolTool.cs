using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T5 (I3 + I6 + I13): 一个位置上的符号事实、签名、结构化类型与文档。 */
internal static class LspSymbolTool
{
    public const string Name = "symbol";

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Resolve one position into symbol facts: kind, container, declaration and definition locations, canonical signature, overloads, structured type and documentation. "
                + LspToolSupport.CoordinateDescription
                + " A position that lands on no identifier is an error; metadata.pending means the server is still loading this file, "
                + "so symbol: null there is a state rather than an answer.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["wait_ms"] = LspToolSupport.WaitParameter(),
                },
                "path",
                "line"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        var document = await LspToolSupport
            .ReadDocumentAsync(path, call, LspToolSession.LanguageOf(path))
            .ConfigureAwait(false);
        var position = LspToolSupport.Anchor(args, document);
        var (workspace, _) = session.Resolve(args, call);
        var snapshot = await LspToolSupport.WaitForReadyAsync(workspace, path, args, call.Signal).ConfigureAwait(false);
        // 服务器还在加载时它对本文件答"没有符号", 与"这个符号不存在"无法区分: 那是状态, 不是结果。
        var pending = workspace.PendingWork(path);
        var symbols = await workspace.GetSymbolsAtAsync(path, position, null, call.Signal).ConfigureAwait(false);
        var types = await workspace.GetTypesAtAsync(path, position, null, call.Signal).ConfigureAwait(false);
        var failures = new List<string>();
        var declaration = await TryAsync(() => workspace.GetDeclarationAsync(path, position, call.Signal), "declaration", failures).ConfigureAwait(false);
        var definition = await TryAsync(() => workspace.GetDefinitionAsync(path, position, call.Signal), "definition", failures).ConfigureAwait(false);
        var typeDefinition = await TryAsync(() => workspace.GetTypeDefinitionAsync(path, position, call.Signal), "typeDefinition", failures).ConfigureAwait(false);
        var implementation = await TryAsync(() => workspace.GetImplementationAsync(path, position, call.Signal), "implementation", failures).ConfigureAwait(false);
        var hover = await TryAsync(() => workspace.GetHoverAsync(path, position, call.Signal), "hover", failures).ConfigureAwait(false);
        var resolved = Resolve(symbols, position);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["position"] = LspToolSupport.Position(position),
            ["metadata"] = LspToolSupport.Metadata(
                resolved is null ? snapshot.Syntax.SourceKind : resolved.Provenance ?? snapshot.Syntax.SourceKind,
                pending,
                truncated: false,
                failure: Missing(pending, resolved, failures)),
            ["symbol"] = Symbol(symbols, resolved),
            ["declarations"] = LspToolSupport.Locations(declaration),
            ["definitions"] = LspToolSupport.Locations(definition),
            ["typeDefinitions"] = LspToolSupport.Locations(typeDefinition),
            ["implementations"] = LspToolSupport.Locations(implementation),
            ["signature"] = Signature(types, resolved),
            ["overloads"] = Overloads(types, resolved),
            ["type"] = TypeFacts(snapshot, types, resolved) is { Expression: { } typeExpression } ? LspTypeRenderer.Expression(typeExpression) : null,
            ["documentation"] = Documentation(hover),
        };
    }

    /**
     * 每个位置请求单独降级: 服务器声明了能力不代表它对每个位置都能答.
     * 一层的失败不该让整个符号查询失败, 但要如实写进 missing。
     */
    private static async Task<IReadOnlyList<LspLocation>> TryAsync(
        Func<Task<IReadOnlyList<LspLocation>>> request,
        string layer,
        List<string> failures)
    {
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException or IOException)
        {
            failures.Add($"{layer}: {error.Message}");
            return [];
        }
    }

    private static async Task<string?> TryAsync(
        Func<Task<string?>> request,
        string layer,
        List<string> failures)
    {
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException or IOException)
        {
            failures.Add($"{layer}: {error.Message}");
            return null;
        }
    }

    /** 加载中的原因优先于"没有符号": 那时符号表还没建好, 说没有符号是错的。 */
    private static string? Missing(string? pending, SymbolNode? resolved, List<string> failures)
    {
        if (pending is not null)
            return null;
        if (failures.Count > 0)
            return string.Join("; ", failures);
        return resolved is null ? "no symbol covers this position" : null;
    }

    private static SymbolNode? Resolve(SymbolGraph graph, LspPosition position)
        => graph.Nodes
            .Where(node => node.Range.Contains(position) || node.SelectionRange.Contains(position))
            .OrderBy(node => node.Range.Span)
            .FirstOrDefault();

    private static JsonObject? Symbol(SymbolGraph graph, SymbolNode? node)
    {
        if (node is null)
            return null;
        var container = graph.Nodes
            .Where(candidate => !ReferenceEquals(candidate, node) && candidate.Range.Contains(node.Range))
            .OrderBy(candidate => candidate.Range.Span)
            .FirstOrDefault();
        return new JsonObject
        {
            ["id"] = node.Id,
            ["name"] = node.Name,
            ["kind"] = node.Kind,
            ["detail"] = node.Detail,
            ["container"] = container?.Name,
            ["containerKind"] = container?.Kind,
            ["uri"] = node.Uri,
            ["range"] = LspToolSupport.Range(node.Range),
            ["selectionRange"] = LspToolSupport.Range(node.SelectionRange),
            ["version"] = node.DocumentVersion,
            ["source"] = node.Provenance,
        };
    }

    private static JsonObject? Signature(TypeFactsSnapshot types, SymbolNode? node)
    {
        if (node is null)
            return null;
        var signature = types.Signatures
            .FirstOrDefault(candidate => candidate.SymbolId == node.Id)
            ?? types.Signatures.FirstOrDefault(candidate => candidate.Range.Overlaps(node.Range));
        return signature is null ? null : LspTypeRenderer.Signature(signature);
    }

    private static JsonArray? Overloads(TypeFactsSnapshot types, SymbolNode? node)
    {
        if (node is null)
            return null;
        var overloads = types.Signatures
            .Where(candidate => candidate.SymbolId == node.Id)
            .Select(candidate => (JsonNode?)LspTypeRenderer.Signature(candidate))
            .ToArray();
        return overloads.Length == 0 ? null : new JsonArray(overloads);
    }

    private static TypeFact? TypeFacts(DocumentSnapshot snapshot, TypeFactsSnapshot types, SymbolNode? node)
    {
        if (node is null)
            return null;
        return types.Facts.FirstOrDefault(fact => fact.SymbolId == node.Id)
            ?? types.Facts.FirstOrDefault(fact => fact.Range is { } range && range.Overlaps(node.Range));
    }

    /** hover 是 markdown 或 plaintext: 两者都原样带上, 让调用方自己决定怎么渲染。 */
    private static JsonObject? Documentation(string? hover)
    {
        if (string.IsNullOrWhiteSpace(hover))
            return null;
        var text = UnwrapFence(hover.Trim());
        return new JsonObject
        {
            ["text"] = text,
            ["format"] = text.Contains("```", StringComparison.Ordinal) ? "markdown" : "plaintext",
        };
    }

    /** Roslyn 的 hover 常把整段文档包进一个 csharp 围栏: 只有围栏包着全部内容时才拆掉, 正文里的代码块原样保留。 */
    private static string UnwrapFence(string text)
    {
        const string fence = "```";
        if (!text.StartsWith(fence, StringComparison.Ordinal) || !text.EndsWith(fence, StringComparison.Ordinal) || text.Length < fence.Length * 2)
            return text;
        var body = text[fence.Length..^fence.Length];
        var newline = body.IndexOf('\n');
        if (newline < 0 || body.Contains(fence, StringComparison.Ordinal))
            return text;
        var language = body[..newline].Trim();
        return language.Any(char.IsWhiteSpace) ? text : body[(newline + 1)..].TrimEnd();
    }
}
