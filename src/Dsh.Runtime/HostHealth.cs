using System.Text.Json;

namespace Dsh.Runtime;

/** `run/host.health` 里一行的结果取值。 */
public static class HostHealthStatus
{
    public const string Success = "success";
    public const string Failure = "failure";
}

/**
 * 宿主健康状况的一条记录: 启动与打开会话库的每个阶段写一行, 带上当时能拿到的全部判据。
 *
 * UI 不打开库也能读出"宿主怎么了": 读最后一行即可, 历史行留给事后排查。
 */
public sealed record HostHealthEntry(
    string Stage,
    string Status,
    DateTimeOffset At,
    string? Version = null,
    string? DatabasePath = null,
    string? DatabaseOwner = null,
    string? ErrorType = null,
    string? Error = null)
{
    public bool IsFailure => string.Equals(Status, HostHealthStatus.Failure, StringComparison.Ordinal);
}

/**
 * `run/host.health`: 追加写入的 JSON Lines, 一行一条。
 *
 * 写失败不影响调用方 —— 这个文件是诊断辅料, 不是启动的前置条件。
 */
public static class HostHealth
{
    public const string FileName = "host.health";

    private const string StageProperty = "stage";
    private const string StatusProperty = "status";
    private const string AtProperty = "at";
    private const string VersionProperty = "version";
    private const string DatabasePathProperty = "databasePath";
    private const string DatabaseOwnerProperty = "databaseOwner";
    private const string ErrorTypeProperty = "errorType";
    private const string ErrorProperty = "error";

    public static string PathIn(DshPaths paths) => System.IO.Path.Combine(paths.RunPath, FileName);

    public static void Write(DshPaths paths, HostHealthEntry entry)
    {
        try
        {
            Directory.CreateDirectory(paths.RunPath);
            using var stream = new FileStream(
                PathIn(paths), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteString(StageProperty, entry.Stage);
            writer.WriteString(StatusProperty, entry.Status);
            writer.WriteString(AtProperty, entry.At);
            WriteOptional(writer, VersionProperty, entry.Version);
            WriteOptional(writer, DatabasePathProperty, entry.DatabasePath);
            WriteOptional(writer, DatabaseOwnerProperty, entry.DatabaseOwner);
            WriteOptional(writer, ErrorTypeProperty, entry.ErrorType);
            WriteOptional(writer, ErrorProperty, entry.Error);
            writer.WriteEndObject();
            writer.Flush();
            stream.WriteByte((byte)'\n');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 诊断文件写不进去(只读家目录、磁盘满): 启动照原样继续, 原因已经进了日志。
        }
    }

    /** 最后一条可读的记录; 文件不存在或整份都读不动时返回 null。 */
    public static HostHealthEntry? Read(DshPaths paths)
    {
        string[] lines;
        try
        {
            var path = PathIn(paths);
            if (!File.Exists(path))
                return null;
            lines = File.ReadAllLines(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            if (Parse(lines[index]) is { } entry)
                return entry;
        }
        return null;
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            writer.WriteString(name, value);
    }

    private static HostHealthEntry? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            var stage = Text(root, StageProperty);
            var status = Text(root, StatusProperty);
            if (stage is null || status is null)
                return null;
            return new HostHealthEntry(
                stage,
                status,
                DateTimeOffset.TryParse(Text(root, AtProperty), out var at) ? at : DateTimeOffset.MinValue,
                Text(root, VersionProperty),
                Text(root, DatabasePathProperty),
                Text(root, DatabaseOwnerProperty),
                Text(root, ErrorTypeProperty),
                Text(root, ErrorProperty));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
