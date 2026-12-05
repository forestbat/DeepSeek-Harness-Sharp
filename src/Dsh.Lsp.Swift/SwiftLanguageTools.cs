using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Swift;

/** Swift 的工具族: 成员、类型与声明全部来自 swiftc 的 -dump-ast。 */
public sealed class SwiftLanguageTools(LanguageInfoProfile profile, SwiftAnalyzer analyzer) : ILanguageToolProvider
{
    public LanguageInfoProfile Profile => profile;

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        Tool("type_members",
            "List the properties, methods and constructors the Swift type at one position declares, with each member's compiler-resolved type.",
            ["path", "line", "character"],
            MembersAsync),
        Tool("types",
            "Report the Swift type at one position as swiftc resolved it, plus the raw interface type and the declaration it points at.",
            ["path", "line", "character"],
            TypesAsync),
        Tool("declarations",
            "List every Swift declaration in a file with its nesting, kind and access level.",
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
            Name = $"swift_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Output = LspToolSupport.Output(),
            Execute = execute,
            IsConcurrencySafe = _ => true,
            TimeoutMs = (int)SwiftOptions.DefaultTimeout.TotalMilliseconds,
            Disclosure = new ToolDisclosure("lsp:swift", $"Swift {name.Replace('_', ' ')}."),
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return Unavailable("the file is not on disk");
        var root = await analyzer.ParseAsync(path, exec.Signal).ConfigureAwait(false);
        if (root is null)
            return Unavailable(analyzer.LastError);

        var point = SwiftPositions.Point(document, range.Start);
        // 光标落在成员里时, 取包含它的那个类型声明。
        var record = SwiftSemantics.Record(root, point);
        var members = record is null ? [] : SwiftSemantics.Members(record);
        var typed = SwiftSemantics.Typed(root, point);
        var expression = typed is null ? null : SwiftSemantics.Type(typed, SwiftSemantics.IsDeclaration(typed.Kind));
        return new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = Metadata(members.Count == 0, "the position is not inside a Swift type declaration"),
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
            ["languageId"] = profile.LanguageId,
            ["metadata"] = Metadata(expression is null, "no type at this position"),
            ["kind"] = node.Kind,
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["interfaceType"] = node.InterfaceType,
            ["inferredType"] = node.Type,
            ["declaration"] = node.Decl,
        };
    }

    private async Task<object?> DeclarationsAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LocateAsync(args, exec).ConfigureAwait(false);
        var provider = new SwiftDeclarationProvider(analyzer);
        var declarations = await provider.ExtractAsync(
            document,
            null,
            new SymbolGraph(document.Uri, document.Version, [], []),
            exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = Metadata(declarations.Count == 0, "swiftc reported no declarations for this file"),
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

    private async Task<(TypeExpression? Expression, SwiftNode? Node)> ResolveAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return (null, null);
        var root = await analyzer.ParseAsync(path, exec.Signal).ConfigureAwait(false);
        if (root is null)
            return (null, null);
        var node = SwiftSemantics.Typed(root, SwiftPositions.Point(document, range.Start));
        return node is null
            ? (null, null)
            : (SwiftSemantics.Type(node, SwiftSemantics.IsDeclaration(node.Kind)), node);
    }

    private JsonObject Metadata(bool partial, string missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial ? analyzer.LastError ?? missing : null);

    private JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, reason),
        };

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, ToolRunContext exec)
        => LspToolSupport.LocateAsync(args, exec, "swift");
}
