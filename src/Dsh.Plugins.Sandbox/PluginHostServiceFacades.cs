using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Compaction;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Skills;
using Dsh.Subprocess;
using YamlDotNet.RepresentationModel;

namespace Dsh.Plugins.Sandbox;

/** Host-side implementations of DSH credentials, storage, filesystem, subprocess, skill, compaction and web-server facades. */
internal sealed class PluginHostServiceFacades(
    Context context,
    PluginExecutionEnvironment environment,
    Func<string, PluginPermission, bool> require,
    Func<string, IDisposable, int> lease,
    Func<HarnessHome> home)
{
    public const string CredentialsPrefix = "credentials.";
    public const string StoragePrefix = "storage.";
    public const string StorageDomainPrefix = "storageDomain.";
    public const string FsPrefix = "fs.";
    public const string SubprocessPrefix = "subprocess.";
    public const string SkillsPrefix = "skills.";
    public const string CompactionPrefix = "compaction.";
    public const string WebServerPrefix = "webServer.";

    private const string CredentialsFileName = ".credentials.yaml";
    private const string StorageDirectoryName = "plugin-storage";
    private const string CredentialsVersion = "version";
    private const int MaximumSkillContentLength = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<int, StorageState> _storage = [];
    private readonly Dictionary<int, SubprocessHandle> _processes = [];
    private readonly Dictionary<int, JsonObject> _routes = [];

    public static bool Handles(string operation)
        => operation.StartsWith(CredentialsPrefix, StringComparison.Ordinal)
            || operation.StartsWith(StoragePrefix, StringComparison.Ordinal)
            || operation.StartsWith(StorageDomainPrefix, StringComparison.Ordinal)
            || operation.StartsWith(FsPrefix, StringComparison.Ordinal)
            || operation.StartsWith(SubprocessPrefix, StringComparison.Ordinal)
            || operation.StartsWith(SkillsPrefix, StringComparison.Ordinal)
            || operation.StartsWith(CompactionPrefix, StringComparison.Ordinal)
            || operation.StartsWith(WebServerPrefix, StringComparison.Ordinal);

    public async Task<JsonElement> ExecuteAsync(string package, string operation, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (operation.StartsWith(CredentialsPrefix, StringComparison.Ordinal))
            return Credentials(package, operation, arguments);
        if (operation.StartsWith(StorageDomainPrefix, StringComparison.Ordinal))
            return Storage(package, "storage." + operation[StorageDomainPrefix.Length..], arguments);
        if (operation.StartsWith(StoragePrefix, StringComparison.Ordinal))
            return Storage(package, operation, arguments);
        if (operation.StartsWith(FsPrefix, StringComparison.Ordinal))
            return FileSystem(package, operation, arguments);
        if (operation.StartsWith(SubprocessPrefix, StringComparison.Ordinal))
            return await Subprocess(package, operation, arguments, cancellationToken).ConfigureAwait(false);
        if (operation.StartsWith(SkillsPrefix, StringComparison.Ordinal))
            return await Skills(package, operation, arguments, cancellationToken).ConfigureAwait(false);
        if (operation.StartsWith(CompactionPrefix, StringComparison.Ordinal))
            return await Compaction(package, operation, arguments, cancellationToken).ConfigureAwait(false);
        if (operation.StartsWith(WebServerPrefix, StringComparison.Ordinal))
            return WebServer(package, operation, arguments);
        throw new InvalidOperationException($"unsupported host service operation: {operation}");
    }

    private static JsonElement Ok(JsonObject? body = null)
    {
        var result = body ?? new JsonObject();
        result["ok"] = true;
        return JsonSerializer.SerializeToElement(result);
    }

    private static JsonElement Fail(string message, string code)
    {
        var result = new JsonObject { ["ok"] = false, ["error"] = message, ["code"] = code };
        return JsonSerializer.SerializeToElement(result);
    }

    private static JsonElement RequiredObject(JsonElement arguments, string name)
    {
        if (arguments.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Object)
            return property;
        throw new ArgumentException($"{name} must be a JSON object");
    }

    private static string RequiredString(JsonElement arguments, string name)
    {
        if (arguments.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            && property.GetString() is { Length: > 0 } value)
            return value;
        throw new ArgumentException($"{name} must be a non-empty string");
    }

    private static string? OptionalString(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var property))
            return null;
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static int? OptionalInt(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var property))
            return null;
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value) ? value : null;
    }

    private static JsonNode? Node(JsonElement element)
        => element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : JsonNode.Parse(element.GetRawText());

    private static string Text(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.GetRawText();

    private HarnessHome Home() => home();

    private AgentRegistry AgentService()
        => context.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("the agents service is not registered");

    private IAgent RequireAgent(JsonElement arguments)
    {
        var id = OptionalString(arguments, "agent") ?? OptionalString(arguments, "id")
            ?? throw new ArgumentException("agent operation requires an agent id");
        var agents = AgentService();
        return agents.Get(SessionId.Create(id)) ?? agents.GetByAgent(AgentId.Create(id))
            ?? throw new InvalidOperationException($"agent \"{id}\" was not found");
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    // ---- credentials ----

    private JsonElement Credentials(string package, string operation, JsonElement arguments)
    {
        var action = operation[CredentialsPrefix.Length..];
        return action switch
        {
            "resolve" => CredentialsResolve(arguments),
            "describe" => CredentialsDescribe(arguments),
            "set" => CredentialsSet(package, arguments),
            "unset" => CredentialsUnset(package, arguments),
            "readRecord" => CredentialsReadRecord(arguments),
            "describeRecord" => CredentialsDescribeRecord(arguments),
            "writeRecord" => CredentialsWriteRecord(package, arguments),
            "deleteRecord" => CredentialsDeleteRecord(package, arguments),
            "listRecords" => CredentialsListRecords(),
            _ => throw new InvalidOperationException($"unsupported credentials operation: {operation}"),
        };
    }

    private (string? Value, string? Source, bool Writable) ResolveCredential(string reference)
    {
        var process = Environment.GetEnvironmentVariable(reference);
        if (!string.IsNullOrEmpty(process))
            return (process, "env", false);
        var document = ReadCredentials();
        if (document.Refs.TryGetValue(reference, out var stored) && !string.IsNullOrEmpty(stored))
            return (stored, "file", true);
        var credentials = context.GetProp("credentials") as ICredentials;
        var layered = credentials?.Get(reference);
        return string.IsNullOrEmpty(layered) ? (null, null, true) : (layered, "dotenv", true);
    }

    private JsonElement CredentialsResolve(JsonElement arguments)
    {
        var reference = RequiredString(arguments, "ref");
        var (value, source, _) = ResolveCredential(reference);
        var resolved = value is null ? null : new JsonObject { ["value"] = value, ["source"] = source };
        return Ok(new JsonObject { ["resolved"] = resolved });
    }

    private JsonElement CredentialsDescribe(JsonElement arguments)
    {
        var reference = RequiredString(arguments, "ref");
        var (value, source, writable) = ResolveCredential(reference);
        var result = new JsonObject
        {
            ["configured"] = value is not null,
            ["writable"] = writable,
        };
        if (source is not null)
            result["source"] = source;
        return Ok(result);
    }

    private JsonElement CredentialsSet(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var reference = RequiredString(arguments, "ref");
        var value = RequiredString(arguments, "value");
        ValidateCredentialRef(reference);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(reference)))
            return Fail($"credential \"{reference}\" is shadowed by the process environment", "CREDENTIAL_SHADOWED");
        var document = ReadCredentials();
        document.Refs[reference] = value;
        WriteCredentials(document);
        return Ok();
    }

    private JsonElement CredentialsUnset(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var reference = RequiredString(arguments, "ref");
        ValidateCredentialRef(reference);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(reference)))
            return Fail($"credential \"{reference}\" is shadowed by the process environment", "CREDENTIAL_SHADOWED");
        var document = ReadCredentials();
        if (document.Refs.Remove(reference))
            WriteCredentials(document);
        return Ok();
    }

    private JsonElement CredentialsReadRecord(JsonElement arguments)
    {
        var key = RequiredString(arguments, "key");
        var document = ReadCredentials();
        return Ok(new JsonObject
        {
            ["record"] = document.Records.TryGetValue(key, out var record) ? record.DeepClone() : null,
        });
    }

    private JsonElement CredentialsDescribeRecord(JsonElement arguments)
    {
        var key = RequiredString(arguments, "key");
        var document = ReadCredentials();
        if (!document.Records.TryGetValue(key, out var record))
            return Ok(new JsonObject { ["configured"] = false, ["writable"] = true });
        return Ok(new JsonObject
        {
            ["configured"] = true,
            ["kind"] = record is JsonObject obj && obj.TryGetPropertyValue("kind", out var kind) ? kind?.GetValue<string>() : null,
            ["writable"] = true,
        });
    }

    private JsonElement CredentialsWriteRecord(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var key = RequiredString(arguments, "key");
        var record = Node(arguments.GetProperty("record"))
            ?? throw new ArgumentException("record must be a JSON value");
        var document = ReadCredentials();
        document.Records[key] = record.DeepClone();
        WriteCredentials(document);
        return Ok();
    }

    private JsonElement CredentialsDeleteRecord(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var key = RequiredString(arguments, "key");
        var document = ReadCredentials();
        document.Records.Remove(key);
        WriteCredentials(document);
        return Ok();
    }

    private JsonElement CredentialsListRecords()
    {
        var document = ReadCredentials();
        var rows = new JsonArray();
        foreach (var pair in document.Records)
            rows.Add(new JsonObject
            {
                ["key"] = pair.Key,
                ["kind"] = pair.Value is JsonObject obj && obj.TryGetPropertyValue("kind", out var kind)
                    ? kind?.GetValue<string>()
                    : null,
            });
        return Ok(new JsonObject { ["records"] = rows });
    }

    private static void ValidateCredentialRef(string reference)
    {
        if (reference.Length == 0 || !(char.IsAsciiLetter(reference[0]) || reference[0] == '_')
            || reference.Skip(1).Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ArgumentException($"credential ref \"{reference}\" is not a valid environment reference");
    }

    private CredentialsDocument ReadCredentials()
    {
        var path = Path.Combine(Home().Root, CredentialsFileName);
        if (!File.Exists(path))
            return new CredentialsDocument();
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text))
            return new CredentialsDocument();
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        if (stream.Documents.Count == 0)
            return new CredentialsDocument();
        if (stream.Documents[0].RootNode is not YamlMappingNode root)
            throw new InvalidOperationException("credentials document must be a mapping");
        var document = new CredentialsDocument();
        if (root.Children.TryGetValue(new YamlScalarNode(CredentialsVersion), out var versionNode)
            && versionNode is YamlScalarNode versionScalar
            && versionScalar.Value is { Length: > 0 } version
            && version != "1")
            throw new InvalidOperationException($"credentials document version \"{version}\" is unsupported");
        if (root.Children.TryGetValue(new YamlScalarNode("refs"), out var refsNode)
            && refsNode is YamlMappingNode refs)
        {
            foreach (var pair in refs.Children)
                if (pair.Key is YamlScalarNode { Value: { } key } && pair.Value is YamlScalarNode { Value: { } value })
                    document.Refs[key] = value;
        }
        if (root.Children.TryGetValue(new YamlScalarNode("records"), out var recordsNode)
            && recordsNode is YamlMappingNode records)
        {
            foreach (var pair in records.Children)
                if (pair.Key is YamlScalarNode { Value: { } key })
                    document.Records[key] = YamlToJson(pair.Value);
        }
        return document;
    }

    private void WriteCredentials(CredentialsDocument document)
    {
        var root = new YamlMappingNode();
        root.Add(CredentialsVersion, "1");
        if (document.Refs.Count > 0)
        {
            var refs = new YamlMappingNode();
            foreach (var pair in document.Refs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                refs.Add(pair.Key, pair.Value);
            root.Add("refs", refs);
        }
        if (document.Records.Count > 0)
        {
            var records = new YamlMappingNode();
            foreach (var pair in document.Records.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                records.Add(pair.Key, JsonToYaml(pair.Value));
            root.Add("records", records);
        }
        var stream = new YamlStream(new YamlDocument(root));
        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        var path = Path.Combine(Home().Root, CredentialsFileName);
        Directory.CreateDirectory(Home().Root);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, writer.ToString());
        File.Move(temporary, path, overwrite: true);
    }

    private static JsonNode YamlToJson(YamlNode node)
    {
        return node switch
        {
            YamlMappingNode map => new JsonObject(map.Children.Select(pair =>
                KeyValuePair.Create(((YamlScalarNode)pair.Key).Value ?? "", YamlToJson(pair.Value)))),
            YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(YamlToJson).ToArray()),
            YamlScalarNode scalar when scalar.Value is { } value && TryScalar(value, out var json) => json,
            YamlScalarNode scalar => JsonValue.Create(scalar.Value),
            _ => JsonValue.Create(""),
        };
    }

    private static bool TryScalar(string value, out JsonNode node)
    {
        if (value is "null" or "~")
        {
            node = null!;
            return true;
        }
        if (bool.TryParse(value, out var boolean))
        {
            node = JsonValue.Create(boolean);
            return true;
        }
        if (long.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var integer))
        {
            node = JsonValue.Create(integer);
            return true;
        }
        if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            node = JsonValue.Create(number);
            return true;
        }
        node = JsonValue.Create(value);
        return true;
    }

    private static YamlNode JsonToYaml(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                {
                    var map = new YamlMappingNode();
                    foreach (var pair in obj)
                        map.Add(new YamlScalarNode(pair.Key), JsonToYaml(pair.Value));
                    return map;
                }
            case JsonArray array:
                return new YamlSequenceNode(array.Select(JsonToYaml));
            case JsonValue value when value.TryGetValue<bool>(out var boolean):
                return new YamlScalarNode(boolean ? "true" : "false");
            case JsonValue value when value.TryGetValue<string>(out var text):
                return new YamlScalarNode(text);
            case JsonValue value:
                return new YamlScalarNode(value.ToJsonString());
            default:
                return new YamlScalarNode("null");
        }
    }

    private sealed class CredentialsDocument
    {
        public Dictionary<string, string> Refs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, JsonNode> Records { get; } = new(StringComparer.Ordinal);
    }

    // ---- storage ----

    private JsonElement Storage(string package, string operation, JsonElement arguments)
    {
        var action = operation[StoragePrefix.Length..];
        return action switch
        {
            "open" or "domain.open" => StorageOpen(package, arguments),
            "put" => StoragePut(package, arguments),
            "delete" => StorageDelete(package, arguments),
            "setGlobal" => StorageSetGlobal(package, arguments),
            _ => throw new InvalidOperationException($"unsupported storage operation: {operation}"),
        };
    }

    private JsonElement StorageOpen(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var domain = RequiredString(arguments, "name");
        ValidateStorageName(domain);
        var state = LoadStorage(package, domain, arguments);
        var handle = 0;
        handle = lease(package, new ActionDisposable(() =>
        {
            lock (_gate)
                _storage.Remove(handle);
        }));
        lock (_gate)
            _storage[handle] = state;
        return Ok(new JsonObject
        {
            ["handle"] = handle,
            ["tables"] = state.TablesJson(),
            ["global"] = state.Global?.DeepClone(),
        });
    }

    private JsonElement StoragePut(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var state = RequireStorage(arguments);
        var table = RequiredString(arguments, "table");
        var key = RequiredString(arguments, "key");
        if (!state.Tables.TryGetValue(table, out var records))
            throw new InvalidOperationException($"storage table \"{table}\" is not open");
        records[key] = Node(arguments.GetProperty("value"));
        state.Write();
        return Ok();
    }

    private JsonElement StorageDelete(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var state = RequireStorage(arguments);
        var table = RequiredString(arguments, "table");
        var key = RequiredString(arguments, "key");
        if (!state.Tables.TryGetValue(table, out var records))
            throw new InvalidOperationException($"storage table \"{table}\" is not open");
        var removed = records.Remove(key);
        if (removed)
            state.Write();
        return Ok(new JsonObject { ["removed"] = removed });
    }

    private JsonElement StorageSetGlobal(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var state = RequireStorage(arguments);
        state.Global = Node(arguments.GetProperty("value"));
        state.Write();
        return Ok();
    }

    private StorageState RequireStorage(JsonElement arguments)
    {
        var handle = OptionalInt(arguments, "handle")
            ?? throw new ArgumentException("storage operation requires a handle");
        lock (_gate)
            return _storage.TryGetValue(handle, out var state)
                ? state
                : throw new InvalidOperationException("storage handle is no longer open");
    }

    private static void ValidateStorageName(string name)
    {
        if (name.Length == 0 || name.Any(character => !char.IsAsciiLetterOrDigit(character)
            && character is not ('.' or '_' or '-')))
            throw new ArgumentException($"storage name \"{name}\" is invalid");
    }

    private StorageState LoadStorage(string package, string domain, JsonElement arguments)
    {
        var path = Path.Combine(Home().Root, StorageDirectoryName, Hash(package), $"{domain}.json");
        var state = new StorageState(path);
        var existed = File.Exists(path);
        if (existed)
            state.Load();
        if (arguments.TryGetProperty("tables", out var tables) && tables.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tables.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                {
                    ValidateStorageName(name);
                    state.Tables.TryAdd(name, new Dictionary<string, JsonNode?>(StringComparer.Ordinal));
                }
        }
        if (!existed && arguments.TryGetProperty("globalInitial", out var initial))
            state.Global = Node(initial);
        return state;
    }

    private sealed class StorageState(string path)
    {
        public string Path { get; } = path;
        public Dictionary<string, Dictionary<string, JsonNode?>> Tables { get; } = new(StringComparer.Ordinal);
        public JsonNode? Global { get; set; }

        public void Load()
        {
            var root = JsonNode.Parse(File.ReadAllText(Path)) as JsonObject
                ?? throw new InvalidOperationException("storage document is not a JSON object");
            if (root["tables"] is JsonObject tables)
            {
                foreach (var pair in tables)
                    if (pair.Value is JsonObject records)
                    {
                        var table = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                        foreach (var record in records)
                            table[record.Key] = record.Value?.DeepClone();
                        Tables[pair.Key] = table;
                    }
            }
            Global = root["global"]?.DeepClone();
        }

        public JsonObject TablesJson()
        {
            var tables = new JsonObject();
            foreach (var pair in Tables)
            {
                var records = new JsonObject();
                foreach (var record in pair.Value)
                    records[record.Key] = record.Value?.DeepClone();
                tables[pair.Key] = records;
            }
            return tables;
        }

        public void Write()
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var root = new JsonObject
            {
                ["tables"] = TablesJson(),
                ["global"] = Global?.DeepClone(),
            };
            var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, root.ToJsonString());
            File.Move(temporary, Path, overwrite: true);
        }
    }

    // ---- filesystem ----

    private JsonElement FileSystem(string package, string operation, JsonElement arguments)
    {
        var action = operation[FsPrefix.Length..];
        return action switch
        {
            "resolve" => FsResolve(arguments),
            "stat" => FsStat(package, arguments),
            "lstat" => FsLstat(package, arguments),
            "readText" => FsReadText(package, arguments),
            "writeText" => FsWriteText(package, arguments),
            "editText" => FsEditText(package, arguments),
            "listDir" => FsListDir(package, arguments),
            "fileUrl" => FsFileUrl(arguments),
            "processPath" => FsProcessPath(arguments),
            "contains" => FsContains(arguments),
            _ => throw new InvalidOperationException($"unsupported fs operation: {operation}"),
        };
    }

    private string ResolveFsPath(JsonElement arguments, string name, string? cwd = null)
    {
        if (!arguments.TryGetProperty(name, out var value))
            throw new ArgumentException($"fs operation requires {name}");
        var raw = value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : value.ValueKind == JsonValueKind.Object
                && value.TryGetProperty("targetKey", out var key)
                && key.ValueKind == JsonValueKind.String
                    ? key.GetString() ?? ""
                    : value.ValueKind == JsonValueKind.Object
                        && value.TryGetProperty("displayPath", out var display)
                        && display.ValueKind == JsonValueKind.String
                            ? display.GetString() ?? ""
                            : "";
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException($"fs {name} must name a path");
        return Path.GetFullPath(raw, cwd ?? environment.WorkingDirectory);
    }

    private static JsonObject FsTarget(string path)
        => new() { ["targetKey"] = path, ["displayPath"] = path };

    private static string FsVersion(string path, FileSystemInfo info)
    {
        var stamp = info switch
        {
            FileInfo file => file.Length ^ file.LastWriteTimeUtc.Ticks,
            DirectoryInfo directory => directory.LastWriteTimeUtc.Ticks,
            _ => 0,
        };
        return $"{stamp:x}";
    }

    private JsonElement FsResolve(JsonElement arguments)
    {
        var path = RequiredString(arguments, "path");
        var cwd = arguments.TryGetProperty("opts", out var opts) ? OptionalString(opts, "cwd") : null;
        var full = Path.GetFullPath(path, cwd ?? environment.WorkingDirectory);
        return Ok(new JsonObject { ["target"] = FsTarget(full) });
    }

    private JsonElement FsStat(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var path = ResolveFsPath(arguments, "target");
        if (File.Exists(path))
        {
            var info = new FileInfo(path);
            return Ok(new JsonObject
            {
                ["info"] = new JsonObject
                {
                    ["version"] = FsVersion(path, info),
                    ["type"] = "file",
                    ["size"] = info.Length,
                },
            });
        }
        if (Directory.Exists(path))
        {
            var info = new DirectoryInfo(path);
            return Ok(new JsonObject
            {
                ["info"] = new JsonObject
                {
                    ["version"] = FsVersion(path, info),
                    ["type"] = "directory",
                },
            });
        }
        return Ok(new JsonObject { ["info"] = null });
    }

    private JsonElement FsLstat(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var path = ResolveFsPath(arguments, "path");
        if (File.Exists(path) || Directory.Exists(path))
        {
            var info = new FileInfo(path);
            var type = Directory.Exists(path) ? "directory" : info.LinkTarget is not null ? "symlink" : "file";
            return Ok(new JsonObject
            {
                ["info"] = new JsonObject
                {
                    ["version"] = FsVersion(path, info),
                    ["type"] = type,
                    ["size"] = type == "file" ? info.Length : null,
                },
            });
        }
        return Ok(new JsonObject { ["info"] = null });
    }

    private JsonElement FsReadText(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var path = ResolveFsPath(arguments, "target");
        if (!File.Exists(path))
            throw new FileNotFoundException($"fs target does not exist: {path}");
        return Ok(new JsonObject { ["text"] = File.ReadAllText(path, new UTF8Encoding(false, false)) });
    }

    private JsonElement FsWriteText(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var path = ResolveFsPath(arguments, "target");
        var content = arguments.TryGetProperty("content", out var contentProperty)
            && contentProperty.ValueKind == JsonValueKind.String
                ? contentProperty.GetString() ?? ""
                : throw new ArgumentException("fs writeText requires content");
        var before = File.Exists(path) ? File.ReadAllText(path, new UTF8Encoding(false, false)) : null;
        var expected = arguments.TryGetProperty("expected", out var expectedProperty)
            && expectedProperty.ValueKind == JsonValueKind.Object
            ? expectedProperty
            : default;
        if (expected.ValueKind == JsonValueKind.Object)
        {
            var kind = OptionalString(expected, "kind");
            if (kind == "createIfAbsent" && File.Exists(path))
                throw new RuntimeException("FS_STALE_VERSION", $"fs target already exists: {path}");
            if (kind == "replaceIfVersion")
            {
                var version = OptionalString(expected, "version");
                if (!File.Exists(path) || version != FsVersion(path, new FileInfo(path)))
                    throw new RuntimeException("FS_STALE_VERSION", $"fs target version changed: {path}");
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false, false));
        return Ok(new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["operation"] = before is null ? "create" : "update",
                ["version"] = FsVersion(path, new FileInfo(path)),
                ["before"] = before,
                ["after"] = content,
            },
        });
    }

    private JsonElement FsEditText(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var path = ResolveFsPath(arguments, "target");
        if (!File.Exists(path))
            throw new RuntimeException("FS_NOT_FOUND", $"fs target does not exist: {path}");
        var request = RequiredObject(arguments, "edit");
        var oldString = RequiredString(request, "oldString");
        var newString = OptionalString(request, "newString") ?? "";
        var replaceAll = request.TryGetProperty("replaceAll", out var replaceAllProperty)
            && replaceAllProperty.ValueKind == JsonValueKind.True;
        var expected = arguments.TryGetProperty("expected", out var expectedProperty)
            && expectedProperty.ValueKind == JsonValueKind.Object
            ? expectedProperty
            : default;
        if (expected.ValueKind == JsonValueKind.Object)
        {
            var version = OptionalString(expected, "version");
            if (version != FsVersion(path, new FileInfo(path)))
                throw new RuntimeException("FS_STALE_VERSION", $"fs target version changed: {path}");
        }
        var before = File.ReadAllText(path, new UTF8Encoding(false, false));
        var count = CountOccurrences(before, oldString);
        if (replaceAll ? count == 0 : count != 1)
            throw new RuntimeException("FS_EDIT_MATCH", $"fs edit expected {(replaceAll ? "at least one" : "one")} match, found {count}");
        var after = replaceAll ? before.Replace(oldString, newString, StringComparison.Ordinal)
            : before.Replace(oldString, newString, StringComparison.Ordinal);
        File.WriteAllText(path, after, new UTF8Encoding(false, false));
        return Ok(new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["version"] = FsVersion(path, new FileInfo(path)),
                ["before"] = before,
                ["after"] = after,
            },
        });
    }

    private static int CountOccurrences(string text, string value)
    {
        if (value.Length == 0)
            return text.Length + 1;
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private JsonElement FsListDir(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var path = ResolveFsPath(arguments, "target");
        var entries = new JsonArray();
        foreach (var entry in Directory.EnumerateFileSystemEntries(path).OrderBy(item => item, StringComparer.Ordinal))
        {
            var info = new FileInfo(entry);
            var isDirectory = Directory.Exists(entry);
            var json = new JsonObject
            {
                ["name"] = Path.GetFileName(entry),
                ["type"] = isDirectory ? "directory" : "file",
                ["target"] = FsTarget(entry),
                ["version"] = isDirectory
                    ? FsVersion(entry, new DirectoryInfo(entry))
                    : FsVersion(entry, info),
            };
            if (!isDirectory)
                json["size"] = info.Length;
            entries.Add(json);
        }
        return Ok(new JsonObject { ["entries"] = entries });
    }

    private static JsonElement FsFileUrl(JsonElement arguments)
    {
        var path = ResolveTargetString(arguments, "target");
        return Ok(new JsonObject { ["url"] = new Uri(path).AbsoluteUri });
    }

    private static JsonElement FsProcessPath(JsonElement arguments)
        => Ok(new JsonObject { ["path"] = ResolveTargetString(arguments, "target") });

    private static JsonElement FsContains(JsonElement arguments)
    {
        var parent = ResolveTargetString(arguments, "parent");
        var child = ResolveTargetString(arguments, "child");
        var root = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(child);
        return Ok(new JsonObject
        {
            ["contains"] = string.Equals(root, target, StringComparison.Ordinal)
                || target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal),
        });
    }

    private static string ResolveTargetString(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var value))
            throw new ArgumentException($"fs operation requires {name}");
        if (value.ValueKind == JsonValueKind.String)
            return Path.GetFullPath(value.GetString() ?? "");
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("targetKey", out var key) && key.ValueKind == JsonValueKind.String)
                return Path.GetFullPath(key.GetString() ?? "");
            if (value.TryGetProperty("displayPath", out var display) && display.ValueKind == JsonValueKind.String)
                return Path.GetFullPath(display.GetString() ?? "");
        }
        throw new ArgumentException($"fs {name} must name a target");
    }

    // ---- subprocess ----

    private async Task<JsonElement> Subprocess(string package, string operation, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var action = operation[SubprocessPrefix.Length..];
        if (action == "resolveExecutable")
        {
            require(package, PluginPermission.Read);
            var command = RequiredString(arguments, "command");
            var env = ReadStringMap(arguments, "env");
            var service = RequireSubprocess();
            var resolved = await service.ResolveExecutable(command, env, cancellationToken).ConfigureAwait(false);
            return Ok(new JsonObject { ["path"] = resolved });
        }
        if (action == "spawn")
            return await SpawnSubprocess(package, arguments, cancellationToken).ConfigureAwait(false);
        var handle = OptionalInt(arguments, "handle")
            ?? throw new ArgumentException("subprocess operation requires a handle");
        SubprocessHandle process;
        lock (_gate)
            process = _processes.TryGetValue(handle, out var found)
                ? found
                : throw new InvalidOperationException("subprocess handle is no longer active");
        switch (action)
        {
            case "read":
                var stream = OptionalString(arguments, "stream") ?? "stdout";
                var from = arguments.TryGetProperty("from", out var fromProperty)
                    && fromProperty.TryGetInt64(out var offset) ? offset : 0;
                var reader = stream == "stderr" ? process.StderrReader : process.StdoutReader;
                var read = reader.ReadFrom(from);
                return Ok(new JsonObject
                {
                    ["read"] = new JsonObject
                    {
                        ["text"] = read.Text,
                        ["nextOffset"] = read.NextOffset,
                        ["lossy"] = read.Lossy,
                        ["spillPath"] = read.SpillPath,
                    },
                });
            case "wait":
                var outcome = await process.Done.WaitAsync(cancellationToken).ConfigureAwait(false);
                return Ok(new JsonObject
                {
                    ["outcome"] = new JsonObject
                    {
                        ["exitCode"] = outcome.ExitCode,
                        ["signal"] = outcome.Signal,
                    },
                });
            case "write":
                var text = OptionalString(arguments, "text") ?? "";
                await process.StandardInput.WriteAsync(text).ConfigureAwait(false);
                return Ok();
            case "terminate":
                process.Terminate();
                return Ok();
            default:
                throw new InvalidOperationException($"unsupported subprocess operation: {operation}");
        }
    }

    private SubprocessService RequireSubprocess()
        => context.Get<SubprocessService>(SubprocessService.ServiceName, false)
            ?? throw new InvalidOperationException("the subprocess service is not registered");

    private async Task<JsonElement> SpawnSubprocess(string package, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        require(package, PluginPermission.Write);
        if (!arguments.TryGetProperty("argv", out var argvProperty) || argvProperty.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("subprocess.spawn requires argv");
        var argv = argvProperty.EnumerateArray().Select(item => item.GetString() ?? "").ToList();
        if (argv.Count == 0)
            throw new ArgumentException("subprocess.spawn requires at least one argument");
        var cwd = OptionalString(arguments, "cwd") ?? environment.WorkingDirectory;
        var stdio = arguments.TryGetProperty("stdio", out var stdioProperty)
            && stdioProperty.ValueKind == JsonValueKind.Object ? stdioProperty : default;
        var keepOpen = stdio.ValueKind == JsonValueKind.Object
            && OptionalString(stdio, "stdin") is "pipe" or "inherit";
        var spec = new SubprocessSpawnSpec
        {
            Argv = argv,
            Cwd = cwd,
            Env = ReadNullableStringMap(arguments, "env"),
            KeepStandardInputOpen = keepOpen,
            Signal = cancellationToken,
        };
        if (stdio.ValueKind == JsonValueKind.Object)
        {
            if (stdio.TryGetProperty("stdout", out var stdout) && stdout.ValueKind == JsonValueKind.Object)
                spec = spec with { Stdout = ReadCollect(stdout) };
            if (stdio.TryGetProperty("stderr", out var stderr) && stderr.ValueKind == JsonValueKind.Object)
                spec = spec with { Stderr = ReadCollect(stderr) };
        }
        var service = RequireSubprocess();
        var process = await service.SpawnAsync(spec).ConfigureAwait(false);
        var handle = 0;
        handle = lease(package, new ActionDisposable(() =>
        {
            lock (_gate)
                _processes.Remove(handle);
            process.Dispose();
        }));
        lock (_gate)
            _processes[handle] = process;
        return Ok(new JsonObject { ["handle"] = handle, ["pid"] = process.Pid });
    }

    private static SubprocessCollect ReadCollect(JsonElement options)
    {
        var maxBytes = OptionalInt(options, "maxBytes")
            ?? new SubprocessSpawnSpec { Argv = [], Cwd = "" }.Stdout.MaxBytes;
        var spill = OptionalInt(options, "spillMaxBytes")
            ?? new SubprocessSpawnSpec { Argv = [], Cwd = "" }.Stdout.SpillMaxBytes;
        return new SubprocessCollect(maxBytes, spill);
    }

    private static IReadOnlyDictionary<string, string>? ReadStringMap(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Object)
            return null;
        return property.EnumerateObject()
            .Where(pair => pair.Value.ValueKind == JsonValueKind.String)
            .ToDictionary(pair => pair.Name, pair => pair.Value.GetString() ?? "", StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, string?>? ReadNullableStringMap(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Object)
            return null;
        return property.EnumerateObject()
            .ToDictionary(pair => pair.Name,
                pair => pair.Value.ValueKind == JsonValueKind.String ? pair.Value.GetString() : null,
                StringComparer.Ordinal);
    }

    // ---- skills ----

    private async Task<JsonElement> Skills(string package, string operation, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var action = operation[SkillsPrefix.Length..];
        var registry = context.Get<SkillRegistry>(SkillRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("the skills service is not registered");
        if (action == "list")
        {
            require(package, PluginPermission.Read);
            var skills = await registry.List(new SkillViewOptions { Cwd = OptionalString(arguments, "cwd"), Signal = cancellationToken })
                .ConfigureAwait(false);
            var rows = new JsonArray();
            foreach (var skill in skills)
                rows.Add(SkillSummaryJson(skill));
            return Ok(new JsonObject { ["skills"] = rows });
        }
        if (action == "get")
        {
            require(package, PluginPermission.Read);
            var name = RequiredString(arguments, "name");
            var skill = await registry.Get(name, new SkillViewOptions { Cwd = OptionalString(arguments, "cwd"), Signal = cancellationToken })
                .ConfigureAwait(false);
            if (skill is null)
                return Ok(new JsonObject { ["skill"] = null });
            var json = SkillSummaryJson(skill);
            json["content"] = skill.Content;
            if (skill.Path is not null)
                json["path"] = skill.Path;
            return Ok(new JsonObject { ["skill"] = json });
        }
        if (action == "register")
        {
            require(package, PluginPermission.Write);
            var name = RequiredString(arguments, "name");
            var description = RequiredString(arguments, "description");
            var content = RequiredString(arguments, "content");
            if (content.Length > MaximumSkillContentLength)
                throw new ArgumentException("skill content exceeds the plugin bridge limit");
            var registration = new SkillRegistration
            {
                Name = name,
                Description = description,
                WhenToUse = OptionalString(arguments, "whenToUse"),
                Content = content,
                Source = OptionalString(arguments, "source") ?? SkillSources.Custom,
                Provider = OptionalString(arguments, "provider"),
                Path = OptionalString(arguments, "path"),
                Invocation = ReadSkillInvocation(arguments),
                ResourceBase = ReadSkillResourceBase(arguments),
            };
            var registered = registry.Register(registration);
            var handle = lease(package, registered);
            return Ok(new JsonObject { ["handle"] = handle });
        }
        throw new InvalidOperationException($"unsupported skills operation: {operation}");
    }

    private static SkillInvocationPolicy? ReadSkillInvocation(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("invocation", out var invocation) || invocation.ValueKind != JsonValueKind.Object)
            return null;
        var model = !invocation.TryGetProperty("modelInvocable", out var modelProperty)
            || modelProperty.ValueKind != JsonValueKind.False;
        var user = !invocation.TryGetProperty("userInvocable", out var userProperty)
            || userProperty.ValueKind != JsonValueKind.False;
        return new SkillInvocationPolicy(model, user);
    }

    private static SkillResourceBase? ReadSkillResourceBase(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("resourceBase", out var resource) || resource.ValueKind != JsonValueKind.Object)
            return null;
        var kind = OptionalString(resource, "kind");
        return kind switch
        {
            "directory" when OptionalString(resource, "path") is { } path => new SkillResourceBase.Directory(path),
            "url" when OptionalString(resource, "url") is { } url => new SkillResourceBase.UrlResource { Url = url },
            "opaque" when OptionalString(resource, "description") is { } description => new SkillResourceBase.Opaque(description),
            _ => null,
        };
    }

    private static JsonObject SkillSummaryJson(SkillSummary skill)
    {
        var result = new JsonObject
        {
            ["name"] = skill.Name,
            ["description"] = skill.Description,
            ["whenToUse"] = skill.WhenToUse,
            ["source"] = skill.Source,
            ["provider"] = skill.Provider,
            ["invocation"] = new JsonObject
            {
                ["modelInvocable"] = skill.Invocation.ModelInvocable,
                ["userInvocable"] = skill.Invocation.UserInvocable,
            },
        };
        if (skill.ResourceBase is { } resource)
        {
            result["resourceBase"] = resource switch
            {
                SkillResourceBase.Directory directory => new JsonObject { ["kind"] = "directory", ["path"] = directory.Path },
                SkillResourceBase.UrlResource url => new JsonObject { ["kind"] = "url", ["url"] = url.Url },
                SkillResourceBase.Opaque opaque => new JsonObject { ["kind"] = "opaque", ["description"] = opaque.Description },
                _ => null,
            };
        }
        return result;
    }

    // ---- compaction ----

    private async Task<JsonElement> Compaction(string package, string operation, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        require(package, PluginPermission.Write);
        var action = operation[CompactionPrefix.Length..];
        var engine = context.Get<CompactionEngine>(CompactionEngine.ServiceName, false)
            ?? throw new InvalidOperationException("the compaction service is not registered");
        var agent = RequireAgent(arguments);
        CompactionResult? result = action switch
        {
            "compactIfNeeded" => await engine.CompactIfNeeded(agent,
                OptionalString(arguments, "trigger") == "context-overflow"
                    ? CompactionTrigger.ContextOverflow
                    : CompactionTrigger.Pressure,
                cancellationToken).ConfigureAwait(false),
            "compactNow" => await engine.CompactNow(agent, cancellationToken,
                OptionalString(arguments, "sourceCommandId")).ConfigureAwait(false),
            "compactInTurn" => await engine.CompactInTurn(agent, OptionalString(arguments, "focus"),
                cancellationToken).ConfigureAwait(false),
            "compactRegion" => await engine.CompactRegion(
                arguments.GetProperty("start").GetInt64(),
                arguments.GetProperty("end").GetInt64(),
                agent, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"unsupported compaction operation: {operation}"),
        };
        return Ok(new JsonObject
        {
            ["result"] = result is null ? null : CompactionResultJson(result),
        });
    }

    private static JsonObject CompactionResultJson(CompactionResult result)
        => new()
        {
            ["compactionId"] = result.CompactionId.Value,
            ["sourceCommandId"] = result.SourceCommandId,
            ["startSeq"] = result.StartSeq,
            ["summarySeq"] = result.SummarySeq,
            ["endSeq"] = result.EndSeq,
            ["summary"] = DshJson.ToNode(result.Summary),
            ["shadowedRange"] = new JsonObject
            {
                ["start"] = result.ShadowedRange.Start,
                ["end"] = result.ShadowedRange.End,
            },
            ["shadowedSeqs"] = new JsonArray(result.ShadowedSeqs.Select(seq => (JsonNode?)JsonValue.Create(seq)).ToArray()),
            ["shadowedTokenCount"] = result.ShadowedTokenCount,
        };

    // ---- web server ----

    private JsonElement WebServer(string package, string operation, JsonElement arguments)
    {
        var action = operation[WebServerPrefix.Length..];
        if (action == "info")
            return Ok(new JsonObject { ["host"] = "127.0.0.1", ["port"] = 0 });
        if (action == "register")
        {
            require(package, PluginPermission.Read);
            var route = RequiredObject(arguments, "route");
            var path = RequiredString(route, "path");
            if (!path.StartsWith('/'))
                throw new ArgumentException("webServer route path must start with '/'");
            var kind = OptionalString(route, "kind") ?? "exact";
            if (kind is not ("exact" or "prefix"))
                throw new ArgumentException("webServer route kind must be exact or prefix");
            var key = $"{kind}:{path}";
            lock (_gate)
            {
                if (_routes.Values.Any(existing =>
                    string.Equals(existing["key"]?.GetValue<string>(), key, StringComparison.Ordinal)))
                    throw new InvalidOperationException($"webServer route already registered: {key}");
            }
            var handle = 0;
            handle = lease(package, new ActionDisposable(() =>
            {
                lock (_gate)
                    _routes.Remove(handle);
            }));
            lock (_gate)
                _routes[handle] = new JsonObject { ["package"] = package, ["key"] = key };
            return Ok(new JsonObject { ["handle"] = handle, ["host"] = "127.0.0.1", ["port"] = 0 });
        }
        throw new InvalidOperationException($"unsupported webServer operation: {operation}");
    }

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                dispose();
        }
    }
}
