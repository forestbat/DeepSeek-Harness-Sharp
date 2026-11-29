using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Analysis;

/** Turns presentation-level hover and inlay-hint responses into separate type facts. */
public sealed class TypeFactExtractor(
    ILspRequestChannel channel,
    LspCapabilityProfile capabilities,
    IStructuredTypeProvider? structuredTypes = null)
{
    public async Task<TypeFactsSnapshot> ExtractAsync(
        LspDocument document,
        SyntaxSnapshot snapshot,
        DocumentAnalysisOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!options.IncludeTypes)
            return TypeFactsSnapshot.Empty;

        var selected = snapshot.Nodes
            .Where(node => node.Name.Length > 0)
            .Take(Math.Max(0, options.MaxSymbols))
            .ToArray();
        return await ExtractAsync(document, selected, options, cancellationToken).ConfigureAwait(false);
    }

    /** 只取调用方点名的节点; 每个节点要打 hover 与 signatureHelp 两次请求。 */
    public async Task<TypeFactsSnapshot> ExtractAsync(
        LspDocument document,
        IReadOnlyList<SyntaxNode> selected,
        DocumentAnalysisOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!options.IncludeTypes)
            return TypeFactsSnapshot.Empty;

        var positions = Positions(document);
        var facts = new IReadOnlyList<TypeFact>[selected.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, selected.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, options.MaxConcurrency),
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                facts[index] = await HoverAsync(document, selected[index], positions, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        var hints = options.IncludeInlayHints && capabilities.InlayHint
            ? await InlayHintsAsync(document, positions, cancellationToken).ConfigureAwait(false)
            : [];
        var signatures = options.IncludeSignatures && capabilities.SignatureHelp
            ? await SignaturesAsync(document, selected, options, positions, cancellationToken).ConfigureAwait(false)
            : [];
        return new TypeFactsSnapshot([.. facts.SelectMany(fact => fact)], hints, signatures);
    }

    private LspWirePositions Positions(LspDocument document)
        => new(document, LspPositionEncodingParser.Parse(capabilities.PositionEncoding));

    private async Task<IReadOnlyList<TypeFact>> HoverAsync(
        LspDocument document,
        SyntaxNode node,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        if (!capabilities.Hover)
            return [];
        try
        {
            var parameters = new JsonObject
            {
                ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
                ["position"] = LspJson.PositionNode(positions.ToWire(node.SelectionRange.Start)),
            };
            var result = await channel.RequestAsync("textDocument/hover", parameters, cancellationToken)
                .ConfigureAwait(false);
            var contents = LspJson.Property(result, "contents");
            var display = HoverText(contents);
            if (string.IsNullOrWhiteSpace(display))
                return [];
            var expression = structuredTypes is null
                ? null
                : await structuredTypes.ResolveAsync(document, node.SelectionRange, cancellationToken).ConfigureAwait(false);
            var range = LspJson.Range(LspJson.Property(result, "range")) is { } reported
                ? positions.FromWire(reported)
                : node.SelectionRange;
            return
            [
                new TypeFact(
                    SymbolIdentity.For(document.Uri, node),
                    display,
                    "textDocument/hover",
                    range,
                    display,
                    LspJson.String(contents, "kind"),
                    LspJson.String(contents, "language"),
                    expression,
                    DocumentVersion: document.Version),
            ];
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<InlayHintFact>> InlayHintsAsync(
        LspDocument document,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await channel.RequestAsync("textDocument/inlayHint", new JsonObject
            {
                ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
                ["range"] = LspJson.RangeNode(positions.ToWire(
                    new LspRange(LspPosition.Zero, document.PositionAt(document.Length)))),
            }, cancellationToken).ConfigureAwait(false);
            var hints = new List<InlayHintFact>();
            foreach (var item in LspJson.Items(result))
            {
                LspRange? range = InlayRange(item) is { } reported ? positions.FromWire(reported) : null;
                if (range is null)
                    continue;
                hints.Add(new InlayHintFact(
                    range.Value,
                    HintLabel(LspJson.Property(item, "label")),
                    LspJson.Boolean(item, "paddingLeft"),
                    LspJson.Boolean(item, "paddingRight"),
                    HintTooltip(LspJson.Property(item, "tooltip"))));
            }

            return hints;
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<SignatureFact>> SignaturesAsync(
        LspDocument document,
        IReadOnlyList<SyntaxNode> selected,
        DocumentAnalysisOptions options,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        var signatures = new IReadOnlyList<SignatureFact>[selected.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, selected.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, options.MaxConcurrency),
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                signatures[index] = await SignatureAsync(document, selected[index], positions, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        return [.. signatures.SelectMany(signature => signature)];
    }

    /**
     * 声明位置只回答「这一处有哪些重载」; activeParameter 只有在调用点上才有意义,
     * 所以两处各问一次: 声明处取 overloads, 调用点处取 activeParameter。
     * 调用点由调用方显式给的 position 决定, 没给就不猜。
     */
    private async Task<IReadOnlyList<SignatureFact>> SignatureAsync(
        LspDocument document,
        SyntaxNode node,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        var declaration = await RequestAsync(document, node.SelectionRange.Start, positions, cancellationToken).ConfigureAwait(false);
        var callSite = node.CallSiteStart is { } start && start != node.SelectionRange.Start
            ? await RequestAsync(document, start, positions, cancellationToken).ConfigureAwait(false)
            : declaration;
        var activeParameter = LspJson.Int32(callSite, "activeParameter");
        return LspJson.Items(LspJson.Property(declaration, "signatures"))
            .Select(signature => new SignatureFact(
                SymbolIdentity.For(document.Uri, node),
                LspJson.String(signature, "label") ?? string.Empty,
                Documentation(LspJson.Property(signature, "documentation")),
                activeParameter,
                node.SelectionRange,
                Parameters(LspJson.Property(signature, "parameters")),
                DocumentVersion: document.Version))
            .Where(signature => signature.Label.Length > 0)
            .ToArray();
    }

    private async Task<JsonElement?> RequestAsync(
        LspDocument document,
        LspPosition position,
        LspWirePositions positions,
        CancellationToken cancellationToken)
    {
        try
        {
            return await channel.RequestAsync("textDocument/signatureHelp", new JsonObject
            {
                ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
                ["position"] = LspJson.PositionNode(positions.ToWire(position)),
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException)
        {
            return null;
        }
    }

    private static string? Documentation(JsonElement? documentation)
    {
        if (documentation is not { } value)
            return null;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : LspJson.String(value, "value");
    }

    private static IReadOnlyList<SignatureParameterFact> Parameters(JsonElement? parameters)
        => LspJson.Items(parameters)
            .Select(parameter => new SignatureParameterFact(
                ParameterLabel(LspJson.Property(parameter, "label")),
                Documentation(LspJson.Property(parameter, "documentation"))))
            .ToArray();

    private static string ParameterLabel(JsonElement? label)
    {
        if (label is not { } value)
            return string.Empty;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;
        return value.ValueKind == JsonValueKind.Array
            ? string.Join(',', value.EnumerateArray().Select(item => item.GetRawText()))
            : string.Empty;
    }

    private static LspRange? InlayRange(JsonElement item)
    {
        if (LspJson.Range(LspJson.Property(item, "range")) is { } range)
            return range;
        return LspJson.Position(LspJson.Property(item, "position")) is { } position
            ? new LspRange(position, position)
            : null;
    }

    public static string HoverText(JsonElement? contents)
    {
        if (contents is not { } value)
            return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Join(
                "\n\n",
                value.EnumerateArray().Select(item => HoverText(item)).Where(text => text.Length > 0)),
            JsonValueKind.Object => LspJson.String(value, "value")
                ?? LspJson.String(value, "label")
                ?? string.Empty,
            _ => string.Empty,
        };
    }

    private static string HintLabel(JsonElement? label)
    {
        if (label is not { } value)
            return string.Empty;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;
        return value.ValueKind == JsonValueKind.Array
            ? string.Join(string.Empty, value.EnumerateArray().Select(part => LspJson.String(part, "value") ?? string.Empty))
            : string.Empty;
    }

    private static string? HintTooltip(JsonElement? tooltip)
        => tooltip is { } value
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : LspJson.String(value, "value")
            : null;
}
