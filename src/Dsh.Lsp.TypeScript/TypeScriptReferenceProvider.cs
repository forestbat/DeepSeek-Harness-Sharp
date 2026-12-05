using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.TypeScript;

/** 引用是编译器按符号同一性找出来的, 不是按名字匹配。 */
public sealed class TypeScriptReferenceProvider(TypeScriptAnalyzer analyzer) : IReferenceProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<SymbolEdge>> ResolveAsync(
        string rootPath,
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!TypeScriptSemantics.IsTypeScriptOrJavaScript(document.LanguageId))
            return [];
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return [];
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("references", path, line, character, cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
            return [];
        var source = $"{document.Uri}|{range.Start.Line}:{range.Start.Character}";
        var edges = new List<SymbolEdge>();
        foreach (var item in LspJson.Items(result.Value))
        {
            var name = LspJson.String(item, "name") ?? "?";
            if (Location(item, "range") is { } reference)
                edges.Add(new SymbolEdge(source, SymbolEdgeKind.Reference, reference, Name));
            if (Location(item, "definition") is { } definition)
                edges.Add(new SymbolEdge($"{source}|{name}", SymbolEdgeKind.Definition, definition, Name));
        }

        return edges
            .DistinctBy(edge => $"{edge.Kind}|{edge.Target.Uri}|{edge.Target.Range.Start.Line}:{edge.Target.Range.Start.Character}")
            .ToArray();
    }

    private static LspLocation? Location(JsonElement item, string property)
    {
        if (LspJson.Range(LspJson.Property(item, property)) is not { } range)
            return null;
        var uri = LspJson.String(item, "uri");
        return new LspLocation(uri is null ? string.Empty : LspDocumentUri.FromPath(uri), range);
    }
}
