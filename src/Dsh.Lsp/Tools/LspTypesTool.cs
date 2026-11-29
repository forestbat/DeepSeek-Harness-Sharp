using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T6 (I4 + I6 批量): 整个文件的类型表, 含推断/声明区分、可空、成员、转换与重载。 */
internal static class LspTypesTool
{
    public const string Name = "lsp_types";

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the type table for a file or range: structured type expressions, declared versus inferred, nullability, members, conversions and overloads.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter("1-based first line; omit for the whole file."),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                    ["end_character"] = LspToolSupport.CharacterParameter(),
                    ["include_inlay"] = LspToolSupport.BooleanParameter("Include inlay hints, default true.", true),
                    ["include_signatures"] = LspToolSupport.BooleanParameter("Include signatures, default true.", true),
                    ["kinds"] = LspToolSupport.StringArrayParameter("Only return these type kinds."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.TypesGroup,
                "Return the type table for a file or range."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var types = await workspace.GetTypesAsync(path, null, exec.Signal).ConfigureAwait(false);
        var range = Window(args);
        var kinds = LspToolSupport.Strings(args, "kinds");
        var facts = types.Facts
            .Where(fact => range is not { } window || fact.Range is { } factRange && window.Overlaps(factRange))
            .Where(fact => kinds.Count == 0 || fact.Expression is { } expression && kinds.Contains(expression.Kind.ToString()))
            .ToArray();
        var fromHoverOnly = facts.Length > 0
            && facts.All(fact => fact.Expression is null && fact.SourceMethod == "textDocument/hover");
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                facts.Length == 0 ? snapshot.Syntax.SourceKind : facts[0].SourceMethod,
                facts.Length == 0 || fromHoverOnly,
                facts.Length == 0
                    ? "no type provider produced facts for this range"
                    : fromHoverOnly ? "types came from hover text, not a structured provider" : null),
            ["derived"] = fromHoverOnly ? LspToolSupport.Derived("evidence") : null,
            ["facts"] = new JsonArray(facts.Select(fact => (JsonNode?)Fact(fact)).ToArray()),
            ["signatures"] = LspToolSupport.Bool(args, "include_signatures", true)
                ? new JsonArray(types.Signatures.Select(signature => (JsonNode?)Signature(signature)).ToArray())
                : null,
            ["hints"] = LspToolSupport.Bool(args, "include_inlay", true)
                ? new JsonArray(types.Hints.Select(hint => (JsonNode?)new JsonObject
                {
                    ["label"] = hint.Label,
                    ["range"] = LspToolSupport.Range(hint.Range),
                    ["tooltip"] = hint.Tooltip,
                    ["paddingLeft"] = hint.PaddingLeft,
                    ["paddingRight"] = hint.PaddingRight,
                }).ToArray())
                : null,
        };
    }

    private static LspRange? Window(JsonElement args)
    {
        if (!args.TryGetProperty("line", out _) && !args.TryGetProperty("end_line", out _))
            return null;
        var start = LspToolSupport.Position(args);
        return new LspRange(
            start,
            new LspPosition(
                Math.Max(0, (LspJson.Int32(args, "end_line") ?? start.Line + 1) - 1),
                Math.Max(0, (LspJson.Int32(args, "end_character") ?? start.Character + 1) - 1)));
    }

    internal static JsonObject Fact(TypeFact fact)
        => new()
        {
            ["symbolId"] = fact.SymbolId,
            ["display"] = fact.Display,
            ["format"] = fact.Format,
            ["language"] = fact.Language,
            ["source"] = fact.SourceMethod,
            ["range"] = fact.Range is { } range ? LspToolSupport.Range(range) : null,
            ["version"] = fact.DocumentVersion,
            ["expression"] = fact.Expression is { } expression ? Expression(expression) : null,
        };

    internal static JsonObject Signature(SignatureFact fact)
        => new()
        {
            ["symbolId"] = fact.SymbolId,
            ["label"] = fact.Label,
            ["documentation"] = fact.Documentation,
            ["activeParameter"] = fact.ActiveParameter,
            ["range"] = LspToolSupport.Range(fact.Range),
            ["version"] = fact.DocumentVersion,
            ["parameters"] = fact.Parameters is { Count: > 0 } parameters
                ? new JsonArray(parameters.Select(parameter => (JsonNode?)new JsonObject
                {
                    ["label"] = parameter.Label,
                    ["documentation"] = parameter.Documentation,
                    ["type"] = parameter.Type is { } type ? Expression(type) : null,
                }).ToArray())
                : null,
            ["returnType"] = fact.ReturnType is { } returnType ? Expression(returnType) : null,
        };

    internal static JsonObject Expression(TypeExpression expression)
        => new()
        {
            ["display"] = expression.Display,
            ["kind"] = expression.Kind.ToString(),
            ["name"] = expression.Name,
            ["nullable"] = expression.IsNullable,
            ["declared"] = expression.IsDeclared,
            ["inferred"] = expression.IsInferred,
            ["element"] = expression.Element is { } element ? Expression(element) : null,
            ["arguments"] = Expressions(expression.Arguments),
            ["elements"] = Expressions(expression.Elements),
            ["parameters"] = Expressions(expression.Parameters),
            ["returnType"] = expression.ReturnType is { } returnType ? Expression(returnType) : null,
            ["overloadSignatures"] = Strings(expression.OverloadSignatures),
            ["conversions"] = Strings(expression.Conversions),
            ["members"] = expression.Members is { Count: > 0 } members
                ? new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["name"] = member.Name,
                    ["kind"] = member.Kind,
                    ["type"] = member.Type is { } type ? Expression(type) : null,
                }).ToArray())
                : null,
        };

    private static JsonArray? Expressions(IReadOnlyList<TypeExpression>? expressions)
        => expressions is { Count: > 0 }
            ? new JsonArray(expressions.Select(item => (JsonNode?)Expression(item)).ToArray())
            : null;

    private static JsonArray? Strings(IReadOnlyList<string>? values)
        => values is { Count: > 0 }
            ? new JsonArray(values.Select(value => (JsonNode?)value).ToArray())
            : null;
}
