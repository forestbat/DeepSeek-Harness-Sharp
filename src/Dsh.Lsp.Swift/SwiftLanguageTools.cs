using System.Text.Json;
using System.Text.Json.Nodes;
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

    private const string Coordinates = LspToolSupport.CoordinateDescription;

    public IReadOnlyList<LspTool> CreateTools() =>
    [
        Tool("type_members",
            "List the properties, methods and constructors the Swift type at one position declares, with each member's compiler-resolved type. " + Coordinates,
            ["path", "line"],
            MembersAsync),
        Tool("types",
            "Report the Swift type at one position as swiftc resolved it, plus the raw interface type and the declaration it points at. " + Coordinates,
            ["path", "line"],
            TypesAsync),
        Tool("declarations",
            "List every Swift declaration in a file with its nesting, kind and access level.",
            ["path"],
            DeclarationsAsync),
    ];

    private LspTool Tool(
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
        if (name == "declarations")
        {
            properties["limit"] = LspToolSupport.NumberParameter($"Page size (default {LspToolSupport.DefaultPageLimit}).");
            properties["cursor"] = LspToolSupport.CursorParameter();
        }
        return new LspTool
        {
            Name = $"swift_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(properties, [.. parameters]),
            Execute = execute,
        };
    }

    private async Task<object?> MembersAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return Unavailable("the file is not on disk");
        var root = await analyzer.ParseAsync(path, call.Signal).ConfigureAwait(false);
        if (root is null)
            return Unavailable(analyzer.LastError);

        var point = SwiftPositions.Point(document, range.Start);
        // 光标落在成员里时, 取包含它的那个类型声明。
        var record = SwiftSemantics.Record(root, point);
        var members = record is null ? null : SwiftSemantics.Members(record);
        var typed = SwiftSemantics.Typed(root, point);
        var expression = typed is null ? null : SwiftSemantics.Type(typed, SwiftSemantics.IsDeclaration(typed.Kind));
        // 坐标上本来就没有类型时, 空成员表说的是"这个位置不是类型声明", 与"这个类型没有成员"不是一回事。
        return new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = Metadata(members is null, members is null
                ? "the position is not inside a Swift type declaration"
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

    private async Task<object?> TypesAsync(JsonElement args, LspToolCall call)
    {
        var (expression, node) = await ResolveAsync(args, call).ConfigureAwait(false);
        if (node is null)
            return Unavailable("nothing at this position");
        return new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = Metadata(expression is null, expression is null ? "no type at this position" : null),
            ["kind"] = node.Kind,
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["interfaceType"] = node.InterfaceType,
            ["inferredType"] = node.Type,
            ["declaration"] = node.Decl,
        };
    }

    private async Task<object?> DeclarationsAsync(JsonElement args, LspToolCall call)
    {
        var (document, _) = await LocateAsync(args, call).ConfigureAwait(false);
        var provider = new SwiftDeclarationProvider(analyzer);
        var declarations = await provider.ExtractAsync(
            document,
            null,
            new SymbolGraph(document.Uri, document.Version, [], []),
            call.Signal).ConfigureAwait(false);
        var metadata = Metadata(false, declarations.Count == 0 ? "swiftc reported no declarations for this file" : null);
        var response = new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = metadata,
        };
        LspToolSupport.AddPage(
            response,
            metadata,
            args,
            "declarations",
            declarations,
            declaration => new JsonObject
            {
                ["name"] = declaration.Name,
                ["kind"] = declaration.Kind,
                ["scope"] = declaration.ContainerId,
                ["access"] = declaration.Visibility,
                ["range"] = LspToolSupport.Range(declaration.Range),
            },
            LspToolSupport.DefaultPageLimit);
        return response;
    }

    private async Task<(TypeExpression? Expression, SwiftNode? Node)> ResolveAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return (null, null);
        var root = await analyzer.ParseAsync(path, call.Signal).ConfigureAwait(false);
        if (root is null)
            return (null, null);
        var node = SwiftSemantics.Typed(root, SwiftPositions.Point(document, range.Start));
        return node is null
            ? (null, null)
            : (SwiftSemantics.Type(node, SwiftSemantics.IsDeclaration(node.Kind)), node);
    }

    private JsonObject Metadata(bool partial, string? missing)
        => LspToolSupport.Metadata(analyzer.Name, partial, partial && analyzer.LastError is { } error ? error : missing);

    private JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, reason),
        };

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, LspToolCall call)
        => LspToolSupport.LocateAsync(args, call, "swift");
}
