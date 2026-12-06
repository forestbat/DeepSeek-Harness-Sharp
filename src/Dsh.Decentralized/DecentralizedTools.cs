using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Llm;
using Dsh.Runtime;
using static Dsh.Agent.ToolArgHelper;

namespace Dsh.Decentralized;

public static class DecentralizedTools
{
    public const string StatusToolName = "decentralized_status";
    public const string PublishProfileToolName = "decentralized_publish_profile";
    public const string DiscoverToolName = "decentralized_discover";
    public const string SendToolName = "decentralized_send";
    public const string PollToolName = "decentralized_poll";
    public const string EndorseToolName = "decentralized_endorse";
    public const string RevokeToolName = "decentralized_revoke";
    public const string ProbePeerToolName = "decentralized_probe_peer";

    public static IDisposable Register(
        Context ctx,
        NostrKeyPair localKeys,
        NostrRelayClient relays,
        NostrDiscoveryProvider discovery,
        NostrChannelAdapter channel,
        ProgressiveTrustEngine trustEngine)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new CallbackDisposable();

        var registrations = new IDisposable[]
        {
            tools.Register(StatusTool(localKeys, relays, trustEngine)),
            tools.Register(PublishProfileTool(discovery)),
            tools.Register(DiscoverTool(discovery)),
            tools.Register(SendTool(channel)),
            tools.Register(PollTool(channel)),
            tools.Register(EndorseTool(discovery)),
            tools.Register(RevokeTool(discovery)),
            tools.Register(ProbePeerTool(trustEngine)),
        };
        return new CallbackDisposable(() =>
        {
            foreach (var reg in registrations)
                reg.Dispose();
        });
    }

    private static ToolDefinition StatusTool(
        NostrKeyPair localKeys,
        NostrRelayClient relays,
        ProgressiveTrustEngine trustEngine) => new()
    {
        Name = StatusToolName,
        Description = "Inspect the local decentralized identity, validated relay endpoints, and trust graph counts.",
        Parameters = EmptyObjectSchema(),
        Output = ObjectOutput(value => $"Decentralized identity {value.GetProperty("npub").GetString()}."),
        IsConcurrencySafe = _ => true,
        Execute = (_, _) =>
        {
            var configuredRelays = relays.ValidateConfiguredRelays();
            var relayArray = new JsonArray();
            foreach (var url in configuredRelays)
                relayArray.Add((JsonNode?)JsonValue.Create(url));
            return Task.FromResult<object?>(new JsonObject
            {
                ["publicKeyHex"] = localKeys.PublicKeyHex,
                ["npub"] = localKeys.Npub,
                ["relays"] = relayArray,
                ["peerCount"] = trustEngine.ListPeers().Count,
                ["endorsementCount"] = trustEngine.ListEndorsements().Count,
                ["revocationCount"] = trustEngine.ListRevocations().Count,
            });
        },
    };

    private static ToolDefinition PublishProfileTool(NostrDiscoveryProvider discovery) => new()
    {
        Name = PublishProfileToolName,
        Description = "Publish a signed agent capability card to configured decentralized relays.",
        Parameters = ObjectSchema(
            ["card_id", "name", "endpoint"],
            new JsonObject
            {
                ["card_id"] = new JsonObject { ["type"] = "string" },
                ["name"] = new JsonObject { ["type"] = "string" },
                ["description"] = new JsonObject { ["type"] = "string" },
                ["endpoint"] = new JsonObject { ["type"] = "string" },
                ["capabilities"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                ["agent_id"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Published profile card {value.GetProperty("cardId").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("publish decentralized profile cards");
            var cardId = RequireString(args, "card_id");
            var name = RequireString(args, "name");
            var description = OptionalString(args, "description") ?? string.Empty;
            var endpoint = RequireString(args, "endpoint");
            var agentId = OptionalString(args, "agent_id") is { } raw ? AgentId.Create(raw) : (AgentId?)null;
            var capabilities = ReadStringList(args, "capabilities");
            var results = await discovery.PublishCardAsync(cardId, name, description, endpoint, capabilities, agentId, cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["cardId"] = cardId,
                ["acceptedRelays"] = results.Count(r => r.Accepted),
                ["totalRelays"] = results.Count,
            };
        },
    };

    private static ToolDefinition DiscoverTool(NostrDiscoveryProvider discovery) => new()
    {
        Name = DiscoverToolName,
        Description = "Query configured relays for verified agent capability cards and Web-of-Trust endorsements.",
        Parameters = EmptyObjectSchema(),
        Output = ObjectOutput(value => $"Discovered {value.GetProperty("count").GetInt32()} decentralized agent cards."),
        IsConcurrencySafe = _ => false,
        Execute = async (_, exec) =>
        {
            DemandLocalTrust("query decentralized relays for discovery");
            var cards = await discovery.DiscoverAsync(exec.Signal).ConfigureAwait(false);
            var list = new JsonArray();
            foreach (var card in cards)
            {
                list.Add((JsonNode)new JsonObject
                {
                    ["cardId"] = card.CardId,
                    ["name"] = card.Name,
                    ["endpoint"] = card.Endpoint,
                    ["publicKey"] = card.PublicKey,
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

    private static ToolDefinition SendTool(NostrChannelAdapter channel) => new()
    {
        Name = SendToolName,
        Description = "Send a NIP-59 gift-wrapped direct message or fabric-inv1. handshake ticket to a peer pubkey or npub.",
        Parameters = ObjectSchema(
            ["recipient_pubkey", "body"],
            new JsonObject
            {
                ["recipient_pubkey"] = new JsonObject { ["type"] = "string" },
                ["body"] = new JsonObject { ["type"] = "string" },
                ["target_agent_id"] = new JsonObject { ["type"] = "string" },
                ["thread_id"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Sent gift-wrapped payload ({value.GetProperty("acceptedRelays").GetInt32()} relays)."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("send outbound decentralized messages");
            var recipient = RequireString(args, "recipient_pubkey");
            var body = RequireString(args, "body");
            var targetAgentId = OptionalString(args, "target_agent_id");
            var threadId = OptionalString(args, "thread_id");
            var results = await channel.SendDirectMessageAsync(recipient, body, targetAgentId, threadId, cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["acceptedRelays"] = results.Count(r => r.Accepted),
                ["totalRelays"] = results.Count,
            };
        },
    };

    private static ToolDefinition PollTool(NostrChannelAdapter channel) => new()
    {
        Name = PollToolName,
        Description = "Poll configured relays for inbound gift-wrapped messages and dispatch them with ExternalAgent attribution.",
        Parameters = EmptyObjectSchema(),
        Output = ObjectOutput(value => $"Polled {value.GetProperty("total").GetInt32()} messages ({value.GetProperty("accepted").GetInt32()} accepted)."),
        IsConcurrencySafe = _ => false,
        Execute = async (_, exec) =>
        {
            DemandLocalTrust("poll inbound decentralized messages");
            var outcomes = await channel.PollInboundAsync(exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["total"] = outcomes.Count,
                ["accepted"] = outcomes.Count(o => o.Accepted),
                ["rejected"] = outcomes.Count(o => !o.Accepted),
            };
        },
    };

    private static ToolDefinition EndorseTool(NostrDiscoveryProvider discovery) => new()
    {
        Name = EndorseToolName,
        Description = "Publish a signed Web-of-Trust endorsement for a peer pubkey or npub.",
        Parameters = ObjectSchema(
            ["subject_pubkey", "scope"],
            new JsonObject
            {
                ["subject_pubkey"] = new JsonObject { ["type"] = "string" },
                ["scope"] = new JsonObject { ["type"] = "string" },
                ["trust_level"] = new JsonObject { ["type"] = "integer" },
                ["note"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Endorsed peer {value.GetProperty("subject").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("publish decentralized trust endorsements");
            var subject = RequireString(args, "subject_pubkey");
            var scope = RequireString(args, "scope");
            var level = IntOr(args, "trust_level") ?? 1;
            var note = OptionalString(args, "note");
            var results = await discovery.PublishEndorsementAsync(subject, scope, level, note: note, cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["subject"] = NostrCrypto.ResolveHexPubKey(subject),
                ["acceptedRelays"] = results.Count(r => r.Accepted),
            };
        },
    };

    private static ToolDefinition RevokeTool(NostrDiscoveryProvider discovery) => new()
    {
        Name = RevokeToolName,
        Description = "Publish a signed Web-of-Trust revocation for a compromised or untrusted peer pubkey.",
        Parameters = ObjectSchema(
            ["target_pubkey", "reason"],
            new JsonObject
            {
                ["target_pubkey"] = new JsonObject { ["type"] = "string" },
                ["reason"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Revoked peer {value.GetProperty("target").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("publish decentralized trust revocations");
            var target = RequireString(args, "target_pubkey");
            var reason = RequireString(args, "reason");
            var results = await discovery.PublishRevocationAsync(target, reason, exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["target"] = NostrCrypto.ResolveHexPubKey(target),
                ["acceptedRelays"] = results.Count(r => r.Accepted),
            };
        },
    };

    private static ToolDefinition ProbePeerTool(ProgressiveTrustEngine trustEngine) => new()
    {
        Name = ProbePeerToolName,
        Description = "Record a progressive trust probe outcome and evaluate WoT admission for a peer pubkey.",
        Parameters = ObjectSchema(
            ["pubkey", "success"],
            new JsonObject
            {
                ["pubkey"] = new JsonObject { ["type"] = "string" },
                ["success"] = new JsonObject { ["type"] = "boolean" },
                ["auto_promote"] = new JsonObject { ["type"] = "boolean" },
                ["note"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Peer stage is {value.GetProperty("stage").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = (args, _) =>
        {
            DemandLocalTrust("record decentralized peer probe results");
            var pubKey = NostrCrypto.ResolveHexPubKey(RequireString(args, "pubkey"));
            var success = BoolOr(args, "success", false);
            var autoPromote = BoolOr(args, "auto_promote", false);
            var note = OptionalString(args, "note");
            var peer = trustEngine.RecordProbeResult(pubKey, success, autoPromote, note: note);
            var admission = trustEngine.EvaluateAdmission(pubKey);
            return Task.FromResult<object?>(new JsonObject
            {
                ["pubkey"] = pubKey,
                ["stage"] = peer.Stage.ToString(),
                ["admitted"] = admission.Admitted,
                ["reason"] = admission.Reason,
            });
        },
    };

    private static void DemandLocalTrust(string action)
    {
        if (AgentTurnAttribution.Current?.TrustLevel == MessageTrustLevel.ExternalAgent)
            throw new UnauthorizedAccessException($"ExternalAgent turns cannot {action}.");
    }

    private static IReadOnlyList<string> ReadStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty(name, out var prop)
            || prop.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var items = new List<string>();
        foreach (var element in prop.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { Length: > 0 } value)
                items.Add(value);
        }
        return items;
    }

    private sealed class CallbackDisposable(Action? dispose = null) : IDisposable
    {
        public void Dispose() => dispose?.Invoke();
    }
}
