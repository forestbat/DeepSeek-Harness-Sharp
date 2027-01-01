using System.Text.Json;
using System.Text.Json.Nodes;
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

    private const string Coordinates = LspToolSupport.CoordinateDescription;

    public LanguageInfoProfile Profile => JavaProfiles.Java;

    public IReadOnlyList<LspTool> CreateTools() =>
    [
        Tool("type_members",
            "List the members the Java type at one position declares, with accessibility, static, and each member's type. "
                + "Pass depth>1 to expand member types; the default lists this type's own members and renders member types by name. " + Coordinates,
            ["path", "line"],
            MembersAsync),
        Tool("generics",
            "Report the Java type at one position with its erasure and its type arguments, including wildcard bounds. " + Coordinates,
            ["path", "line"],
            GenericsAsync),
        Tool("flow",
            "Return the control-flow graph of the Java method enclosing a position: statements, branches and def-use. " + Coordinates,
            ["path", "line"],
            FlowAsync),
        Tool("project",
            "Report the Java project model for a file: source path, sibling file and import counts, and javac release level. "
                + "Pass detail=true to list every sibling source and import.",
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
        {
            properties["line"] = LspToolSupport.LineParameter();
            properties["character"] = LspToolSupport.CharacterParameter();
        }
        if (name == "type_members")
        {
            properties["depth"] = LspToolSupport.NumberParameter("How many member levels to expand (default 1): 1 lists this type's own members and renders member types by name only.");
            properties["limit"] = LspToolSupport.NumberParameter($"Page size (default {LspToolSupport.DefaultPageLimit}).");
            properties["cursor"] = LspToolSupport.CursorParameter();
        }
        if (name == "project")
            properties["detail"] = LspToolSupport.BooleanParameter("List every sibling source and import; false reports only their counts.");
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
        var depth = Math.Max(1, LspToolSupport.Int(args, "depth", 1));
        var (expression, erasure) = await ResolveAsync(args, call, depth).ConfigureAwait(false);
        var members = expression?.Members;
        // 坐标上本来就没有类型时, 空成员表说的是"这个位置没有类型", 与"这个类型没有成员"不是一回事。
        var metadata = expression is null
            ? Metadata(true, "no type at this position: pass a position on a type declaration")
            : Metadata(members is null, members is null
                ? "the position names no type"
                : members.Count == 0 ? "the type at this position declares no members" : null);
        var response = new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = metadata,
            // 成员单独列在 members 里: type 只给类型摘要, 不再把同一张表塞两遍。
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression with { Members = null }),
            ["erasure"] = erasure,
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

    private async Task<object?> GenericsAsync(JsonElement args, LspToolCall call)
    {
        var (expression, erasure) = await ResolveAsync(args, call).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(expression is null, expression is null ? "no type at this position" : null),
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

    private async Task<object?> FlowAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var graph = await flow.BuildAsync(document, range, call.Signal).ConfigureAwait(false);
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

    private async Task<object?> ProjectAsync(JsonElement args, LspToolCall call)
    {
        var (document, _) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return Unavailable("the document is not on disk");
        var result = await analyzer.InvokeAsync("project", path, 0, 0, call.Signal).ConfigureAwait(false);
        if (result is null)
            return Unavailable(analyzer.LastError);
        var detail = LspToolSupport.Bool(args, "detail");
        var files = LspJson.Items(LspJson.Property(result.Value, "files"))
            .Where(file => file.ValueKind == JsonValueKind.String)
            .Select(file => file.GetString()!)
            .ToArray();
        var imports = LspJson.Items(LspJson.Property(result.Value, "imports"))
            .Where(imported => imported.ValueKind == JsonValueKind.String)
            .Select(imported => imported.GetString()!)
            .ToArray();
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
                ["fileCount"] = files.Length,
                ["importCount"] = imports.Length,
                ["files"] = detail ? new JsonArray(files.Select(file => (JsonNode?)file).ToArray()) : null,
                ["imports"] = detail ? new JsonArray(imports.Select(imported => (JsonNode?)imported).ToArray()) : null,
            },
        };
    }

    private async Task<(TypeExpression? Expression, string? Erasure)> ResolveAsync(JsonElement args, LspToolCall call, int depth = 0)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = JavaSemantics.PathOf(document);
        if (path is null)
            return (null, null);
        var result = await analyzer.InvokeAsync(
            "type",
            path,
            range.Start.Line,
            range.Start.Character,
            call.Signal,
            depth).ConfigureAwait(false);
        if (result is null)
            return (null, null);
        return (JavaSemantics.Type(result.Value), JavaSemantics.Erasure(result.Value));
    }

    private JsonObject Metadata(bool partial, string? missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial && analyzer.LastError is { } error ? error : missing);

    private static JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("javac-tree-api", true, reason),
        };

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, LspToolCall call)
        => LspToolSupport.LocateAsync(args, call, LanguageId);
}
