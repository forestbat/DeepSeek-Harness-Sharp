using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Go;

/** Go 的工具族: 成员、转换、控制流、包模型全部来自 go/types 与 go/cfg。 */
public sealed class GoLanguageTools(GoAnalyzer analyzer, GoFlowProvider flow) : ILanguageToolProvider
{
    private const string LanguageId = "go";

    private const string Coordinates = LspToolSupport.CoordinateDescription;

    public LanguageInfoProfile Profile => GoProfiles.Go;

    public IReadOnlyList<LspTool> CreateTools() =>
    [
        Tool("type_members",
            "List the fields or methods of the Go type at one position, including embedded fields and each member's type. " + Coordinates,
            ["path", "line"],
            MembersAsync),
        Tool("conversions",
            "List the types the Go value at one position converts to, judged by go/types ConvertibleTo. " + Coordinates,
            ["path", "line"],
            ConversionsAsync),
        Tool("flow",
            "Return the golang.org/x/tools control-flow graph for the Go function enclosing a position: basic blocks, branches and def-use. " + Coordinates,
            ["path", "line"],
            FlowAsync),
        Tool("project",
            "Report the Go package model for a file: import path, module, compiled files, imports and language version.",
            ["path"],
            ProjectAsync),
    ];

    private static LspTool Tool(
        string name,
        string description,
        IReadOnlyList<string> parameters,
        Func<JsonElement, LspToolCall, Task<object?>> execute)
    {
        var properties = new JsonObject
        {
            ["path"] = LspToolSupport.PathParameter(),
            ["root"] = LspToolSupport.RootParameter(),
        };
        if (parameters.Contains("line"))
            properties["line"] = LspToolSupport.LineParameter();
        properties["character"] = LspToolSupport.CharacterParameter();
        return new LspTool
        {
            Name = $"{LanguageId}_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Execute = execute,
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var expression = await ResolveAsync(document, range, call).ConfigureAwait(false);
        var members = expression?.Members;
        // 坐标上本来就没有类型时, 空成员表说的是"这个位置没有类型", 与"这个类型没有成员"不是一回事。
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = expression is null
                ? Metadata(true, $"no type resolved at line {range.Start.Line + 1} character {range.Start.Character + 1}")
                : Metadata(members is null || members.Count == 0, members is null
                    ? "the position names no type"
                    : members.Count == 0 ? "the type at this position declares no members" : null),
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["members"] = members is { Count: > 0 }
                ? new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["name"] = member.Name,
                    ["kind"] = member.Kind,
                    ["type"] = member.Type is { } type ? LspTypeRenderer.Expression(type) : null,
                }).ToArray())
                : null,
        };
    }

    private async Task<object?> ConversionsAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var expression = await ResolveAsync(document, range, call).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(expression?.Conversions is null or { Count: 0 }, "no type this value converts to"),
            ["type"] = expression?.Display,
            ["conversions"] = expression?.Conversions is { Count: > 0 } conversions
                ? new JsonArray(conversions.Select(conversion => (JsonNode?)conversion).ToArray())
                : null,
        };
    }

    private async Task<object?> FlowAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var graph = await flow.BuildAsync(document, range, call.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(flow.Name, graph is null, graph is null ? analyzer.LastError ?? "the position is not inside a function" : null),
            ["flow"] = graph is null
                ? null
                : new JsonObject
                {
                    ["entry"] = graph.Entry,
                    ["exit"] = graph.Exit,
                    ["nodes"] = new JsonArray(graph.Nodes.Select(node => (JsonNode?)new JsonObject
                    {
                        ["id"] = node.Id,
                        ["kind"] = node.Kind,
                        ["operations"] = node.Operations is { Count: > 0 } operations
                            ? new JsonArray(operations.Select(operation => (JsonNode?)LspToolSupport.Range(operation.Range)).ToArray())
                            : null,
                    }).ToArray()),
                    ["edges"] = new JsonArray(graph.Edges.Select(edge => (JsonNode?)new JsonObject
                    {
                        ["from"] = edge.From,
                        ["to"] = edge.To,
                        ["kind"] = edge.Kind,
                    }).ToArray()),
                    ["variables"] = graph.Variables is { Count: > 0 } variables
                        ? new JsonArray(variables.Select(variable => (JsonNode?)new JsonObject
                        {
                            ["name"] = variable.Name,
                            ["definitions"] = new JsonArray(variable.Definitions.Select(definition => (JsonNode?)LspToolSupport.Range(definition)).ToArray()),
                            ["uses"] = new JsonArray(variable.Uses.Select(use => (JsonNode?)LspToolSupport.Range(use)).ToArray()),
                        }).ToArray())
                        : null,
                },
        };
    }

    private async Task<object?> ProjectAsync(JsonElement args, LspToolCall call)
    {
        var (document, _) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return new JsonObject
            {
                ["languageId"] = LanguageId,
                ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, "the document is not on disk"),
            };
        var result = await analyzer.InvokeAsync("project", path, 0, 0, call.Signal).ConfigureAwait(false);
        if (result is null)
            return new JsonObject
            {
                ["languageId"] = LanguageId,
                ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, analyzer.LastError),
            };
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name),
            ["project"] = new JsonObject
            {
                ["path"] = LspJson.String(result.Value, "path"),
                ["package"] = LspJson.String(result.Value, "package"),
                ["importPath"] = LspJson.String(result.Value, "package"),
                ["module"] = LspJson.String(result.Value, "module"),
                ["goVersion"] = LspJson.String(result.Value, "goVersion"),
                ["files"] = new JsonArray(LspJson.Items(LspJson.Property(result.Value, "files"))
                    .Where(file => file.ValueKind == JsonValueKind.String)
                    .Select(file => (JsonNode?)file.GetString())
                    .ToArray()),
                ["imports"] = new JsonArray(LspJson.Items(LspJson.Property(result.Value, "imports"))
                    .Where(imported => imported.ValueKind == JsonValueKind.String)
                    .Select(imported => (JsonNode?)imported.GetString())
                    .ToArray()),
            },
        };
    }

    private async Task<TypeExpression?> ResolveAsync(LspDocument document, LspRange range, LspToolCall call)
    {
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return null;
        var result = await analyzer.InvokeAsync(
            "type",
            path,
            range.Start.Line,
            SourceColumns.ToBytes(document, range.Start),
            call.Signal).ConfigureAwait(false);
        return result is null ? null : GoSemantics.Type(result.Value);
    }

    private JsonObject Metadata(bool partial, string? missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial ? analyzer.LastError ?? missing : null);

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, LspToolCall call)
        => LspToolSupport.LocateAsync(args, call, LanguageId);
}
