using System.Text.Json.Serialization;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Core;

[JsonConverter(typeof(JsonStringEnumConverter<PrincipalKind>))]
public enum PrincipalKind
{
    Human,
    Agent,
    ExternalChannel,
    System,
    RemoteUser,
}

[JsonConverter(typeof(JsonStringEnumConverter<MessageTrustLevel>))]
public enum MessageTrustLevel
{
    OwnerHuman,
    DelegatedHuman,
    TrustedPeerAgent,
    ExternalAgent,
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentMessageIntent>))]
public enum AgentMessageIntent
{
    Notify,
    Task,
    Steer,
    Control,
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentDeliveryStatus>))]
public enum AgentDeliveryStatus
{
    DeliveredLive,
    QueuedOffline,
    WokeAndDelivered,
    Deduplicated,
    Rejected,
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentRuntimeEventKind>))]
public enum AgentRuntimeEventKind
{
    TurnStarted,
    TurnCompleted,
    TurnFailed,
    ApprovalRequested,
    AgentWoken,
    AgentSuspended,
    MessageDelivered,
    Custom,
}

public sealed record MessagePrincipal(
    PrincipalKind Kind,
    string Id,
    string? DisplayName = null,
    string? MachineId = null,
    string? ChannelId = null);

public sealed record MessageAttribution(
    MessagePrincipal Sender,
    MessageTrustLevel TrustLevel,
    AgentMessageIntent Intent,
    string? EnvelopeId = null,
    string? CorrelationId = null);

public sealed record AgentEnvelope(
    string EnvelopeId,
    AgentId TargetAgentId,
    SessionId? TargetSessionId,
    MessagePrincipal Sender,
    MessageTrustLevel TrustLevel,
    AgentMessageIntent Intent,
    string Body,
    string? CorrelationId = null,
    string? IdempotencyKey = null,
    long CreatedAt = 0,
    bool WakeIfSuspended = true,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record AgentDeliveryResult(
    string EnvelopeId,
    AgentDeliveryStatus Status,
    AgentId TargetAgentId,
    SessionId? DeliveredSessionId = null,
    string? Reason = null,
    MessageId? DeliveredMessageId = null);

public sealed record AgentRuntimeEvent(
    string EventId,
    AgentId AgentId,
    SessionId? SessionId,
    AgentRuntimeEventKind Kind,
    string Summary,
    long Timestamp,
    string? CorrelationId = null,
    string? Detail = null);

public sealed record AgentEventSubscription(
    string SubscriptionId,
    AgentId PublisherAgentId,
    AgentId? SubscriberAgentId,
    IReadOnlyList<AgentRuntimeEventKind>? Kinds = null,
    bool WakeSubscriber = true);

[JsonConverter(typeof(JsonStringEnumConverter<OfflineMailboxEnqueueStatus>))]
public enum OfflineMailboxEnqueueStatus
{
    Enqueued,
    Duplicate,
    QuotaExceeded,
}

/// <summary>Persists offline agent envelopes with idempotent deduplication, retention pruning, and bounded per-agent capacity.</summary>
public interface IOfflineMailboxStore
{
    const string ServiceName = "offlineMailbox";
    const int DefaultMaxEnvelopesPerAgent = 256;
    static readonly TimeSpan DefaultMaxEnvelopeAge = TimeSpan.FromDays(7);

    /// <summary>Prunes expired entries and enqueues the envelope unless it is a duplicate or the mailbox reached <see cref="DefaultMaxEnvelopesPerAgent"/>.</summary>
    OfflineMailboxEnqueueStatus Enqueue(AgentEnvelope envelope);

    /// <summary>Returns non-expired queued envelopes for the target agent without draining them.</summary>
    IReadOnlyList<AgentEnvelope> Peek(AgentId agentId);

    /// <summary>Prunes expired entries and drains remaining queued envelopes for the target agent.</summary>
    IReadOnlyList<AgentEnvelope> Drain(AgentId agentId);

    /// <summary>Removes a specific queued envelope by identifier for the target agent.</summary>
    bool Remove(AgentId agentId, string envelopeId);

    /// <summary>Removes multiple queued envelopes in one batch for the target agent.</summary>
    int RemoveRange(AgentId agentId, IReadOnlyCollection<string> envelopeIds);
}

public interface IAgentMessageBus
{
    const string ServiceName = "agentBus";

    Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default);
    Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default);
    IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId);
    IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null);
    IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null);
    Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default);
}

/// <summary>Provides async-local turn attribution so agents, tools, and safety policies enforce message origin trust across awaits and background work.</summary>
/// <remarks>Once any step in a turn introduces an <see cref="MessageTrustLevel.ExternalAgent"/> message, the turn stays tainted at external trust until the next turn clears it.</remarks>
public static class AgentTurnAttribution
{
    private static readonly AsyncLocal<MessageAttribution?> CurrentSlot = new();

    public static MessageAttribution? Current => CurrentSlot.Value;

    public static IDisposable Enter(MessageAttribution? attribution)
    {
        var previous = CurrentSlot.Value;
        CurrentSlot.Value = attribution;
        return new CallbackDisposable(() => CurrentSlot.Value = previous);
    }

    /// <summary>Returns the more restrictive attribution between the active async-local slot and an optional fallback attribution.</summary>
    public static MessageAttribution? MostRestrictiveWith(MessageAttribution? fallback)
    {
        var current = CurrentSlot.Value;
        if (current is null)
            return fallback;
        if (fallback is null)
            return current;
        return fallback.TrustLevel.RestrictivenessRank() > current.TrustLevel.RestrictivenessRank()
            ? fallback
            : current;
    }
}

/// <summary>Defines explicit restrictiveness ranks for <see cref="MessageTrustLevel"/> independent of enum declaration order.</summary>
public static class AgentAttributionTrustLevelExtensions
{
    public static int RestrictivenessRank(this MessageTrustLevel trustLevel) => trustLevel switch
    {
        MessageTrustLevel.OwnerHuman => 0,
        MessageTrustLevel.DelegatedHuman => 1,
        MessageTrustLevel.TrustedPeerAgent => 2,
        MessageTrustLevel.ExternalAgent => 3,
        _ => 3,
    };

    public static bool IsAtLeastAsRestrictiveAs(this MessageTrustLevel candidate, MessageTrustLevel baseline)
        => candidate.RestrictivenessRank() >= baseline.RestrictivenessRank();
}
