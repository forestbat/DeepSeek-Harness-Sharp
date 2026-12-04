using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Go;

/**
 * Go 工具链报的是 0-based 行 + 字节列; LSP 要 UTF-16 列。
 * 非 ASCII 行两者不等, 所以按行文本把字节列换算成 UTF-16 下标。
 */
internal static class GoSemantics
{
    public static bool IsGo(string languageId)
        => languageId.Equals("go", StringComparison.OrdinalIgnoreCase);

    public static string? PathOf(LspDocument document)
        => LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    public static LspRange ToLsp(LspDocument document, JsonElement? element)
    {
        if (element is not { } span || span.ValueKind != JsonValueKind.Object)
            return new LspRange(new LspPosition(0, 0), new LspPosition(0, 0));
        var start = LspJson.Property(span, "start");
        var end = LspJson.Property(span, "end");
        return new LspRange(Position(document, start), Position(document, end));
    }

    private static LspPosition Position(LspDocument document, JsonElement? element)
        => element is { } position
            ? SourceColumns.ToPosition(document, LspJson.Int32(position, "line") ?? 0, LspJson.Int32(position, "column") ?? 0)
            : new LspPosition(0, 0);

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
            "Pointer" => TypeExpressionKind.Pointer,
            "Union" => TypeExpressionKind.Union,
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
            Conversions: Strings(LspJson.Property(element, "conversions")),
            Members: Members(LspJson.Property(element, "members")));
    }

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
            .Select(item => new TypeMember(
                LspJson.String(item, "name") ?? "?",
                LspJson.Boolean(item, "embedded")
                    ? $"{LspJson.String(item, "kind") ?? "Field"}(embedded)"
                    : LspJson.String(item, "kind") ?? "Field",
                LspJson.Property(item, "type") is { } type ? Type(type) : null))
            .ToArray();
        return items.Length == 0 ? null : items;
    }

    /** Go 的显示名带包限定, 统一去掉本包前缀, 让输出与其它语言一致。 */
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
                ToLsp(document, LspJson.Property(item, "range")),
                ToLsp(document, LspJson.Property(item, "selectionRange")),
                document.Version,
                "go-toolchain",
                LspJson.String(item, "scope"),
                Visibility: LspJson.Boolean(item, "exported") ? "exported" : "unexported",
                GenericParameters: Strings(LspJson.Property(item, "genericParameters"))));
        }

        return declarations;
    }
}
