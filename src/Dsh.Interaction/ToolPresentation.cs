using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dsh.Interaction;

/** 工具调用与结果的展示文本: 把转义过的 JSON 还原成可读字符, shell 工具优先展示命令原文。 */
public static class ToolPresentation
{
    /** 只做转义还原: 把 \u0022 / \u6D4B 这类 Unicode 转义还原成原字符。 */
    private static readonly JsonSerializerOptions UnescapedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private const int IndentLimit = 2000;

    public static string FormatArguments(string? rawArguments)
    {
        if (string.IsNullOrWhiteSpace(rawArguments))
            return "";
        try
        {
            using var document = JsonDocument.Parse(rawArguments);
            var arguments = document.RootElement;
            if (arguments.ValueKind != JsonValueKind.Object)
                return Render(arguments);
            if (arguments.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String)
                return FormatShell(arguments, command.GetString() ?? "");
            return Render(arguments);
        }
        catch (JsonException)
        {
            return rawArguments.Trim();
        }
    }

    public static string FormatResult(string text)
    {
        var stripped = UserFacingText.StripSystemReminders(text);
        if (stripped.Length == 0)
            return "(no output)";
        // 只有看起来像 JSON 且确实含转义的结果才重新序列化, 其余原样显示, 避免改动正文。
        if (stripped[0] is not ('{' or '[')
            || (stripped.IndexOf("\\u", StringComparison.Ordinal) < 0
                && stripped.IndexOf("\\\"", StringComparison.Ordinal) < 0))
            return stripped;
        try
        {
            using var document = JsonDocument.Parse(stripped);
            return document.RootElement.ValueKind == JsonValueKind.Null
                ? stripped
                : JsonSerializer.Serialize(document.RootElement, UnescapedJson);
        }
        catch (JsonException)
        {
            return stripped;
        }
    }

    /** 小对象缩进展示便于阅读, 大对象保持单行, 避免一条工具调用撑满屏幕。 */
    private static string Render(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Null)
            return "";
        var compact = JsonSerializer.Serialize(node, UnescapedJson);
        return compact.Length <= IndentLimit ? JsonSerializer.Serialize(node, IndentedJson) : compact;
    }

    private static string FormatShell(JsonElement arguments, string command)
    {
        var lines = new List<string> { command.TrimEnd() };
        foreach (var property in arguments.EnumerateObject())
        {
            if (property.Name == "command")
                continue;
            lines.Add($"{property.Name}: {Scalar(property.Value)}");
        }
        return string.Join('\n', lines);
    }

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => JsonSerializer.Serialize(value, UnescapedJson),
    };
}
