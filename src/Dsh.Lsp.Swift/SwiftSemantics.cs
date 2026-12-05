using Dsh.Lsp.Model;

namespace Dsh.Lsp.Swift;

/** swiftc AST 上的位置查找与形状转换。 */
internal static class SwiftSemantics
{
    /** 声明节点: 其余是表达式、语句与类型语法节点。 */
    private static readonly HashSet<string> DeclarationKinds = new(StringComparer.Ordinal)
    {
        "struct_decl",
        "class_decl",
        "enum_decl",
        "protocol_decl",
        "extension_decl",
        "actor_decl",
        "var_decl",
        "let_decl",
        "func_decl",
        "constructor_decl",
        "destructor_decl",
        "subscript_decl",
        "typealias_decl",
        "associatedtype_decl",
        "enum_case_decl",
        "operator_decl",
        "precedencegroup_decl",
        "import_decl",
        "macro_decl",
    };

    /** 能承载成员的类型声明。 */
    private static readonly HashSet<string> RecordKinds = new(StringComparer.Ordinal)
    {
        "struct_decl",
        "class_decl",
        "enum_decl",
        "protocol_decl",
        "extension_decl",
        "actor_decl",
    };

    private static readonly HashSet<string> PrimitiveNames = new(StringComparer.Ordinal)
    {
        "Int", "Int8", "Int16", "Int32", "Int64",
        "UInt", "UInt8", "UInt16", "UInt32", "UInt64",
        "Float", "Double", "Bool", "String", "Character", "Void", "Never",
    };

    public static bool IsDeclaration(string kind) => DeclarationKinds.Contains(kind);

    public static bool IsSwift(string languageId)
        => languageId.Equals("swift", StringComparison.OrdinalIgnoreCase);

    public static bool IsRecord(string kind) => RecordKinds.Contains(kind);

    /**
     * 包含该位置的所有节点。
     *
     * 不按父子链下探: swiftc 会给隐式节点省略位置, 链一断就找不到该位置的表达式;
     * 直接筛出所有覆盖该点的节点最稳。
     */
    private static IEnumerable<SwiftNode> Containing(SwiftNode root, SwiftPoint point)
    {
        if (Covers(root, point))
            yield return root;
        foreach (var node in Descendants(root))
        {
            if (Covers(node, point))
                yield return node;
        }
    }

    private static bool Covers(SwiftNode node, SwiftPoint point)
        => node.Start.IsKnown
            && SameFile(node.Start.File, point.File)
            && SwiftPoint.Compare(node.Start, point) <= 0
            && SwiftPoint.Compare(point, node.End) <= 0;

    /** 最内层: 起点最靠后, 起点相同时范围最小。 */
    private static SwiftNode? Innermost(IEnumerable<SwiftNode> nodes)
    {
        SwiftNode? best = null;
        foreach (var node in nodes)
        {
            if (best is null)
            {
                best = node;
                continue;
            }

            var start = SwiftPoint.Compare(node.Start, best.Start);
            if (start > 0 || (start == 0 && SwiftPoint.Compare(node.End, best.End) < 0))
                best = node;
        }

        return best;
    }

    public static SwiftNode? NodeAt(SwiftNode root, SwiftPoint point)
        => Innermost(Containing(root, point));

    /** 该位置最内层带类型的节点: 声明看 interface_type, 表达式看 type。 */
    public static SwiftNode? Typed(SwiftNode root, SwiftPoint point)
        => Innermost(Containing(root, point).Where(node => node.AnyType is not null));

    /** 该位置所在的最内层类型声明, 用于给出成员列表。 */
    public static SwiftNode? Record(SwiftNode root, SwiftPoint point)
        => Innermost(Containing(root, point).Where(node => IsRecord(node.Kind)));
    public static SwiftNode? Find(SwiftNode node, Func<SwiftNode, bool> predicate)
    {
        if (predicate(node))
            return node;
        foreach (var child in node.Children)
        {
            if (Find(child, predicate) is { } found)
                return found;
        }

        return null;
    }

    public static IEnumerable<SwiftNode> Descendants(SwiftNode node)
    {
        foreach (var child in node.Children)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    /** 编译器给出的类型拼写转成结构化形状; `<<error type>>` 表示编译器没解析出来, 不算结果。 */
    public static TypeExpression? Type(SwiftNode node, bool declared)
    {
        var display = Clean(node.AnyType);
        if (display is null)
            return null;
        var kind = KindOf(display);
        return new TypeExpression(
            display,
            kind,
            BaseName(display),
            IsInferred: !declared,
            IsDeclared: declared,
            IsNullable: display.EndsWith('?') || display.StartsWith("Optional<", StringComparison.Ordinal));
    }

    public static IReadOnlyList<TypeMember> Members(SwiftNode record)
    {
        var members = new List<TypeMember>();
        foreach (var child in record.Children)
        {
            if (!IsDeclaration(child.Kind) || child.IsImplicit || child.Name is not { Length: > 0 } name)
                continue;
            members.Add(new TypeMember(name, MemberKind(child.Kind), Type(child, true)));
        }

        return members;
    }

    /** swiftc 把 self 写在柯里化签名的第一个箭头里, 这里只保留原始拼写, 由调用方决定怎么显示。 */
    public static string MemberKind(string kind) => kind switch
    {
        "var_decl" or "let_decl" => "Property",
        "func_decl" => "Method",
        "constructor_decl" => "Constructor",
        "destructor_decl" => "Destructor",
        "subscript_decl" => "Subscript",
        "typealias_decl" => "TypeAlias",
        "associatedtype_decl" => "AssociatedType",
        "enum_case_decl" => "EnumCase",
        "operator_decl" => "Operator",
        _ => "Declaration",
    };

    /** 类型的短名: 去掉模块前缀、泛型实参与可空标记, 用于在同一棵 dump 里找成员。 */
    public static string? BaseName(string? display)
    {
        var value = Clean(display);
        if (value is null)
            return null;
        var angled = value.IndexOf('<', StringComparison.Ordinal);
        if (angled > 0)
            value = value[..angled];
        value = value.TrimEnd('?', '!');
        var dot = value.LastIndexOf('.');
        if (dot >= 0)
            value = value[(dot + 1)..];
        return value.Length == 0 ? null : value;
    }

    private static string? Clean(string? display)
    {
        if (string.IsNullOrWhiteSpace(display) || display.Contains("<<error type>>", StringComparison.Ordinal))
            return null;
        var value = display.Trim();
        foreach (var prefix in (string[])["@lvalue ", "inout ", "borrowing ", "consuming ", "sending "])
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
                value = value[prefix.Length..];
        }

        return value.Length == 0 ? null : value;
    }

    private static TypeExpressionKind KindOf(string display)
    {
        if (display.Contains("->", StringComparison.Ordinal))
            return TypeExpressionKind.Function;
        if (display.StartsWith("Optional<", StringComparison.Ordinal))
            return TypeExpressionKind.Nullable;
        if (display.StartsWith('(') && display.EndsWith(')'))
            return TypeExpressionKind.Tuple;
        if (display.StartsWith('[') && display.EndsWith(']'))
            return TypeExpressionKind.Array;
        if (display.Contains('<', StringComparison.Ordinal) && display.EndsWith('>'))
            return TypeExpressionKind.Generic;
        return PrimitiveNames.Contains(display.TrimEnd('?', '!')) ? TypeExpressionKind.Primitive : TypeExpressionKind.Named;
    }

    /** 一次 dump 里可能有多个文件, 位置比较必须同文件; 空文件名表示"与父节点同一个文件"。 */
    private static bool SameFile(string left, string right)
        => left.Length == 0 || right.Length == 0 || string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
