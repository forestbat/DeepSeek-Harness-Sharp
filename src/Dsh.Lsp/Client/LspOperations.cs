using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Client;

/** Typed operations for navigation, highlights, rename, and code actions. */
public sealed class LspOperations(
    ILspRequestChannel channel,
    LspCapabilityProfile capabilities,
    Func<string, bool>? isSupported = null,
    Func<string, LspWirePositions?>? positionsFor = null)
{
    private bool Supported(string method) => isSupported?.Invoke(method) ?? capabilities.Supports(method);

    public async Task<IReadOnlyList<DocumentHighlightFact>> HighlightsAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken = default)
    {
        if (!Supported("textDocument/documentHighlight"))
            return [];
        var result = await channel.RequestAsync("textDocument/documentHighlight", PositionParameters(uri, position), cancellationToken)
            .ConfigureAwait(false);
        return LspJson.Items(result)
            .Select(item => new DocumentHighlightFact(
                ToInternal(uri, LspJson.Range(LspJson.Property(item, "range"))) ?? EmptyRange(),
                HighlightKind(LspJson.Int32(item, "kind"))))
            .ToArray();
    }

    public async Task<RenameTarget?> PrepareRenameAsync(
        string uri,
        LspPosition position,
        CancellationToken cancellationToken = default)
    {
        if (!Supported("textDocument/prepareRename") && !Supported("textDocument/rename"))
            return null;
        var result = await channel.RequestAsync("textDocument/prepareRename", PositionParameters(uri, position), cancellationToken)
            .ConfigureAwait(false);
        if (result is not { } value)
            return null;
        if (value.ValueKind == JsonValueKind.Object)
        {
            var range = ToInternal(uri, LspJson.Range(LspJson.Property(value, "range")));
            return range is null
                ? null
                : new RenameTarget(range.Value, LspJson.String(value, "placeholder") ?? string.Empty);
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2)
            return null;
        var positions = value.EnumerateArray().ToArray();
        return new RenameTarget(
            ToInternal(uri, new LspRange(LspJson.Position(positions[0]), LspJson.Position(positions[1]))),
            string.Empty);
    }

    public async Task<WorkspaceEditFact?> RenameAsync(
        string uri,
        LspPosition position,
        string newName,
        CancellationToken cancellationToken = default)
    {
        if (!Supported("textDocument/rename"))
            return null;
        var parameters = PositionParameters(uri, position);
        parameters["newName"] = newName;
        var result = await channel.RequestAsync("textDocument/rename", parameters, cancellationToken)
            .ConfigureAwait(false);
        return ParseWorkspaceEdit(result, positionsFor);
    }

    public async Task<IReadOnlyList<CodeActionFact>> CodeActionsAsync(
        string uri,
        LspRange range,
        IReadOnlyList<LspDiagnostic> diagnostics,
        CancellationToken cancellationToken = default)
    {
        if (!Supported("textDocument/codeAction"))
            return [];
        var context = new JsonObject
        {
            ["diagnostics"] = new JsonArray(diagnostics.Select(DiagnosticNode).ToArray()),
        };
        var result = await channel.RequestAsync("textDocument/codeAction", new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(uri),
            ["range"] = LspJson.RangeNode(positionsFor?.Invoke(uri)?.ToWire(range) ?? range),
            ["context"] = context,
        }, cancellationToken).ConfigureAwait(false);
        return ParseCodeActions(result, positionsFor);
    }

    public async Task<CodeActionFact?> ResolveCodeActionAsync(
        JsonElement action,
        CancellationToken cancellationToken = default)
    {
        if (!Supported("codeAction/resolve") || action.ValueKind != JsonValueKind.Object)
            return null;
        var result = await channel.RequestAsync(
            "codeAction/resolve",
            JsonNode.Parse(action.GetRawText()) as JsonObject,
            cancellationToken).ConfigureAwait(false);
        if (result is not { } value)
            return null;
        var items = value.ValueKind == JsonValueKind.Array
            ? value
            : JsonSerializer.SerializeToElement(new JsonArray(JsonNode.Parse(value.GetRawText())));
        return ParseCodeActions(items).FirstOrDefault();
    }

    public async Task<IReadOnlyList<WorkspaceSymbolFact>> WorkspaceSymbolsAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (!Supported("workspace/symbol"))
            return [];
        var result = await channel.RequestAsync("workspace/symbol", new JsonObject { ["query"] = query }, cancellationToken)
            .ConfigureAwait(false);
        return WorkspaceSymbols(result);
    }

    public static WorkspaceEditFact? ParseWorkspaceEdit(
        JsonElement? result,
        Func<string, LspWirePositions?>? positionsFor = null)
    {
        if (result is not { } value || value.ValueKind != JsonValueKind.Object)
            return null;
        var documents = new List<DocumentEdits>();
        if (LspJson.Property(value, "changes") is { ValueKind: JsonValueKind.Object } changes)
        {
            foreach (var property in changes.EnumerateObject())
            {
                var changeUri = LspDocumentUri.Normalize(property.Name);
                AddDocument(documents, changeUri, property.Value, positionsFor?.Invoke(changeUri));
            }
        }

        var operations = new List<WorkspaceFileOperation>();
        foreach (var change in LspJson.Items(LspJson.Property(value, "documentChanges")))
        {
            switch (LspJson.String(change, "kind"))
            {
                case "create":
                    if (LspJson.String(change, "uri") is { } createUri)
                        operations.Add(new WorkspaceFileOperation(
                            WorkspaceFileOperationKind.Create,
                            LspDocumentUri.Normalize(createUri),
                            Overwrite: OptionBool(change, "overwrite"),
                            IgnoreIfExists: OptionBool(change, "ignoreIfExists")));
                    continue;
                case "rename":
                    if (LspJson.String(change, "oldUri") is { } oldUri && LspJson.String(change, "newUri") is { } newUri)
                        operations.Add(new WorkspaceFileOperation(
                            WorkspaceFileOperationKind.Rename,
                            LspDocumentUri.Normalize(oldUri),
                            LspDocumentUri.Normalize(newUri),
                            OptionBool(change, "overwrite"),
                            OptionBool(change, "ignoreIfExists")));
                    continue;
                case "delete":
                    if (LspJson.String(change, "uri") is { } deleteUri)
                        operations.Add(new WorkspaceFileOperation(
                            WorkspaceFileOperationKind.Delete,
                            LspDocumentUri.Normalize(deleteUri),
                            IgnoreIfExists: OptionBool(change, "ignoreIfExists")));
                    continue;
            }

            var uri = LspJson.String(LspJson.Property(change, "textDocument"), "uri") is { } documentUri ? LspDocumentUri.Normalize(documentUri) : null;
            if (uri is not null)
                AddDocument(
                    documents,
                    uri,
                    LspJson.Property(change, "edits"),
                    positionsFor?.Invoke(uri),
                    LspJson.Int32(LspJson.Property(change, "textDocument"), "version"));
        }

        return documents.Count == 0 && operations.Count == 0 ? null : new WorkspaceEditFact(documents, operations);
    }

    public static IReadOnlyList<CodeActionFact> ParseCodeActions(
        JsonElement? result,
        Func<string, LspWirePositions?>? positionsFor = null)
        => LspJson.Items(result)
            .Select(item => new CodeActionFact(
                LspJson.String(item, "title") ?? string.Empty,
                LspJson.String(item, "kind"),
                LspJson.Boolean(item, "isPreferred"),
                LspJson.Boolean(item, "disabled"),
                LspJson.String(LspJson.Property(item, "disabled"), "reason"),
                ParseWorkspaceEdit(LspJson.Property(item, "edit"), positionsFor),
                LspJson.Property(item, "data"),
                item.Clone(),
                ParseCommand(LspJson.Property(item, "command"))))
            .Where(action => action.Title.Length > 0)
            .ToArray();

    public static IReadOnlyList<WorkspaceSymbolFact> WorkspaceSymbols(
        JsonElement? result,
        Func<string, LspWirePositions?>? positionsFor = null)
        => LspJson.Items(result)
            .Select(item =>
            {
                var location = LspJson.Property(item, "location");
                var uri = LspJson.String(location, "uri") is { } reportedUri ? LspDocumentUri.Normalize(reportedUri) : null;
                var range = LspJson.Range(LspJson.Property(location, "range")) is { } reported
                    ? positionsFor?.Invoke(uri ?? string.Empty)?.FromWire(reported) ?? reported
                    : (LspRange?)null;
                return uri is null || range is null
                    ? null
                    : new WorkspaceSymbolFact(
                        LspJson.String(item, "name") ?? string.Empty,
                        LspSymbolKinds.Name(LspJson.Int32(item, "kind") ?? 0),
                        LspJson.String(item, "containerName"),
                        uri,
                        range.Value);
            })
            .Where(symbol => symbol is not null)
            .Select(symbol => symbol!)
            .ToArray();

    private static void AddDocument(
        List<DocumentEdits> documents,
        string uri,
        JsonElement? edits,
        LspWirePositions? positions,
        int? version = null)
    {
        var textEdits = LspJson.Items(edits)
            .Select(edit => new TextEditFact(
                LspJson.Range(LspJson.Property(edit, "range")) is { } reported
                    ? positions?.FromWire(reported) ?? reported
                    : EmptyRange(),
                LspJson.String(edit, "newText") ?? string.Empty))
            .ToArray();
        if (textEdits.Length > 0)
            documents.Add(new DocumentEdits(uri, textEdits, version));
    }

    private static bool OptionBool(JsonElement change, string name)
        => LspJson.Boolean(LspJson.Property(change, "options"), name);

    private static CommandFact? ParseCommand(JsonElement? command)
    {
        if (command is not { ValueKind: JsonValueKind.Object } value)
            return null;
        var name = LspJson.String(value, "command");
        return name is null
            ? null
            : new CommandFact(
                LspJson.String(value, "title") ?? name,
                name,
                LspJson.Property(value, "arguments"));
    }

    private static JsonObject DiagnosticNode(LspDiagnostic diagnostic)
    {
        var node = new JsonObject
        {
            ["range"] = LspJson.RangeNode(diagnostic.Range),
            ["message"] = diagnostic.Message,
        };
        if (diagnostic.Severity is { } severity)
            node["severity"] = (int)severity;
        if (diagnostic.Code is { } code)
            node["code"] = code;
        if (diagnostic.Source is { } source)
            node["source"] = source;
        return node;
    }

    /** 出站位置按服务器声明的编码换算; 没有换算器时按 utf-16 原样发。 */
    private JsonObject PositionParameters(string uri, LspPosition position)
        => new()
        {
            ["textDocument"] = LspJson.TextDocumentNode(uri),
            ["position"] = LspJson.PositionNode(ToWire(uri, position)),
        };

    private LspPosition ToWire(string uri, LspPosition position)
        => positionsFor?.Invoke(uri)?.ToWire(position) ?? position;

    private LspRange ToInternal(string uri, LspRange range)
        => positionsFor?.Invoke(uri)?.FromWire(range) ?? range;

    private LspRange? ToInternal(string uri, LspRange? range)
        => range is { } value ? ToInternal(uri, value) : null;

    private static string HighlightKind(int? kind) => kind switch
    {
        1 => "text",
        2 => "read",
        3 => "write",
        _ => "unknown",
    };

    private static LspRange EmptyRange() => new(LspPosition.Zero, LspPosition.Zero);
}
