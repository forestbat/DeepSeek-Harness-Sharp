using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Clang;

/** C / C++ 的 C 档工具族: 成员、去糖类型、控制流、编译参数全部来自 clang。 */
public sealed class ClangLanguageTools(
    string languageId,
    LanguageInfoProfile profile,
    ClangAnalyzer analyzer,
    ClangFlowProvider flow) : ILanguageToolProvider
{
    public LanguageInfoProfile Profile => profile;

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        Tool("type_members",
            $"List the fields and methods the {languageId} record at one position declares, with access level and each member's type.",
            ["path", "line", "character"],
            MembersAsync),
        Tool("types",
            $"Report the {languageId} type at one position: clang's qualType, the desugared type behind typedefs, and pointer or reference shape.",
            ["path", "line", "character"],
            TypesAsync),
        Tool("flow",
            $"Return the statement-level control-flow graph of the {languageId} function enclosing a position, with def-use from the AST.",
            ["path", "line", "character"],
            FlowAsync),
        Tool("declarations",
            $"List every {languageId} declaration in a file with its nesting, kind and access level.",
            ["path"],
            DeclarationsAsync),
    ];

    private ToolDefinition Tool(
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
            Name = $"{languageId}_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Output = LspToolSupport.Output(),
            Execute = execute,
            IsConcurrencySafe = _ => true,
            TimeoutMs = (int)ClangOptions.DefaultTimeout.TotalMilliseconds,
            Disclosure = new ToolDisclosure($"lsp:{languageId}", $"{languageId} {name.Replace('_', ' ')}."),
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, ToolRunContext exec)
    {
        var (expression, node) = await ResolveAsync(args, exec).ConfigureAwait(false);
        var record = node is null ? null : ClangSemantics.Find(node, candidate => candidate.Children.Count > 0);
        var members = record is null ? [] : ClangSemantics.Members(record);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = Metadata(members.Count == 0, "the position does not name a record"),
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["members"] = members.Count == 0
                ? null
                : new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["name"] = member.Name,
                    ["kind"] = member.Kind,
                    ["type"] = member.Type is { } type ? LspTypeRenderer.Expression(type) : null,
                }).ToArray()),
        };
    }

    private async Task<object?> TypesAsync(JsonElement args, ToolRunContext exec)
    {
        var (expression, node) = await ResolveAsync(args, exec).ConfigureAwait(false);
        if (node is null)
            return Unavailable("nothing at this position");
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = Metadata(expression is null, "no type at this position"),
            ["kind"] = node.Kind,
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["qualType"] = node.Type,
            ["desugaredQualType"] = node.DesugaredType,
        };
    }

    private async Task<object?> FlowAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var graph = await flow.BuildAsync(document, range, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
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

    private async Task<object?> DeclarationsAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LocateAsync(args, exec).ConfigureAwait(false);
        var provider = new ClangDeclarationProvider(analyzer);
        var declarations = await provider.ExtractAsync(
            document,
            null,
            new SymbolGraph(document.Uri, document.Version, [], []),
            exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = languageId,
            ["metadata"] = Metadata(declarations.Count == 0, "clang reported no declarations for this file"),
            ["declarations"] = declarations.Count == 0
                ? null
                : new JsonArray(declarations.Select(declaration => (JsonNode?)new JsonObject
                {
                    ["name"] = declaration.Name,
                    ["kind"] = declaration.Kind,
                    ["scope"] = declaration.ContainerId,
                    ["access"] = declaration.Visibility,
                    ["range"] = LspToolSupport.Range(declaration.Range),
                }).ToArray()),
        };
    }

    private async Task<(TypeExpression? Expression, ClangNode? Node)> ResolveAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = ClangPositions.PathOf(document);
        if (path is null)
            return (null, null);
        var root = await analyzer.ParseAsync(path, exec.Signal).ConfigureAwait(false);
        if (root is null)
            return (null, null);
        var node = ClangSemantics.NodeAt(root, ClangPositions.Offset(document, range.Start));
        return node is null
            ? (null, null)
            : (ClangSemantics.Type(node, ClangSemantics.IsDeclaration(node.Kind)), node);
    }

    private JsonObject Metadata(bool partial, string missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial ? analyzer.LastError ?? missing : null);

    private JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = languageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, reason),
        };

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, ToolRunContext exec)
        => LspToolSupport.LocateAsync(args, exec, "cpp");
}
