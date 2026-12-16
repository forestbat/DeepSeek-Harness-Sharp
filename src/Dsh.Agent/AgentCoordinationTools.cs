using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Agent;

public sealed record AgentTargetsToolResult(
    IReadOnlyList<AgentProfile> Agents);

public sealed record AgentWakeToolResult(
    AgentId AgentId,
    SessionId SessionId,
    string Status);

public sealed record AgentSuspendToolResult(
    AgentId AgentId,
    bool Suspended);

/** Registers model-facing agent coordination tools on ToolRuntime with AOT-safe static schemas and progressive disclosure. */
public static class AgentCoordinationTools
{
    private static readonly ToolDisclosure CoordinationDisclosure = new(
        "agent_coordination",
        "纯本地长期持久 Agent 协作（创建、唤醒、挂起、跨会话消息与事件订阅）；`agent_*` 仅管理本机持久 `AgentId`（跨会话/调度/重启），跨机执行请用 `machine_*`，当前会话内一次性子代理请用 `subagent`/`send_message`/`interrupt_agent`/`list_agents`。",
        DefaultVisible: false);

    public static IDisposable Register(Context ctx)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new DisposeBag();

        var bag = new DisposeBag(
        [
            tools.Register(TargetsTool(ctx)),
            tools.Register(SpawnTool(ctx)),
            tools.Register(WakeTool(ctx)),
            tools.Register(SuspendTool(ctx)),
            tools.Register(MessageTool(ctx)),
        ]);
        bag.Add(tools.Register(SubscribeTool(ctx, bag)));
        return bag;
    }

    private static ToolDefinition TargetsTool(Context ctx) => new()
    {
        Name = "agent_targets",
        Description = "List known local persistent agent profiles (local-only across sessions and schedules; use list_agents for ephemeral in-session subagents, or machine_* for remote hosts).",
        Disclosure = CoordinationDisclosure,
        Parameters = ObjectSchema(new JsonObject()),
        Output = JsonOutput(ObjectSchema(
            new JsonObject
            {
                ["agents"] = new JsonObject { ["type"] = "array" },
            },
            disallowExtra: false,
            "agents")),
        IsConcurrencySafe = _ => true,
        Execute = (_, _) =>
        {
            var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
            var profiles = manager?.List() ?? [];
            return Task.FromResult<object?>(JsonSerializer.SerializeToElement(
                new AgentTargetsToolResult(profiles),
                DshAgentJsonContext.Default.AgentTargetsToolResult));
        },
    };

    private static ToolDefinition SpawnTool(Context ctx) => new()
    {
        Name = "agent_spawn",
        Description = "Spawn or run a local persistent agent across sessions and schedules (use subagent for ephemeral in-session child workers, or machine_* for remote hosts).",
        Disclosure = CoordinationDisclosure,
        Parameters = ObjectSchema(new JsonObject
        {
            ["name"] = Prop("string", "Display name for the spawned agent."),
            ["prompt"] = Prop("string", "Optional initial task prompt to send."),
            ["cwd"] = Prop("string", "Optional working directory."),
            ["agent_id"] = Prop("string", "Optional existing AgentId to resume or run."),
            ["agent_preset"] = Prop("string", "Optional agent preset name."),
            ["wait_for_completion"] = Prop("boolean", "Wait for the initial prompt turn to finish."),
        }),
        Output = JsonOutput(ObjectSchema(
            new JsonObject
            {
                ["agentId"] = Prop("string"),
                ["sessionId"] = Prop("string"),
                ["backendKind"] = Prop("string"),
                ["targetId"] = Prop("string"),
                ["state"] = Prop("string"),
                ["summary"] = Prop("string"),
                ["completed"] = Prop("boolean"),
                ["output"] = Prop("string"),
                ["error"] = Prop("string"),
                ["updatedAt"] = Prop("integer"),
                ["outcome"] = Prop("string"),
            },
            disallowExtra: false,
            "agentId", "state", "completed")),
        Execute = async (args, exec) =>
        {
            if (HasNonEmptyArg(args, "target_id") || HasNonEmptyArg(args, "backend"))
                throw new ArgumentException("agent_spawn only supports local persistent agents; use machine_* for remote hosts or subagent for remote targets.");
            _ = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName)
                ?? throw new InvalidOperationException("agent_spawn requires the persistentAgents service");
            var rawAgentId = OptionalString(args, "agent_id");
            var request = new AgentDispatchRequest(
                TargetId: LocalAgentExecutionBackend.LocalTargetId,
                PreferredBackend: AgentBackendKind.Local,
                Prompt: OptionalString(args, "prompt"),
                Cwd: OptionalString(args, "cwd"),
                Name: OptionalString(args, "name"),
                AgentId: rawAgentId is { Length: > 0 } ? AgentId.Create(rawAgentId) : null,
                WaitForCompletion: BoolArg(args, "wait_for_completion") ?? false,
                Sender: SenderFrom(exec.Agent),
                AgentPreset: OptionalString(args, "agent_preset"));
            var router = ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName, false);
            var handle = router is not null
                ? await router.DispatchAsync(request, exec.Signal).ConfigureAwait(false)
                : await new LocalAgentExecutionBackend(ctx).DispatchAsync(request, exec.Signal).ConfigureAwait(false);
            await using (handle.ConfigureAwait(false))
            {
                var snapshot = await handle.GetStatusAsync(exec.Signal).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(snapshot, DshAgentJsonContext.Default.AgentExecutionSnapshot);
            }
        },
    };

    private static ToolDefinition WakeTool(Context ctx) => new()
    {
        Name = "agent_wake",
        Description = "Wake a suspended or offline persistent agent by AgentId and flush its offline mailbox.",
        Disclosure = CoordinationDisclosure,
        Parameters = ObjectSchema(
            new JsonObject
            {
                ["agent_id"] = Prop("string", "Target AgentId to wake."),
            },
            disallowExtra: true,
            "agent_id"),
        Output = JsonOutput(ObjectSchema(
            new JsonObject
            {
                ["agentId"] = Prop("string"),
                ["sessionId"] = Prop("string"),
                ["status"] = Prop("string"),
            },
            disallowExtra: false,
            "agentId", "sessionId", "status")),
        Execute = async (args, exec) =>
        {
            var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName)
                ?? throw new InvalidOperationException("agent_wake requires the persistentAgents service");
            var agentId = RequireString(args, "agent_id");
            var agent = await manager.WakeAsync(AgentId.Create(agentId), exec.Signal).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(
                new AgentWakeToolResult(agent.AgentId, agent.Id, agent.Status.ToString()),
                DshAgentJsonContext.Default.AgentWakeToolResult);
        },
    };

    private static ToolDefinition SuspendTool(Context ctx) => new()
    {
        Name = "agent_suspend",
        Description = "Suspend a live persistent agent by AgentId, releasing its runtime handle while keeping its profile and session on disk.",
        Disclosure = CoordinationDisclosure,
        Parameters = ObjectSchema(
            new JsonObject
            {
                ["agent_id"] = Prop("string", "Target AgentId to suspend."),
            },
            disallowExtra: true,
            "agent_id"),
        Output = JsonOutput(ObjectSchema(
            new JsonObject
            {
                ["agentId"] = Prop("string"),
                ["suspended"] = Prop("boolean"),
            },
            disallowExtra: false,
            "agentId", "suspended")),
        Execute = async (args, exec) =>
        {
            var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName)
                ?? throw new InvalidOperationException("agent_suspend requires the persistentAgents service");
            var targetId = AgentId.Create(RequireString(args, "agent_id"));
            if (exec.Agent?.AgentId == targetId)
                throw new InvalidOperationException($"agent \"{targetId}\" cannot suspend itself from within its own running turn");
            await manager.SuspendAsync(targetId, exec.Signal).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(
                new AgentSuspendToolResult(targetId, true),
                DshAgentJsonContext.Default.AgentSuspendToolResult);
        },
    };

    private static ToolDefinition MessageTool(Context ctx) => new()
    {
        Name = "agent_message",
        Description = "Send an envelope to a persistent target AgentId across sessions or offline storage (use send_message for ephemeral in-session subagents).",
        Disclosure = CoordinationDisclosure,
        Parameters = ObjectSchema(
            new JsonObject
            {
                ["target_agent_id"] = Prop("string", "Target AgentId."),
                ["body"] = Prop("string", "Message body."),
                ["intent"] = Prop("string", "Message intent: notify, task, steer, or control."),
                ["target_session_id"] = Prop("string", "Optional specific SessionId under the target agent."),
                ["correlation_id"] = Prop("string", "Optional correlation id."),
                ["idempotency_key"] = Prop("string", "Optional idempotency key for deduplication."),
                ["wake_if_suspended"] = Prop("boolean", "Wake suspended target agent if true (default true)."),
            },
            disallowExtra: true,
            "target_agent_id", "body"),
        Output = JsonOutput(ObjectSchema(
            new JsonObject
            {
                ["envelopeId"] = Prop("string"),
                ["status"] = Prop("string"),
                ["targetAgentId"] = Prop("string"),
                ["deliveredSessionId"] = Prop("string"),
                ["reason"] = Prop("string"),
                ["deliveredMessageId"] = Prop("string"),
            },
            disallowExtra: false,
            "envelopeId", "status", "targetAgentId")),
        Execute = async (args, exec) =>
        {
            var bus = ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName)
                ?? throw new InvalidOperationException("agent_message requires the agentBus service");
            var targetId = AgentId.Create(RequireString(args, "target_agent_id"));
            var body = RequireString(args, "body");
            var intentText = OptionalString(args, "intent");
            var intent = intentText is not null && Enum.TryParse<AgentMessageIntent>(intentText, ignoreCase: true, out var parsedIntent)
                ? parsedIntent
                : AgentMessageIntent.Task;
            var targetSessionText = OptionalString(args, "target_session_id");
            var trust = AgentEnvelopeFactory.ResolveAgentTrust(AgentTurnAttribution.Current);
            var envelope = AgentEnvelopeFactory.Create(
                targetId,
                SenderFrom(exec.Agent),
                trust,
                intent,
                body,
                targetSessionId: targetSessionText is { Length: > 0 } ? SessionId.Create(targetSessionText) : null,
                correlationId: OptionalString(args, "correlation_id"),
                idempotencyKey: OptionalString(args, "idempotency_key"),
                wakeIfSuspended: BoolArg(args, "wake_if_suspended") ?? true);
            var delivery = await bus.SendAsync(envelope, exec.Signal).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(delivery, DshAgentJsonContext.Default.AgentDeliveryResult);
        },
    };

    private static readonly AgentRuntimeEventKind[] DefaultWakeSubscriptionKinds =
    [
        AgentRuntimeEventKind.TurnCompleted,
        AgentRuntimeEventKind.TurnFailed,
        AgentRuntimeEventKind.ApprovalRequested,
    ];

    private static ToolDefinition SubscribeTool(Context ctx, DisposeBag subscriptions) => new()
    {
        Name = "agent_subscribe",
        Description = "Subscribe a persistent agent to runtime lifecycle events emitted by another AgentId.",
        Disclosure = CoordinationDisclosure,
        Parameters = ObjectSchema(
            new JsonObject
            {
                ["publisher_agent_id"] = Prop("string", "Publisher AgentId to observe."),
                ["subscriber_agent_id"] = Prop("string", "Subscriber AgentId (defaults to caller agent)."),
                ["kinds"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "Optional list of AgentRuntimeEventKind values.",
                },
                ["wake_subscriber"] = Prop("boolean", "Wake subscriber if suspended when event occurs (default true)."),
            },
            disallowExtra: true,
            "publisher_agent_id"),
        Output = JsonOutput(ObjectSchema(
            new JsonObject
            {
                ["subscriptionId"] = Prop("string"),
                ["publisherAgentId"] = Prop("string"),
                ["subscriberAgentId"] = Prop("string"),
                ["kinds"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["wakeSubscriber"] = Prop("boolean"),
            },
            disallowExtra: false,
            "subscriptionId", "publisherAgentId", "wakeSubscriber")),
        Execute = (args, exec) =>
        {
            var bus = ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName)
                ?? throw new InvalidOperationException("agent_subscribe requires the agentBus service");
            var publisherId = AgentId.Create(RequireString(args, "publisher_agent_id"));
            var subscriberText = OptionalString(args, "subscriber_agent_id");
            AgentId? subscriberId = subscriberText is { Length: > 0 }
                ? AgentId.Create(subscriberText)
                : exec.Agent?.AgentId;
            var wakeSubscriber = BoolArg(args, "wake_subscriber") ?? true;
            var kinds = ParseKinds(args);
            if (kinds is null && wakeSubscriber)
                kinds = DefaultWakeSubscriptionKinds;
            var subscription = new AgentEventSubscription(
                $"sub-{Guid.NewGuid():N}",
                publisherId,
                subscriberId,
                kinds,
                wakeSubscriber);
            var handle = bus.Subscribe(subscription);
            subscriptions.Add(handle);
            return Task.FromResult<object?>(
                JsonSerializer.SerializeToElement(subscription, DshAgentJsonContext.Default.AgentEventSubscription));
        },
    };

    private static JsonObject Prop(string type, string? description = null)
    {
        var obj = new JsonObject { ["type"] = type };
        if (description is not null)
            obj["description"] = description;
        return obj;
    }

    private static JsonObject ObjectSchema(JsonObject properties, bool disallowExtra = true, params string[] required)
    {
        var schema = new JsonObject { ["type"] = "object" };
        if (disallowExtra)
            schema["additionalProperties"] = false;
        if (required.Length > 0)
        {
            var requiredArray = new JsonArray();
            foreach (var item in required)
                requiredArray.Add(item);
            schema["required"] = requiredArray;
        }
        schema["properties"] = properties;
        return schema;
    }

    private static ToolOutputDefinition JsonOutput(JsonObject schema)
        => new(schema, static (_, value) => [new TextBlock(value.GetRawText())]);

    private static string RequireString(JsonElement args, string name)
        => OptionalString(args, name)
            ?? throw new ArgumentException($"\"{name}\" must be a non-empty string");

    private static string? OptionalString(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String
            && prop.GetString() is { Length: > 0 } value
            ? value
            : null;

    private static bool HasNonEmptyArg(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && (prop.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(prop.GetString()));

    private static bool? BoolArg(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(name, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private static IReadOnlyList<AgentRuntimeEventKind>? ParseKinds(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("kinds", out var element) || element.ValueKind != JsonValueKind.Array)
            return null;
        var parsed = new List<AgentRuntimeEventKind>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && Enum.TryParse<AgentRuntimeEventKind>(item.GetString(), ignoreCase: true, out var kind))
            {
                parsed.Add(kind);
            }
        }
        return parsed.Count > 0 ? parsed : null;
    }

    private static MessagePrincipal SenderFrom(IAgent? agent)
        => AgentEnvelopeFactory.PrincipalForAgent(agent, "coordination-tools", "AgentCoordinationTools");

}
