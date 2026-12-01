using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Analysis;

/** Rebuilds the structural view that LSP exposes through symbols, folding ranges, and tokens. */
public sealed class SyntaxSnapshotBuilder(ILspRequestChannel channel, LspCapabilityProfile capabilities)
{
    public async Task<SyntaxSnapshot> BuildAsync(
        LspDocument document,
        IReadOnlyList<LspDiagnostic> diagnostics,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await BuildShallowAsync(document, diagnostics, cancellationToken).ConfigureAwait(false);
        var tokens = await GetSemanticTokensAsync(document, cancellationToken).ConfigureAwait(false);
        return snapshot with { SemanticTokens = tokens };
    }

    public async Task<SyntaxSnapshot> BuildShallowAsync(
        LspDocument document,
        IReadOnlyList<LspDiagnostic> diagnostics,
        CancellationToken cancellationToken = default)
    {
        var symbolsTask = capabilities.DocumentSymbol
            ? channel.RequestAsync("textDocument/documentSymbol", new JsonObject
            {
                ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            }, cancellationToken)
            : Task.FromResult<JsonElement?>(null);
        var foldingTask = capabilities.FoldingRange
            ? channel.RequestAsync("textDocument/foldingRange", new JsonObject
            {
                ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            }, cancellationToken)
            : Task.FromResult<JsonElement?>(null);
        await Task.WhenAll(symbolsTask, foldingTask).ConfigureAwait(false);
        var wire = Positions(document);
        var symbols = ParseSymbols(await symbolsTask.ConfigureAwait(false), document.Version, wire);
        var sourceKind = "lsp";
        var partial = !capabilities.DocumentSymbol;
        if (symbols.Count == 0 && !capabilities.DocumentSymbol)
        {
            symbols = await FallbackSymbolsAsync(document, diagnostics, cancellationToken).ConfigureAwait(false);
            if (symbols.Count > 0)
            {
                sourceKind = "lsp-fallback";
                partial = false;
            }
        }

        return new SyntaxSnapshot(
            document.Uri,
            document.Version,
            document.LanguageId,
            symbols,
            [],
            ParseFoldingRanges(await foldingTask.ConfigureAwait(false), wire),
            diagnostics,
            SourceKind: sourceKind,
            IsPartial: partial);
    }

    private async Task<IReadOnlyList<SyntaxNode>> FallbackSymbolsAsync(
        LspDocument document,
        IReadOnlyList<LspDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var wire = Positions(document);
        if (capabilities.WorkspaceSymbol)
        {
            foreach (var query in new[] { "", "*" })
            {
                var result = await channel.RequestAsync("workspace/symbol", new JsonObject { ["query"] = query }, cancellationToken)
                    .ConfigureAwait(false);
                var symbols = LspJson.Items(result)
                    .Where(item => LspDocumentUri.Normalize(LspJson.String(LspJson.Property(item, "location"), "uri") ?? string.Empty) == document.Uri)
                    .Select(item => ParseSymbolInformation(item, document.Version, wire))
                    .ToArray();
                if (symbols.Length > 0)
                    return symbols;
            }
        }

        if (!capabilities.SelectionRange)
            return [];
        var position = diagnostics.FirstOrDefault()?.Range.Start ?? LspPosition.Zero;
        var response = await channel.RequestAsync("textDocument/selectionRange", new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            ["positions"] = new JsonArray(LspJson.PositionNode(wire.ToWire(position))),
        }, cancellationToken).ConfigureAwait(false);
        var first = LspJson.Items(response).FirstOrDefault();
        return first.ValueKind == JsonValueKind.Object && SelectionNode(first, wire) is { } selection
            ? [selection]
            : [];
    }

    private static SyntaxNode? SelectionNode(JsonElement item, LspWirePositions wire)
    {
        var range = ToInternal(LspJson.Range(LspJson.Property(item, "range")), wire);
        if (range is null)
            return null;
        var parent = LspJson.Property(item, "parent");
        var children = parent is { ValueKind: JsonValueKind.Object } && SelectionNode(parent.Value, wire) is { } child
            ? new[] { child }
            : Array.Empty<SyntaxNode>();
        return new SyntaxNode(
            "selection",
            null,
            0,
            range.Value,
            range.Value,
            [],
            children,
            Role: "selection",
            Provenance: "textDocument/selectionRange");
    }

    public async Task<IReadOnlyList<SemanticToken>> GetSemanticTokensAsync(
        LspDocument document,
        CancellationToken cancellationToken = default)
    {
        if (!capabilities.SemanticTokens)
            return [];
        var result = await channel.RequestAsync("textDocument/semanticTokens/full", new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
        }, cancellationToken).ConfigureAwait(false);
        return ParseSemanticTokens(result, Positions(document));
    }

    /** 服务器声明的编码决定 character 的含义; 解析结果统一换成内部 UTF-16。 */
    private LspWirePositions Positions(LspDocument document)
        => new(document, LspPositionEncodingParser.Parse(capabilities.PositionEncoding));

    private static IReadOnlyList<SyntaxNode> ParseSymbols(
        JsonElement? result,
        int version,
        LspWirePositions wire)
    {
        var items = LspJson.Items(result);
        if (items.Count == 0)
            return [];
        return items[0].TryGetProperty("location", out _)
            ? items.Select(item => ParseSymbolInformation(item, version, wire)).ToArray()
            : items.Select(item => ParseDocumentSymbol(item, version, wire)).ToArray();
    }

    private static SyntaxNode ParseDocumentSymbol(JsonElement item, int version, LspWirePositions wire)
    {
        var range = ToInternal(LspJson.Range(LspJson.Property(item, "range")), wire) ?? EmptyRange();
        var selectionRange = ToInternal(LspJson.Range(LspJson.Property(item, "selectionRange")), wire) ?? range;
        var name = LspJson.String(item, "name") ?? string.Empty;
        return new SyntaxNode(
            name,
            LspJson.String(item, "detail"),
            LspJson.Int32(item, "kind") ?? 0,
            range,
            selectionRange,
            Tags(item),
            LspJson.Items(LspJson.Property(item, "children"))
                .Select(child => ParseDocumentSymbol(child, version, wire))
                .ToArray(),
            Role: "documentSymbol",
            IsError: false,
            DocumentVersion: version,
            Provenance: "textDocument/documentSymbol",
            Id: $"{selectionRange.Start.Line}:{selectionRange.Start.Character}|{name}");
    }

    private static SyntaxNode ParseSymbolInformation(JsonElement item, int version, LspWirePositions wire)
    {
        var location = LspJson.Property(item, "location");
        var range = ToInternal(LspJson.Range(LspJson.Property(location, "range")), wire) ?? EmptyRange();
        var name = LspJson.String(item, "name") ?? string.Empty;
        return new SyntaxNode(
            name,
            LspJson.String(item, "containerName"),
            LspJson.Int32(item, "kind") ?? 0,
            range,
            range,
            Tags(item),
            [],
            Role: "documentSymbol",
            IsError: false,
            DocumentVersion: version,
            Provenance: "textDocument/documentSymbol",
            Id: $"{range.Start.Line}:{range.Start.Character}|{name}");
    }

    private static IReadOnlyList<string> Tags(JsonElement item)
        => LspJson.Items(LspJson.Property(item, "tags"))
            .Where(tag => tag.ValueKind == JsonValueKind.Number && tag.TryGetInt32(out _))
            .Select(tag => tag.GetInt32().ToString())
            .ToArray();

    private static IReadOnlyList<FoldingRange> ParseFoldingRanges(JsonElement? result, LspWirePositions wire)
    {
        var ranges = new List<FoldingRange>();
        foreach (var item in LspJson.Items(result))
        {
            var startLine = LspJson.Int32(item, "startLine");
            var endLine = LspJson.Int32(item, "endLine");
            if (startLine is null || endLine is null)
                continue;
            ranges.Add(new FoldingRange(
                startLine.Value,
                LspJson.Int32(item, "startCharacter") is { } start
                    ? wire.FromWire(new LspPosition(startLine.Value, start)).Character
                    : null,
                endLine.Value,
                LspJson.Int32(item, "endCharacter") is { } end
                    ? wire.FromWire(new LspPosition(endLine.Value, end)).Character
                    : null,
                LspJson.String(item, "kind")));
        }

        return ranges;
    }

    private IReadOnlyList<SemanticToken> ParseSemanticTokens(JsonElement? result, LspWirePositions wire)
    {
        var data = LspJson.Items(LspJson.Property(result, "data"))
            .Where(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out _))
            .Select(item => item.GetInt32())
            .ToArray();
        if (data.Length < 5)
            return [];

        var tokens = new List<SemanticToken>(data.Length / 5);
        var line = 0;
        var character = 0;
        for (var index = 0; index + 4 < data.Length; index += 5)
        {
            var deltaLine = data[index];
            var deltaStart = data[index + 1];
            var length = data[index + 2];
            var tokenType = data[index + 3];
            var tokenModifiers = data[index + 4];
            if (deltaLine < 0 || deltaStart < 0 || length < 0)
                continue;
            if (deltaLine > 0)
            {
                line += deltaLine;
                character = deltaStart;
            }
            else
            {
                character += deltaStart;
            }

            if (character < 0)
                continue;
            var type = tokenType >= 0 && tokenType < capabilities.SemanticTokenTypes.Count
                ? capabilities.SemanticTokenTypes[tokenType]
                : "unknown";
            tokens.Add(new SemanticToken(
                wire.FromWire(new LspPosition(line, character), length),
                type,
                Modifiers(tokenModifiers)));
        }

        return tokens;
    }

    private IReadOnlyList<string> Modifiers(int mask)
    {
        var modifiers = new List<string>();
        for (var index = 0; index < capabilities.SemanticTokenModifiers.Count; index++)
        {
            if ((mask & (1 << index)) != 0)
                modifiers.Add(capabilities.SemanticTokenModifiers[index]);
        }

        return modifiers;
    }

    private static LspRange? ToInternal(LspRange? range, LspWirePositions wire)
        => range is { } value ? wire.FromWire(value) : null;

    private static LspRange EmptyRange() => new(LspPosition.Zero, LspPosition.Zero);
}
