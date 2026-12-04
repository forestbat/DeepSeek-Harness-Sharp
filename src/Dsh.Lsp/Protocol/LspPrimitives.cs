using System.Text.Json;

namespace Dsh.Lsp.Protocol;

/** Zero-based UTF-16 position, matching the LSP wire format. */
public readonly record struct LspPosition(int Line, int Character) : IComparable<LspPosition>
{
    public int CompareTo(LspPosition other)
    {
        var line = Line.CompareTo(other.Line);
        return line != 0 ? line : Character.CompareTo(other.Character);
    }

    public static LspPosition Zero => new(0, 0);
}

/** Half-open range. Start is inclusive, End is exclusive. */
public readonly record struct LspRange(LspPosition Start, LspPosition End)
{
    public bool IsEmpty => Start == End;

    /** 行优先的跨度: 同一文件里按它升序排就是从最内层到最外层。 */
    public (int Lines, int Characters) Span => (End.Line - Start.Line, End.Character - Start.Character);

    public bool Contains(LspPosition position) => position.CompareTo(Start) >= 0 && position.CompareTo(End) < 0;

    public bool Contains(LspRange range) => range.Start.CompareTo(Start) >= 0 && range.End.CompareTo(End) <= 0;

    public bool Overlaps(LspRange other) => Start.CompareTo(other.End) < 0 && other.Start.CompareTo(End) < 0;
}

public sealed record LspLocation(string Uri, LspRange Range);

public sealed record LspTextChange(LspRange? Range, string Text, int? RangeLength = null)
{
    public static LspTextChange Full(string text) => new(null, text);

    public static LspTextChange Replace(LspRange range, string text, int? rangeLength = null)
        => new(range, text, rangeLength);
}

public enum LspDiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4,
}

public enum LspSaveReason
{
    Save = 1,
    Manual = 2,
    FocusOut = 3,
}

public enum LspFileEventType
{
    Created = 1,
    Changed = 2,
    Deleted = 3,
}

public sealed record LspFileEvent(string Uri, LspFileEventType Type);

public sealed record LspDiagnostic(
    LspRange Range,
    LspDiagnosticSeverity Severity,
    string? Code,
    string? Source,
    string Message,
    IReadOnlyList<string> Tags,
    JsonElement? Data,
    IReadOnlyList<LspDiagnosticRelatedInformation>? RelatedInformation = null,
    string? CodeDescription = null);

public sealed record LspDiagnosticRelatedInformation(
    string Message,
    LspLocation Location);

public static class LspDocumentUri
{
    public static string FromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        return new Uri(fullPath, UriKind.Absolute).AbsoluteUri;
    }

    public static bool TryGetPath(string uri, out string path)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            // "%3A" 形式的盘符会让 LocalPath 以 '/' 开头, 直接当路径用会拼成当前盘的相对路径。
            var local = parsed.LocalPath;
            if (OperatingSystem.IsWindows() && local.Length > 2 && local[0] == '/' && local[2] == ':')
                local = local[1..];
            path = local;
            return true;
        }

        path = string.Empty;
        return false;
    }

    /**
     * 把服务器回传的 file URI 收成这台机器上的规范形式。
     *
     * 服务器可能写成 file:///d%3A/... 或 file:///D:/...: 先按 URI 自己的路径段处理盘符,
     * 再交给 GetFullPath。盘符只在这台机器是 Windows 时才有意义: 是就保留并统一成大写, 不是就去掉。
     * 用 AbsolutePath 而不是 LocalPath: 后者会按本机规则改写 DOS 路径, 在非 Windows 上连盘符后的斜杠都不留。
     */
    public static string Normalize(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
            return uri;
        if (!parsed.IsFile)
            return parsed.AbsoluteUri;
        return LocalPath(Uri.UnescapeDataString(parsed.AbsolutePath)) is { } path
            ? FromPath(path)
            : parsed.AbsoluteUri;
    }

    /** 带盘符的绝对路径按本机平台改写; 没有盘符时返回 null, 调用方保持原样。 */
    private static string? LocalPath(string local)
    {
        var withoutRoot = local.StartsWith('/') ? local[1..] : local;
        if (withoutRoot.Length < 2 || withoutRoot[1] != ':')
            return null;
        return OperatingSystem.IsWindows()
            ? char.ToUpperInvariant(withoutRoot[0]) + withoutRoot[1..]
            : withoutRoot[2..];
    }
}
