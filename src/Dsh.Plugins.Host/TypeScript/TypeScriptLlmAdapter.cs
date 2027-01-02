using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Plugins;

/** Registers a host LLM adapter whose calls are forwarded to the TypeScript guest runtime. */
internal static class TypeScriptLlmRegistration
{
    public static IDisposable Register(Context context, JsonElement root,
        Func<string, JsonObject, Task<JsonElement>> send)
    {
        if (!root.TryGetProperty("providers", out var providersProperty)
            || providersProperty.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("llm.registerAdapter requires providers");
        var providers = providersProperty.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? "")
            .Where(item => item.Length > 0)
            .ToList();
        if (providers.Count == 0)
            throw new ArgumentException("llm.registerAdapter requires at least one provider");
        var adapterId = root.TryGetProperty("adapterId", out var idProperty) ? idProperty.GetString() : null;
        if (string.IsNullOrWhiteSpace(adapterId))
            throw new ArgumentException("llm.registerAdapter requires an adapterId");
        var providerId = providers[0];
        var providerName = providerId;
        if (root.TryGetProperty("providerInfo", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            providerId = StringProperty(info, "id") ?? providerId;
            providerName = StringProperty(info, "name") ?? providerName;
        }
        var service = context.Get<LlmRuntime>(LlmRuntime.ServiceName, false)
            ?? throw new InvalidOperationException("the llm service is not registered");
        var adapter = new TypeScriptLlmAdapter(send, adapterId, providerId,
            new LlmProviderInfo(providerId, providerName));
        return service.RegisterAdapter(providers, adapter);
    }

    public static JsonElement ParseResponse(string response, string operation)
    {
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            throw new InvalidOperationException(root.TryGetProperty("error", out var error)
                ? error.GetString() ?? $"TypeScript {operation} failed"
                : $"TypeScript {operation} failed");
        return root.TryGetProperty("result", out var result)
            && result.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? result.Clone()
                : default;
    }

    internal static string? StringProperty(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
}

internal sealed class TypeScriptLlmAdapter(
    Func<string, JsonObject, Task<JsonElement>> send,
    string adapterId,
    string provider,
    LlmProviderInfo providerInfo) : LlmAdapter
{
    private const string ListModelsOperation = "llm.adapter.listModels";
    private const string ResolveModelOperation = "llm.adapter.resolveModel";
    private const string StreamOperation = "llm.adapter.stream";

    public override LlmProviderInfo ProviderInfo => providerInfo;

    public override ResolvedRetryPolicy ProviderRetryPolicy
        => ResolvedRetryPolicy.Resolve(null, "plugin llm adapter");

    public override IReadOnlyList<LlmModelInfo> ListModels()
    {
        var result = send(ListModelsOperation, new JsonObject
        {
            ["adapterId"] = adapterId,
            ["provider"] = provider,
        }).GetAwaiter().GetResult();
        var models = new List<LlmModelInfo>();
        if (result.ValueKind != JsonValueKind.Array)
            return models;
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            var id = TypeScriptLlmRegistration.StringProperty(item, "id") ?? "";
            models.Add(new LlmModelInfo(
                TypeScriptLlmRegistration.StringProperty(item, "provider") ?? provider,
                id,
                TypeScriptLlmRegistration.StringProperty(item, "name") ?? id,
                TypeScriptLlmRegistration.StringProperty(item, "description"),
                StringArray(item, "inputModalities")));
        }
        return models;
    }

    public override LlmResolvedModelInfo? ResolveModel(string model)
    {
        var result = send(ResolveModelOperation, new JsonObject
        {
            ["adapterId"] = adapterId,
            ["provider"] = provider,
            ["model"] = model,
        }).GetAwaiter().GetResult();
        if (result.ValueKind != JsonValueKind.Object)
            return null;
        var id = TypeScriptLlmRegistration.StringProperty(result, "id") ?? model;
        var name = TypeScriptLlmRegistration.StringProperty(result, "name") ?? id;
        return new LlmResolvedModelInfo(
            TypeScriptLlmRegistration.StringProperty(result, "provider") ?? provider,
            id,
            name,
            TypeScriptLlmRegistration.StringProperty(result, "description"),
            StringArray(result, "inputModalities"),
            IntProperty(result, "contextWindow"),
            IntProperty(result, "defaultMaxTokens"),
            Reasoning(result),
            TypeScriptLlmRegistration.StringProperty(result, "systemPromptUpdate"),
            TypeScriptLlmRegistration.StringProperty(result, "toolUpdate"));
    }

    public override async IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var payload = SerializeOptions(options);
        payload["adapterId"] = adapterId;
        var result = await send(StreamOperation, payload).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in result.EnumerateArray())
        {
            var chunk = DshJson.Deserialize<StreamChunk>(item);
            if (chunk is not null)
                yield return chunk;
        }
    }

    private static JsonObject SerializeOptions(GenerateOptions options)
    {
        var payload = new JsonObject
        {
            ["provider"] = options.Provider,
            ["model"] = options.Model,
            ["messages"] = DshJson.ToNode(options.Messages),
        };
        if (options.ReasoningEffort is { } effort)
            payload["reasoningEffort"] = effort.Value;
        if (options.System is { } system)
            payload["system"] = system;
        if (options.Tools is { } tools)
            payload["tools"] = DshJson.ToNode(tools);
        if (options.Temperature is { } temperature)
            payload["temperature"] = temperature;
        if (options.MaxTokens is { } maxTokens)
            payload["maxTokens"] = maxTokens;
        if (options.Stop is { } stop)
            payload["stop"] = new JsonArray(stop.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        if (options.SessionId is { } sessionId)
            payload["sessionId"] = sessionId.Value;
        if (options.Purpose is { } purpose)
            payload["purpose"] = purpose.ToString();
        return payload;
    }

    private static IReadOnlyList<string>? StringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Array)
            return null;
        return [.. property.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? "")];
    }

    private static int? IntProperty(JsonElement element, string name)
        => element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out var value)
                ? value
                : null;

    private static LlmModelReasoningInfo? Reasoning(JsonElement element)
    {
        if (!element.TryGetProperty("reasoning", out var reasoning) || reasoning.ValueKind != JsonValueKind.Object)
            return null;
        var efforts = new List<LlmReasoningEffortInfo>();
        if (reasoning.TryGetProperty("efforts", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var id = TypeScriptLlmRegistration.StringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                efforts.Add(new LlmReasoningEffortInfo(
                    ReasoningEffortId.Create(id),
                    TypeScriptLlmRegistration.StringProperty(item, "name") ?? id,
                    TypeScriptLlmRegistration.StringProperty(item, "description")));
            }
        }
        if (efforts.Count == 0)
            return null;
        var defaultEffort = TypeScriptLlmRegistration.StringProperty(reasoning, "defaultEffort");
        return new LlmModelReasoningInfo(efforts,
            defaultEffort is null ? null : ReasoningEffortId.Create(defaultEffort));
    }
}
