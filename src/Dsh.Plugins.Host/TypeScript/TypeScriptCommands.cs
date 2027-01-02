using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Runtime;

namespace Dsh.Plugins;

/** Registers a TypeScript command definition on the host commands service and adapts its callback. */
internal static class TypeScriptCommands
{
    public static IDisposable Register(Context context, JsonElement root, Func<string, string, Task<string>> execute)
    {
        var name = root.TryGetProperty("name", out var nameProperty) ? nameProperty.GetString() : null;
        var description = root.TryGetProperty("description", out var descriptionProperty)
            ? descriptionProperty.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("commands.register requires a name");
        if (string.IsNullOrWhiteSpace(description))
            throw new ArgumentException("commands.register requires a description");
        var service = context.Get("commands", strict: false)
            ?? throw new InvalidOperationException("the commands service is not registered");
        var assembly = service.GetType().Assembly;
        var definitionType = assembly.GetType("Dsh.Interaction.CommandDefinition")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandDefinition type was not found.");
        var invocationType = assembly.GetType("Dsh.Interaction.CommandInvocation")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandInvocation type was not found.");
        var definition = Activator.CreateInstance(definitionType)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandDefinition could not be constructed.");
        definitionType.GetProperty("Name")!.SetValue(definition, name);
        definitionType.GetProperty("Description")!.SetValue(definition, description);
        var recordInput = !root.TryGetProperty("recordInput", out var recordProperty)
            || recordProperty.ValueKind != JsonValueKind.False;
        definitionType.GetProperty("RecordInput")!.SetValue(definition, recordInput);
        if (root.TryGetProperty("acceptsPrompt", out var acceptsProperty)
            && acceptsProperty.ValueKind == JsonValueKind.True)
            definitionType.GetProperty("AcceptsPrompt")!.SetValue(definition, true);
        if (root.TryGetProperty("input", out var inputProperty)
            && inputProperty.ValueKind == JsonValueKind.Object
            && inputProperty.TryGetProperty("hint", out var hintProperty)
            && hintProperty.GetString() is { Length: > 0 } hint)
        {
            var inputType = assembly.GetType("Dsh.Interaction.CommandInputDescriptor")
                ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandInputDescriptor type was not found.");
            var images = inputProperty.TryGetProperty("images", out var imagesProperty)
                && imagesProperty.ValueKind == JsonValueKind.True;
            var input = Activator.CreateInstance(inputType, [hint, images]);
            definitionType.GetProperty("Input")!.SetValue(definition, input);
        }
        var handlerSlot = definitionType.GetProperty("Handler")!.PropertyType;
        var handlerReturn = handlerSlot.GetMethod("Invoke")?.ReturnType
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandDefinition.Handler has no Invoke method.");
        var handlerResult = handlerReturn.GetGenericArguments()[0];
        var invocationParameter = Expression.Parameter(invocationType, "invocation");
        var executeMethod = typeof(TypeScriptCommands).GetMethod(nameof(ExecuteHandler),
            BindingFlags.Static | BindingFlags.NonPublic)!;
        var adaptMethod = typeof(TypeScriptCommands).GetMethod(nameof(AdaptTask),
            BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(handlerResult);
        var executeCall = Expression.Call(executeMethod,
            Expression.Constant(context), Expression.Constant(name),
            Expression.Convert(invocationParameter, typeof(object)), Expression.Constant(execute));
        var adapted = Expression.Call(adaptMethod, Expression.Convert(executeCall, typeof(Task<object>)));
        var handler = Expression.Lambda(handlerSlot, Expression.Convert(adapted, handlerReturn),
            invocationParameter).Compile();
        definitionType.GetProperty("Handler")!.SetValue(definition, handler);
        var register = service.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "Register"
                && method.GetParameters().Length == 2
                && method.GetParameters()[0].ParameterType == definitionType)
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE",
                "the commands service does not expose Register(CommandDefinition, ScopeKey?)");
        return (IDisposable)register.Invoke(service, [definition, null])!;
    }

    private static async Task<object> ExecuteHandler(Context context, string name, object invocation,
        Func<string, string, Task<string>> execute)
    {
        var invocationJson = SerializeInvocation(invocation);
        var response = await execute(name, invocationJson).ConfigureAwait(false);
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                ? error.GetString() ?? "TypeScript command failed"
                : "TypeScript command failed");
        var result = root.TryGetProperty("result", out var resultProperty)
            ? resultProperty.Clone()
            : default;
        return BuildResult(context, result);
    }

    private static async Task<T> AdaptTask<T>(Task<object> source)
        where T : class
        => (T)(await source.ConfigureAwait(false));

    private static object BuildResult(Context context, JsonElement result)
    {
        var commandsService = context.Get("commands", strict: false)
            ?? throw new InvalidOperationException("the commands service is not registered");
        var resultType = commandsService.GetType().Assembly.GetType("Dsh.Interaction.CommandResult")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandResult type was not found.");
        string? kind = null;
        string? text = null;
        string? followup = null;
        if (result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("kind", out var kindProperty) && kindProperty.ValueKind == JsonValueKind.String)
                kind = kindProperty.GetString();
            if (result.TryGetProperty("text", out var textProperty) && textProperty.ValueKind == JsonValueKind.String)
                text = textProperty.GetString();
            if (result.TryGetProperty("followupPrompt", out var followupProperty)
                && followupProperty.ValueKind == JsonValueKind.String)
                followup = followupProperty.GetString();
        }
        if (string.Equals(kind, "error", StringComparison.OrdinalIgnoreCase))
        {
            var errorType = resultType.GetNestedType("Error")
                ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandResult.Error type was not found.");
            return Activator.CreateInstance(errorType, [text ?? "", followup])!;
        }
        var successType = resultType.GetNestedType("Success")
            ?? throw new RuntimeException("PLUGIN_TS_SERVICE_INCOMPATIBLE", "CommandResult.Success type was not found.");
        return Activator.CreateInstance(successType, [text, null, followup])!;
    }

    private static string SerializeInvocation(object invocation)
    {
        var type = invocation.GetType();
        object? Read(string name) => type.GetProperty(name)?.GetValue(invocation);
        var payload = new JsonObject
        {
            ["commandId"] = Read("CommandId") as string ?? "",
            ["rawInput"] = Read("RawInput") as string ?? "",
        };
        if (Read("Agent") is { } agent)
        {
            var agentType = agent.GetType();
            object? ReadAgent(string name) => agentType.GetProperty(name)?.GetValue(agent);
            var id = ReadAgent("Id");
            if (id is not null)
                id = id.GetType().GetProperty("Value")?.GetValue(id) ?? id;
            var agentId = ReadAgent("AgentId");
            if (agentId is not null)
                agentId = agentId.GetType().GetProperty("Value")?.GetValue(agentId) ?? agentId;
            payload["agent"] = new JsonObject
            {
                ["id"] = id?.ToString(),
                ["agentId"] = agentId?.ToString(),
                ["status"] = ReadAgent("Status")?.ToString(),
            };
        }
        return payload.ToJsonString();
    }
}
