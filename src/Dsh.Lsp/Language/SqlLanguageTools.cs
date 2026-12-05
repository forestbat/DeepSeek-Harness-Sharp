using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Language;

/**
 * SQL 没有类型系统: 它的真实强项是标识符绑定。
 *
 * 这里做两件事: 从 DDL 建表/列目录, 再按 FROM/JOIN 的别名把语句里的标识符绑到表和列上。
 * 绑不上的标识符如实报 unresolved, 不猜。
 */
public sealed class SqlLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "sql";

    private static readonly HashSet<string> ClauseKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "ON", "USING", "WHERE", "GROUP", "ORDER",
        "HAVING", "LIMIT", "OFFSET", "UNION", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE", "RETURNING",
        "WITH", "AS", "SELECT", "DISTINCT", "AND", "OR", "NOT", "NULL", "COUNT", "SUM", "AVG", "MIN", "MAX",
    };

    private static readonly HashSet<string> ConstraintKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRIMARY", "FOREIGN", "UNIQUE", "CHECK", "CONSTRAINT", "KEY", "INDEX", "EXCLUDE", "LIKE",
    };

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Nominal,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.Implicit,
        LanguageMemberKinds.Field,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "sql_resolve",
            Description = "Build the table and column catalog from the DDL in a SQL file and bind every identifier in the statements to a table, reporting the ones that cannot be bound.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = ExecuteAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:sql", "SQL table and column resolution."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var tokens = Tokenize(document.Text);
        var catalog = Catalog(tokens);
        var statements = Statements(tokens, catalog, document);
        var unresolved = statements
            .SelectMany(statement => statement["references"]!.AsArray())
            .Where(reference => reference!["table"] is null && reference["kind"]!.GetValue<string>() == "column")
            .Select(reference => reference!["name"]!.GetValue<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var tables = new JsonObject();
        foreach (var (name, columns) in catalog)
            tables[name] = new JsonArray(columns.Select(column => (JsonNode?)column).ToArray());

        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                "sql-catalog",
                unresolved.Length > 0,
                unresolved.Length > 0 ? "some identifiers could not be bound to a table" : null),
            ["tables"] = tables,
            ["statements"] = new JsonArray(statements.Select(statement => (JsonNode?)statement).ToArray()),
            ["unresolved"] = unresolved.Length == 0
                ? null
                : new JsonArray(unresolved.Select(name => (JsonNode?)name).ToArray()),
        };
    }

    private readonly record struct Token(string Value, int Offset, bool Quoted, bool IsWord);

    /** 去掉注释与字符串字面量, 其余按标识符/符号切分; 每个 token 记住字节偏移。 */
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var index = 0;
        while (index < text.Length)
        {
            var current = text[index];
            if (char.IsWhiteSpace(current))
            {
                index++;
                continue;
            }

            if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
            {
                while (index < text.Length && text[index] != '\n')
                    index++;
                continue;
            }

            if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                index += 2;
                while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/'))
                    index++;
                index = Math.Min(text.Length, index + 2);
                continue;
            }

            if (current is '\'' or '"' or '`' or '[')
            {
                var closing = current == '[' ? ']' : current;
                var start = index;
                index++;
                var builder = new StringBuilder();
                while (index < text.Length && text[index] != closing)
                {
                    builder.Append(text[index]);
                    index++;
                }

                index = Math.Min(text.Length, index + 1);
                tokens.Add(new Token(builder.ToString(), start, current == '"', false));
                continue;
            }

            if (char.IsLetterOrDigit(current) || current is '_' or '@' or '$')
            {
                var start = index;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] is '_' or '@' or '$'))
                    index++;
                tokens.Add(new Token(text[start..index], start, false, true));
                continue;
            }

            tokens.Add(new Token(current.ToString(), index, false, false));
            index++;
        }

        return tokens;
    }

    /** CREATE TABLE 建目录: 只认顶层列名, 跳过约束关键字开头的项。 */
    private static Dictionary<string, List<string>> Catalog(List<Token> tokens)
    {
        var catalog = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index + 2 < tokens.Count; index++)
        {
            if (!Is(tokens[index], "CREATE") || !Is(tokens[index + 1], "TABLE"))
                continue;
            var nameIndex = index + 2;
            if (Is(tokens[nameIndex], "IF"))
                nameIndex += 3;
            if (nameIndex >= tokens.Count)
                break;
            var name = Name(tokens[nameIndex]);
            var open = nameIndex + 1;
            while (open < tokens.Count && tokens[open].Value != "(")
                open++;
            var columns = new List<string>();
            var depth = 0;
            var expectColumn = true;
            for (var cursor = open; cursor < tokens.Count; cursor++)
            {
                var token = tokens[cursor];
                if (token.Value == "(")
                {
                    depth++;
                    continue;
                }

                if (token.Value == ")")
                {
                    depth--;
                    if (depth == 0)
                        break;
                    continue;
                }

                if (depth == 1 && token.Value == ",")
                {
                    expectColumn = true;
                    continue;
                }

                if (depth != 1 || !expectColumn || !token.IsWord)
                    continue;
                expectColumn = false;
                if (!ConstraintKeywords.Contains(token.Value))
                    columns.Add(token.Value);
            }

            catalog[name] = columns;
        }

        return catalog;
    }

    /** 逐条语句解析 FROM/JOIN 的别名, 再把标识符绑到表列。 */
    private static List<JsonObject> Statements(List<Token> tokens, Dictionary<string, List<string>> catalog, Dsh.Lsp.Client.LspDocument document)
    {
        var statements = new List<JsonObject>();
        var start = 0;
        for (var index = 0; index <= tokens.Count; index++)
        {
            var atEnd = index == tokens.Count;
            if (!atEnd && tokens[index].Value != ";")
                continue;
            if (index > start)
                statements.Add(Statement(tokens.GetRange(start, index - start), catalog, document));
            start = index + 1;
        }

        return statements;
    }

    private static JsonObject Statement(List<Token> tokens, Dictionary<string, List<string>> catalog, Dsh.Lsp.Client.LspDocument document)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < tokens.Count; index++)
        {
            if (!Is(tokens[index], "FROM") && !Is(tokens[index], "JOIN"))
                continue;
            var cursor = index + 1;
            if (cursor >= tokens.Count || !tokens[cursor].IsWord)
                continue;
            var table = Name(tokens[cursor]);
            if (cursor + 2 < tokens.Count && tokens[cursor + 1].Value == "." && tokens[cursor + 2].IsWord)
            {
                table = Name(tokens[cursor + 2]);
                cursor += 2;
            }

            aliases[table] = table;
            cursor++;
            if (cursor < tokens.Count && Is(tokens[cursor], "AS"))
                cursor++;
            if (cursor < tokens.Count && tokens[cursor].IsWord && !ClauseKeywords.Contains(tokens[cursor].Value))
                aliases[Name(tokens[cursor])] = table;
        }

        // 只有数据语句才谈得上把列绑到表上; DDL 的列名已经进了目录。
        var isDataStatement = tokens.Count > 0
            && (Is(tokens[0], "SELECT") || Is(tokens[0], "INSERT") || Is(tokens[0], "UPDATE")
                || Is(tokens[0], "DELETE") || Is(tokens[0], "WITH"));
        var references = new List<JsonObject>();
        for (var index = 0; isDataStatement && index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (!token.IsWord || ClauseKeywords.Contains(token.Value))
                continue;
            var next = index + 1 < tokens.Count ? tokens[index + 1].Value : string.Empty;
            var previous = index > 0 ? tokens[index - 1].Value : string.Empty;
            var qualified = previous == ".";
            if (qualified)
                continue;

            string? table = null;
            string? column = null;
            if (catalog.ContainsKey(token.Value))
            {
                table = Name(token);
                references.Add(Reference(token, "table", table, null, document));
                continue;
            }

            if (next == "." && index + 2 < tokens.Count)
            {
                var qualifier = Name(token);
                if (aliases.TryGetValue(qualifier, out var resolved))
                {
                    table = resolved;
                    column = tokens[index + 2].Value;
                }

                references.Add(Reference(token, "column", table, column, document));
                continue;
            }

            var owners = aliases.Values
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(owner => catalog.TryGetValue(owner, out var columns)
                    && columns.Contains(token.Value, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (IsNumber(token.Value) || next == "(" || next == ".")
                continue;
            references.Add(owners.Length == 1
                ? Reference(token, "column", owners[0], token.Value, document)
                : Reference(token, "column", null, token.Value, document));
        }

        var command = tokens.Count > 0 ? tokens[0].Value.ToUpperInvariant() : "UNKNOWN";
        var first = tokens.Count == 0 ? 0 : tokens[0].Offset;
        var last = tokens.Count == 0 ? 0 : tokens[^1].Offset;
        return new JsonObject
        {
            ["command"] = command,
            ["range"] = Range(document, first, last),
            ["references"] = new JsonArray(references.Select(reference => (JsonNode?)reference).ToArray()),
        };
    }

    private static JsonObject Reference(Token token, string kind, string? table, string? column, Dsh.Lsp.Client.LspDocument document)
        => new()
        {
            ["name"] = token.Value,
            ["kind"] = kind,
            ["table"] = table,
            ["column"] = column,
            ["range"] = Range(document, token.Offset, token.Offset + token.Value.Length),
        };

    /** token 记的是字节偏移, 输出统一换回 LSP 的行列。 */
    private static JsonObject Range(Dsh.Lsp.Client.LspDocument document, int start, int end)
        => new()
        {
            ["start"] = LspToolSupport.Range(new LspRange(SourceColumns.At(document, start), SourceColumns.At(document, end)))["start"]!.DeepClone(),
            ["end"] = LspToolSupport.Range(new LspRange(SourceColumns.At(document, start), SourceColumns.At(document, end)))["end"]!.DeepClone(),
        };

    private static bool IsNumber(string value)
        => value.Length > 0 && value.All(character => char.IsDigit(character) || character == '.');

    private static bool Is(Token token, string keyword)
        => token.IsWord && token.Value.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    private static string Name(Token token)
        => token.Value.Contains('.') ? token.Value[(token.Value.LastIndexOf('.') + 1)..] : token.Value;
}
