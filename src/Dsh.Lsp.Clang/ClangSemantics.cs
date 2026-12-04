using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Clang;

/** clang AST 上的位置查找与形状转换。 */
internal static class ClangSemantics
{
    /** 成员与声明的类别: 只认这些, 其余是表达式与内建节点。 */
    private static readonly HashSet<string> DeclarationKinds = new(StringComparer.Ordinal)
    {
        "FunctionDecl",
        "CXXMethodDecl",
        "CXXConstructorDecl",
        "CXXDestructorDecl",
        "CXXConversionDecl",
        "CXXRecordDecl",
        "RecordDecl",
        "ClassTemplateDecl",
        "FieldDecl",
        "VarDecl",
        "ParmVarDecl",
        "EnumDecl",
        "EnumConstantDecl",
        "TypedefDecl",
        "TypeAliasDecl",
        "NamespaceDecl",
    };

    public static bool IsDeclaration(string kind) => DeclarationKinds.Contains(kind);

    public static bool IsC(string languageId)
        => languageId.Equals("c", StringComparison.OrdinalIgnoreCase);

    public static bool IsCpp(string languageId)
        => languageId.Equals("cpp", StringComparison.OrdinalIgnoreCase)
            || languageId.Equals("c++", StringComparison.OrdinalIgnoreCase)
            || languageId.Equals("objective-c++", StringComparison.OrdinalIgnoreCase);

    /**
     * 该位置对应的节点链 (外到内)。
     *
     * clang 的 loc 只标在关键字与标识符上, 类型名的位置没有独立节点, 所以按范围包含关系下探,
     * 并优先选择起点不晚于该位置的子节点; 这样 `Point next` 里的 `Point` 会落到 `VarDecl next`。
     */
    public static IReadOnlyList<ClangNode> Path(ClangNode root, int offset)
    {
        var path = new List<ClangNode>();
        var current = root;
        while (current is not null)
        {
            path.Add(current);
            current = Child(current, offset);
        }

        return path;
    }

    public static ClangNode? NodeAt(ClangNode root, int offset)
        => Path(root, offset) is { Count: > 0 } path ? path[^1] : null;

    /** 该位置最内层带类型的节点: 变量、表达式与声明都挂着自己的 qualType。 */
    public static ClangNode? Typed(ClangNode root, int offset)
    {
        var path = Path(root, offset);
        for (var index = path.Count - 1; index >= 0; index--)
        {
            if (path[index].Type is not null)
                return path[index];
        }

        return null;
    }

    private static ClangNode? Child(ClangNode node, int offset)
    {
        ClangNode? best = null;
        foreach (var child in node.Children)
        {
            if (!Straddles(child, offset))
                continue;
            if (child.Offset is { } start && start <= offset)
                best = child;
            else if (best is null)
                best = child;
        }

        return best;
    }

    private static bool Straddles(ClangNode node, int offset)
        => node.Offset is { } start && offset >= start && offset <= (node.EndOffset ?? start);
    /** 深度优先找第一个满足条件的节点。 */
    public static ClangNode? Find(ClangNode node, Func<ClangNode, bool> predicate)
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

    public static IEnumerable<ClangNode> Descendants(ClangNode node)
    {
        foreach (var child in node.Children)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    /** clang 的 qualType 是编译器给出的类型拼写, desugaredQualType 是 typedef 去糖后的类型。 */
    public static TypeExpression? Type(ClangNode node, bool declared)
    {
        var display = node.Type ?? node.DesugaredType;
        if (display is null)
            return null;
        var kind = display.Contains('*', StringComparison.Ordinal)
            ? TypeExpressionKind.Pointer
            : display.Contains('&', StringComparison.Ordinal)
                ? TypeExpressionKind.Reference
                : TypeExpressionKind.Named;
        return new TypeExpression(
            display,
            kind,
            node.Name,
            IsNullable: display.Contains('*', StringComparison.Ordinal),
            IsDeclared: declared,
            IsInferred: !declared);
    }

    public static IReadOnlyList<TypeMember> Members(ClangNode record)
    {
        var members = new List<TypeMember>();
        foreach (var child in record.Children)
        {
            if (child.Kind is not ("FieldDecl" or "CXXMethodDecl" or "CXXConstructorDecl" or "CXXDestructorDecl"
                or "CXXConversionDecl" or "VarDecl" or "EnumConstantDecl"))
                continue;
            if (child.IsImplicit || child.Name is null)
                continue;
            var kind = child.Kind switch
            {
                "FieldDecl" => "Field",
                "VarDecl" => "StaticField",
                "EnumConstantDecl" => "EnumConstant",
                "CXXConstructorDecl" => "Constructor",
                "CXXDestructorDecl" => "Destructor",
                "CXXConversionDecl" => "ConversionOperator",
                _ => "Method",
            };
            if (child.Access is { } access)
                kind = $"{kind} [{access}]";
            members.Add(new TypeMember(child.Name, kind, Type(child, true)));
        }

        return members;
    }
}
