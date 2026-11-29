using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Language;

/**
 * Shell 没有类型系统: 它的真实强项是变量作用域与命令结构。
 *
 * 这里按 POSIX 的引用规则切词 (单引号不展开、双引号保留变量、反斜杠转义),
 * 再分函数内的赋值与使用、命令与参数、管道阶段。判不准的一律不报。
 */
public sealed class ShellLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "shellscript";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Dynamic,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.Coercion,
        LanguageMemberKinds.None,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "shell_scope",
            Description = "Group shell variable definitions and uses by the function they belong to, and list commands with their arguments and pipeline stages.",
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
            Disclosure = new ToolDisclosure("lsp:shellscript", "Shell scopes and commands."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var lexical = Lex(document.Text);
        var functions = new JsonArray();
        foreach (var function in lexical.Functions)
        {
            functions.Add(new JsonObject
            {
                ["name"] = function.Name,
                ["range"] = Position(document, function.Offset, function.Offset + function.Name.Length),
            });
        }

        var variables = new JsonObject();
        foreach (var variable in lexical.Variables)
        {
            var entry = new JsonObject
            {
                ["scope"] = variable.Scope,
                ["definitions"] = new JsonArray(variable.Definitions
                    .Select(offset => (JsonNode?)Position(document, offset, offset + variable.Name.Length))
                    .ToArray()),
                ["uses"] = new JsonArray(variable.Uses
                    .Select(offset => (JsonNode?)Position(document, offset, offset + variable.Name.Length))
                    .ToArray()),
            };
            variables[variable.Name] = entry;
        }

        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("shell-lexer", false),
            ["functions"] = functions,
            ["variables"] = variables,
            ["commands"] = new JsonArray(lexical.Commands
                .Select(command => (JsonNode?)new JsonObject
                {
                    ["name"] = command.Name,
                    ["arguments"] = new JsonArray(command.Arguments
                        .Select(argument => (JsonNode?)argument)
                        .ToArray()),
                    ["stage"] = command.Stage,
                    ["range"] = Position(document, command.Offset, command.Offset + command.Name.Length),
                })
                .ToArray()),
            ["pipelines"] = lexical.Pipelines,
        };
    }

    private static JsonObject Position(LspDocument document, int start, int end)
    {
        var range = LspToolSupport.Range(new LspRange(SourceColumns.At(document, start), SourceColumns.At(document, end)));
        return new JsonObject { ["start"] = range["start"]!.DeepClone(), ["end"] = range["end"]!.DeepClone() };
    }

    private sealed record ShellFunction(string Name, int Offset);

    private sealed record ShellCommand(string Name, IReadOnlyList<string> Arguments, int Offset, int Stage);

    private sealed class ShellVariable(string name, string scope)
    {
        public string Name { get; } = name;

        public string Scope { get; } = scope;

        public List<int> Definitions { get; } = [];

        public List<int> Uses { get; } = [];
    }

    private sealed record ShellLexicon(
        IReadOnlyList<ShellFunction> Functions,
        IReadOnlyList<ShellVariable> Variables,
        IReadOnlyList<ShellCommand> Commands,
        int Pipelines);

    /**
     * 逐字符扫描: 维护「当前所在的函数」、当前简单命令的参数列表与管道阶段。
     *
     * 赋值语句 `NAME=value` 算定义, `$NAME`/`${NAME}` 算使用, 其余行首词算命令。
     */
    private static ShellLexicon Lex(string text)
    {
        var functions = new List<ShellFunction>();
        var variables = new Dictionary<string, ShellVariable>(StringComparer.Ordinal);
        var order = new List<string>();
        var commands = new List<ShellCommand>();
        var pipelines = 1;
        var scope = "script";
        var depth = 0;
        var functionDepth = -1;
        var commandStart = -1;
        var builder = new StringBuilder();
        var words = new List<(string Value, int Offset)>();
        var stage = 0;
        var index = 0;

        void Flush()
        {
            if (builder.Length > 0)
            {
                words.Add((builder.ToString(), commandStart));
                builder.Clear();
            }

            commandStart = -1;
        }

        void CompleteCommand()
        {
            Flush();
            if (words.Count > 0)
                commands.Add(new ShellCommand(words[0].Value, words.Skip(1).Select(word => word.Value).ToArray(), words[0].Offset, stage));
            words.Clear();
            stage = 0;
        }

        ShellVariable Variable(string name, string owner)
        {
            if (!variables.TryGetValue(name, out var variable))
            {
                variable = new ShellVariable(name, owner);
                variables[name] = variable;
                order.Add(name);
            }

            return variable;
        }

        while (index < text.Length)
        {
            var current = text[index];
            if (current == '\n')
            {
                CompleteCommand();
                index++;
                continue;
            }

            if (current is ' ' or '\t')
            {
                Flush();
                index++;
                continue;
            }

            if (current == '#' && (index == 0 || text[index - 1] is '\n' or ' ' or '\t' or ';'))
            {
                while (index < text.Length && text[index] != '\n')
                    index++;
                continue;
            }

            if (current == '|')
            {
                CompleteCommand();
                if (index + 1 < text.Length && text[index + 1] == '|')
                {
                    index += 2;
                    continue;
                }

                stage++;
                pipelines++;
                index++;
                continue;
            }

            if (current is ';' or '&')
            {
                CompleteCommand();
                index++;
                continue;
            }

            if (current == '{')
            {
                depth++;
                Flush();
                index++;
                continue;
            }

            if (current == '}')
            {
                depth--;
                CompleteCommand();
                if (functionDepth >= 0 && depth <= functionDepth)
                {
                    scope = "script";
                    functionDepth = -1;
                }

                index++;
                continue;
            }

            if (current is '\'' or '"')
            {
                if (commandStart < 0)
                    commandStart = index;
                var quote = current;
                index++;
                while (index < text.Length && text[index] != quote)
                {
                    if (quote == '"' && text[index] == '$')
                    {
                        var (name, next) = VariableName(text, index);
                        if (name is not null)
                            Variable(name, scope).Uses.Add(index);
                        index = next;
                        continue;
                    }

                    if (quote == '"' && text[index] == '\\' && index + 1 < text.Length)
                        index++;
                    builder.Append(text[index]);
                    index++;
                }

                index++;
                continue;
            }

            if (current == '\\' && index + 1 < text.Length)
            {
                if (text[index + 1] == '\n')
                {
                    index += 2;
                    continue;
                }

                builder.Append(text[index + 1]);
                index += 2;
                continue;
            }

            if (current == '$')
            {
                var (name, next) = VariableName(text, index);
                if (name is not null)
                {
                    if (commandStart < 0)
                        commandStart = index;
                    Variable(name, scope).Uses.Add(index);
                    builder.Append(name);
                    index = next;
                    continue;
                }
            }

            if (char.IsLetter(current) || current is '_' || char.IsDigit(current))
            {
                var start = index;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] is '_' or '-' or '.' or '/' or ':' or '='))
                    index++;
                var word = text[start..index];
                // 赋值: NAME=value 在同一个词内出现等号时按定义处理。
                var equals = word.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0 && IsIdentifier(word[..equals]))
                {
                    Variable(word[..equals], scope).Definitions.Add(start);
                    continue;
                }

                if (IsIdentifier(word) && FollowedByParentheses(text, index))
                {
                    functions.Add(new ShellFunction(word, start));
                    scope = word;
                    functionDepth = depth + 1;
                    Flush();
                    continue;
                }

                if (commandStart < 0)
                    commandStart = start;
                builder.Append(word);
                continue;
            }

            Flush();
            index++;
        }

        CompleteCommand();
        return new ShellLexicon(functions, order.Select(name => variables[name]).ToArray(), commands, pipelines);
    }

    /** 函数定义写作 name() : 词后面紧跟括号就是定义, 括号本身不参与词。 */
    private static bool FollowedByParentheses(string text, int index)
    {
        var cursor = index;
        while (cursor < text.Length && text[cursor] is ' ' or '\t')
            cursor++;
        return cursor + 1 < text.Length && text[cursor] == '(' && text[cursor + 1] == ')';
    }

    private static bool IsIdentifier(string candidate)
        => candidate.Length > 0 && (char.IsLetter(candidate[0]) || candidate[0] == '_')
            && candidate.All(character => char.IsLetterOrDigit(character) || character == '_');

    /** `$NAME` 与 `${NAME}` 都解析; 返回名字与下一个位置。 */
    private static (string? Name, int Next) VariableName(string text, int index)
    {
        var cursor = index + 1;
        if (cursor >= text.Length)
            return (null, index + 1);
        if (text[cursor] == '{')
        {
            cursor++;
            var start = cursor;
            while (cursor < text.Length && text[cursor] != '}')
                cursor++;
            var name = text[start..cursor];
            return (IsIdentifier(name) ? name : null, Math.Min(text.Length, cursor + 1));
        }

        var begin = cursor;
        while (cursor < text.Length && (char.IsLetterOrDigit(text[cursor]) || text[cursor] == '_'))
            cursor++;
        var plain = text[begin..cursor];
        return (IsIdentifier(plain) ? plain : null, cursor);
    }
}
