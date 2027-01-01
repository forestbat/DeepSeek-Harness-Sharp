using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/** 工具面共用的取值与输出骨架: 每个工具在自己的实现里只声明自己的参数与要点。 */
public static class LspToolSupport
{
    public const string PathDescription = "Source file path; absolute, or relative to root.";
    public const string RootDescription = "Workspace root. Defaults to the LSP endpoint process working directory, which is not the caller's directory: pass root (or an absolute path) when they differ.";
    public const string LineDescription = "1-based line.";
    public const string CharacterDescription = "1-based UTF-16 column; omit to anchor on the first name on that line.";
    public const string CoordinateDescription = "Lines and characters are 1-based, matching line/character, so a returned range.start can be passed straight back in.";
    public const string WaitDescription = "Wait up to this many milliseconds for the server to finish loading before answering.";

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

    public static JsonObject CursorParameter()
        => new()
        {
            ["type"] = "integer",
            ["description"] = "Offset to continue from, as returned by next.",
        };

    public static JsonObject WaitParameter() => NumberParameter(WaitDescription);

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

    /** 三项必备元数据之一: 这一层数据实际来自哪里; 这里只说"不全"和原因, 不猜状态。 */
    public static JsonObject Metadata(string source, bool partial = false, string? missing = null)
        => new()
        {
            ["source"] = source,
            ["partial"] = partial,
            ["pending"] = null,
            ["truncated"] = false,
            ["missing"] = missing,
        };

    /**
     * 两种"结果不完整"分开报: pending 是服务器还在算, truncated 是被 limit 截断。
     *
     * partial 表示三者之一, 供只看布尔值的调用方; 调用方要区分原因时读 pending 与 truncated。
     */
    public static JsonObject Metadata(string source, string? pending, bool truncated, string? failure = null)
        => new()
        {
            ["source"] = source,
            ["partial"] = pending is not null || truncated || failure is not null,
            ["pending"] = pending,
            ["truncated"] = truncated,
            ["missing"] = pending ?? failure ?? (truncated ? TruncatedReason : null),
        };

    public const string TruncatedReason = "result paginated by limit";

    /** 语言族清单类输出(scoped members/declarations)的默认分页大小。 */
    public const int DefaultPageLimit = 200;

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

    /**
     * 点查询的锚点: line 必填, character 缺省时落到该行第一个名字上。
     *
     * 缺省列号落到第 1 列通常是缩进或方括号, 服务器在那里答"没有符号",
     * 与"这个符号没有引用/没有成员"是同一个返回值, 调用方无法区分。
     */
    public static LspPosition Anchor(JsonElement args, LspDocument document)
    {
        var line = LspJson.Int32(args, "line")
            ?? throw new ArgumentException("line is required: pass the 1-based line of the symbol.");
        var index = Math.Max(0, line - 1);
        var character = LspJson.Int32(args, "character") ?? FirstNameColumn(document, index);
        return new LspPosition(index, Math.Max(0, character - 1));
    }

    /** 这一列上是不是一个名字: 落在空白、括号或特性符号上时, 服务器不会给出任何符号。 */
    public static bool OnName(LspDocument document, LspPosition position)
        => document.OffsetAt(position) is var offset
            && offset >= 0
            && offset < document.Text.Length
            && IsNameCharacter(document.Text[offset]);

    /** 入参坐标靠文件文本校正: 这一步不依赖服务器, 所以"坐标没落在名字上"在起服务器之前就报得出来。 */
    public static async Task<LspDocument> ReadDocumentAsync(
        string path,
        LspToolCall call,
        string languageId)
        => LspDocument.Create(
            LspDocumentUri.FromPath(path),
            languageId,
            await File.ReadAllTextAsync(path, call.Signal).ConfigureAwait(false));

    /** 该行原文, 用于告诉调用方坐标落到了什么上面。 */
    public static string LineText(LspDocument document, int line)
    {
        var length = document.LineLength(line);
        return length <= 0 ? string.Empty : document.Slice(new LspRange(new LspPosition(line, 0), new LspPosition(line, length)));
    }

    internal static string RequireName(LspDocument document, LspPosition position, string tool)
    {
        if (OnName(document, position))
            return string.Empty;
        var line = position.Line + 1;
        var character = position.Character + 1;
        var text = LineText(document, position.Line).Trim();
        return $"{tool} needs a position on a name: line {line} character {character} lands on '{(position.Character < document.LineLength(position.Line) ? document.Text[document.OffsetAt(position)] : ' ')}' in \"{Clip(text)}\". Pass the 1-based column inside the identifier.";
    }

    private static string Clip(string text)
        => text.Length <= 120 ? text : string.Concat(text.AsSpan(0, 120), "…");

    /** 声明行开头的修饰符、声明关键字与基元类型名不是被声明的符号名: 缺省列号跳过它们, 落到真正的名字上。 */
    private static readonly HashSet<string> LeadingKeywords = new(StringComparer.Ordinal)
    {
        "public", "private", "protected", "internal", "file", "static", "readonly", "sealed", "abstract",
        "virtual", "override", "partial", "async", "unsafe", "extern", "new", "const", "volatile", "required",
        "final", "native", "synchronized", "transient", "default", "strictfp", "export", "declare",
        "namespace", "module", "package", "import", "using", "from", "open", "pub", "class", "struct",
        "interface", "enum", "record", "type", "trait", "impl", "func", "function", "fn", "def", "let", "var",
        "val", "mut", "ref", "out", "template", "typename", "typedef", "union", "return",
        "int", "long", "short", "char", "byte", "bool", "boolean", "float", "double", "decimal", "string",
        "void", "object", "dynamic", "any", "number", "bigint", "undefined", "usize", "isize", "rune", "uint",
        "i8", "i16", "i32", "i64", "i128", "u8", "u16", "u32", "u64", "u128", "f32", "f64",
    };

    private static int FirstNameColumn(LspDocument document, int line)
    {
        if (line < 0 || line >= document.LineCount)
            return 1;
        var text = LineText(document, line);
        var first = 0;
        var index = 0;
        while (index < text.Length)
        {
            if (!IsNameCharacter(text[index]))
            {
                index++;
                continue;
            }
            var start = index;
            while (index < text.Length && IsNameCharacter(text[index]))
                index++;
            if (first == 0)
                first = start + 1;
            if (!LeadingKeywords.Contains(text[start..index]))
                return start + 1;
        }

        return first == 0 ? 1 : first;
    }

    private static bool IsNameCharacter(char character)
        => char.IsLetterOrDigit(character) || character is '_' or '$';

    /** 语言专属工具的共同入口: 解析 path/root, 读盘, 建文档, 再算请求范围。 */
    public static async Task<(LspDocument Document, LspRange Range)> LocateAsync(
        JsonElement args,
        LspToolCall call,
        string languageId)
    {
        var fullPath = call.Resolve(args, "path");
        var text = await File.ReadAllTextAsync(fullPath, call.Signal).ConfigureAwait(false);
        var document = LspDocument.Create(LspDocumentUri.FromPath(fullPath), languageId, text);
        // 整文件工具只给 path: 没有 line 就没有锚点, 从文件头算起。
        var start = args.TryGetProperty("line", out _) ? Anchor(args, document) : LspPosition.Zero;
        var end = new LspPosition(
            Math.Max(0, (Int(args, "end_line", start.Line + 1)) - 1),
            Math.Max(0, (Int(args, "end_character", start.Character + 1)) - 1));
        return (document, new LspRange(start, end));
    }

    /**
     * 调用方给的窗口: 只给 line 时按整行解释, 起点让 Anchor 决定, 免得窗口又落回第 1 列。
     *
     * 没有 line 也没有 end_line 时没有窗口, 返回 null。
     */
    public static LspRange? Window(JsonElement args, LspDocument document)
    {
        if (!args.TryGetProperty("line", out _) && !args.TryGetProperty("end_line", out _))
            return null;
        var start = Anchor(args, document);
        return new LspRange(
            start,
            new LspPosition(
                Math.Max(0, (LspJson.Int32(args, "end_line") ?? start.Line + 1) - 1),
                Math.Max(0, (LspJson.Int32(args, "end_character") ?? start.Character + 1) - 1)));
    }

    /** 输出范围统一成 1-based, 与入参同一套基准: 返回的坐标可以直接再传回来。 */
    public static JsonObject Range(LspRange range)
        => new()
        {
            ["start"] = Position(range.Start),
            ["end"] = Position(range.End),
        };

    /** 输出坐标的 1-based 形式: 与 line/character 同一套基准。 */
    public static JsonObject Position(LspPosition position)
        => new()
        {
            ["line"] = position.Line + 1,
            ["character"] = position.Character + 1,
        };

    public static JsonObject Location(LspLocation location)
        => new() { ["uri"] = location.Uri, ["range"] = Range(location.Range) };

    public static JsonArray Locations(IReadOnlyList<LspLocation> locations)
        => new(locations.Select(location => (JsonNode?)Location(location)).ToArray());

    /** 给 wait_ms 的等待预算算剩余时间: 循环等待时用它把同一份预算分给几段 progress。 */
    public static TimeSpan Remaining(long deadline)
        => TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));

    /**
     * 服务器还在加载时等它, 有预算再重新取快照: 加载期间服务器照样回答, 只是可能只答了一部分。
     *
     * 先取一次快照把会话拉起来; 冷启动时 progress 还没到, 等完再刷新一轮快照才看得到 pending。
     */
    public static async Task<DocumentSnapshot> WaitForReadyAsync(
        LspWorkspace workspace,
        string path,
        JsonElement args,
        CancellationToken cancellationToken)
    {
        var waitMs = Math.Max(0, Int(args, "wait_ms", 0));
        var snapshot = await workspace.GetSnapshotAsync(path, null, cancellationToken).ConfigureAwait(false);
        if (waitMs == 0)
            return snapshot;
        return await WaitForReadyAsync(workspace, path, snapshot, Environment.TickCount64 + waitMs, cancellationToken)
            .ConfigureAwait(false);
    }

    /** 批量调用把同一份等待预算分给多个文件: 截止时间由调用方按页算一次。 */
    public static async Task<DocumentSnapshot> WaitForReadyAsync(
        LspWorkspace workspace,
        string path,
        DocumentSnapshot snapshot,
        long deadline,
        CancellationToken cancellationToken)
    {
        while (Environment.TickCount64 < deadline)
        {
            await workspace.WaitForPendingAsync(path, Remaining(deadline), cancellationToken).ConfigureAwait(false);
            snapshot = await workspace.RefreshSnapshotAsync(path, cancellationToken).ConfigureAwait(false);
            if (workspace.PendingWork(path) is null)
                break;
        }

        return snapshot;
    }

    /** 语言族清单类输出按 limit/cursor 分页: 写 field 当前页并补 total/more/next, 截断时更新 metadata。 */
    public static void AddPage<T>(
        JsonObject response,
        JsonObject metadata,
        JsonElement args,
        string field,
        IReadOnlyList<T> items,
        Func<T, JsonNode?> render,
        int defaultLimit)
    {
        var limit = Math.Max(1, Int(args, "limit", defaultLimit));
        var offset = Math.Max(0, Int(args, "cursor", 0));
        var (page, more) = Page(items, limit, offset);
        response[field] = items.Count == 0 ? null : new JsonArray(page.Select(render).ToArray());
        response["total"] = items.Count;
        response["more"] = more;
        response["next"] = more ? offset + page.Count : null;
        if (!more)
            return;
        metadata["truncated"] = true;
        metadata["partial"] = true;
        metadata["missing"] ??= TruncatedReason;
    }

    /** 大结果统一按 limit 截断并给出 more/next, 调用方不必各自实现翻页。 */
    public static (IReadOnlyList<T> Page, bool More) Page<T>(IReadOnlyList<T> items, int limit, int offset)
    {
        if (limit <= 0 || items.Count <= offset)
            return ([], offset < items.Count);
        var take = Math.Min(limit, items.Count - offset);
        return (items.Skip(offset).Take(take).ToArray(), offset + take < items.Count);
    }
}
