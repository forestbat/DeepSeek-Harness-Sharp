using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Analysis;

/** Connects outline symbols through definition, declaration, and reference requests. */
public sealed class SymbolGraphBuilder(ILspRequestChannel channel, LspCapabilityProfile capabilities)
{
    public async Task<SymbolGraph> BuildAsync(
        LspDocument document,
        SyntaxSnapshot snapshot,
        DocumentAnalysisOptions options,
        CancellationToken cancellationToken = default)
    {
        var selected = snapshot.Nodes
            .Where(node => node.Name.Length > 0)
            .Take(Math.Max(0, options.MaxSymbols))
            .Select(node => new SymbolNode(
                SymbolIdentity.For(document.Uri, node),
                node.Name,
                node.Kind,
                node.Detail,
                document.Uri,
                node.Range,
                node.SelectionRange,
                document.Version,
                "textDocument/documentSymbol"))
            .ToArray();
        return await BuildAsync(document, selected, options, cancellationToken).ConfigureAwait(false);
    }

    /** 只解析调用方点名的符号: 文件级请求不该顺手把整份符号表都打一遍服务器。 */
    public async Task<SymbolGraph> BuildAsync(
        LspDocument document,
        IReadOnlyList<SymbolNode> symbols,
        DocumentAnalysisOptions options,
        CancellationToken cancellationToken = default)
    {
        var selected = symbols.Take(Math.Max(0, options.MaxSymbols)).ToArray();
        if (selected.Length == 0)
            return new SymbolGraph(document.Uri, document.Version, [], []);

        var positions = new LspWirePositions(document, LspPositionEncodingParser.Parse(capabilities.PositionEncoding));
        var edges = new IReadOnlyList<SymbolEdge>[selected.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, selected.Length),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, options.MaxConcurrency),
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                edges[index] = await ResolveSymbolAsync(selected[index], options, positions, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return new SymbolGraph(document.Uri, document.Version, selected, [.. edges.SelectMany(edge => edge)]);
    }

    public async Task<IReadOnlyList<SymbolEdge>> ResolveSymbolAsync(
        SymbolNode node,
        DocumentAnalysisOptions options,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        try
        {
            var edges = new List<SymbolEdge>();
            if (capabilities.Definition)
                await AddLocationsAsync(edges, node, "textDocument/definition", SymbolEdgeKind.Definition, positions, cancellationToken)
                    .ConfigureAwait(false);
            if (capabilities.Declaration)
                await AddLocationsAsync(edges, node, "textDocument/declaration", SymbolEdgeKind.Declaration, positions, cancellationToken)
                    .ConfigureAwait(false);
            if (capabilities.TypeDefinition)
                await AddLocationsAsync(edges, node, "textDocument/typeDefinition", SymbolEdgeKind.TypeDefinition, positions, cancellationToken)
                    .ConfigureAwait(false);
            if (capabilities.Implementation)
                await AddLocationsAsync(edges, node, "textDocument/implementation", SymbolEdgeKind.Implementation, positions, cancellationToken)
                    .ConfigureAwait(false);
            if (capabilities.References && options.IncludeReferences)
                await AddReferencesAsync(edges, node, options, positions, cancellationToken).ConfigureAwait(false);
            return edges;
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException)
        {
            return [];
        }
    }

    private async Task AddLocationsAsync(
        List<SymbolEdge> edges,
        SymbolNode node,
        string method,
        SymbolEdgeKind kind,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        var result = await channel.RequestAsync(method, PositionParameters(node, positions), cancellationToken).ConfigureAwait(false);
        foreach (var location in ParseLocations(result, positions))
            edges.Add(new SymbolEdge(node.Id, kind, location, method));
    }

    private async Task AddReferencesAsync(
        List<SymbolEdge> edges,
        SymbolNode node,
        DocumentAnalysisOptions options,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        var parameters = PositionParameters(node, positions);
        parameters["context"] = new JsonObject { ["includeDeclaration"] = options.IncludeDeclaration };
        var result = await channel.RequestAsync("textDocument/references", parameters, cancellationToken).ConfigureAwait(false);
        foreach (var location in ParseLocations(result, positions))
            edges.Add(new SymbolEdge(node.Id, SymbolEdgeKind.Reference, location, "textDocument/references"));
    }

    private static JsonObject PositionParameters(SymbolNode node, LspWirePositions positions)
        => new()
        {
            ["textDocument"] = LspJson.TextDocumentNode(node.Uri),
            ["position"] = LspJson.PositionNode(positions.ToWire(node.SelectionRange.Start)),
        };

    public static IReadOnlyList<LspLocation> ParseLocations(JsonElement? result, LspWirePositions? positions = null)
    {
        if (result is not { } value)
            return [];
        if (value.ValueKind == JsonValueKind.Object)
            return ParseLocation(value, positions) is { } single ? [single] : [];
        if (value.ValueKind != JsonValueKind.Array)
            return [];
        var locations = new List<LspLocation>();
        var seen = new HashSet<(string Uri, int StartLine, int StartCharacter, int EndLine, int EndCharacter)>();
        foreach (var item in value.EnumerateArray())
        {
            if (ParseLocation(item, positions) is not { } location)
                continue;
            // 服务器会把声明重复报一次 (roslyn 在 includeDeclaration 时如此)，同一位置只留一条。
            if (seen.Add((
                    location.Uri,
                    location.Range.Start.Line,
                    location.Range.Start.Character,
                    location.Range.End.Line,
                    location.Range.End.Character)))
                locations.Add(location);
        }

        return locations;
    }

    private static LspLocation? ParseLocation(JsonElement item, LspWirePositions? positions)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;
        var targetUri = LspJson.String(item, "targetUri") ?? LspJson.String(item, "uri");
        var range = LspJson.Range(LspJson.Property(item, "targetSelectionRange"))
            ?? LspJson.Range(LspJson.Property(item, "targetRange"))
            ?? LspJson.Range(LspJson.Property(item, "range"));
        if (targetUri is null || range is null)
            return null;
        return new LspLocation(LspDocumentUri.Normalize(targetUri), positions?.FromWire(range.Value) ?? range.Value);
    }
}
