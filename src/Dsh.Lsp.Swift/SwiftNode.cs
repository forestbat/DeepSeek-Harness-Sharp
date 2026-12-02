namespace Dsh.Lsp.Swift;

/** 源码里的一个点: 行号与列号都是 1 起始, 列按 UTF-8 字节数, 与 swiftc 的 dump 一致。 */
public readonly record struct SwiftPoint(string File, int Line, int Column)
{
    public bool IsKnown => Line > 0;

    /** 同一位置上的先后比较; 文件不参与比较(同一棵 dump 内的文件集合是固定的)。 */
    public static int Compare(SwiftPoint left, SwiftPoint right)
    {
        var line = left.Line.CompareTo(right.Line);
        return line != 0 ? line : left.Column.CompareTo(right.Column);
    }


}

/**
 * swiftc -dump-ast 的一个节点。
 *
 * 只保留判断位置、类型与引用需要的字段: `interface_type` 是声明上编译器算出的类型,
 * `type` 是表达式上推断出的类型, `decl` 指向被引用声明的 `文件:行:列`。
 */
public sealed record SwiftNode(
    string Kind,
    string? Name,
    string? InterfaceType,
    string? Type,
    string? Decl,
    string? Access,
    bool IsImplicit,
    SwiftPoint Start,
    SwiftPoint End,
    IReadOnlyList<SwiftNode> Children)
{
    public bool IsDeclaration => SwiftSemantics.IsDeclaration(Kind);

    /** 编译器给这个节点算出的类型: 声明看 interface_type, 表达式看 type。 */
    public string? AnyType => InterfaceType ?? Type;

    /** 引用目标: `decl="模块.(file).类型.成员@文件:行:列"` 里 `@` 之后的部分。 */
    public string? DeclTarget => SwiftLocations.Target(Decl);

    public string Range => $"{Start.File}:{Start.Line}:{Start.Column}-{End.Line}:{End.Column}";
}

/** swiftc dump 里的位置写法: `[文件:行:列 - line:行:列]` 与 `"文件:行:列-行:列"` 两种。 */
public static class SwiftLocations
{
    public static bool TryParse(string text, out SwiftPoint start, out SwiftPoint end)
    {
        start = default;
        end = default;
        var value = text.Trim().Trim('[', ']').Trim().Trim('"');
        if (value.Length == 0)
            return false;

        var separator = value.IndexOf(" - ", StringComparison.Ordinal);
        string left;
        string right;
        if (separator > 0)
        {
            left = value[..separator];
            right = value[(separator + 3)..];
        }
        else if (TryPoint(value, out var file, out var line, out var column))
        {
            // 单个位置: `location=文件:行:列`, 或 `decl` 里 `@` 之后的那一段。
            // 先试单点再试连字符: 路径本身可能带 `-`, 反过来会从路径中间切开。
            start = new SwiftPoint(file, line, column);
            end = start;
            return true;
        }
        else if (!TrySplitDash(value, out left, out right))
        {
            return false;
        }

        if (!TryPoint(left, out var startFile, out var startLine, out var startColumn))
            return false;
        start = new SwiftPoint(startFile, startLine, startColumn);
        end = TryPoint(right, out var endFile, out var endLine, out var endColumn)
            ? new SwiftPoint(endFile.Length == 0 ? startFile : endFile, endLine, endColumn)
            : start;
        return true;
    }

    /** `decl` 里的引用目标: `@` 之后如果是一个位置就取它。 */
    public static string? Target(string? declaration)
    {
        if (string.IsNullOrEmpty(declaration))
            return null;
        var at = declaration.LastIndexOf('@');
        if (at < 0)
            return null;
        var tail = declaration[(at + 1)..];
        return TryParse(tail, out var start, out _) ? $"{start.File}:{start.Line}:{start.Column}" : null;
    }

    /** 去掉 `line:` 前缀后按最后两个 `:` 切出文件名、行、列; 只有一个冒号时是 `行:列`, 文件名留空。 */
    private static bool TryPoint(string text, out string file, out int line, out int column)
    {
        file = string.Empty;
        line = 0;
        column = 0;
        var value = text.Trim();
        if (value.Length == 0)
            return false;
        var last = value.LastIndexOf(':');
        if (last <= 0 || !int.TryParse(value[(last + 1)..], out column))
            return false;
        var previous = value.LastIndexOf(':', last - 1);
        if (previous < 0)
            return int.TryParse(value[..last], out line);
        if (!int.TryParse(value[(previous + 1)..last], out line))
            return false;
        var name = value[..previous];
        file = name is "line" ? string.Empty : name;
        return true;
    }

    /** 无空格写法: 从右往左找那个让尾部成为 `行:列-行:列` 的连字符。 */
    private static bool TrySplitDash(string value, out string left, out string right)
    {
        left = value;
        right = value;
        for (var index = value.Length - 1; index > 0; index--)
        {
            if (value[index] != '-')
                continue;
            var tail = value[(index + 1)..];
            if (!TryPoint(tail, out _, out _, out _))
                continue;
            left = value[..index];
            right = tail;
            return true;
        }

        return false;
    }
}
