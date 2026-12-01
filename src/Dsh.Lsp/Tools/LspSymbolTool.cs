using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T5 (I3 + I6 + I13): 一个位置上的符号事实、签名、结构化类型与文档。 */
internal static class LspSymbolTool
{
    public const string Name = "lsp_symbol";

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Resolve one position into symbol facts: kind, container, declaration and definition locations, canonical signature, overloads, structured type and documentation.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.TypesGroup,
                "Resolve one position into symbol facts, signature and documentation."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var position = LspToolSupport.Position(args);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var symbols = await workspace.GetSymbolsAtAsync(path, position, null, exec.Signal).ConfigureAwait(false);
        var types = await workspace.GetTypesAtAsync(path, position, null, exec.Signal).ConfigureAwait(false);
        var declaration = await workspace.GetDeclarationAsync(path, position, exec.Signal).ConfigureAwait(false);
        var definition = await workspace.GetDefinitionAsync(path, position, exec.Signal).ConfigureAwait(false);
        var typeDefinition = await workspace.GetTypeDefinitionAsync(path, position, exec.Signal).ConfigureAwait(false);
        var implementation = await workspace.GetImplementationAsync(path, position, exec.Signal).ConfigureAwait(false);
        var hover = await workspace.GetHoverAsync(path, position, exec.Signal).ConfigureAwait(false);
        var resolved = Resolve(symbols, position);
        var pending = workspace.PendingWork(path);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                resolved is null ? snapshot.Syntax.SourceKind : resolved.Provenance ?? snapshot.Syntax.SourceKind,
                pending is not null || snapshot.Syntax.IsPartial,
                pending ?? (resolved is null ? "no symbol covers this position" : null)),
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
        => string.IsNullOrWhiteSpace(hover)
            ? null
            : new JsonObject
            {
                ["text"] = hover,
                ["format"] = hover.Contains("```", StringComparison.Ordinal) ? "markdown" : "plaintext",
            };
}
