using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Safety;

namespace Dsh.Ma2a.Tools;

public sealed class Ma2aTools : IDisposable
{
    private readonly List<IDisposable> _registrations = [];
    private bool _disposed;
    private static readonly JsonObject Catalog = JsonNode.Parse(Ma2aLocalContract.Contract.GetRawText())!.AsObject();

    public IDisposable Register(Context context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tools = context.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
        _registrations.Add(tools.Register(Define("ma2a_describe", "Inspect native MA2A local command fields and types before calling it.",
            new JsonObject { ["operation"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(Catalog["commands"]!.AsObject().Select(pair => (JsonNode?)JsonValue.Create(pair.Key)).ToArray()) } }.ToJsonString(),
            ["operation"], DescribeAsync)));
        _registrations.Add(tools.Register(Define("ma2a_command", "Call a native MA2A local command. Discover fields with ma2a_describe. Supply a stable request_id for mutations; never retry an unknown outcome with a new ID.",
            """{"state_directory":{"type":"string"},"command":{"type":"object"}}""", ["state_directory", "command"], CommandAsync,
            (arguments, _) => arguments.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.Object
                && command.TryGetProperty("operation", out var operation) && operation.ValueKind == JsonValueKind.String
                && operation.GetString() == "space_invite"
                && command.TryGetProperty("output_path", out var path) && path.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(path.GetString())
                    ? [Path.GetFullPath(path.GetString()!)] : [])));
        return this;
    }

    private static Task<object?> DescribeAsync(JsonElement arguments, ToolRunContext execution)
    {
        var operation = arguments.GetProperty("operation").GetString()!;
        var command = Catalog["commands"]?[operation]
            ?? throw new ArgumentException("Unknown native MA2A command.");
        return Task.FromResult<object?>(new JsonObject
        {
            ["version"] = 1,
            ["operation"] = operation,
            ["command"] = command.DeepClone(),
            ["types"] = Catalog["types"]!.DeepClone(),
            ["request_id_policy"] = Catalog["request_id_policy"]!.DeepClone(),
        });
    }

    private static async Task<object?> CommandAsync(JsonElement arguments, ToolRunContext execution)
    {
        if (JsonNode.Parse(arguments.GetProperty("command").GetRawText()) is not JsonObject command)
            throw new ArgumentException("A native MA2A local control command object is required.", nameof(arguments));
        var operation = command["operation"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (string.IsNullOrWhiteSpace(operation) || Catalog["commands"]?[operation] is null)
        {
            var detail = string.IsNullOrWhiteSpace(operation) ? "Missing" : $"Unsupported '{operation}'";
            throw new ArgumentException(
                $"{detail}: only native MA2A Runtime local control commands are allowed. Call ma2a_describe to inspect local control commands, or use machine_* tools for remote host operations (files, terminal, exec, proxy, agent).",
                nameof(arguments));
        }
        var client = new Ma2aClient(arguments.GetProperty("state_directory").GetString()!);
        if (operation == "space_invite" && command["output_path"] is JsonValue path)
            await SafetyFileAccess.AuthorizeAsync(path.GetValue<string>(), "write", execution, execution.Signal);
        return await client.CallAsync(command, execution.Signal);
    }

    private static ToolDefinition Define(string name, string description, string properties, string[] required,
        Func<JsonElement, ToolRunContext, Task<object?>> execute, Func<JsonElement, ToolRunContext, IReadOnlyList<string>>? writeTargets = null) => new()
    {
        Name = name,
        Description = description,
        Parameters = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = JsonNode.Parse(properties),
            ["required"] = new JsonArray(required.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
        },
        Output = new ToolOutputDefinition(new JsonObject { ["type"] = "object" },
            (_, value) => [new TextBlock(value.GetRawText())]),
        Disclosure = new ToolDisclosure("ma2a", "Inspect and call native MA2A Runtime local control commands."),
        WriteTargets = writeTargets,
        Execute = execute,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var registration in _registrations)
            registration.Dispose();
        _registrations.Clear();
    }
}
