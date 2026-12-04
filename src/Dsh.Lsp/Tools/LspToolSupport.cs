using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** 工具面共用的取值与输出骨架: 每个工具在自己的实现里只声明自己的参数与要点。 */
public static class LspToolSupport
{
    public const string PathDescription = "Source file path, relative to root when not absolute.";
    public const string RootDescription = "Workspace root. Defaults to the session working directory.";
    public const string LineDescription = "1-based line.";
    public const string CharacterDescription = "1-based UTF-16 column.";

    public static ToolOutputDefinition Output()
        => new(
            new JsonObject { ["type"] = "object", ["additionalProperties"] = true },
            (_, value) => [new TextBlock(value.GetRawText())]);

    public static JsonObject PathParameter()
        => new() { ["type"] = "string", ["description"] = PathDescription };

    public static JsonObject RootParameter()
        => new() { ["type"] = "string", ["description"] = RootDescription };

    public static JsonObject LineParameter(string description = LineDescription)
        => new() { ["type"] = "number", ["description"] = description };

    public static JsonObject CharacterParameter(string description = CharacterDescription)
        => new() { ["type"] = "number", ["description"] = description };

    public static JsonObject StringParameter(string description)
        => new() { ["type"] = "string", ["description"] = description };

    public static JsonObject NumberParameter(string description)
        => new() { ["type"] = "number", ["description"] = description };

    public static JsonObject BooleanParameter(string description, bool defaultValue = false)
        => new() { ["type"] = "boolean", ["description"] = description, ["default"] = defaultValue };

    public static JsonObject StringArrayParameter(string description)
        => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = description,
        };

    public static JsonObject Parameters(
        JsonObject properties,
        params string[] required)
    {
        properties["root"] = RootParameter();
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(name => (JsonNode?)name).ToArray()),
        };
    }

    /** 三项必备元数据之一: 这一层数据实际来自哪里。 */
    public static JsonObject Metadata(string source, bool partial = false, string? missing = null)
        => new()
        {
            ["source"] = source,
            ["partial"] = partial,
            ["missing"] = missing,
        };

    /** 工具分组: 同一类问题归一组, 组内工具在披露前对模型不可见。 */
    public const string StructureGroup = "lsp:structure";
    public const string TypesGroup = "lsp:types";
    public const string GraphGroup = "lsp:graph";
    public const string EditGroup = "lsp:edit";

    /** 工具声明的超时预算; 真正生效的是连接层每次请求的 LspClientOptions.RequestTimeout。 */
    public const int DefaultTimeoutMs = 30_000;

    /**
     * 走降级路径时标注证据强度:
     * evidence = 原文照搬的服务器文本(例如把 hover 当类型);
     * heuristic = 按名字或位置推断(例如把同名符号当引用)。
     */
    public static JsonObject Derived(string kind)
        => new() { ["kind"] = kind };

    public static bool Bool(JsonElement args, string name, bool fallback = false)
        => args.TryGetProperty(name, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    public static int Int(JsonElement args, string name, int fallback)
        => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
            ? number
            : fallback;

    public static HashSet<string> Strings(JsonElement args, string name)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (!args.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return values;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text)
                values.Add(text);
        }

        return values;
    }

    /** 解析一个路径型参数: 相对路径按 root 展开, root 缺省时用会话工作目录。 */
    public static string ResolvePath(JsonElement args, string name, ToolRunContext exec)
    {
        var value = LspJson.String(args, name) ?? throw new ArgumentException($"{name} is required");
        var root = LspJson.String(args, "root")
            ?? exec.Agent?.Session.WorkingDirectory
            ?? Environment.CurrentDirectory;
        return Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
    }

    /** 1-based 入参换成 LSP 的 0-based 位置, 与既有工具保持同一套换算。 */
    public static LspPosition Position(JsonElement args)
        => new(
            Math.Max(0, Int(args, "line", 1) - 1),
            Math.Max(0, Int(args, "character", 1) - 1));

    /** 语言专属工具的共同入口: 解析 path/root, 读盘, 建文档, 再算请求范围。 */
    public static async Task<(LspDocument Document, LspRange Range)> LocateAsync(
        JsonElement args,
        ToolRunContext exec,
        string languageId)
    {
        var path = LspJson.String(args, "path") ?? throw new ArgumentException("path is required");
        var root = LspJson.String(args, "root")
            ?? exec.Agent?.Session.WorkingDirectory
            ?? Environment.CurrentDirectory;
        var fullPath = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var text = await File.ReadAllTextAsync(fullPath, exec.Signal).ConfigureAwait(false);
        var document = LspDocument.Create(LspDocumentUri.FromPath(fullPath), languageId, text);
        var start = Position(args);
        var end = new LspPosition(
            Math.Max(0, (Int(args, "end_line", start.Line + 1)) - 1),
            Math.Max(0, (Int(args, "end_character", start.Character + 1)) - 1));
        return (document, new LspRange(start, end));
    }

    public static JsonObject Range(LspRange range)
        => new()
        {
            ["start"] = new JsonObject { ["line"] = range.Start.Line, ["character"] = range.Start.Character },
            ["end"] = new JsonObject { ["line"] = range.End.Line, ["character"] = range.End.Character },
        };

    public static JsonObject Location(LspLocation location)
        => new() { ["uri"] = location.Uri, ["range"] = Range(location.Range) };

    public static JsonArray Locations(IReadOnlyList<LspLocation> locations)
        => new(locations.Select(location => (JsonNode?)Location(location)).ToArray());

    /** 大结果统一按 limit 截断并给出 more/next, 调用方不必各自实现翻页。 */
    public static (IReadOnlyList<T> Page, bool More) Page<T>(IReadOnlyList<T> items, int limit, int offset)
    {
        if (limit <= 0 || items.Count <= offset)
            return ([], offset < items.Count);
        var take = Math.Min(limit, items.Count - offset);
        return (items.Skip(offset).Take(take).ToArray(), offset + take < items.Count);
    }
}
