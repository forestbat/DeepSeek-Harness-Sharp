using System.Text.Json;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.TypeScript;

/** 分析器 JSON 与 Dsh.Lsp 模型之间的形状转换。 */
internal static class TypeScriptSemantics
{
    public static bool IsTypeScriptOrJavaScript(string languageId)
        => languageId.Equals("typescript", StringComparison.OrdinalIgnoreCase)
            || languageId.Equals("typescriptreact", StringComparison.OrdinalIgnoreCase)
            || languageId.Equals("javascript", StringComparison.OrdinalIgnoreCase)
            || languageId.Equals("javascriptreact", StringComparison.OrdinalIgnoreCase);

    /** 分析器需要磁盘上的真实文件路径; 文档不在磁盘上就没有编译器语义可谈。 */
    public static string? PathOf(LspDocument document)
        => LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    public static TypeExpression? Type(JsonElement element)
    {
        var display = LspJson.String(element, "display");
        if (display is null)
            return null;
        var kind = LspJson.String(element, "kind") switch
        {
            "Primitive" => TypeExpressionKind.Primitive,
            "Named" => TypeExpressionKind.Named,
            "Generic" => TypeExpressionKind.Generic,
            "Array" => TypeExpressionKind.Array,
            "Tuple" => TypeExpressionKind.Tuple,
            "Function" => TypeExpressionKind.Function,
            "Union" => TypeExpressionKind.Union,
            "Intersection" => TypeExpressionKind.Intersection,
            _ => TypeExpressionKind.Unknown,
        };
        return new TypeExpression(
            display,
            kind,
            LspJson.String(element, "name"),
            Arguments: Types(LspJson.Property(element, "arguments")),
            Elements: Types(LspJson.Property(element, "elements")),
            Parameters: Types(LspJson.Property(element, "parameters")),
            ReturnType: LspJson.Property(element, "returnType") is { } returnType ? Type(returnType) : null,
            Element: LspJson.Property(element, "element") is { } item ? Type(item) : null,
            IsNullable: LspJson.Boolean(element, "nullable"),
            IsDeclared: LspJson.Boolean(element, "declared"),
            IsInferred: LspJson.Boolean(element, "inferred"),
            OverloadSignatures: Strings(LspJson.Property(element, "signatures"), "signature"),
            Conversions: null,
            Members: Members(LspJson.Property(element, "members")));
    }

    private static IReadOnlyList<TypeExpression>? Types(JsonElement? element)
    {
        var items = LspJson.Items(element).Select(Type).Where(type => type is not null).Select(type => type!).ToArray();
        return items.Length == 0 ? null : items;
    }

    private static IReadOnlyList<string>? Strings(JsonElement? element, string property)
    {
        var items = LspJson.Items(element)
            .Select(item => LspJson.String(item, property))
            .Where(value => value is not null)
            .Select(value => value!)
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    private static IReadOnlyList<TypeMember>? Members(JsonElement? element)
    {
        var items = LspJson.Items(element)
            .Select(item => new TypeMember(
                LspJson.String(item, "name") ?? "?",
                LspJson.Boolean(item, "optional")
                    ? $"{LspJson.String(item, "kind") ?? "Member"}?"
                    : LspJson.String(item, "kind") ?? "Member",
                LspJson.Property(item, "type") is { } type ? Type(type) : null))
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    public static IReadOnlyList<StubDeclaration> Declarations(string uri, int version, JsonElement element)
    {
        var declarations = new List<StubDeclaration>();
        foreach (var item in LspJson.Items(element))
        {
            var name = LspJson.String(item, "name");
            var range = LspJson.Range(LspJson.Property(item, "range"));
            if (name is null || range is null)
                continue;
            var selection = LspJson.Range(LspJson.Property(item, "selectionRange")) ?? range.Value;
            declarations.Add(new StubDeclaration(
                LspJson.String(item, "id") ?? $"{uri}#{name}",
                name,
                LspJson.String(item, "kind") ?? "Unknown",
                uri,
                range.Value,
                selection,
                version,
                "typescript-compiler",
                LspJson.String(item, "containerId"),
                Visibility: LspJson.String(item, "visibility"),
                GenericParameters: LspJson.Items(LspJson.Property(item, "genericParameters"))
                    .Where(parameter => parameter.ValueKind == JsonValueKind.String)
                    .Select(parameter => parameter.GetString()!)
                    .ToArray()));
        }

        return declarations;
    }
}
