using System.Text.Json;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using static Dsh.Agent.ToolArgHelper;

namespace Dsh.Agent;

public sealed record AgentTargetsToolResult(
    IReadOnlyList<RemoteExecutionTarget> Targets,
    IReadOnlyList<AgentProfile> Agents);

public sealed record AgentWakeToolResult(
    AgentId AgentId,
    SessionId SessionId,
    string Status);

public sealed record AgentSuspendToolResult(
    AgentId AgentId,
    bool Suspended);

/** Registers model-facing agent coordination tools on ToolRuntime with AOT-safe schemas and progressive disclosure. */
public static class AgentCoordinationTools
{
    private static readonly ToolDisclosure CoordinationDisclosure = new(
        "agent_coordination",
        "长期持久 Agent 协作（创建、唤醒、挂起、跨会话消息与事件订阅）；与当前会话临时 child worker 工具(subagent/send_message/interrupt_agent/list_agents)不同，agent_* 面向跨会话/调度/重启的持久 AgentId。",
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
        Description = "List available persistent agent execution targets and known persistent agent profiles (use list_agents for ephemeral in-session subagents).",
        Disclosure = CoordinationDisclosure,
        Parameters = EmptyObjectSchema(),
        Output = JsonOutput(ParseSchema("""
            {
              "type": "object",
              "required": ["targets", "agents"],
              "properties": {
                "targets": { "type": "array" },
                "agents": { "type": "array" }
              }
            }
            """)),
        IsConcurrencySafe = _ => true,
        Execute = async (_, exec) =>
        {
            var router = ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName, false);
            var targets = router is null ? [] : await router.ListTargetsAsync(exec.Signal).ConfigureAwait(false);
            var manager = ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
            var profiles = manager?.List() ?? [];
            return JsonSerializer.SerializeToElement(
                new AgentTargetsToolResult(targets, profiles),
                DshAgentJsonContext.Default.AgentTargetsToolResult);
        },
    };

    private static ToolDefinition SpawnTool(Context ctx) => new()
    {
        Name = "agent_spawn",
        Description = "Spawn or dispatch a persistent agent across sessions and schedules (use subagent for ephemeral in-session child workers).",
        Disclosure = CoordinationDisclosure,
        Parameters = ParseSchema("""
            {
              "type": "object",
              "additionalProperties": false,
              "properties": {
                "name": { "type": "string", "description": "Display name for the spawned agent." },
                "prompt": { "type": "string", "description": "Optional initial task prompt to dispatch." },
                "target_id": { "type": "string", "description": "Target identifier from agent_targets." },
                "backend": { "type": "string", "description": "Backend kind: local." },
                "cwd": { "type": "string", "description": "Optional working directory." },
                "agent_id": { "type": "string", "description": "Optional existing AgentId to dispatch to." },
                "agent_preset": { "type": "string", "description": "Optional agent preset name." },
                "wait_for_completion": { "type": "boolean", "description": "Wait for the initial prompt turn to finish." }
              }
            }
            """),
        Output = JsonOutput(ParseSchema("""
            {
              "type": "object",
              "required": ["agentId", "backendKind", "targetId", "state", "completed"],
              "properties": {
                "agentId": { "type": "string" },
                "sessionId": { "type": "string" },
                "backendKind": { "type": "string" },
                "targetId": { "type": "string" },
                "state": { "type": "string" },
                "summary": { "type": "string" },
                "completed": { "type": "boolean" },
                "output": { "type": "string" },
                "error": { "type": "string" },
                "updatedAt": { "type": "integer" },
                "outcome": { "type": "string" }
              }
            }
            """)),
        Execute = async (args, exec) =>
        {
            var router = ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName)
                ?? throw new InvalidOperationException("agent_spawn requires the agentExecutionRouter service");
            var backendText = OptionalString(args, "backend");
            AgentBackendKind? preferredBackend = backendText is not null && Enum.TryParse<AgentBackendKind>(backendText, ignoreCase: true, out var parsedBackend)
                ? parsedBackend
                : null;
            var rawAgentId = OptionalString(args, "agent_id");
            var request = new AgentDispatchRequest(
                TargetId: OptionalString(args, "target_id"),
                PreferredBackend: preferredBackend,
                Prompt: OptionalString(args, "prompt"),
                Cwd: OptionalString(args, "cwd"),
                Name: OptionalString(args, "name"),
                AgentId: rawAgentId is { Length: > 0 } ? AgentId.Create(rawAgentId) : null,
                WaitForCompletion: BoolArg(args, "wait_for_completion") ?? false,
                Sender: SenderFrom(exec.Agent),
                AgentPreset: OptionalString(args, "agent_preset"));
            var handle = await router.DispatchAsync(request, exec.Signal).ConfigureAwait(false);
            var snapshot = await handle.GetStatusAsync(exec.Signal).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(snapshot, DshAgentJsonContext.Default.AgentExecutionSnapshot);
        },
    };

    private static ToolDefinition WakeTool(Context ctx) => new()
    {
        Name = "agent_wake",
        Description = "Wake a suspended or offline persistent agent by AgentId and flush its offline mailbox.",
        Disclosure = CoordinationDisclosure,
        Parameters = ParseSchema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["agent_id"],
              "properties": {
                "agent_id": { "type": "string", "description": "Target AgentId to wake." }
              }
            }
            """),
        Output = JsonOutput(ParseSchema("""
            {
              "type": "object",
              "required": ["agentId", "sessionId", "status"],
              "properties": {
                "agentId": { "type": "string" },
                "sessionId": { "type": "string" },
                "status": { "type": "string" }
              }
            }
            """)),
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
        Parameters = ParseSchema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["agent_id"],
              "properties": {
                "agent_id": { "type": "string", "description": "Target AgentId to suspend." }
              }
            }
            """),
        Output = JsonOutput(ParseSchema("""
            {
              "type": "object",
              "required": ["agentId", "suspended"],
              "properties": {
                "agentId": { "type": "string" },
                "suspended": { "type": "boolean" }
              }
            }
            """)),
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
        Parameters = ParseSchema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["target_agent_id", "body"],
              "properties": {
                "target_agent_id": { "type": "string", "description": "Target AgentId." },
                "body": { "type": "string", "description": "Message body." },
                "intent": { "type": "string", "description": "Message intent: notify, task, steer, or control." },
                "target_session_id": { "type": "string", "description": "Optional specific SessionId under the target agent." },
                "correlation_id": { "type": "string", "description": "Optional correlation id." },
                "idempotency_key": { "type": "string", "description": "Optional idempotency key for deduplication." },
                "wake_if_suspended": { "type": "boolean", "description": "Wake suspended target agent if true (default true)." }
              }
            }
            """),
        Output = JsonOutput(ParseSchema("""
            {
              "type": "object",
              "required": ["envelopeId", "status", "targetAgentId"],
              "properties": {
                "envelopeId": { "type": "string" },
                "status": { "type": "string" },
                "targetAgentId": { "type": "string" },
                "deliveredSessionId": { "type": "string" },
                "reason": { "type": "string" },
                "deliveredMessageId": { "type": "string" }
              }
            }
            """)),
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
        Parameters = ParseSchema("""
            {
              "type": "object",
              "additionalProperties": false,
              "required": ["publisher_agent_id"],
              "properties": {
                "publisher_agent_id": { "type": "string", "description": "Publisher AgentId to observe." },
                "subscriber_agent_id": { "type": "string", "description": "Subscriber AgentId (defaults to caller agent)." },
                "kinds": {
                  "type": "array",
                  "items": { "type": "string" },
                  "description": "Optional list of AgentRuntimeEventKind values."
                },
                "wake_subscriber": { "type": "boolean", "description": "Wake subscriber if suspended when event occurs (default true)." }
              }
            }
            """),
        Output = JsonOutput(ParseSchema("""
            {
              "type": "object",
              "required": ["subscriptionId", "publisherAgentId", "wakeSubscriber"],
              "properties": {
                "subscriptionId": { "type": "string" },
                "publisherAgentId": { "type": "string" },
                "subscriberAgentId": { "type": "string" },
                "kinds": { "type": "array", "items": { "type": "string" } },
                "wakeSubscriber": { "type": "boolean" }
              }
            }
            """)),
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
