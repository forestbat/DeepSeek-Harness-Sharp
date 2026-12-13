using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** 工具面共用的取值与输出骨架: 每个工具在自己的实现里只声明自己的参数与要点。 */
public static class LspToolSupport
{
    public const string PathDescription = "Source file path; absolute, or relative to root.";
    public const string RootDescription = "Workspace root. Defaults to the LSP endpoint process working directory, which is not the caller's directory: pass root (or an absolute path) when they differ.";
    public const string LineDescription = "1-based line.";
    public const string CharacterDescription = "1-based UTF-16 column.";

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

    /**
     * 两种"结果不完整"分开报: pending 是服务器还在算, truncated 是被 limit 截断。
     *
     * partial 表示二者之一, 供只看布尔值的调用方; 调用方要区分原因时读 pending 与 truncated。
     */
    public static JsonObject Metadata(string source, string? pending, bool truncated)
        => new()
        {
            ["source"] = source,
            ["partial"] = pending is not null || truncated,
            ["pending"] = pending,
            ["truncated"] = truncated,
            ["missing"] = pending ?? (truncated ? TruncatedReason : null),
        };

    public const string TruncatedReason = "result paginated by limit";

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

    /** 1-based 入参换成 LSP 的 0-based 位置, 与既有工具保持同一套换算。 */
    public static LspPosition Position(JsonElement args)
        => new(
            Math.Max(0, Int(args, "line", 1) - 1),
            Math.Max(0, Int(args, "character", 1) - 1));

    /** 语言专属工具的共同入口: 解析 path/root, 读盘, 建文档, 再算请求范围。 */
    public static async Task<(LspDocument Document, LspRange Range)> LocateAsync(
        JsonElement args,
        LspToolCall call,
        string languageId)
    {
        var fullPath = call.Resolve(args, "path");
        var text = await File.ReadAllTextAsync(fullPath, call.Signal).ConfigureAwait(false);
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
