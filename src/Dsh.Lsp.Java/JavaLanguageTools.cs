using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Java;

/** Java 的工具族: 成员、擦除与通配符、控制流、项目模型全部来自 javac。 */
public sealed class JavaLanguageTools(JavaAnalyzer analyzer, JavaFlowProvider flow) : ILanguageToolProvider
{
    private const string LanguageId = "java";

    public LanguageInfoProfile Profile => JavaProfiles.Java;

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        Tool("type_members",
            "List the members the Java type at one position declares, with accessibility, static, and each member's type.",
            ["path", "line", "character"],
            MembersAsync),
        Tool("generics",
            "Report the Java type at one position with its erasure and its type arguments, including wildcard bounds.",
            ["path", "line", "character"],
            GenericsAsync),
        Tool("flow",
            "Return the control-flow graph of the Java method enclosing a position: statements, branches and def-use.",
            ["path", "line", "character"],
            FlowAsync),
        Tool("project",
            "Report the Java project model for a file: source path, sibling sources, imports and javac release level.",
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
            TimeoutMs = (int)JavaOptions.DefaultTimeout.TotalMilliseconds,
            Disclosure = new ToolDisclosure($"lsp:{LanguageId}", $"Java {name.Replace('_', ' ')}."),
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, ToolRunContext exec)
    {
        var (expression, erasure) = await ResolveAsync(args, exec).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(expression?.Members is null or { Count: 0 }, "the position does not name a type"),
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["erasure"] = erasure,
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

    private async Task<object?> GenericsAsync(JsonElement args, ToolRunContext exec)
    {
        var (expression, erasure) = await ResolveAsync(args, exec).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(expression is null, "no type at this position"),
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["erasure"] = erasure,
            ["overloads"] = expression?.OverloadSignatures is { Count: > 0 } overloads
                ? new JsonArray(overloads.Select(overload => (JsonNode?)overload).ToArray())
                : null,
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
            ["metadata"] = LspToolSupport.Metadata(flow.Name, graph is null, graph is null ? analyzer.LastError ?? "the position is not inside a method" : null),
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
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var result = await analyzer.InvokeAsync("project", path, 0, 0, exec.Signal).ConfigureAwait(false);
        if (result is null)
            return Unavailable(analyzer.LastError);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name),
            ["project"] = new JsonObject
            {
                ["path"] = LspJson.String(result.Value, "path"),
                ["javaVersion"] = LspJson.String(result.Value, "javaVersion"),
                ["javaVendor"] = LspJson.String(result.Value, "javaVendor"),
                ["release"] = LspJson.String(result.Value, "release"),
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

    private async Task<(TypeExpression? Expression, string? Erasure)> ResolveAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return (null, null);
        var result = await analyzer.InvokeAsync(
            "type",
            path,
            range.Start.Line,
            range.Start.Character,
            exec.Signal).ConfigureAwait(false);
        if (result is null)
            return (null, null);
        return (JavaSemantics.Type(result.Value), JavaSemantics.Erasure(result.Value));
    }

    private JsonObject Metadata(bool partial, string missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial ? analyzer.LastError ?? missing : null);

    private static JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("javac-tree-api", true, reason),
        };

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, ToolRunContext exec)
        => LspToolSupport.LocateAsync(args, exec, LanguageId);
}
