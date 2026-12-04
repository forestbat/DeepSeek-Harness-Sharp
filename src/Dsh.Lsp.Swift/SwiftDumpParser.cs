using System.Text;

namespace Dsh.Lsp.Swift;

/**
 * swiftc -dump-ast 的行文本解析。
 *
 * dump 的形状是 S 表达式: `(kind 属性… 子节点… )`, 属性有 `key=value`、带引号的字符串、`[...]` 位置,
 * 以及 `implicit` 这类开关。节点外还会夹杂错误行(`file:行:列: error: …`), 扫描时当噪声跳过。
 */
public static class SwiftDumpParser
{
    private enum TokenKind
    {
        Open,
        Close,
        Text,
        Bracket,
        Quoted,
        Angle,
    }

    private readonly record struct Token(TokenKind Kind, string Text);

    public static SwiftNode? Parse(string dump)
    {
        if (string.IsNullOrWhiteSpace(dump))
            return null;
        var tokens = Tokenize(dump);
        var nodes = new List<SwiftNode>();
        var index = 0;
        while (index < tokens.Count)
        {
            if (tokens[index].Kind != TokenKind.Open)
            {
                index++;
                continue;
            }

            if (ParseNode(tokens, ref index) is { } node)
                nodes.Add(node);
        }

        // 一次 dump 里每个文件各有一个 source_file: 多个文件时合成一个根, 跨文件的类型才找得到。
        var files = nodes.Where(node => node.Kind == "source_file").ToArray();
        if (files.Length == 1)
            return files[0];
        return nodes.Count == 0
            ? null
            : new SwiftNode("source_file", null, null, null, null, null, false, default, default, nodes);
    }

    private static SwiftNode? ParseNode(List<Token> tokens, ref int index)
    {
        if (index >= tokens.Count || tokens[index].Kind != TokenKind.Open)
            return null;
        index++;
        // 诊断信息里会原样回显源码行(`2 |  let p = Point(x: 1, y: 2)`), 那里的括号不是节点:
        // 节点名一定是小写蛇形标识符, 带 `:` 或 `=` 的一律当噪声。
        if (index >= tokens.Count || tokens[index].Kind != TokenKind.Text || !IsKindName(tokens[index].Text))
            return null;
        var kind = tokens[index].Text;
        index++;

        var attributes = new Attributes();
        var children = new List<SwiftNode>();
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (token.Kind == TokenKind.Close)
            {
                index++;
                break;
            }

            if (token.Kind == TokenKind.Open)
            {
                if (ParseNode(tokens, ref index) is { } child)
                    children.Add(child);
                continue;
            }

            index++;
            switch (token.Kind)
            {
                case TokenKind.Bracket:
                    attributes.ReadRange(token.Text);
                    break;
                case TokenKind.Quoted:
                    attributes.Name ??= token.Text;
                    break;
                case TokenKind.Angle:
                    break;
                default:
                    index = attributes.ReadText(tokens, index - 1) + 1;
                    break;
            }
        }

        return new SwiftNode(
            kind,
            attributes.Name,
            attributes.InterfaceType,
            attributes.Type,
            attributes.Decl,
            attributes.Access,
            attributes.IsImplicit,
            attributes.Start,
            attributes.End,
            children);
    }

    /** 逐个属性累积: `key=value` 的值可能和键同一个 token, 也可能是紧跟的引号或方括号。 */
    private sealed class Attributes
    {
        public string? Name;
        public string? InterfaceType;
        public string? Type;
        public string? Decl;
        public string? Access;
        public bool IsImplicit;
        public bool HasRange;
        public SwiftPoint Start;
        public SwiftPoint End;

        /** 从 tokens[index] 开始读一个属性, 返回它吃掉的最后一个下标。 */
        public int ReadText(List<Token> tokens, int index)
        {
            var text = tokens[index].Text;
            if (text == "implicit")
            {
                IsImplicit = true;
                return index;
            }

            var equals = text.IndexOf('=');
            if (equals < 0)
                return index;
            var key = text[..equals];
            var value = text[(equals + 1)..];
            var last = index;
            if (value.Length == 0 && index + 1 < tokens.Count)
            {
                last = index + 1;
                value = tokens[last].Text;
            }

            switch (key)
            {
                case "interface_type":
                    InterfaceType = value;
                    break;
                case "type":
                    Type = value;
                    break;
                case "decl":
                    Decl = value;
                    break;
                case "access":
                    Access = value;
                    break;
                case "range":
                    ReadRange(value);
                    break;
                case "location":
                    // 没有 range 的节点(部分隐式表达式)只有 location: 当成点来用。
                    if (!HasRange)
                        ReadPoint(value);
                    break;
            }

            return last;
        }

        public void ReadRange(string text)
        {
            if (!SwiftLocations.TryParse(text, out var start, out var end))
                return;
            HasRange = true;
            Start = start;
            End = end;
        }

        private void ReadPoint(string text)
        {
            if (!SwiftLocations.TryParse(text, out var point, out _))
                return;
            Start = point;
            End = point;
        }
    }    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }

            switch (character)
            {
                case '(':
                    tokens.Add(new Token(TokenKind.Open, "("));
                    index++;
                    continue;
                case ')':
                    tokens.Add(new Token(TokenKind.Close, ")"));
                    index++;
                    continue;
                case '"':
                    index = ReadDelimited(text, index, '"', tokens);
                    continue;
                case '[':
                    index = ReadDelimited(text, index, ']', tokens);
                    continue;
                case '<':
                    index = ReadDelimited(text, index, '>', tokens);
                    continue;
            }

            var start = index;
            while (index < text.Length && !IsSeparator(text[index]))
                index++;
            if (index > start)
                tokens.Add(new Token(TokenKind.Text, text[start..index]));
            else
                index++;
        }

        return tokens;
    }

    /** 读一段以 end 结尾的内容; 引号内的转义引号不算结束。 */
    private static int ReadDelimited(string text, int index, char end, List<Token> tokens)
    {
        var kind = end switch
        {
            '"' => TokenKind.Quoted,
            '[' => TokenKind.Bracket,
            _ => TokenKind.Angle,
        };
        var start = index + 1;
        var cursor = start;
        while (cursor < text.Length)
        {
            if (kind == TokenKind.Quoted && text[cursor] == '\\')
            {
                cursor += 2;
                continue;
            }

            if (text[cursor] == end)
            {
                // dump 里的路径与字符串是转义过的(`D:\\work\\a.swift`), 取出来之前要还原。
                tokens.Add(new Token(kind, Unescape(text[start..cursor])));
                return cursor + 1;
            }

            cursor++;
        }

        // 没有配对的结束符: 当作普通文本, 避免整段被吞掉。
        tokens.Add(new Token(TokenKind.Text, text[index..]));
        return text.Length;
    }

    private static bool IsSeparator(char character)
        => char.IsWhiteSpace(character) || character is '(' or ')' or '[' or ']' or '"' or '<' or '>';

    /** 节点名: 小写、数字与下划线, 例如 `struct_decl`、`declref_expr`、`member_ref_expr`。 */
    private static bool IsKindName(string text)
        => text.Length > 0 && text.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_');

    /** 只还原反斜杠与引号: 其余转义在 Swift 源码字符串里有自己的含义, 原样留着更有用。 */
    private static string Unescape(string text)
    {
        if (!text.Contains('\\', StringComparison.Ordinal))
            return text;
        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\\' && index + 1 < text.Length && text[index + 1] is '\\' or '"')
            {
                builder.Append(text[index + 1]);
                index++;
                continue;
            }

            builder.Append(text[index]);
        }

        return builder.ToString();
    }
}
