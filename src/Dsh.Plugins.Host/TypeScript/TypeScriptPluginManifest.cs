using System.Text.Json;

namespace Dsh.Plugins;

/** Build output description for one compiled TypeScript plugin package under `plugins/<directory>/`. */
public sealed record TypeScriptPluginManifest(
    int SchemaVersion,
    string Package,
    string Artifact,
    IReadOnlyList<string> Inject,
    string? Entry = null,
    string? Version = null,
    string? ClientEntry = null,
    IReadOnlyList<string>? DirectCapabilities = null)
{
    public const string FileName = "dsh-plugin.json";
    public const int CurrentSchemaVersion = 1;

    public static string PathIn(string packageDirectory) => Path.Combine(packageDirectory, FileName);

    public static bool ExistsIn(string directory) => File.Exists(PathIn(directory));

    public static TypeScriptPluginManifest? TryRead(string packageDirectory, out string? failure)
    {
        failure = null;
        var path = PathIn(packageDirectory);
        try
        {
            if (new FileInfo(path).Length > PluginHostOperations.MaximumFrameBytes)
            {
                failure = $"{FileName} 超过插件清单大小上限";
                return null;
            }
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var manifest = Parse(document.RootElement, packageDirectory, out failure);
            return manifest;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            failure = $"{FileName} 读取失败: {error.Message}";
            return null;
        }
    }

    private static TypeScriptPluginManifest? Parse(JsonElement root, string packageDirectory, out string? failure)
    {
        failure = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            failure = $"{FileName} 必须是 JSON 对象";
            return null;
        }
        if (!root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version)
            || version != CurrentSchemaVersion)
        {
            failure = $"{FileName} 的 schemaVersion 必须为 {CurrentSchemaVersion}";
            return null;
        }
        if (!TryString(root, "package", out var package) || string.IsNullOrWhiteSpace(package)
            || package.AsSpan().Trim().Length != package.Length || package.Any(char.IsControl))
        {
            failure = $"{FileName} 缺少合法的 package";
            return null;
        }
        if (!TryString(root, "artifact", out var artifact) || string.IsNullOrWhiteSpace(artifact)
            || !string.Equals(Path.GetFileName(artifact), artifact, StringComparison.Ordinal)
            || artifact is "." or ".."
            || !artifact.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            failure = $"{FileName} 的 artifact 必须是插件目录内的托管 dll 文件名";
            return null;
        }
        if (!File.Exists(Path.Combine(packageDirectory, artifact)))
        {
            failure = $"TypeScript 插件制品不存在: {artifact}";
            return null;
        }
        var inject = ReadStrings(root, "inject", out var injectFailure);
        if (injectFailure is not null)
        {
            failure = injectFailure;
            return null;
        }
        var directCapabilities = ReadStrings(root, "directCapabilities", out var capabilityFailure);
        if (capabilityFailure is not null)
        {
            failure = capabilityFailure;
            return null;
        }
        if (directCapabilities.Any(value => value is not ("read" or "write" or "network")))
        {
            failure = $"{FileName} 的 directCapabilities 只允许 read/write/network";
            return null;
        }
        return new TypeScriptPluginManifest(version, package, artifact, inject,
            OptionalString(root, "entry"), OptionalString(root, "version"), OptionalString(root, "clientEntry"),
            directCapabilities);
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString() ?? "";
        return true;
    }

    private static string? OptionalString(JsonElement root, string name)
        => root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static IReadOnlyList<string> ReadStrings(JsonElement root, string name, out string? failure)
    {
        failure = null;
        if (!root.TryGetProperty(name, out var property))
            return [];
        if (property.ValueKind != JsonValueKind.Array)
        {
            failure = $"{FileName} 的 {name} 必须是字符串数组";
            return [];
        }
        var values = new List<string>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                failure = $"{FileName} 的 {name} 必须是字符串数组";
                return [];
            }
            values.Add(item.GetString()!);
        }
        return values;
    }
}
