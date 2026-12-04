using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.TypeScript;

/**
 * TypeScript 的工具族: 类型、签名、收窄、控制流、tsconfig 全部来自 TypeScript 编译器。
 *
 * 同一个引擎服务两门语言, 所以按语言实例化两次, 工具名带语言前缀。
 */
public sealed class TypeScriptLanguageTools(
    string languageId,
    LanguageInfoProfile profile,
    TypeScriptAnalyzer analyzer) : ILanguageToolProvider
{
    public LanguageInfoProfile Profile => profile;

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        Tool("type_members",
            $"List the members of the {languageId} type at one position: property, method, getter/setter, optionality and each member's type.",
            ["path", "line", "character"],
            MembersAsync,
            "type members"),
        Tool("signatures",
            $"List the call signatures of the {languageId} symbol at one position with parameter and return types.",
            ["path", "line", "character"],
            SignaturesAsync,
            "call signatures"),
        Tool("narrowing",
            $"Report the declared type of the {languageId} symbol at one position next to the type control-flow analysis narrows it to there.",
            ["path", "line", "character"],
            NarrowingAsync,
            "flow narrowing"),
        Tool("flow",
            $"Return the control-flow graph for the {languageId} function enclosing a position: blocks, branches, loops, returns, exceptions and def-use.",
            ["path", "line", "character", "end_line", "end_character"],
            FlowAsync,
            "control flow"),
        Tool("project",
            $"Report the {languageId} project model for a file: tsconfig path, compiler options, files and project references.",
            ["path"],
            ProjectAsync,
            "project model"),
    ];

    private ToolDefinition Tool(
        string name,
        string description,
        IReadOnlyList<string> parameters,
        Func<JsonElement, ToolRunContext, Task<object?>> execute,
        string disclosure)
    {
        var properties = new JsonObject
        {
            ["path"] = LspToolSupport.PathParameter(),
            ["root"] = LspToolSupport.RootParameter(),
        };
        if (parameters.Contains("line"))
            properties["line"] = LspToolSupport.LineParameter();
        if (parameters.Contains("character"))
            properties["character"] = LspToolSupport.CharacterParameter();
        if (parameters.Contains("end_line"))
            properties["end_line"] = LspToolSupport.LineParameter("1-based last line of the range.");
        if (parameters.Contains("end_character"))
            properties["end_character"] = LspToolSupport.CharacterParameter("1-based last UTF-16 column of the range.");
        return new ToolDefinition
        {
            Name = $"{languageId}_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Output = LspToolSupport.Output(),
            Execute = execute,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure($"lsp:{languageId}", $"{languageId} {disclosure}."),
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, ToolRunContext exec)
    {
        var (expression, metadata) = await ResolveAsync(args, exec, "type").ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = metadata,
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["members"] = expression?.Members is { Count: > 0 } members
                ? new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["name"] = member.Name,
                    ["kind"] = member.Kind,
                    ["type"] = member.Type is { } type ? LspTypeRenderer.Expression(type) : null,
                }).ToArray())
                : null,
        };
    }

    private async Task<object?> SignaturesAsync(JsonElement args, ToolRunContext exec)
    {
        var (expression, metadata) = await ResolveAsync(args, exec, "type").ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = metadata,
            ["type"] = expression?.Display,
            ["signatures"] = expression?.OverloadSignatures is { Count: > 0 } signatures
                ? new JsonArray(signatures.Select(signature => (JsonNode?)signature).ToArray())
                : null,
        };
    }

    private async Task<object?> NarrowingAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("narrowing", path, line, character, exec.Signal)
            .ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = Metadata(analyzer.Name, result is null, analyzer.LastError, "the position does not name a variable"),
            ["symbol"] = result is null ? null : LspJson.String(result.Value, "symbol"),
            ["declared"] = result is null ? null : LspJson.String(result.Value, "declared"),
            ["narrowed"] = result is null ? null : LspJson.String(result.Value, "narrowed"),
            ["changed"] = result is not null && LspJson.Boolean(result.Value, "changed"),
        };
    }

    private async Task<object?> FlowAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("flow", path, line, character, exec.Signal)
            .ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = Metadata(analyzer.Name, result is null, analyzer.LastError, "the position is not inside a function"),
            ["flow"] = result is null ? null : Flow(result.Value),
        };
    }

    private async Task<object?> ProjectAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var result = await analyzer.InvokeAsync("project", path, 0, 0, exec.Signal).ConfigureAwait(false);
        if (result is null)
            return Unavailable(analyzer.LastError);
        var options = LspJson.Property(result.Value, "compilerOptions");
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, options is null, options is null ? "no tsconfig.json next to this file" : null),
            ["project"] = new JsonObject
            {
                ["path"] = LspJson.String(result.Value, "path"),
                ["compilerOptions"] = options is null ? null : JsonNode.Parse(options.Value.GetRawText()),
                ["files"] = new JsonArray(LspJson.Items(LspJson.Property(result.Value, "files"))
                    .Where(file => file.ValueKind == JsonValueKind.String)
                    .Select(file => (JsonNode?)file.GetString())
                    .ToArray()),
                ["projectReferences"] = new JsonArray(LspJson.Items(LspJson.Property(result.Value, "projectReferences"))
                    .Where(reference => reference.ValueKind == JsonValueKind.String)
                    .Select(reference => (JsonNode?)reference.GetString())
                    .ToArray()),
            },
        };
    }

    private async Task<(TypeExpression? Expression, JsonObject Metadata)> ResolveAsync(
        JsonElement args,
        ToolRunContext exec,
        string kind)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return (null, LspToolSupport.Metadata(analyzer.Name, true, "the document is not on disk"));
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync(kind, path, line, character, exec.Signal).ConfigureAwait(false);
        var expression = result is null ? null : TypeScriptSemantics.Type(result.Value);
        return (expression, LspToolSupport.Metadata(
            analyzer.Name,
            expression is null,
            expression is null ? analyzer.LastError ?? "no compiler type for this position" : null));
    }

    private JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = languageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, reason),
        };

    private static JsonObject Metadata(string source, bool partial, string? error, string fallback)
        => LspToolSupport.Metadata(source, partial, error ?? (partial ? fallback : null));

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, ToolRunContext exec)
        => LspToolSupport.LocateAsync(args, exec, "typescript");

    private static JsonObject Flow(JsonElement element)
        => new()
        {
            ["entry"] = LspJson.Int32(element, "entry"),
            ["exit"] = LspJson.Int32(element, "exit"),
            ["nodes"] = new JsonArray(LspJson.Items(LspJson.Property(element, "nodes"))
                .Select(node => (JsonNode?)new JsonObject
                {
                    ["id"] = LspJson.Int32(node, "id"),
                    ["kind"] = LspJson.String(node, "kind"),
                    ["operations"] = new JsonArray(LspJson.Items(LspJson.Property(node, "operations"))
                        .Select(operation => (JsonNode?)new JsonObject
                        {
                            ["kind"] = LspJson.String(operation, "kind"),
                            ["range"] = LspJson.Range(LspJson.Property(operation, "range")) is { } range
                                ? LspToolSupport.Range(range)
                                : null,
                        }).ToArray()),
                }).ToArray()),
            ["edges"] = new JsonArray(LspJson.Items(LspJson.Property(element, "edges"))
                .Select(edge => (JsonNode?)new JsonObject
                {
                    ["from"] = LspJson.Int32(edge, "from"),
                    ["to"] = LspJson.Int32(edge, "to"),
                    ["kind"] = LspJson.String(edge, "kind"),
                }).ToArray()),
            ["variables"] = new JsonArray(LspJson.Items(LspJson.Property(element, "variables"))
                .Select(variable => (JsonNode?)new JsonObject
                {
                    ["name"] = LspJson.String(variable, "name"),
                    ["definitions"] = new JsonArray(LspJson.Items(LspJson.Property(variable, "definitions"))
                        .Select(range => (JsonNode?)(LspJson.Range(range) is { } value ? LspToolSupport.Range(value) : null))
                        .ToArray()),
                    ["uses"] = new JsonArray(LspJson.Items(LspJson.Property(variable, "uses"))
                        .Select(range => (JsonNode?)(LspJson.Range(range) is { } value ? LspToolSupport.Range(value) : null))
                        .ToArray()),
                }).ToArray()),
        };
}
