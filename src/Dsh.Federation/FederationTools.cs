using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Llm;
using Dsh.Runtime;
using static Dsh.Agent.ToolArgHelper;

namespace Dsh.Federation;

public static class FederationTools
{
    public const string ResolveIdentityToolName = "federation_resolve_identity";
    public const string PublishRecordToolName = "federation_publish_record";
    public const string DiscoverToolName = "federation_discover";
    public const string SubscribeLabelerToolName = "federation_subscribe_labeler";
    public const string SendTaskToolName = "federation_send_task";

    public static IDisposable Register(
        Context ctx,
        DidWebResolver didResolver,
        AtProtoDirectoryClient directory,
        ActivityPubS2sAdapter activityPub)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new CallbackDisposable();

        var registrations = new IDisposable[]
        {
            tools.Register(ResolveIdentityTool(didResolver)),
            tools.Register(PublishRecordTool(directory)),
            tools.Register(DiscoverTool(directory)),
            tools.Register(SubscribeLabelerTool(directory)),
            tools.Register(SendTaskTool(activityPub)),
        };
        return new CallbackDisposable(() =>
        {
            foreach (var reg in registrations)
                reg.Dispose();
        });
    }

    private static ToolDefinition ResolveIdentityTool(DidWebResolver resolver) => new()
    {
        Name = ResolveIdentityToolName,
        Description = "Resolve a did:web, did:plc, ATProto handle, or WebFinger account into verified identity metadata.",
        Parameters = ObjectSchema(
            ["identifier"],
            new JsonObject
            {
                ["identifier"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Resolved identity {value.GetProperty("did").GetString()}."),
        IsConcurrencySafe = _ => true,
        Execute = async (args, exec) =>
        {
            var identifier = RequireString(args, "identifier");
            if (identifier.StartsWith("acct:", StringComparison.OrdinalIgnoreCase) || identifier.Contains('@'))
            {
                var actorUri = await resolver.ResolveWebFingerActorAsync(identifier, cancellationToken: exec.Signal).ConfigureAwait(false);
                return new JsonObject
                {
                    ["did"] = actorUri ?? identifier,
                    ["activityPubActorUri"] = actorUri,
                };
            }

            var did = identifier.StartsWith("did:", StringComparison.OrdinalIgnoreCase)
                ? identifier
                : await resolver.ResolveHandleToDidAsync(identifier, exec.Signal).ConfigureAwait(false);
            var resolved = await resolver.ResolveDidAsync(did, exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["did"] = resolved.Did,
                ["handle"] = resolved.Handle,
                ["pdsEndpoint"] = resolved.PdsEndpoint,
                ["activityPubActorUri"] = resolved.ActivityPubActorUri,
            };
        },
    };

    private static ToolDefinition PublishRecordTool(AtProtoDirectoryClient directory) => new()
    {
        Name = PublishRecordToolName,
        Description = "Publish a signed app.dsh.agent.card record to an ATProto PDS repository.",
        Parameters = ObjectSchema(
            ["pds_url", "repo_did", "card_id", "name", "endpoint"],
            new JsonObject
            {
                ["pds_url"] = new JsonObject { ["type"] = "string" },
                ["repo_did"] = new JsonObject { ["type"] = "string" },
                ["card_id"] = new JsonObject { ["type"] = "string" },
                ["name"] = new JsonObject { ["type"] = "string" },
                ["description"] = new JsonObject { ["type"] = "string" },
                ["endpoint"] = new JsonObject { ["type"] = "string" },
                ["agent_id"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Published record {value.GetProperty("uri").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("publish federated ATProto records");
            var pds = RequireString(args, "pds_url");
            var repo = RequireString(args, "repo_did");
            var cardId = RequireString(args, "card_id");
            var name = RequireString(args, "name");
            var description = OptionalString(args, "description") ?? string.Empty;
            var endpoint = RequireString(args, "endpoint");
            var agentId = OptionalString(args, "agent_id");
            var record = new AgentCardRecord(
                AgentLexicons.AgentCardCollection,
                cardId,
                name,
                description,
                endpoint,
                [],
                agentId,
                CreatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var result = await directory.PublishAgentCardAsync(pds, repo, record, cardId, exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["uri"] = result.Uri,
                ["cid"] = result.Cid,
            };
        },
    };

    private static ToolDefinition DiscoverTool(AtProtoDirectoryClient directory) => new()
    {
        Name = DiscoverToolName,
        Description = "Discover federated agent cards across configured PDS, directory, and DID endpoints.",
        Parameters = EmptyObjectSchema(),
        Output = ObjectOutput(value => $"Discovered {value.GetProperty("count").GetInt32()} federated agent cards."),
        IsConcurrencySafe = _ => false,
        Execute = async (_, exec) =>
        {
            DemandLocalTrust("discover federated agent cards");
            var cards = await directory.DiscoverDirectoryAsync(cancellationToken: exec.Signal).ConfigureAwait(false);
            var list = new JsonArray();
            foreach (var card in cards)
            {
                list.Add((JsonNode)new JsonObject
                {
                    ["cardId"] = card.CardId,
                    ["name"] = card.Name,
                    ["endpoint"] = card.Endpoint,
                    ["ownerPrincipalId"] = card.OwnerPrincipalId,
                });
            }
            return new JsonObject
            {
                ["count"] = cards.Count,
                ["cards"] = list,
            };
        },
    };

    private static ToolDefinition SubscribeLabelerTool(AtProtoDirectoryClient directory) => new()
    {
        Name = SubscribeLabelerToolName,
        Description = "Fetch verification or revocation labels from an ATProto labeler endpoint and update local trust.",
        Parameters = ObjectSchema(
            ["labeler_url"],
            new JsonObject
            {
                ["labeler_url"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Applied {value.GetProperty("labelCount").GetInt32()} labeler verdicts."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("apply federated labeler verdicts");
            var url = RequireString(args, "labeler_url");
            var labels = await directory.QueryAndApplyLabelsAsync(url, cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["labelerUrl"] = url,
                ["labelCount"] = labels.Count,
            };
        },
    };

    private static ToolDefinition SendTaskTool(ActivityPubS2sAdapter activityPub) => new()
    {
        Name = SendTaskToolName,
        Description = "Dispatch a signed ActivityPub server-to-server structured Task activity to a peer inbox.",
        Parameters = ObjectSchema(
            ["inbox_url", "task_id", "task_name", "content"],
            new JsonObject
            {
                ["inbox_url"] = new JsonObject { ["type"] = "string" },
                ["task_id"] = new JsonObject { ["type"] = "string" },
                ["task_name"] = new JsonObject { ["type"] = "string" },
                ["content"] = new JsonObject { ["type"] = "string" },
                ["target_agent_id"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"ActivityPub dispatch returned status {value.GetProperty("statusCode").GetInt32()}."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("dispatch federated ActivityPub tasks");
            var inboxUrl = RequireString(args, "inbox_url");
            var taskId = RequireString(args, "task_id");
            var taskName = RequireString(args, "task_name");
            var content = RequireString(args, "content");
            var targetAgentId = OptionalString(args, "target_agent_id");
            if (!Uri.TryCreate(inboxUrl, UriKind.Absolute, out var inboxUri))
                throw new ArgumentException($"Invalid ActivityPub inbox URL: '{inboxUrl}'.", nameof(args));
            using var response = await activityPub.SendTaskAsync(
                inboxUri,
                taskId,
                taskName,
                content,
                targetAgentId,
                cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["statusCode"] = (int)response.StatusCode,
                ["accepted"] = response.IsSuccessStatusCode,
            };
        },
    };

    private static void DemandLocalTrust(string action)
    {
        if (AgentTurnAttribution.Current?.TrustLevel == MessageTrustLevel.ExternalAgent)
            throw new UnauthorizedAccessException($"ExternalAgent turns cannot {action}.");
    }

    private sealed class CallbackDisposable(Action? dispose = null) : IDisposable
    {
        public void Dispose() => dispose?.Invoke();
    }
}
