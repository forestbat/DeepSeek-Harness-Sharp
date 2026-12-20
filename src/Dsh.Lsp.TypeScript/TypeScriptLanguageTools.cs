using System.Text.Json;
using System.Text.Json.Nodes;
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

    private const string Coordinates = LspToolSupport.CoordinateDescription;

    public IReadOnlyList<LspTool> CreateTools() =>
    [
        Tool("type_members",
            $"List the members of the {languageId} type at one position: property, method, getter/setter, optionality and each member's type. "
                + "Pass depth>1 to expand member types; the default lists this type's own members and renders member types by name. " + Coordinates,
            ["path", "line"],
            MembersAsync,
            "type members"),
        Tool("signatures",
            $"List the call signatures of the {languageId} symbol at one position with parameter and return types. " + Coordinates,
            ["path", "line"],
            SignaturesAsync,
            "call signatures"),
        Tool("narrowing",
            $"Report the declared type of the {languageId} symbol at one position next to the type control-flow analysis narrows it to there. " + Coordinates,
            ["path", "line"],
            NarrowingAsync,
            "flow narrowing"),
        Tool("flow",
            $"Return the control-flow graph for the {languageId} function enclosing a position: blocks, branches, loops, returns, exceptions and def-use. " + Coordinates,
            ["path", "line", "end_line", "end_character"],
            FlowAsync,
            "control flow"),
        Tool("project",
            $"Report the {languageId} project model for a file: tsconfig path, compiler options, project file count and project references. "
                + "Pass detail=true to list every project file.",
            ["path"],
            ProjectAsync,
            "project model"),
    ];

    private LspTool Tool(
        string name,
        string description,
        IReadOnlyList<string> parameters,
        Func<JsonElement, LspToolCall, Task<object?>> execute,
        string disclosure)
    {
        var properties = new JsonObject
        {
            ["path"] = LspToolSupport.PathParameter(),
            ["root"] = LspToolSupport.RootParameter(),
        };
        if (parameters.Contains("line"))
            properties["line"] = LspToolSupport.LineParameter();
        properties["character"] = LspToolSupport.CharacterParameter();
        if (name == "type_members")
        {
            properties["depth"] = LspToolSupport.NumberParameter("How many member levels to expand (default 1): 1 lists this type's own members and renders member types by name only.");
            properties["limit"] = LspToolSupport.NumberParameter($"Page size (default {LspToolSupport.DefaultPageLimit}).");
            properties["cursor"] = LspToolSupport.CursorParameter();
        }
        if (name == "project")
            properties["detail"] = LspToolSupport.BooleanParameter("List every project file; false reports only the count.");
        if (parameters.Contains("end_line"))
            properties["end_line"] = LspToolSupport.LineParameter("1-based last line of the range.");
        if (parameters.Contains("end_character"))
            properties["end_character"] = LspToolSupport.CharacterParameter("1-based last UTF-16 column of the range.");
        return new LspTool
        {
            Name = $"{languageId}_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Execute = execute,
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, LspToolCall call)
    {
        var depth = Math.Max(1, LspToolSupport.Int(args, "depth", 1));
        var (expression, error, metadata) = await ResolveAsync(args, call, "type", depth).ConfigureAwait(false);
        var members = expression?.Members;
        // 坐标上本来就没有类型时, 空成员表说的是"这个位置没有类型", 与"这个类型没有成员"不是一回事。
        if (expression is not null)
        {
            metadata = WithMissing(metadata, members is null
                ? error ?? "no type at this position: pass a position on a type name"
                : members.Count == 0 ? "the type at this position declares no members" : null);
        }
        var response = new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = metadata,
            // 成员单独列在 members 里: type 只给类型摘要, 不再把同一张表塞两遍。
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression with { Members = null }),
        };
        LspToolSupport.AddPage(
            response,
            metadata,
            args,
            "members",
            members ?? [],
            member => new JsonObject
            {
                ["name"] = member.Name,
                ["kind"] = member.Kind,
                ["type"] = member.Type is { } type ? LspTypeRenderer.Expression(type) : null,
            },
            LspToolSupport.DefaultPageLimit);
        return response;
    }

    private async Task<object?> SignaturesAsync(JsonElement args, LspToolCall call)
    {
        var (expression, _, metadata) = await ResolveAsync(args, call, "type").ConfigureAwait(false);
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

    private async Task<object?> NarrowingAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("narrowing", path, line, character, call.Signal)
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

    private async Task<object?> FlowAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync("flow", path, line, character, call.Signal)
            .ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = Metadata(analyzer.Name, result is null, analyzer.LastError, "the position is not inside a function"),
            ["flow"] = result is null ? null : Flow(result.Value),
        };
    }

    private async Task<object?> ProjectAsync(JsonElement args, LspToolCall call)
    {
        var (document, _) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var result = await analyzer.InvokeAsync("project", path, 0, 0, call.Signal).ConfigureAwait(false);
        if (result is null)
            return Unavailable(analyzer.LastError);
        var options = LspJson.Property(result.Value, "compilerOptions");
        var detail = LspToolSupport.Bool(args, "detail");
        var files = LspJson.Items(LspJson.Property(result.Value, "files"))
            .Where(file => file.ValueKind == JsonValueKind.String)
            .Select(file => file.GetString()!)
            .ToArray();
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, options is null, options is null ? "no tsconfig.json next to this file" : null),
            ["project"] = new JsonObject
            {
                ["path"] = LspJson.String(result.Value, "path"),
                ["compilerOptions"] = options is null ? null : JsonNode.Parse(options.Value.GetRawText()),
                ["fileCount"] = files.Length,
                ["files"] = detail ? new JsonArray(files.Select(file => (JsonNode?)file).ToArray()) : null,
                ["projectReferences"] = new JsonArray(LspJson.Items(LspJson.Property(result.Value, "projectReferences"))
                    .Where(reference => reference.ValueKind == JsonValueKind.String)
                    .Select(reference => (JsonNode?)reference.GetString())
                    .ToArray()),
            },
        };
    }

    /** 失败原因单独带出来: 空结果要说清是"位置不对"还是"这个类型真的没有成员"。 */
    private async Task<(TypeExpression? Expression, string? Error, JsonObject Metadata)> ResolveAsync(
        JsonElement args,
        LspToolCall call,
        string kind,
        int depth = 0)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = TypeScriptSemantics.PathOf(document);
        if (path is null)
            return (null, "the document is not on disk", LspToolSupport.Metadata(analyzer.Name, true, "the document is not on disk"));
        var (line, character) = (range.Start.Line, range.Start.Character);
        var result = await analyzer.InvokeAsync(kind, path, line, character, call.Signal, depth).ConfigureAwait(false);
        var expression = result is null ? null : TypeScriptSemantics.Type(result.Value);
        var error = expression is null ? analyzer.LastError ?? "no compiler type for this position" : null;
        return (expression, error, LspToolSupport.Metadata(analyzer.Name, expression is null, error));
    }

    /** 已经算出的失败原因优先: 那才是"为什么这里是空的"。 */
    private static JsonObject WithMissing(JsonObject metadata, string? missing)
    {
        metadata["missing"] = missing;
        return metadata;
    }

    private JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = languageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, reason),
        };

    private static JsonObject Metadata(string source, bool partial, string? error, string fallback)
        => LspToolSupport.Metadata(source, partial, error ?? (partial ? fallback : null));

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, LspToolCall call)
        => LspToolSupport.LocateAsync(args, call, "typescript");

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
