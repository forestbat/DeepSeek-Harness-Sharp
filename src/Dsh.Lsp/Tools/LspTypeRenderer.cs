using System.Text.Json.Nodes;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/**
 * 类型事实的渲染。
 *
 * 语言无关的 lsp_types 与语言专属工具输出同一套形状, 差异只在字段是否为空。
 */
public static class LspTypeRenderer
{
    public static JsonObject Fact(TypeFact fact)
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

    public static JsonObject Signature(SignatureFact fact)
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

    public static JsonObject Expression(TypeExpression expression)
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
