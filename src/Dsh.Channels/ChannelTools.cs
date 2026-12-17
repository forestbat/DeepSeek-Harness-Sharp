using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Channels;

public static class ChannelTools
{
    public const string ChannelBindTool = "channel_bind";
    public const string ChannelSendTool = "channel_send";
    public const string TriggerAddTool = "trigger_add";
    public const string TriggerListTool = "trigger_list";

    private static readonly ToolDisclosure ChannelsDisclosure = new(
        "channels",
        "External messaging channel bindings (github, slack, discord, feishu, dingtalk, wecom) and automation triggers.",
        DefaultVisible: false);

    public static IDisposable Apply(Context ctx, ExternalChannelRouter router)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new DisposeBag();

        return new DisposeBag(
        [
            tools.Register(BindTool(router)),
            tools.Register(SendTool(router)),
            tools.Register(AddTriggerTool(router)),
            tools.Register(ListTriggersTool(router)),
        ]);
    }

    private static ToolDefinition BindTool(ExternalChannelRouter router) => new()
    {
        Name = ChannelBindTool,
        Description = "Bind, unbind, or list external channel bindings (github, slack, discord, feishu, dingtalk, wecom) routed to persistent agents; signing secrets and bot tokens are configured in settings.yaml under plugins.\"@deepseek-ai/dsh-channels\".secrets and kept only in memory.",
        Disclosure = ChannelsDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["action"],
            new JsonObject
            {
                ["action"] = AgentToolSchema.Prop("string", "Action to perform: bind, unbind, or list.", ["bind", "unbind", "list"]),
                ["binding_id"] = AgentToolSchema.Prop("string", "Unique channel binding identifier."),
                ["adapter_kind"] = AgentToolSchema.Prop("string", "Channel adapter kind: github, slack, discord, feishu, dingtalk, or wecom."),
                ["channel_key"] = AgentToolSchema.Prop("string", "External channel, chat, or repository key, or * for wildcard."),
                ["target_agent_id"] = AgentToolSchema.Prop("string", "Target persistent AgentId."),
                ["outbound_url"] = AgentToolSchema.Prop("string", "Optional outbound webhook or API URL."),
                ["secret_ref"] = AgentToolSchema.Prop("string", "Key name in plugins.\"@deepseek-ai/dsh-channels\".secrets in settings.yaml (kept in memory only)."),
                ["enabled"] = AgentToolSchema.Prop("boolean", "Whether the binding is active (default true)."),
            }),
        Output = AgentToolSchema.ObjectOutput(value =>
            value.TryGetProperty("bindings", out var bindings)
                ? $"Listed {bindings.GetArrayLength()} channel binding(s)."
                : value.TryGetProperty("unbound", out var unbound)
                    ? $"Unbind {value.GetProperty("bindingId").GetString()}: {unbound.GetBoolean()}."
                    : $"Bound channel {value.GetProperty("bindingId").GetString()} -> {value.GetProperty("targetAgentId").GetString()}."),
        Execute = (args, _) => Task.FromResult<object?>(ExecuteBindAction(router, args)),
    };

    private static JsonObject ExecuteBindAction(ExternalChannelRouter router, JsonElement args)
    {
        var action = AgentToolSchema.RequireString(args, "action").ToLowerInvariant();
        if (action == "list")
            return BuildBindingListResponse(router);

        var bindingId = AgentToolSchema.RequireString(args, "binding_id");
        if (action == "unbind")
        {
            return new JsonObject
            {
                ["bindingId"] = bindingId,
                ["unbound"] = router.Unbind(bindingId),
            };
        }
        if (action != "bind")
            throw new ArgumentException($"Unsupported channel_bind action '{action}'.");

        var bound = router.Bind(new ChannelBinding(
            bindingId,
            AgentToolSchema.RequireString(args, "adapter_kind"),
            AgentToolSchema.RequireString(args, "channel_key"),
            AgentId.Create(AgentToolSchema.RequireString(args, "target_agent_id")),
            AgentToolSchema.OptionalString(args, "secret_ref"),
            AgentToolSchema.OptionalString(args, "outbound_url"),
            AgentToolSchema.BoolOr(args, "enabled", true)));
        return new JsonObject
        {
            ["bindingId"] = bound.BindingId,
            ["adapterKind"] = bound.AdapterKind,
            ["channelKey"] = bound.ChannelKey,
            ["targetAgentId"] = bound.TargetAgentId.Value,
            ["enabled"] = bound.Enabled,
        };
    }

    private static JsonObject BuildBindingListResponse(ExternalChannelRouter router)
    {
        var rows = new JsonArray();
        foreach (var binding in router.ListBindings())
        {
            rows.Add(new JsonObject
            {
                ["bindingId"] = binding.BindingId,
                ["adapterKind"] = binding.AdapterKind,
                ["channelKey"] = binding.ChannelKey,
                ["targetAgentId"] = binding.TargetAgentId.Value,
                ["outboundUrl"] = binding.OutboundUrl,
                ["hasSecret"] = router.HasSecret(binding),
                ["hasOutboundSecret"] = router.HasOutboundSecret(binding),
                ["enabled"] = binding.Enabled,
            });
        }
        var secretRefs = new JsonArray();
        foreach (var secretRef in router.ListSecretRefs())
            secretRefs.Add(secretRef);
        return new JsonObject
        {
            ["bindings"] = rows,
            ["secretRefs"] = secretRefs,
        };
    }

    private static ToolDefinition SendTool(ExternalChannelRouter router) => new()
    {
        Name = ChannelSendTool,
        Description = "Send an outbound message through a bound external channel adapter.",
        Disclosure = ChannelsDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["binding_id", "body"],
            new JsonObject
            {
                ["binding_id"] = AgentToolSchema.Prop("string", "Target channel binding identifier."),
                ["body"] = AgentToolSchema.Prop("string", "Message text to send."),
                ["thread_id"] = AgentToolSchema.Prop("string", "Optional thread or root message identifier."),
                ["reply_to_message_id"] = AgentToolSchema.Prop("string", "Optional message identifier to reply to."),
            }),
        Output = AgentToolSchema.ObjectOutput(value => $"Sent outbound message on binding {value.GetProperty("bindingId").GetString()}."),
        Execute = async (args, exec) =>
        {
            var bindingId = AgentToolSchema.RequireString(args, "binding_id");
            var body = AgentToolSchema.RequireString(args, "body");
            await router.SendOutboundAsync(
                new ChannelOutboundMessage(
                    bindingId,
                    body,
                    AgentToolSchema.OptionalString(args, "thread_id"),
                    AgentToolSchema.OptionalString(args, "reply_to_message_id")),
                exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["bindingId"] = bindingId,
                ["sent"] = true,
            };
        },
    };

    private static ToolDefinition AddTriggerTool(ExternalChannelRouter router) => new()
    {
        Name = TriggerAddTool,
        Description = "Register an automation trigger rule matching external or agent runtime events to wake or message a target agent.",
        Disclosure = ChannelsDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["name", "source_kind", "event_pattern", "target_agent_id", "prompt_template"],
            new JsonObject
            {
                ["rule_id"] = AgentToolSchema.Prop("string", "Optional rule identifier."),
                ["name"] = AgentToolSchema.Prop("string", "Human-readable trigger name."),
                ["source_kind"] = AgentToolSchema.Prop("string", "Event source kind (github, slack, discord, feishu, dingtalk, wecom, agent, or *)."),
                ["event_pattern"] = AgentToolSchema.Prop("string", "Wildcard event pattern to match."),
                ["target_agent_id"] = AgentToolSchema.Prop("string", "Target persistent AgentId."),
                ["prompt_template"] = AgentToolSchema.Prop("string", "Prompt template supporting {source}, {event}, {summary}, and {payload}."),
                ["wake_agent"] = AgentToolSchema.Prop("boolean", "Wake suspended target agent when triggered (default true)."),
                ["enabled"] = AgentToolSchema.Prop("boolean", "Whether the trigger rule is active (default true)."),
            }),
        Output = AgentToolSchema.ObjectOutput(value => $"Added trigger {value.GetProperty("ruleId").GetString()} ({value.GetProperty("sourceKind").GetString()}:{value.GetProperty("eventPattern").GetString()})."),
        Execute = (args, _) =>
        {
            var ruleId = AgentToolSchema.OptionalString(args, "rule_id") ?? $"trg-{Guid.NewGuid():N}";
            var rule = router.AddTrigger(new AutomationTriggerRule(
                ruleId,
                AgentToolSchema.RequireString(args, "name"),
                AgentToolSchema.RequireString(args, "source_kind"),
                AgentToolSchema.RequireString(args, "event_pattern"),
                AgentId.Create(AgentToolSchema.RequireString(args, "target_agent_id")),
                AgentToolSchema.RequireString(args, "prompt_template"),
                AgentToolSchema.BoolOr(args, "enabled", true),
                AgentToolSchema.BoolOr(args, "wake_agent", true)));
            return Task.FromResult<object?>(new JsonObject
            {
                ["ruleId"] = rule.RuleId,
                ["name"] = rule.Name,
                ["sourceKind"] = rule.SourceKind,
                ["eventPattern"] = rule.EventPattern,
                ["targetAgentId"] = rule.TargetAgentId.Value,
            });
        },
    };

    private static ToolDefinition ListTriggersTool(ExternalChannelRouter router) => new()
    {
        Name = TriggerListTool,
        Description = "List configured automation trigger rules, optionally filtered by source kind.",
        Disclosure = ChannelsDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            [],
            new JsonObject
            {
                ["source_kind"] = AgentToolSchema.Prop("string", "Optional source kind filter."),
            }),
        Output = AgentToolSchema.ObjectOutput(value => $"Listed {value.GetProperty("triggers").GetArrayLength()} trigger rule(s)."),
        Execute = (args, _) =>
        {
            var sourceFilter = AgentToolSchema.OptionalString(args, "source_kind");
            var rows = new JsonArray();
            foreach (var rule in router.ListTriggers())
            {
                if (sourceFilter is not null && !string.Equals(rule.SourceKind, sourceFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                rows.Add(new JsonObject
                {
                    ["ruleId"] = rule.RuleId,
                    ["name"] = rule.Name,
                    ["sourceKind"] = rule.SourceKind,
                    ["eventPattern"] = rule.EventPattern,
                    ["targetAgentId"] = rule.TargetAgentId.Value,
                    ["enabled"] = rule.Enabled,
                    ["wakeAgent"] = rule.WakeAgent,
                });
            }
            return Task.FromResult<object?>(new JsonObject { ["triggers"] = rows });
        },
    };
}
