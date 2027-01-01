using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;

namespace Dsh.Plugins.Sandbox;

/** Host-side implementation of DSH service calls made through the TypeScript plugin bridge. */
internal sealed class PluginHostServiceBridge(
    Context context,
    PluginExecutionEnvironment environment,
    Func<string, PluginPermission, bool> require) : IDisposable
{
    public const string SettingsPrefix = "settings.";
    public const string AgentsPrefix = "agents.";
    public const string SessionsPrefix = "sessions.";
    public const string HostReleasePackageOperation = "host.releasePackage";
    public const string HostReleaseOperation = "host.release";
    private const string NamespacesKey = "plugin_namespaces";
    private readonly Lock _gate = new();
    private readonly List<NamespaceRegistration> _namespaces = [];
    private readonly Dictionary<int, Lease> _leases = [];
    private int _nextHandle;
    private PluginHostServiceFacades? _facades;
    private FileSystemWatcher? _settingsWatcher;

    private PluginHostServiceFacades Facades
        => _facades ??= new PluginHostServiceFacades(context, environment, require, AddLease, Home);

    public static bool Handles(string operation)
        => operation.StartsWith(SettingsPrefix, StringComparison.Ordinal)
            || operation.StartsWith(AgentsPrefix, StringComparison.Ordinal)
            || operation.StartsWith(SessionsPrefix, StringComparison.Ordinal)
            || operation is HostReleasePackageOperation or HostReleaseOperation or "runtime.capabilities"
                or PluginHostOperations.RequireCapabilities
                or "host.systemPrompt.section" or "host.tools.get" or "host.tools.list" or "host.settings.schema"
            || PluginHostServiceFacades.Handles(operation);

    public async Task<JsonElement> ExecuteAsync(string package, string operation, JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (PluginHostServiceFacades.Handles(operation))
            return await Facades.ExecuteAsync(package, operation, arguments, cancellationToken).ConfigureAwait(false);
        var result = operation switch
        {
            "runtime.capabilities" => Ok(new JsonObject
            {
                ["systemPrompt"] = true,
                ["events"] = true,
                ["settings"] = true,
                ["agents"] = true,
                ["sessions"] = true,
            }),
            PluginHostOperations.RequireCapabilities => RequireCapabilities(package, arguments),
            HostReleaseOperation => ReleaseLease(arguments),
            HostReleasePackageOperation => ReleasePackage(package),
            "host.systemPrompt.section" => HostSystemPromptSection(package, arguments),
            "host.tools.get" => HostTool(arguments),
            "host.tools.list" => HostTools(),
            "host.settings.schema" => HostSettingsSchema(package, arguments),
            SettingsPrefix + "status" => SettingsStatus(),
            SettingsPrefix + "describe" => DescribeSettings(arguments),
            SettingsPrefix + "register" => RegisterNamespace(package, arguments),
            SettingsPrefix + "unregister" => UnregisterNamespace(package, arguments),
            SettingsPrefix + "releasePackage" => ReleasePackage(package),
            SettingsPrefix + "get" => GetSetting(arguments),
            SettingsPrefix + "update" => UpdateSetting(package, arguments, SettingWrite.Merge),
            SettingsPrefix + "replace" => UpdateSetting(package, arguments, SettingWrite.Replace),
            SettingsPrefix + "mutate" => UpdateSetting(package, arguments, SettingWrite.Mutate),
            SettingsPrefix + "prepare" => PrepareDocument(),
            AgentsPrefix + "list" => ListAgents(),
            AgentsPrefix + "roots" => ListAgentRoots(),
            AgentsPrefix + "get" => GetAgent(arguments),
            AgentsPrefix + "create" => await CreateAgent(package, arguments, cancellationToken).ConfigureAwait(false),
            AgentsPrefix + "resume" => await ResumeAgent(package, arguments, cancellationToken).ConfigureAwait(false),
            AgentsPrefix + "followup" => SendAgentMessage(package, arguments, AgentMessageMode.Followup),
            AgentsPrefix + "steer" => SendAgentMessage(package, arguments, AgentMessageMode.Steer),
            AgentsPrefix + "inject" => SendAgentMessage(package, arguments, AgentMessageMode.Inject),
            AgentsPrefix + "send" => SendAgentMessage(package, arguments, AgentMessageMode.Send),
            AgentsPrefix + "cancel" => CancelAgent(package, arguments),
            AgentsPrefix + "whenIdle" => await WhenAgentIdle(arguments, cancellationToken).ConfigureAwait(false),
            AgentsPrefix + "inbox.prepend" => MutateInbox(package, arguments, InboxAction.Prepend),
            AgentsPrefix + "inbox.append" => MutateInbox(package, arguments, InboxAction.Append),
            AgentsPrefix + "inbox.remove" => MutateInbox(package, arguments, InboxAction.Remove),
            AgentsPrefix + "inbox.clear" => MutateInbox(package, arguments, InboxAction.Clear),
            AgentsPrefix + "tools.restrict" => RestrictTools(package, arguments),
            AgentsPrefix + "tools.get" => ScopedTool(arguments, list: false),
            AgentsPrefix + "tools.list" => ScopedTool(arguments, list: true),
            SessionsPrefix + "list" => ListSessions(),
            SessionsPrefix + "get" => GetSession(arguments),
            SessionsPrefix + "create" => CreateSession(package, arguments),
            SessionsPrefix + "fork" => ForkSession(package, arguments),
            SessionsPrefix + "flush" => await FlushSession(arguments, cancellationToken).ConfigureAwait(false),
            SessionsPrefix + "deriveMessages" => SessionDeriveMessages(arguments),
            SessionsPrefix + "eventAt" => SessionEventAt(arguments),
            SessionsPrefix + "snapshotEvents" => SessionSnapshotEvents(arguments),
            SessionsPrefix + "ownEvents" => SessionOwnEvents(arguments),
            SessionsPrefix + "append" => AppendSessionEvent(package, arguments),
            _ => throw new InvalidOperationException($"unsupported host service operation: {operation}"),
        };
        return result;
    }

    private HarnessHome Home()
        => (context.GetProp("harnessOptions") as HarnessOptions)?.Home
            ?? new HarnessHome(Path.GetDirectoryName(environment.SettingsPath)!);

    private static JsonElement Ok(JsonObject? body = null)
    {
        var result = body ?? new JsonObject();
        result["ok"] = true;
        return JsonSerializer.SerializeToElement(result);
    }

    private static JsonElement SectionBody(string ns, JsonNode? value, long revision)
        => Ok(new JsonObject
        {
            ["ns"] = ns,
            ["value"] = value,
            ["revision"] = revision,
        });

    private JsonElement DescribeSettings(JsonElement arguments)
    {
        var redactSecrets = arguments.TryGetProperty("redactSecrets", out var redactProperty)
            && redactProperty.ValueKind == JsonValueKind.True;
        List<NamespaceRegistration> registrations;
        lock (_gate)
            registrations = [.. _namespaces];
        var rows = new JsonArray();
        foreach (var registration in registrations)
        {
            var user = ReadNamespace(registration.Ns);
            var revision = Revision(user);
            var value = ResolveSchema(registration.Schema, ToNode(user), registration.Base);
            var (redacted, secrets) = RedactSettings(registration.Schema, value, []);
            var row = new JsonObject
            {
                ["ns"] = registration.Ns,
                ["schema"] = JsonNode.Parse(registration.Schema.GetRawText()),
                ["value"] = redactSecrets ? redacted : value,
                ["revision"] = revision,
                ["applies"] = registration.Applies,
                ["secrets"] = secrets,
            };
            if (registration.Base is { } baseValue)
                row["base"] = baseValue.DeepClone();
            if (user is not null)
                row["user"] = ToNode(user);
            rows.Add(row);
        }
        return Ok(new JsonObject
        {
            ["writable"] = true,
            ["hasDocument"] = File.Exists(Home().SettingsFile),
            ["documentPath"] = Home().SettingsFile,
            ["namespaces"] = rows,
        });
    }

    private static (JsonNode? Value, JsonArray Secrets) RedactSettings(JsonElement schema, JsonNode? value,
        List<string> path)
    {
        var secrets = new JsonArray();
        if (schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("role", out var role)
            && string.Equals(role.GetString(), "secret", StringComparison.Ordinal))
        {
            secrets.Add(new JsonObject
            {
                ["path"] = new JsonArray(path.Select(part => (JsonNode?)JsonValue.Create(part)).ToArray()),
                ["set"] = value is not null && value.GetValueKind() != JsonValueKind.Null,
            });
            return (null, secrets);
        }
        var kind = schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("kind", out var kindProperty)
                ? kindProperty.GetString()
                : null;
        if (kind is "object" or "dict"
            && schema.TryGetProperty("fields", out var fields)
            && fields.ValueKind == JsonValueKind.Object)
        {
            var source = value as JsonObject;
            var result = new JsonObject();
            if (source is not null)
            {
                foreach (var pair in source)
                    if (!fields.TryGetProperty(pair.Key, out _))
                        result[pair.Key] = pair.Value?.DeepClone();
            }
            foreach (var field in fields.EnumerateObject())
            {
                var childPath = new List<string>(path) { field.Name };
                var (child, childSecrets) = RedactSettings(field.Value,
                    source is not null && source.TryGetPropertyValue(field.Name, out var sourceValue) ? sourceValue : null,
                    childPath);
                foreach (var secret in childSecrets)
                    secrets.Add(secret?.DeepClone());
                if (child is not null)
                    result[field.Name] = child;
            }
            return (result, secrets);
        }
        if (kind == "array" && value is JsonArray array
            && schema.TryGetProperty("items", out var items))
        {
            var result = new JsonArray();
            for (var index = 0; index < array.Count; index++)
            {
                var childPath = new List<string>(path) { index.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                var (child, childSecrets) = RedactSettings(items, array[index], childPath);
                foreach (var secret in childSecrets)
                    secrets.Add(secret?.DeepClone());
                result.Add(child);
            }
            return (result, secrets);
        }
        return (value?.DeepClone(), secrets);
    }

    private JsonElement SettingsStatus()
    {
        var home = Home();
        return Ok(new JsonObject
        {
            ["writable"] = true,
            ["hasDocument"] = File.Exists(home.SettingsFile),
            ["documentPath"] = home.SettingsFile,
        });
    }

    private JsonElement HostSystemPromptSection(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var service = context.Get<SystemPrompt>(SystemPrompt.ServiceName, false)
            ?? throw new InvalidOperationException("the systemPrompt service is not registered");
        var name = arguments.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("systemPrompt.section requires a name");
        var text = arguments.TryGetProperty("text", out var textProperty)
            && textProperty.ValueKind == JsonValueKind.String
                ? textProperty.GetString() ?? ""
                : "";
        var complete = arguments.TryGetProperty("complete", out var completeProperty)
            && completeProperty.ValueKind == JsonValueKind.True;
        var after = ReadStrings(arguments, "after");
        var before = ReadStrings(arguments, "before");
        var section = new PromptSection(name, _ => text, complete, false, after, before);
        var lease = service.Section(section);
        return Ok(new JsonObject { ["handle"] = AddLease(package, lease) });
    }

    private JsonElement HostTool(JsonElement arguments)
    {
        var tools = context.Get<ToolRuntime>(ToolRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the tools service is not registered");
        var name = arguments.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("tools.get requires a tool name");
        return Ok(new JsonObject { ["tool"] = ToolJson(tools.Get(name)) });
    }

    private JsonElement HostTools()
    {
        var tools = context.Get<ToolRuntime>(ToolRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the tools service is not registered");
        var array = new JsonArray();
        foreach (var definition in tools.All())
            array.Add(ToolJson(definition));
        return Ok(new JsonObject { ["tools"] = array });
    }

    private JsonElement HostSettingsSchema(string package, JsonElement arguments)
    {
        var specs = TypeScriptPluginRuntime.ReadSettingsSchema(arguments);
        if (specs.Count == 0)
            return Ok();
        var lease = DshPluginSettingsRegistry.RegisterScoped(package, specs);
        return Ok(new JsonObject { ["handle"] = AddLease(package, lease) });
    }

    private JsonElement RequireCapabilities(string package, JsonElement arguments)
    {
        if (!arguments.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("runtime.requireCapabilities requires a capabilities array");
        foreach (var capability in capabilities.EnumerateArray())
        {
            var name = capability.GetString();
            var permission = name switch
            {
                "read" => PluginPermission.Read,
                "write" => PluginPermission.Write,
                "network" => PluginPermission.Network,
                _ => throw new ArgumentException($"unknown direct capability: {name}"),
            };
            require(package, permission);
        }
        return Ok();
    }

    private JsonElement RegisterNamespace(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var ns = arguments.GetProperty("ns").GetString() ?? throw new ArgumentException("settings.register requires ns");
        if (!IsNamespace(ns))
            throw new ArgumentException($"settings namespace \"{ns}\" must match ^[a-z][a-z0-9-]*$");
        var schema = arguments.GetProperty("schema").Clone();
        var baseValue = arguments.TryGetProperty("base", out var baseProperty)
            && baseProperty.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? JsonNode.Parse(baseProperty.GetRawText())
                : null;
        var applies = arguments.TryGetProperty("applies", out var appliesProperty)
            && appliesProperty.ValueKind == JsonValueKind.String
                ? appliesProperty.GetString() ?? "live"
                : "live";
        lock (_gate)
        {
            if (_namespaces.Any(item => string.Equals(item.Ns, ns, StringComparison.Ordinal)))
                throw new InvalidOperationException($"settings namespace \"{ns}\" is already registered");
            _namespaces.Add(new NamespaceRegistration(package, ns, schema, baseValue, applies));
        }
        EnsureSettingsWatcher();
        var user = ReadNamespace(ns);
        return SectionBody(ns, ResolveSchema(schema, ToNode(user), baseValue), Revision(user));
    }

    private void EnsureSettingsWatcher()
    {
        if (_settingsWatcher is not null)
            return;
        var file = Home().SettingsFile;
        var directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        var watcher = new FileSystemWatcher(directory, Path.GetFileName(file))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
        };
        FileSystemEventHandler handler = (_, _) => NotifySettingsChanged();
        RenamedEventHandler renamed = (_, _) => NotifySettingsChanged();
        watcher.Changed += handler;
        watcher.Created += handler;
        watcher.Renamed += renamed;
        watcher.EnableRaisingEvents = true;
        _settingsWatcher = watcher;
    }

    private void NotifySettingsChanged()
    {
        List<NamespaceRegistration> registrations;
        lock (_gate)
            registrations = [.. _namespaces];
        foreach (var registration in registrations)
        {
            try
            {
                var user = ReadNamespace(registration.Ns);
                var value = ResolveSchema(registration.Schema, ToNode(user), registration.Base);
                context.Emit(new PluginHostSettingsChangedNotification(
                    registration.Package,
                    registration.Ns,
                    Revision(user).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    value?.ToJsonString() ?? "null"));
            }
            catch (Exception error)
            {
                context.LoggerFor("plugin-ts").Warn("%s",
                    $"settings watcher could not read namespace \"{registration.Ns}\": {error.Message}");
            }
        }
    }

    private JsonElement UnregisterNamespace(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Read);
        var ns = arguments.GetProperty("ns").GetString() ?? throw new ArgumentException("settings.unregister requires ns");
        lock (_gate)
            _namespaces.RemoveAll(item => string.Equals(item.Ns, ns, StringComparison.Ordinal)
                && string.Equals(item.Package, package, StringComparison.Ordinal));
        return Ok();
    }

    private JsonElement ReleasePackage(string package)
    {
        List<IDisposable> leases;
        lock (_gate)
        {
            _namespaces.RemoveAll(item => string.Equals(item.Package, package, StringComparison.Ordinal));
            var owned = _leases.Where(pair => string.Equals(pair.Value.Package, package, StringComparison.Ordinal)).ToList();
            leases = [.. owned.Select(pair => pair.Value.Disposable)];
            foreach (var pair in owned)
                _leases.Remove(pair.Key);
        }
        foreach (var lease in leases)
            lease.Dispose();
        return Ok();
    }

    private JsonElement ReleaseLease(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("handle", out var handleProperty) || !handleProperty.TryGetInt32(out var handle))
            throw new ArgumentException("host.release requires an integer handle");
        IDisposable? lease;
        lock (_gate)
            lease = _leases.Remove(handle, out var removed) ? removed.Disposable : null;
        lease?.Dispose();
        return Ok();
    }

    private JsonElement GetSetting(JsonElement arguments)
    {
        var ns = arguments.GetProperty("ns").GetString() ?? throw new ArgumentException("settings.get requires ns");
        var registration = FindRegistration(ns);
        var user = ReadNamespace(ns);
        return SectionBody(ns, ResolveSchema(registration.Schema, ToNode(user), registration.Base), Revision(user));
    }

    private JsonElement UpdateSetting(string package, JsonElement arguments, SettingWrite mode)
    {
        require(package, PluginPermission.Write);
        var ns = arguments.GetProperty("ns").GetString() ?? throw new ArgumentException("settings write requires ns");
        var registration = FindRegistration(ns);
        long? expected = arguments.TryGetProperty("expectedRevision", out var expectedProperty)
            && expectedProperty.ValueKind == JsonValueKind.Number
                ? expectedProperty.GetInt64()
                : null;
        var next = HarnessSettings.MutatePath(Home(), [NamespacesKey, ns], current =>
        {
            var currentSection = AsDictionary(current);
            var actual = Revision(currentSection);
            if (expected is { } wanted && wanted != actual)
                throw new RuntimeException("SETTINGS_CONFLICT",
                    $"settings namespace \"{ns}\" changed since it was read (expected revision {wanted}, now {actual})");
            var working = currentSection is null ? new Dictionary<string, object?>(StringComparer.Ordinal) : CloneSection(currentSection);
            var updated = mode switch
            {
                SettingWrite.Merge => MergePatch(working, arguments.GetProperty("patch")),
                SettingWrite.Replace => FromElement(arguments.GetProperty("section")) as Dictionary<string, object?>
                    ?? new Dictionary<string, object?>(StringComparer.Ordinal),
                SettingWrite.Mutate => ApplyPathOps(working, arguments.GetProperty("ops")),
                _ => throw new InvalidOperationException("unsupported settings write mode"),
            };
            return (updated, updated);
        });
        return SectionBody(ns, ResolveSchema(registration.Schema, ToNode(next), registration.Base), Revision(next));
    }

    private JsonElement PrepareDocument()
    {
        var home = Home();
        Directory.CreateDirectory(home.Root);
        if (!File.Exists(home.SettingsFile))
            File.WriteAllText(home.SettingsFile, HarnessSettings.LoadTemplate());
        return Ok(new JsonObject { ["path"] = home.SettingsFile });
    }

    private NamespaceRegistration FindRegistration(string ns)
    {
        lock (_gate)
            return _namespaces.FirstOrDefault(item => string.Equals(item.Ns, ns, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"settings namespace \"{ns}\" is not registered");
    }

    private Dictionary<string, object?>? ReadNamespace(string ns)
    {
        var raw = HarnessSettings.ReadPath(Home(), [NamespacesKey, ns]);
        return raw is IDictionary<string, object?> map ? CloneSection(map) : null;
    }

    private static Dictionary<string, object?> CloneSection(IDictionary<string, object?> source)
        => source.ToDictionary(pair => pair.Key, pair => CloneValue(pair.Value), StringComparer.Ordinal);

    private static object? CloneValue(object? value) => value switch
    {
        IDictionary<string, object?> map => map.ToDictionary(pair => pair.Key, pair => CloneValue(pair.Value), StringComparer.Ordinal),
        IEnumerable<object?> sequence => sequence.Select(CloneValue).ToList(),
        _ => value,
    };

    private static Dictionary<string, object?>? AsDictionary(object? value)
        => value is IDictionary<string, object?> map ? CloneSection(map) : null;

    private static long Revision(IDictionary<string, object?>? section)
    {
        if (section is null || section.Count == 0)
            return 0;
        var json = ToNode(section)?.ToJsonString() ?? "{}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return BitConverter.ToUInt32(hash, 0);
    }

    private static Dictionary<string, object?> MergePatch(Dictionary<string, object?> current, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("settings update patch must be a JSON object");
        foreach (var property in patch.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Undefined)
                continue;
            var value = FromElement(property.Value);
            if (value is IDictionary<string, object?> patchMap
                && current.GetValueOrDefault(property.Name) is IDictionary<string, object?> existingMap)
                current[property.Name] = MergePatch(CloneSection(existingMap), JsonSerializer.SerializeToElement(patchMap));
            else
                current[property.Name] = CloneValue(value);
        }
        return current;
    }

    private static Dictionary<string, object?> ApplyPathOps(Dictionary<string, object?> current, JsonElement ops)
    {
        if (ops.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("settings mutate ops must be an array");
        foreach (var operation in ops.EnumerateArray())
        {
            var kind = operation.GetProperty("op").GetString();
            var path = operation.GetProperty("path").EnumerateArray().Select(part => part.GetString() ?? "").ToArray();
            if (kind == "set")
                SetPath(current, path, FromElement(operation.GetProperty("value")));
            else if (kind == "unset")
                UnsetPath(current, path);
            else
                throw new ArgumentException($"settings mutate op must be set or unset, got \"{kind}\"");
        }
        return current;
    }

    private static void SetPath(Dictionary<string, object?> root, string[] path, object? value)
    {
        if (path.Length == 0)
        {
            if (value is not IDictionary<string, object?> replacement)
                throw new ArgumentException("setting the section root requires an object");
            root.Clear();
            foreach (var pair in replacement)
                root[pair.Key] = CloneValue(pair.Value);
            return;
        }
        var current = root;
        for (var index = 0; index < path.Length - 1; index++)
        {
            if (current.GetValueOrDefault(path[index]) is not Dictionary<string, object?> nested)
            {
                nested = new Dictionary<string, object?>(StringComparer.Ordinal);
                current[path[index]] = nested;
            }
            current = nested;
        }
        current[path[^1]] = CloneValue(value);
    }

    private static void UnsetPath(Dictionary<string, object?> root, string[] path)
    {
        if (path.Length == 0)
        {
            root.Clear();
            return;
        }
        var current = root;
        for (var index = 0; index < path.Length - 1; index++)
        {
            if (current.GetValueOrDefault(path[index]) is not Dictionary<string, object?> nested)
                return;
            current = nested;
        }
        current.Remove(path[^1]);
    }

    private static JsonNode? ResolveSchema(JsonElement schema, JsonNode? user, JsonNode? baseValue)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return user ?? baseValue;
        var kind = schema.TryGetProperty("kind", out var kindProperty) ? kindProperty.GetString() : null;
        if (kind is "object" or "dict"
            && schema.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            var result = new JsonObject();
            foreach (var field in fields.EnumerateObject())
            {
                var child = ResolveSchema(field.Value, ObjectChild(user, field.Name), ObjectChild(baseValue, field.Name));
                if (child is not null)
                    result[field.Name] = child;
            }
            return result;
        }
        if (user is not null && user.GetValueKind() != JsonValueKind.Null)
            return user.DeepClone();
        if (baseValue is not null && baseValue.GetValueKind() != JsonValueKind.Null)
            return baseValue.DeepClone();
        if (schema.TryGetProperty("hasDefault", out var hasDefault)
            && hasDefault.ValueKind == JsonValueKind.True
            && schema.TryGetProperty("defaultValue", out var defaultValue))
            return JsonNode.Parse(defaultValue.GetRawText());
        return kind == "object" ? new JsonObject() : null;
    }

    private static JsonNode? ObjectChild(JsonNode? node, string name)
        => node is JsonObject obj && obj.TryGetPropertyValue(name, out var value) ? value : null;

    private static bool IsNamespace(string value)
        => value.Length > 0
            && value[0] is >= 'a' and <= 'z'
            && value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        IDictionary<string, object?> map => new JsonObject(map.Select(pair => KeyValuePair.Create(pair.Key, ToNode(pair.Value)))),
        IEnumerable<object?> sequence => new JsonArray(sequence.Select(ToNode).ToArray()),
        _ => JsonSerializer.SerializeToNode(value, DshJson.Options),
    };

    private static object? FromElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject()
            .ToDictionary(property => property.Name, property => FromElement(property.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(FromElement).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var integer) ? integer : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private AgentRegistry AgentService()
        => context.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("the agents service is not registered");

    private SessionStore SessionService()
        => context.Get<SessionStore>(SessionStore.ServiceName, false)
            ?? throw new InvalidOperationException("the sessions service is not registered");

    private IAgent? FindAgent(string id)
    {
        var agents = AgentService();
        return agents.Get(SessionId.Create(id)) ?? agents.GetByAgent(AgentId.Create(id));
    }

    private IAgent RequireAgent(JsonElement arguments)
    {
        var id = arguments.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("agent operation requires an agent id");
        return FindAgent(id) ?? throw new InvalidOperationException($"agent \"{id}\" was not found");
    }

    private JsonElement ListAgents()
    {
        var agents = AgentService().List();
        var array = new JsonArray();
        foreach (var agent in agents)
            array.Add(AgentJson(agent));
        return Ok(new JsonObject { ["agents"] = array });
    }

    private JsonElement ListAgentRoots()
    {
        var agents = AgentService().Roots();
        var array = new JsonArray();
        foreach (var agent in agents)
            array.Add(AgentJson(agent));
        return Ok(new JsonObject { ["agents"] = array });
    }

    private JsonElement GetAgent(JsonElement arguments)
    {
        var id = arguments.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("agents.get requires an id");
        return Ok(new JsonObject { ["agent"] = FindAgent(id) is { } agent ? AgentJson(agent) : null });
    }

    private async Task<JsonElement> CreateAgent(string package, JsonElement arguments, CancellationToken cancellationToken)
    {
        require(package, PluginPermission.Write);
        var options = new CreateAgentOptions(
            SessionId: OptionalSessionId(arguments, "sessionId"),
            Cwd: MetaString(arguments, "cwd"),
            AgentOptions: ReadAgentOptions(arguments),
            AgentPreset: MetaString(arguments, "agentPreset"),
            Seed: null,
            InheritedEventCount: null,
            Setup: null,
            AgentId: null,
            DelegationDepth: MetaInt(arguments, "delegationDepth"));
        var handle = await AgentService().Create(options, cancellationToken).ConfigureAwait(false);
        var lease = AddLease(package, new ActionDisposable(() =>
        {
            handle.Dispose.Dispose();
            if (handle.Agent is IDisposable disposable)
                disposable.Dispose();
            context.Get<SessionStore>(SessionStore.ServiceName, false)?.Release(handle.Agent.Id);
        }));
        return Ok(new JsonObject
        {
            ["agent"] = AgentJson(handle.Agent),
            ["handle"] = lease,
        });
    }

    private async Task<JsonElement> ResumeAgent(string package, JsonElement arguments, CancellationToken cancellationToken)
    {
        require(package, PluginPermission.Write);
        var id = OptionalSessionId(arguments, "resumeSessionId") ?? OptionalSessionId(arguments, "sessionId")
            ?? throw new ArgumentException("agents.resume requires resumeSessionId");
        var handle = await AgentService().Resume(
            new ResumeAgentOptions(id, ReadAgentOptions(arguments)), cancellationToken).ConfigureAwait(false);
        var lease = AddLease(package, new ActionDisposable(() =>
        {
            handle.Dispose.Dispose();
            if (handle.Agent is IDisposable disposable)
                disposable.Dispose();
            context.Get<SessionStore>(SessionStore.ServiceName, false)?.Release(handle.Agent.Id);
        }));
        return Ok(new JsonObject
        {
            ["agent"] = AgentJson(handle.Agent),
            ["handle"] = lease,
        });
    }

    private static SessionId? OptionalSessionId(JsonElement arguments, string name)
    {
        var value = arguments.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return string.IsNullOrWhiteSpace(value) ? null : SessionId.Create(value);
    }

    private static string? MetaString(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
            return null;
        return meta.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static int? MetaInt(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
            return null;
        return meta.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var value)
                ? value
                : null;
    }

    private static AgentOptions? ReadAgentOptions(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("agentOptions", out var options) || options.ValueKind != JsonValueKind.Object)
            return null;
        var provider = options.TryGetProperty("provider", out var providerProperty) && providerProperty.ValueKind == JsonValueKind.String
            ? providerProperty.GetString()
            : null;
        var model = options.TryGetProperty("model", out var modelProperty) && modelProperty.ValueKind == JsonValueKind.String
            ? modelProperty.GetString()
            : null;
        var effort = options.TryGetProperty("reasoningEffort", out var effortProperty) && effortProperty.ValueKind == JsonValueKind.String
            ? effortProperty.GetString()
            : null;
        var maxTokens = options.TryGetProperty("maxTokens", out var maxProperty) && maxProperty.ValueKind == JsonValueKind.Number
            && maxProperty.TryGetInt32(out var value)
                ? value
                : (int?)null;
        return new AgentOptions(provider, model, effort is null ? null : ReasoningEffortId.Create(effort), maxTokens);
    }

    private JsonObject AgentJson(IAgent agent)
    {
        var options = agent.Options;
        var result = new JsonObject
        {
            ["id"] = agent.Id.Value,
            ["agentId"] = agent.AgentId.Value,
            ["status"] = agent.Status == AgentStatus.Running ? "running" : "idle",
            ["options"] = new JsonObject
            {
                ["provider"] = options.Provider,
                ["model"] = options.Model,
                ["reasoningEffort"] = options.ReasoningEffort?.Value,
                ["maxTokens"] = options.MaxTokens,
            },
            ["session"] = SessionJson(agent.Session),
        };
        if (agent is AgentLoopAgent loop)
        {
            result["inbox"] = new JsonObject
            {
                ["nextTurn"] = MessagesJson(loop.Inbox.NextTurn),
                ["nextStep"] = MessagesJson(loop.Inbox.NextStep),
                ["hasPending"] = loop.Inbox.HasPending,
            };
        }
        return result;
    }

    private static JsonArray MessagesJson(IReadOnlyList<UserMessage> messages)
    {
        var array = new JsonArray();
        foreach (var message in messages)
            array.Add(DshJson.ToNode(message));
        return array;
    }

    private JsonObject SessionJson(Session session)
    {
        return new JsonObject
        {
            ["id"] = session.Id.Value,
            ["header"] = DshJson.ToNode(session.Header),
            ["seq"] = session.Seq,
            ["inheritedEventCount"] = session.InheritedEventCount,
            ["firstLiveSeq"] = session.FirstLiveSeq,
            ["workingDirectory"] = session.WorkingDirectory,
            ["surface"] = new JsonObject
            {
                ["nodes"] = new JsonArray([.. session.SurfaceManager.Nodes.Select(seq => JsonValue.Create(seq))]),
                ["replaceGeneration"] = session.SurfaceManager.ReplaceGeneration,
            },
        };
    }

    private JsonElement SendAgentMessage(string package, JsonElement arguments, AgentMessageMode mode)
    {
        require(package, PluginPermission.Write);
        var agent = RequireAgent(arguments);
        var message = DshJson.Deserialize<UserMessage>(arguments.GetProperty("message"))
            ?? throw new ArgumentException("agent message is not a valid user message");
        switch (mode)
        {
            case AgentMessageMode.Followup:
                agent.Followup(message);
                break;
            case AgentMessageMode.Steer:
                agent.Steer(message);
                break;
            case AgentMessageMode.Inject:
                agent.Inject(message);
                break;
            default:
                var target = arguments.TryGetProperty("target", out var targetProperty)
                    && targetProperty.ValueKind == JsonValueKind.String
                        ? targetProperty.GetString() ?? InboxTargets.NextTurn
                        : InboxTargets.NextTurn;
                var wakeup = !arguments.TryGetProperty("wakeup", out var wakeupProperty)
                    || wakeupProperty.ValueKind != JsonValueKind.False;
                agent.Send(message, target, wakeup);
                break;
        }
        return Ok();
    }

    private JsonElement CancelAgent(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var agent = RequireAgent(arguments);
        var cause = arguments.TryGetProperty("cause", out var causeProperty)
            && causeProperty.ValueKind == JsonValueKind.Object
                ? DshJson.Deserialize<AgentCancelCause>(causeProperty) ?? new AgentCancelCause.User()
                : new AgentCancelCause.User();
        var keepInbox = arguments.TryGetProperty("keepInbox", out var keepProperty)
            && keepProperty.ValueKind == JsonValueKind.True;
        agent.Cancel(cause, keepInbox);
        return Ok();
    }

    private async Task<JsonElement> WhenAgentIdle(JsonElement arguments, CancellationToken cancellationToken)
    {
        var agent = RequireAgent(arguments);
        await agent.WhenIdle().WaitAsync(cancellationToken).ConfigureAwait(false);
        return Ok();
    }

    private JsonElement MutateInbox(string package, JsonElement arguments, InboxAction action)
    {
        require(package, PluginPermission.Write);
        var agent = RequireAgent(arguments);
        var inbox = (agent as AgentLoopAgent)?.Inbox
            ?? throw new InvalidOperationException("agent inbox operations require AgentLoopAgent");
        switch (action)
        {
            case InboxAction.Prepend:
            case InboxAction.Append:
                var message = DshJson.Deserialize<UserMessage>(arguments.GetProperty("message"))
                    ?? throw new ArgumentException("inbox message is not a valid user message");
                var target = arguments.TryGetProperty("target", out var targetProperty)
                    && targetProperty.ValueKind == JsonValueKind.String
                        ? targetProperty.GetString() ?? InboxTargets.NextTurn
                        : InboxTargets.NextTurn;
                if (action == InboxAction.Prepend)
                    inbox.Prepend(target, message);
                else
                    inbox.Append(target, message);
                break;
            case InboxAction.Remove:
                var id = arguments.GetProperty("messageId").GetString()
                    ?? throw new ArgumentException("inbox.remove requires messageId");
                inbox.Remove(MessageId.Create(id));
                break;
            case InboxAction.Clear:
                inbox.Clear();
                break;
            default:
                throw new InvalidOperationException("unsupported inbox action");
        }
        return Ok();
    }

    private JsonElement RestrictTools(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var agent = RequireAgent(arguments);
        var tools = context.Get<ToolRuntime>(ToolRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the tools service is not registered");
        var allow = ReadStrings(arguments, "allow");
        var deny = ReadStrings(arguments, "deny");
        var lease = tools.Restrict(new ToolRestriction(allow, deny), agent.ScopeKey);
        return Ok(new JsonObject { ["handle"] = AddLease(package, lease) });
    }

    private static string[]? ReadStrings(JsonElement arguments, string name)
    {
        if (!arguments.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
            return null;
        return [.. property.EnumerateArray().Select(item => item.GetString() ?? "")];
    }

    private int AddLease(string package, IDisposable disposable)
    {
        var handle = Interlocked.Increment(ref _nextHandle);
        lock (_gate)
            _leases[handle] = new Lease(package, disposable);
        return handle;
    }

    private JsonElement ScopedTool(JsonElement arguments, bool list)
    {
        var agent = RequireAgent(arguments);
        var tools = context.Get<ToolRuntime>(ToolRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the tools service is not registered");
        if (list)
        {
            var array = new JsonArray();
            foreach (var definition in tools.All(agent.ScopeKey))
                array.Add(ToolJson(definition));
            return Ok(new JsonObject { ["tools"] = array });
        }
        var name = arguments.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("agents.tools.get requires a name");
        return Ok(new JsonObject { ["tool"] = ToolJson(tools.Get(name, agent.ScopeKey)) });
    }

    private static JsonNode? ToolJson(ToolDefinition? definition)
    {
        if (definition is null)
            return null;
        return new JsonObject
        {
            ["name"] = definition.Name,
            ["description"] = definition.Description,
            ["parameters"] = ToNode(definition.Parameters),
            ["outputSchema"] = ToNode(definition.Output.Schema),
            ["timeoutMs"] = definition.TimeoutMs,
        };
    }

    private JsonElement ListSessions()
    {
        var array = new JsonArray();
        foreach (var session in SessionService().List())
            array.Add(SessionJson(session));
        return Ok(new JsonObject { ["sessions"] = array });
    }

    private JsonElement GetSession(JsonElement arguments)
    {
        var id = arguments.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("sessions.get requires an id");
        var session = SessionService().Get(SessionId.Create(id));
        return Ok(new JsonObject { ["session"] = session is null ? null : SessionJson(session) });
    }

    private JsonElement CreateSession(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var id = OptionalSessionId(arguments, "id") ?? SessionId.Create(Guid.NewGuid().ToString("N"));
        IReadOnlyList<SessionEvent>? seed = null;
        if (arguments.TryGetProperty("seed", out var seedProperty) && seedProperty.ValueKind == JsonValueKind.Array)
            seed = DshJson.Deserialize<List<SessionEvent>>(seedProperty) ?? [];
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Cwd = MetaString(arguments, "cwd"),
            ParentSession = MetaString(arguments, "parentSession") is { } parent ? SessionId.Create(parent) : null,
            IsSeeded = seed is not null,
            Origin = MetaString(arguments, "origin"),
            DelegationDepth = MetaInt(arguments, "delegationDepth"),
            AgentPreset = MetaString(arguments, "agentPreset"),
        };
        var session = SessionService().Create(id, seed, header, seed?.Count ?? 0);
        var lease = AddLease(package, new ActionDisposable(() => SessionService().Release(id)));
        return Ok(new JsonObject
        {
            ["session"] = SessionJson(session),
            ["handle"] = lease,
        });
    }

    private JsonElement ForkSession(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var source = RequireSession(arguments);
        var boundary = arguments.TryGetProperty("boundary", out var boundaryProperty)
            && boundaryProperty.ValueKind == JsonValueKind.Number
                ? boundaryProperty.GetInt64()
                : source.Seq;
        var childId = OptionalSessionId(arguments, "childId") ?? SessionId.Create(Guid.NewGuid().ToString("N"));
        var seed = source.SnapshotEvents(0, Math.Min(boundary, source.Seq));
        var header = source.Header with
        {
            Id = childId,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ParentSession = source.Id,
            IsSeeded = true,
        };
        var session = SessionService().Create(childId, seed, header, seed.Count);
        var lease = AddLease(package, new ActionDisposable(() => SessionService().Release(childId)));
        return Ok(new JsonObject
        {
            ["session"] = SessionJson(session),
            ["handle"] = lease,
        });
    }

    private async Task<JsonElement> FlushSession(JsonElement arguments, CancellationToken cancellationToken)
    {
        var session = RequireSession(arguments);
        await SessionService().Flush(session).WaitAsync(cancellationToken).ConfigureAwait(false);
        return Ok(new JsonObject { ["participated"] = true });
    }

    private JsonElement SessionDeriveMessages(JsonElement arguments)
    {
        var session = RequireSession(arguments);
        return Ok(new JsonObject
        {
            ["messages"] = DshJson.ToNode(session.DeriveMessages()),
        });
    }

    private JsonElement SessionEventAt(JsonElement arguments)
    {
        var session = RequireSession(arguments);
        var seq = arguments.GetProperty("seq").GetInt64();
        var sessionEvent = session.EventAt(seq);
        return Ok(new JsonObject { ["event"] = sessionEvent is null ? null : EventJson(sessionEvent) });
    }

    private JsonElement SessionSnapshotEvents(JsonElement arguments)
    {
        var session = RequireSession(arguments);
        var from = arguments.TryGetProperty("from", out var fromProperty) && fromProperty.ValueKind == JsonValueKind.Number
            ? fromProperty.GetInt64()
            : 0;
        long? to = arguments.TryGetProperty("to", out var toProperty) && toProperty.ValueKind == JsonValueKind.Number
            ? toProperty.GetInt64()
            : null;
        return EventsResult(session.SnapshotEvents(from, to));
    }

    private JsonElement SessionOwnEvents(JsonElement arguments)
        => EventsResult(RequireSession(arguments).OwnEvents());

    private static JsonElement EventsResult(IReadOnlyList<SessionEvent> events)
    {
        var array = new JsonArray();
        foreach (var sessionEvent in events)
            array.Add(EventJson(sessionEvent));
        return Ok(new JsonObject { ["events"] = array });
    }

    private static JsonNode? EventJson(SessionEvent sessionEvent)
        => JsonNode.Parse(DshJson.Serialize(sessionEvent));

    private Session RequireSession(JsonElement arguments)
    {
        var id = arguments.TryGetProperty("id", out var idProperty) ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("session operation requires a session id");
        return SessionService().Get(SessionId.Create(id))
            ?? throw new InvalidOperationException($"session \"{id}\" was not found");
    }

    private JsonElement AppendSessionEvent(string package, JsonElement arguments)
    {
        require(package, PluginPermission.Write);
        var session = RequireSession(arguments);
        var type = arguments.GetProperty("type").GetString()
            ?? throw new ArgumentException("sessions.append requires a type");
        var data = arguments.TryGetProperty("data", out var dataProperty) ? dataProperty.Clone() : default;
        var payload = CreatePayload(type, data);
        var surfaceOp = ReadSurfaceOp(arguments, payload);
        long[]? sources = null;
        if (arguments.TryGetProperty("sourceEventSeqs", out var sourceProperty)
            && sourceProperty.ValueKind == JsonValueKind.Array)
            sources = [.. sourceProperty.EnumerateArray().Select(item => item.GetInt64())];
        var appended = session.Append(payload, surfaceOp, sources);
        return Ok(new JsonObject { ["event"] = EventJson(appended) });
    }

    private static SessionEventPayload CreatePayload(string type, JsonElement data)
    {
        switch (type)
        {
            case "user/message":
                var message = DshJson.Deserialize<UserMessage>(data)
                    ?? throw new ArgumentException("user/message data is not a valid user message");
                return new UserMessagePayload(message);
            case "working-directory/change":
                return new WorkingDirectoryChangedPayload(data.GetProperty("cwd").GetString() ?? "");
            case "file/changed":
                return new FileChangedPayload(data.GetProperty("path").GetString() ?? "");
            case "turn/start":
                return new TurnStartPayload(data.GetProperty("turn").GetInt32());
            default:
                return new UnknownSessionEventPayload(type, data);
        }
    }

    private static SurfaceOp? ReadSurfaceOp(JsonElement arguments, SessionEventPayload payload)
    {
        if (arguments.TryGetProperty("surfaceOp", out var property))
        {
            if (property.ValueKind == JsonValueKind.String)
            {
                var name = property.GetString();
                if (name == "append")
                    return new SurfaceOp.Append();
            }
            if (property.ValueKind == JsonValueKind.Object)
            {
                var kind = property.TryGetProperty("kind", out var kindProperty) ? kindProperty.GetString()
                    : property.TryGetProperty("op", out var opProperty) ? opProperty.GetString() : null;
                if (kind == "append")
                    return new SurfaceOp.Append();
                if (kind == "replace")
                    return new SurfaceOp.Replace(property.GetProperty("start").GetInt64(),
                        property.GetProperty("end").GetInt64());
            }
        }
        return payload is UserMessagePayload ? new SurfaceOp.Append() : null;
    }

    private sealed record NamespaceRegistration(string Package, string Ns, JsonElement Schema, JsonNode? Base,
        string Applies);

    private sealed record Lease(string Package, IDisposable Disposable);

    private enum SettingWrite
    {
        Merge,
        Replace,
        Mutate,
    }

    private enum AgentMessageMode
    {
        Followup,
        Steer,
        Inject,
        Send,
    }

    private enum InboxAction
    {
        Prepend,
        Append,
        Remove,
        Clear,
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

    public void Dispose()
    {
        List<IDisposable> leases;
        lock (_gate)
        {
            _namespaces.Clear();
            leases = [.. _leases.Values.Select(item => item.Disposable)];
            _leases.Clear();
        }
        foreach (var lease in leases)
            lease.Dispose();
        if (_settingsWatcher is not null)
        {
            _settingsWatcher.EnableRaisingEvents = false;
            _settingsWatcher.Dispose();
            _settingsWatcher = null;
        }
    }
}
