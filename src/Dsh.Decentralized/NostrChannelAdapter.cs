using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Runtime;

namespace Dsh.Decentralized;

public sealed record DecentralizedInboundOutcome(
    bool Accepted,
    string SenderPubKeyHex,
    string MessageType,
    string Body,
    string? DecryptedFabricInvitation = null,
    AgentDeliveryResult? DeliveryResult = null,
    string? RejectionReason = null);

/** Decentralized encrypted DM and Fabric handshake adapter implementing IExternalChannelAdapter where one-time fabric-inv1. tickets are transmitted exclusively inside NIP-59 Gift Wrap envelopes optionally sealed with HybridPqCrypto and inbound messages always enter with ExternalAgent trust. */
public sealed class NostrChannelAdapter(
    Context ctx,
    NostrKeyPair localKeys,
    HybridEncryptionKeyPair localHybridEncryption,
    NostrRelayClient relays,
    ProgressiveTrustEngine trustEngine,
    DecentralizedOptions options,
    TimeProvider? clock = null) : IExternalChannelAdapter
{
    public const string FabricInvitePrefix = "fabric-inv1.";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string AdapterKind => "decentralized";

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(message);

        var recipient = string.IsNullOrWhiteSpace(message.ChannelKey) ? binding.ChannelKey : message.ChannelKey;
        var recipientHex = NostrCrypto.ResolveHexPubKey(recipient);
        if (message.Body.Contains(FabricInvitePrefix, StringComparison.Ordinal))
        {
            var peerEnc = TryGetPeerEncryptionKey(recipientHex);
            await SendFabricInviteAsync(recipientHex, message.Body, peerEnc, binding.TargetAgentId.Value, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SendDirectMessageAsync(recipientHex, message.Body, binding.TargetAgentId.Value, message.ThreadId, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelayPublishResult>> SendDirectMessageAsync(
        string recipientPubKeyOrNpub,
        string body,
        string? targetAgentId = null,
        string? threadId = null,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        if (body.Contains(FabricInvitePrefix, StringComparison.Ordinal))
        {
            if (!body.StartsWith(FabricInvitePrefix, StringComparison.Ordinal))
                throw new ArgumentException($"Embedded '{FabricInvitePrefix}' tickets must be sent directly via SendFabricInviteAsync without surrounding text.", nameof(body));
            return await SendFabricInviteAsync(recipientPubKeyOrNpub, body, null, targetAgentId, cancellationToken).ConfigureAwait(false);
        }

        var recipientHex = NostrCrypto.ResolveHexPubKey(recipientPubKeyOrNpub);
        var payload = new NostrDirectMessagePayload("dm", body, targetAgentId, threadId, CorrelationId: correlationId);
        var payloadJson = JsonSerializer.Serialize(payload, DecentralizedJsonContext.Default.NostrDirectMessagePayload);
        var giftWrap = NostrGiftWrap.Wrap(localKeys, recipientHex, NostrKinds.PrivateDirectMessage, payloadJson, clock: _clock);
        return await relays.PublishAsync(giftWrap, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelayPublishResult>> SendFabricInviteAsync(
        string recipientPubKeyOrNpub,
        string fabricInvitationTicket,
        HybridEncryptionPublicKey? recipientHybridEncryptionKey = null,
        string? targetAgentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fabricInvitationTicket);
        if (!fabricInvitationTicket.StartsWith(FabricInvitePrefix, StringComparison.Ordinal))
            throw new ArgumentException($"Invitation must begin with '{FabricInvitePrefix}'.", nameof(fabricInvitationTicket));

        var recipientHex = NostrCrypto.ResolveHexPubKey(recipientPubKeyOrNpub);
        var effectiveHybridKey = recipientHybridEncryptionKey ?? TryGetPeerEncryptionKey(recipientHex);
        string? sealedTicketJson = null;
        var bodyText = fabricInvitationTicket;
        if (effectiveHybridKey is not null)
        {
            sealedTicketJson = HybridPqCrypto.EncryptToCompactJson(
                effectiveHybridKey,
                Encoding.UTF8.GetBytes(fabricInvitationTicket),
                Encoding.UTF8.GetBytes(recipientHex));
            bodyText = "Encrypted Fabric Space invitation";
        }

        var payload = new NostrDirectMessagePayload(
            "fabric-invite",
            bodyText,
            targetAgentId,
            FabricInviteEnvelopeJson: sealedTicketJson);
        var payloadJson = JsonSerializer.Serialize(payload, DecentralizedJsonContext.Default.NostrDirectMessagePayload);
        var giftWrap = NostrGiftWrap.Wrap(localKeys, recipientHex, NostrKinds.PrivateDirectMessage, payloadJson, clock: _clock);
        return await relays.PublishAsync(giftWrap, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DecentralizedInboundOutcome>> PollInboundAsync(CancellationToken cancellationToken = default)
    {
        var events = await relays.QueryAsync(
            new NostrFilter(Kinds: [NostrKinds.GiftWrap], ReferencedPubKeys: [localKeys.PublicKeyHex], Limit: 100),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var outcomes = new List<DecentralizedInboundOutcome>();
        foreach (var giftWrap in events)
        {
            var outcome = await HandleGiftWrapAsync(giftWrap, cancellationToken).ConfigureAwait(false);
            outcomes.Add(outcome);
        }
        return outcomes;
    }

    public async Task<DecentralizedInboundOutcome> HandleGiftWrapAsync(NostrEvent giftWrap, CancellationToken cancellationToken = default)
    {
        UnwrappedNostrMessage unwrapped;
        try
        {
            unwrapped = NostrGiftWrap.Unwrap(localKeys, giftWrap);
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            return new(false, string.Empty, "invalid", string.Empty, RejectionReason: error.Message);
        }

        var check = trustEngine.CheckInbound(unwrapped.SenderPubKeyHex, unwrapped.Rumor.Id, unwrapped.Rumor.CreatedAt * 1000);
        if (!check.Accepted)
            return new(false, unwrapped.SenderPubKeyHex, "rejected", string.Empty, RejectionReason: check.RejectionReason);

        NostrDirectMessagePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(unwrapped.Rumor.Content, DecentralizedJsonContext.Default.NostrDirectMessagePayload);
        }
        catch (JsonException)
        {
            payload = new NostrDirectMessagePayload("dm", unwrapped.Rumor.Content);
        }
        if (payload is null)
            return new(false, unwrapped.SenderPubKeyHex, "invalid", string.Empty, RejectionReason: "Empty decentralized DM payload.");

        string? decryptedTicket = null;
        if (string.Equals(payload.MessageType, "fabric-invite", StringComparison.OrdinalIgnoreCase))
        {
            decryptedTicket = DecryptFabricInvite(payload);
            if (decryptedTicket is null || !decryptedTicket.StartsWith(FabricInvitePrefix, StringComparison.Ordinal))
                return new(false, unwrapped.SenderPubKeyHex, payload.MessageType, payload.Body, RejectionReason: "Invalid or undecryptable Fabric invitation.");
        }

        var senderNpub = NostrCrypto.EncodeNpub(Convert.FromHexString(unwrapped.SenderPubKeyHex));
        var deliveredBody = decryptedTicket is not null
            ? $"[Decentralized Fabric Invite from {senderNpub}] {decryptedTicket}"
            : payload.Body;

        var delivery = await DispatchInboundWithExternalTrustAsync(
            unwrapped.SenderPubKeyHex,
            senderNpub,
            unwrapped.Rumor.Id,
            unwrapped.Rumor.CreatedAt * 1000,
            payload,
            deliveredBody,
            cancellationToken).ConfigureAwait(false);

        return new(true, unwrapped.SenderPubKeyHex, payload.MessageType, deliveredBody, decryptedTicket, delivery);
    }

    private string? DecryptFabricInvite(NostrDirectMessagePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.FabricInviteEnvelopeJson))
        {
            try
            {
                var plainBytes = HybridPqCrypto.DecryptFromCompactJson(
                    localHybridEncryption,
                    payload.FabricInviteEnvelopeJson,
                    Encoding.UTF8.GetBytes(localKeys.PublicKeyHex));
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }
        return payload.Body.StartsWith(FabricInvitePrefix, StringComparison.Ordinal) ? payload.Body : null;
    }

    private async Task<AgentDeliveryResult?> DispatchInboundWithExternalTrustAsync(
        string senderPubKeyHex,
        string senderNpub,
        string rumorId,
        long timestampMs,
        NostrDirectMessagePayload payload,
        string body,
        CancellationToken cancellationToken)
    {
        var router = ctx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, false);
        if (router is not null)
        {
            var binding = router.ListBindings().FirstOrDefault(candidate =>
                candidate.Enabled
                && string.Equals(candidate.AdapterKind, AdapterKind, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(candidate.ChannelKey, senderPubKeyHex, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate.ChannelKey, senderNpub, StringComparison.OrdinalIgnoreCase)
                    || candidate.ChannelKey == "*"));
            if (binding is not null)
            {
                var inbound = new ChannelInboundMessage(
                    binding.BindingId,
                    AdapterKind,
                    senderPubKeyHex,
                    rumorId,
                    senderNpub,
                    senderNpub,
                    body,
                    timestampMs,
                    payload.ThreadId,
                    payload.MessageType,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["trustLevel"] = nameof(MessageTrustLevel.ExternalAgent),
                        ["senderPubKey"] = senderPubKeyHex,
                    });
                return await router.DispatchInboundAsync(inbound, cancellationToken).ConfigureAwait(false);
            }
        }

        var targetAgent = ResolveTargetAgent(senderNpub, payload.TargetAgentId);
        if (targetAgent is null)
            return null;
        var bus = ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return null;

        // External decentralized senders must never receive higher trust than ExternalAgent and cannot issue Control messages.
        var envelope = AgentEnvelopeFactory.Create(
            targetAgent.Value,
            new MessagePrincipal(PrincipalKind.ExternalChannel, senderNpub, senderNpub, ChannelId: $"decentralized:{senderPubKeyHex}"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task,
            body,
            correlationId: payload.CorrelationId,
            idempotencyKey: $"decentralized:{rumorId}",
            createdAt: timestampMs,
            wakeIfSuspended: true,
            envelopePrefix: "decentralized",
            downgradeControl: true);
        return await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    private AgentId? ResolveTargetAgent(string senderNpub, string? requestedAgentId)
    {
        if (!string.IsNullOrWhiteSpace(requestedAgentId))
            return AgentId.Create(requestedAgentId);
        if (trustEngine.ResolveAgentId(ProtocolKind.Nostr, senderNpub) is { } bound)
            return bound;
        if (!string.IsNullOrWhiteSpace(options.DefaultAgentId))
            return AgentId.Create(options.DefaultAgentId);
        return null;
    }

    private HybridEncryptionPublicKey? TryGetPeerEncryptionKey(string pubKeyHex)
        => trustEngine.GetPeer(pubKeyHex)?.EncryptionPublicKey?.ToKey();
}
