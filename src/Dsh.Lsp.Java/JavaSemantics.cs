using System.Text.Json;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Java;

/** javac 报 0-based 行 + UTF-16 列, 与 LSP 一致; 这里只做形状转换。 */
internal static class JavaSemantics
{
    public static bool IsJava(string languageId)
        => languageId.Equals("java", StringComparison.OrdinalIgnoreCase);

    public static string? PathOf(LspDocument document)
        => LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    public static LspRange Range(JsonElement? element)
        => LspJson.Range(element) ?? new LspRange(new LspPosition(0, 0), new LspPosition(0, 0));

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
            OverloadSignatures: Strings(LspJson.Property(element, "overloads")),
            Conversions: Strings(LspJson.Property(element, "conversions")),
            Members: Members(LspJson.Property(element, "members")));
    }

    /** Java 的擦除是编译器算的: 泛型参数在字节码里消失, 这决定了哪些形态在运行时可见。 */
    public static string? Erasure(JsonElement element) => LspJson.String(element, "erasure");

    private static IReadOnlyList<TypeExpression>? Types(JsonElement? element)
    {
        var items = LspJson.Items(element).Select(Type).OfType<TypeExpression>().ToArray();
        return items.Length == 0 ? null : items;
    }

    private static IReadOnlyList<string>? Strings(JsonElement? element)
    {
        var items = LspJson.Items(element)
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    private static IReadOnlyList<TypeMember>? Members(JsonElement? element)
    {
        var items = LspJson.Items(element)
            .Select(item =>
            {
                var kind = LspJson.String(item, "kind") ?? "Member";
                var flags = new List<string>();
                if (LspJson.Boolean(item, "static"))
                    flags.Add("static");
                if (LspJson.String(item, "visibility") is { } visibility)
                    flags.Add(visibility);
                return new TypeMember(
                    LspJson.String(item, "name") ?? "?",
                    flags.Count == 0 ? kind : $"{kind} [{string.Join(' ', flags)}]",
                    LspJson.Property(item, "type") is { } type ? Type(type) : null);
            })
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    public static IReadOnlyList<StubDeclaration> Declarations(LspDocument document, JsonElement element)
    {
        var declarations = new List<StubDeclaration>();
        foreach (var item in LspJson.Items(element))
        {
            var name = LspJson.String(item, "name");
            if (name is null)
                continue;
            declarations.Add(new StubDeclaration(
                LspJson.String(item, "id") ?? $"{document.Uri}#{name}",
                name,
                LspJson.String(item, "kind") ?? "Unknown",
                document.Uri,
                Range(LspJson.Property(item, "range")),
                Range(LspJson.Property(item, "selectionRange")),
                document.Version,
                "javac-tree-api",
                LspJson.String(item, "scope")));
        }

        return declarations;
    }
}
