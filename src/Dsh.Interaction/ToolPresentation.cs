using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dsh.Interaction;

/** 工具调用与结果的展示文本: 参数按 key: value 每行一项, 字符串取 JSON 还原后的原文, 多行值另起一行铺开; shell 工具优先展示命令原文。 */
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
            return FormatObject(arguments);
        }
        catch (JsonException)
        {
            return rawArguments.Trim();
        }
    }

    /** 每个参数一行; 字符串不套 JSON 引号, 多行字符串(代码、补丁正文)在冒号后换行原样铺开。 */
    private static string FormatObject(JsonElement arguments)
    {
        var lines = new List<string>();
        foreach (var property in arguments.EnumerateObject())
            lines.Add(FormatProperty(property));
        return string.Join('\n', lines);
    }

    private static string FormatProperty(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.String)
            return $"{property.Name}: {RenderInline(property.Value)}";
        var text = property.Value.GetString() ?? "";
        return text.Contains('\n') ? $"{property.Name}:\n{text}" : $"{property.Name}: {text}";
    }

    private static string RenderInline(JsonElement value)
        => value.ValueKind == JsonValueKind.Null ? "null" : JsonSerializer.Serialize(value, UnescapedJson);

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

    /** 非对象根值(数组等)的展示: 小值缩进便于阅读, 大值保持单行, 避免一条工具调用撑满屏幕。 */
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
