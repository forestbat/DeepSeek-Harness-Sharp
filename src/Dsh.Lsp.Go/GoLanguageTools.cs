using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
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

    public LanguageInfoProfile Profile => GoProfiles.Go;

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        Tool("type_members",
            "List the fields or methods of the Go type at one position, including embedded fields and each member's type.",
            ["path", "line", "character"],
            MembersAsync),
        Tool("conversions",
            "List the types the Go value at one position converts to, judged by go/types ConvertibleTo.",
            ["path", "line", "character"],
            ConversionsAsync),
        Tool("flow",
            "Return the golang.org/x/tools control-flow graph for the Go function enclosing a position: basic blocks, branches and def-use.",
            ["path", "line", "character"],
            FlowAsync),
        Tool("project",
            "Report the Go package model for a file: import path, module, compiled files, imports and language version.",
            ["path"],
            ProjectAsync),
    ];

    private static ToolDefinition Tool(
        string name,
        string description,
        IReadOnlyList<string> parameters,
        Func<JsonElement, ToolRunContext, Task<object?>> execute)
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
        return new ToolDefinition
        {
            Name = $"{LanguageId}_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Output = LspToolSupport.Output(),
            Execute = execute,
            IsConcurrencySafe = _ => true,
            TimeoutMs = (int)GoOptions.DefaultTimeout.TotalMilliseconds,
            Disclosure = new ToolDisclosure($"lsp:{LanguageId}", $"Go {name.Replace('_', ' ')}."),
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var expression = await ResolveAsync(document, range, exec).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(expression?.Members is null or { Count: 0 }, "the position does not name a type"),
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

    private async Task<object?> ConversionsAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var expression = await ResolveAsync(document, range, exec).ConfigureAwait(false);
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

    private async Task<object?> FlowAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var graph = await flow.BuildAsync(document, range, exec.Signal).ConfigureAwait(false);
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

    private async Task<object?> ProjectAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return new JsonObject
            {
                ["languageId"] = LanguageId,
                ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, "the document is not on disk"),
            };
        var result = await analyzer.InvokeAsync("project", path, 0, 0, exec.Signal).ConfigureAwait(false);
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

    private async Task<TypeExpression?> ResolveAsync(LspDocument document, LspRange range, ToolRunContext exec)
    {
        var path = GoSemantics.PathOf(document);
        if (path is null)
            return null;
        var result = await analyzer.InvokeAsync(
            "type",
            path,
            range.Start.Line,
            SourceColumns.ToBytes(document, range.Start),
            exec.Signal).ConfigureAwait(false);
        return result is null ? null : GoSemantics.Type(result.Value);
    }

    private JsonObject Metadata(bool partial, string missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial ? analyzer.LastError ?? missing : null);

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, ToolRunContext exec)
        => LspToolSupport.LocateAsync(args, exec, LanguageId);
}
