using Dsh.Llm;

namespace Dsh.Core;

/** Centralizes envelope construction and canonical principal/trust derivation across coordination entry points. */
public static class AgentEnvelopeFactory
{
    public static MessageTrustLevel ResolveAgentTrust(MessageAttribution? currentTurn)
        => currentTurn?.TrustLevel == MessageTrustLevel.ExternalAgent
            ? MessageTrustLevel.ExternalAgent
            : MessageTrustLevel.TrustedPeerAgent;

    public static MessageTrustLevel ResolveRoomTrust(
        RoomRole role,
        bool isDelegatedMember,
        PrincipalKind senderKind,
        bool isRoomOwnerPrincipal = true,
        MessageTrustLevel? callerTrust = null)
    {
        MessageTrustLevel derived;
        if (senderKind == PrincipalKind.ExternalChannel)
            derived = MessageTrustLevel.ExternalAgent;
        else if (isDelegatedMember)
            derived = MessageTrustLevel.DelegatedHuman;
        else if (role == RoomRole.Owner && isRoomOwnerPrincipal && senderKind == PrincipalKind.Human)
            derived = MessageTrustLevel.OwnerHuman;
        else if (role == RoomRole.AgentParticipant || senderKind == PrincipalKind.Agent)
            derived = MessageTrustLevel.TrustedPeerAgent;
        else
            derived = MessageTrustLevel.DelegatedHuman;

        return callerTrust is { } explicitTrust && explicitTrust.RestrictivenessRank() > derived.RestrictivenessRank()
            ? explicitTrust
            : derived;
    }

    public static MessageTrustLevel ResolveChannelTrust(
        bool signatureVerified,
        string? configuredTrustName,
        string? trustedOwnerPrincipalId,
        string senderId)
    {
        if (!signatureVerified)
            return MessageTrustLevel.ExternalAgent;
        if (string.Equals(configuredTrustName, nameof(MessageTrustLevel.OwnerHuman), StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(trustedOwnerPrincipalId)
            && string.Equals(trustedOwnerPrincipalId, senderId, StringComparison.Ordinal))
        {
            return MessageTrustLevel.OwnerHuman;
        }
        if (string.Equals(configuredTrustName, nameof(MessageTrustLevel.DelegatedHuman), StringComparison.OrdinalIgnoreCase))
            return MessageTrustLevel.DelegatedHuman;
        return MessageTrustLevel.ExternalAgent;
    }

    public static MessageTrustLevel ResolveTriggerTrust(bool isExternalSource)
        => isExternalSource ? MessageTrustLevel.ExternalAgent : MessageTrustLevel.DelegatedHuman;

    public static MessagePrincipal PrincipalForAgent(
        IAgent? agent,
        string fallbackId = "coordination-tools",
        string fallbackDisplayName = "AgentCoordinationTools",
        bool useSubagentLabel = false)
    {
        if (agent is null)
            return new(PrincipalKind.System, fallbackId, fallbackDisplayName);
        var displayName = useSubagentLabel ? agent.Session.Header.SubagentLabel ?? agent.Id.Value : null;
        return new(PrincipalKind.Agent, agent.AgentId.Value, displayName);
    }

    public static MessagePrincipal PrincipalForHostCaller(
        string principalId,
        string? clientName,
        RoomRole? role,
        bool isScoped,
        string? spaceId = null)
    {
        if (isScoped)
            return new(PrincipalKind.RemoteUser, principalId, clientName ?? principalId, ChannelId: spaceId);
        return role switch
        {
            RoomRole.Owner => new(PrincipalKind.Human, principalId, clientName ?? principalId),
            RoomRole.AgentParticipant => new(PrincipalKind.Agent, principalId, clientName ?? principalId),
            _ => new(PrincipalKind.RemoteUser, principalId, clientName ?? principalId),
        };
    }

    public const string RemoteRoomSourcePlugin = "remote-room";
    public const string RemoteRoomPromptAction = "prompt";

    public static PluginMessageSource CreateRemoteRoomPromptSource()
        => new(RemoteRoomSourcePlugin, RemoteRoomPromptAction);

    public static string FormatMessageEnvelopeText(
        string tag,
        MessagePrincipal sender,
        MessageTrustLevel trustLevel,
        AgentMessageIntent intent,
        string body,
        bool includeSenderId = false)
    {
        var senderLabel = includeSenderId
            && !string.IsNullOrWhiteSpace(sender.DisplayName)
            && !string.Equals(sender.DisplayName, sender.Id, StringComparison.Ordinal)
            ? $"{sender.DisplayName} ({sender.Id})"
            : string.IsNullOrWhiteSpace(sender.DisplayName) ? sender.Id : sender.DisplayName;
        return $"[{tag} from {senderLabel} ({sender.Kind}, trust={trustLevel}, intent={intent})]\n{body}";
    }

    public static AgentEnvelope Create(
        AgentId targetAgentId,
        MessagePrincipal sender,
        MessageTrustLevel trustLevel,
        AgentMessageIntent intent,
        string body,
        SessionId? targetSessionId = null,
        string? correlationId = null,
        string? idempotencyKey = null,
        long? createdAt = null,
        bool wakeIfSuspended = true,
        IReadOnlyDictionary<string, string>? metadata = null,
        string envelopePrefix = "env",
        bool downgradeControl = false,
        string? envelopeId = null)
    {
        var resolvedId = string.IsNullOrWhiteSpace(envelopeId)
            ? $"{envelopePrefix}-{Guid.NewGuid():N}"
            : envelopeId;
        var resolvedIntent = downgradeControl && intent == AgentMessageIntent.Control
            ? AgentMessageIntent.Task
            : intent;
        var timestamp = createdAt is > 0 ? createdAt.Value : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var normalizedIdempotency = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey;
        return new AgentEnvelope(
            resolvedId,
            targetAgentId,
            targetSessionId,
            sender,
            trustLevel,
            resolvedIntent,
            body,
            correlationId,
            normalizedIdempotency,
            timestamp,
            wakeIfSuspended,
            metadata);
    }
}
