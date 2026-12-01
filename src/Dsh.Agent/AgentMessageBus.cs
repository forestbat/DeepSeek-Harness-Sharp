using System.Collections.Concurrent;
using System.Collections.Immutable;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Agent;

/** Routes agent-to-agent envelopes (live steer/followup, wake-on-demand, offline mailbox) and runtime event subscriptions. */
public sealed class AgentMessageBus(Context ctx) : Service(ctx, IAgentMessageBus.ServiceName), IAgentMessageBus
{
    public const string MessagePluginName = "agent-bus";

    private sealed record SubscriptionEntry(
        AgentEventSubscription Subscription,
        Func<AgentRuntimeEvent, ValueTask>? Handler);

    private static readonly AsyncLocal<ImmutableHashSet<AgentId>?> CausalChainSlot = new();

    private readonly Lock _subscriptionGate = new();
    private readonly Lock _fallbackMailboxGate = new();
    private readonly Lock _dedupGate = new();
    private readonly List<SubscriptionEntry> _subscriptions = [];
    private readonly Dictionary<AgentId, List<AgentEnvelope>> _fallbackMailbox = [];
    private readonly HashSet<(AgentId Agent, string EnvelopeId)> _seenEnvelopeIds = [];
    private readonly HashSet<(AgentId Agent, string Key)> _seenIdempotencyKeys = [];
    private readonly ConcurrentDictionary<MessageId, MessageAttribution> _attributions = [];
    private readonly ConcurrentDictionary<AgentId, SemaphoreSlim> _flushLocks = [];

    internal MessageAttribution? PeekAttribution(MessageId messageId)
        => _attributions.TryGetValue(messageId, out var attribution) ? attribution : null;

    internal MessageAttribution? TakeAttribution(MessageId messageId)
        => _attributions.TryRemove(messageId, out var attribution) ? attribution : null;

    public Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        => SendCoreAsync(envelope, publishDeliveryEvent: true, cancellationToken);

    internal async Task<AgentDeliveryResult> SendCoreAsync(
        AgentEnvelope envelope,
        bool publishDeliveryEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        cancellationToken.ThrowIfCancellationRequested();

        if (envelope.TrustLevel == MessageTrustLevel.ExternalAgent && envelope.Intent == AgentMessageIntent.Control)
        {
            return new AgentDeliveryResult(
                envelope.EnvelopeId,
                AgentDeliveryStatus.Rejected,
                envelope.TargetAgentId,
                envelope.TargetSessionId,
                "ExternalAgent principals are not permitted to send Control messages.");
        }

        if (Ctx.Get<IAgentDiscoveryService>(IAgentDiscoveryService.ServiceName, false) is { } discovery)
        {
            var trust = discovery.FindTrustForTarget(agentId: envelope.TargetAgentId, targetId: envelope.TargetAgentId.Value);
            if (trust is not null
                && (trust.Status is AgentTrustStatus.Revoked or AgentTrustStatus.PendingApproval
                    || (discovery.RequiresExplicitTrust(trust.CardId)
                        && (trust.Status != AgentTrustStatus.Trusted || !trust.Permissions.AllowMessaging))))
            {
                return new AgentDeliveryResult(
                    envelope.EnvelopeId,
                    AgentDeliveryStatus.Rejected,
                    envelope.TargetAgentId,
                    envelope.TargetSessionId,
                    $"Agent '{envelope.TargetAgentId.Value}' is not trusted for messaging ({trust.Status}).");
            }
        }

        if (envelope.TargetSessionId is { } explicitSessionId)
        {
            var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
            if (agents?.Get(explicitSessionId) is { } mismatchedLive && mismatchedLive.AgentId != envelope.TargetAgentId)
            {
                return new AgentDeliveryResult(
                    envelope.EnvelopeId,
                    AgentDeliveryStatus.Rejected,
                    envelope.TargetAgentId,
                    explicitSessionId,
                    $"Session \"{explicitSessionId}\" belongs to agent \"{mismatchedLive.AgentId}\", not \"{envelope.TargetAgentId}\".");
            }
            var persistence = Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
            if (persistence?.Stat(explicitSessionId) is { } persistedStat)
            {
                var mismatchedPersisted = persistedStat.Header.AgentId is { } ownerAgentId
                    ? ownerAgentId != envelope.TargetAgentId
                    : Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false)?.List()
                        .Any(profile => profile.AgentId != envelope.TargetAgentId
                            && (profile.ActiveSessionId == explicitSessionId || profile.SessionIds.Contains(explicitSessionId))) == true;
                if (mismatchedPersisted)
                {
                    return new AgentDeliveryResult(
                        envelope.EnvelopeId,
                        AgentDeliveryStatus.Rejected,
                        envelope.TargetAgentId,
                        explicitSessionId,
                        $"Session \"{explicitSessionId}\" belongs to another agent, not \"{envelope.TargetAgentId}\".");
                }
            }
        }

        if (!TryReserve(envelope))
        {
            return new AgentDeliveryResult(
                envelope.EnvelopeId,
                AgentDeliveryStatus.Deduplicated,
                envelope.TargetAgentId,
                envelope.TargetSessionId,
                "Duplicate envelope or idempotency key.");
        }

        var committed = false;
        try
        {
            var liveTarget = ResolveLiveTarget(envelope.TargetAgentId, envelope.TargetSessionId);
            if (liveTarget is not null)
            {
                var queuedMessageId = DeliverToLiveAgent(liveTarget, envelope, AgentDeliveryStatus.DeliveredLive);
                committed = true;
                if (publishDeliveryEvent)
                {
                    await PublishDeliveryEventAsync(envelope, liveTarget.Id, AgentDeliveryStatus.DeliveredLive, cancellationToken)
                        .ConfigureAwait(false);
                }
                return new AgentDeliveryResult(
                    envelope.EnvelopeId,
                    AgentDeliveryStatus.DeliveredLive,
                    envelope.TargetAgentId,
                    liveTarget.Id,
                    DeliveredMessageId: queuedMessageId);
            }

            var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
            if (envelope.WakeIfSuspended && manager?.Get(envelope.TargetAgentId) is { State: not AgentLifecycleState.Disposed })
            {
                var woken = envelope.TargetSessionId is { } wakeSessionId
                    ? await manager.WakeSessionAsync(envelope.TargetAgentId, wakeSessionId, cancellationToken).ConfigureAwait(false)
                    : await manager.WakeAsync(envelope.TargetAgentId, cancellationToken).ConfigureAwait(false);
                if (envelope.TargetSessionId is { } requiredSessionId
                    && (woken.Id != requiredSessionId || woken.AgentId != envelope.TargetAgentId))
                {
                    return new AgentDeliveryResult(
                        envelope.EnvelopeId,
                        AgentDeliveryStatus.Rejected,
                        envelope.TargetAgentId,
                        woken.Id,
                        $"Woken session \"{woken.Id}\" did not match requested session \"{requiredSessionId}\".");
                }
                var queuedMessageId = DeliverToLiveAgent(woken, envelope, AgentDeliveryStatus.WokeAndDelivered);
                committed = true;
                if (publishDeliveryEvent)
                {
                    await PublishDeliveryEventAsync(envelope, woken.Id, AgentDeliveryStatus.WokeAndDelivered, cancellationToken)
                        .ConfigureAwait(false);
                }
                return new AgentDeliveryResult(
                    envelope.EnvelopeId,
                    AgentDeliveryStatus.WokeAndDelivered,
                    envelope.TargetAgentId,
                    woken.Id,
                    DeliveredMessageId: queuedMessageId);
            }

            if (!EnqueueOffline(envelope))
            {
                committed = true;
                return new AgentDeliveryResult(
                    envelope.EnvelopeId,
                    AgentDeliveryStatus.Deduplicated,
                    envelope.TargetAgentId,
                    envelope.TargetSessionId,
                    "Duplicate offline envelope or idempotency key.");
            }
            committed = true;
            return new AgentDeliveryResult(
                envelope.EnvelopeId,
                AgentDeliveryStatus.QueuedOffline,
                envelope.TargetAgentId,
                envelope.TargetSessionId,
                "Target agent is offline or suspended.");
        }
        finally
        {
            if (!committed)
                ReleaseReservation(envelope);
        }
    }

    public async Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var flushLock = _flushLocks.GetOrAdd(agentId, static _ => new SemaphoreSlim(1, 1));
        await flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queued = PeekOffline(agentId);
            if (queued.Count == 0)
                return 0;

            var delivered = 0;
            foreach (var envelope in queued)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = ResolveLiveTarget(agentId, envelope.TargetSessionId);
                if (target is null)
                    continue;
                if (IsAlreadyInSession(target.Session, envelope))
                {
                    MarkSeen(envelope);
                    RemoveOffline(agentId, envelope.EnvelopeId);
                    continue;
                }
                DeliverToLiveAgent(target, envelope, AgentDeliveryStatus.WokeAndDelivered);
                if (Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } sessions)
                    await sessions.Flush(target.Session).ConfigureAwait(false);
                MarkSeen(envelope);
                RemoveOffline(agentId, envelope.EnvelopeId);
                delivered++;
                await PublishDeliveryEventAsync(envelope, target.Id, AgentDeliveryStatus.WokeAndDelivered, cancellationToken)
                    .ConfigureAwait(false);
            }
            return delivered;
        }
        finally
        {
            flushLock.Release();
        }
    }

    public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId)
    {
        if (Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false) is { } store)
            return store.Peek(agentId);
        lock (_fallbackMailboxGate)
            return _fallbackMailbox.TryGetValue(agentId, out var list) ? [.. list] : [];
    }

    public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var entry = new SubscriptionEntry(subscription, handler);
        lock (_subscriptionGate)
            _subscriptions.Add(entry);
        return new CallbackDisposable(() =>
        {
            lock (_subscriptionGate)
                _subscriptions.Remove(entry);
        });
    }

    public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null)
    {
        lock (_subscriptionGate)
        {
            return publisher is { } publisherId
                ? [.. _subscriptions.Where(entry => entry.Subscription.PublisherAgentId == publisherId).Select(entry => entry.Subscription)]
                : [.. _subscriptions.Select(entry => entry.Subscription)];
        }
    }

    public async Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtimeEvent);
        cancellationToken.ThrowIfCancellationRequested();

        List<SubscriptionEntry> matched;
        lock (_subscriptionGate)
        {
            matched =
            [
                .. _subscriptions.Where(entry =>
                    (entry.Subscription.PublisherAgentId == runtimeEvent.AgentId || IsWildcardObserver(entry))
                    && (entry.Subscription.Kinds is null
                        || entry.Subscription.Kinds.Count == 0
                        || entry.Subscription.Kinds.Contains(runtimeEvent.Kind))),
            ];
        }

        var priorChain = CausalChainSlot.Value;
        var currentChain = (priorChain ?? ImmutableHashSet<AgentId>.Empty).Add(runtimeEvent.AgentId);
        CausalChainSlot.Value = currentChain;
        try
        {
            foreach (var entry in matched)
            {
                if (entry.Handler is not null)
                {
                    try
                    {
                        await entry.Handler(runtimeEvent).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        Ctx.LoggerFor("agentBus").Warn(
                            $"event handler failed for subscription \"{entry.Subscription.SubscriptionId}\": {error.Message}");
                    }
                }

                if (entry.Subscription.WakeSubscriber && entry.Subscription.SubscriberAgentId is { } subscriberId)
                {
                    if (currentChain.Contains(subscriberId))
                        continue;
                    if (subscriberId == runtimeEvent.AgentId
                        && runtimeEvent.Kind is AgentRuntimeEventKind.MessageDelivered or AgentRuntimeEventKind.AgentWoken)
                    {
                        continue;
                    }
                    var detail = runtimeEvent.Detail is { Length: > 0 } ? $"\n{runtimeEvent.Detail}" : string.Empty;
                    var notifyEnvelope = new AgentEnvelope(
                        $"env-{Guid.NewGuid():N}",
                        subscriberId,
                        null,
                        new MessagePrincipal(PrincipalKind.System, "agent-bus", "AgentMessageBus"),
                        MessageTrustLevel.TrustedPeerAgent,
                        AgentMessageIntent.Notify,
                        $"[AGENT EVENT {runtimeEvent.Kind}] publisher={runtimeEvent.AgentId} session={runtimeEvent.SessionId}: {runtimeEvent.Summary}{detail}",
                        runtimeEvent.CorrelationId ?? runtimeEvent.EventId,
                        $"sub:{entry.Subscription.SubscriptionId}:{runtimeEvent.EventId}",
                        runtimeEvent.Timestamp,
                        WakeIfSuspended: true);
                    await SendCoreAsync(notifyEnvelope, publishDeliveryEvent: false, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            CausalChainSlot.Value = priorChain;
        }
    }

    private static bool IsWildcardObserver(SubscriptionEntry entry)
        => string.IsNullOrEmpty(entry.Subscription.PublisherAgentId.Value)
            && entry.Handler is not null
            && !entry.Subscription.WakeSubscriber;

    private IAgent? ResolveLiveTarget(AgentId agentId, SessionId? targetSessionId)
    {
        var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (agents is null)
            return null;
        if (targetSessionId is { } explicitSessionId)
            return agents.Get(explicitSessionId) is { } live && live.AgentId == agentId ? live : null;
        var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        if (manager?.Get(agentId)?.ActiveSessionId is { } activeSessionId
            && agents.Get(activeSessionId) is { } activeAgent)
            return activeAgent;
        return agents.GetByAgent(agentId);
    }

    private MessageId DeliverToLiveAgent(IAgent target, AgentEnvelope envelope, AgentDeliveryStatus status)
    {
        target.Session.Append(new AgentEnvelopePayload(envelope, status));
        var userMessage = CreateEnvelopeUserMessage(envelope);
        var attribution = new MessageAttribution(
            envelope.Sender,
            envelope.TrustLevel,
            envelope.Intent,
            envelope.EnvelopeId,
            envelope.CorrelationId);
        _attributions[userMessage.Id] = attribution;
        if (target is AgentLoopAgent loopAgent)
            loopAgent.SetMessageAttribution(userMessage.Id, attribution);

        if (envelope.Intent == AgentMessageIntent.Steer)
            target.Steer(userMessage);
        else if (envelope.WakeIfSuspended)
            target.Followup(userMessage);
        else
            target.Send(userMessage, InboxTargets.NextTurn, wakeup: false);
        return userMessage.Id;
    }

    private static bool IsAlreadyInSession(Session session, AgentEnvelope envelope)
    {
        var fromSeq = Math.Max(session.InheritedEventCount, session.ResidentFrom);
        foreach (var evt in session.SnapshotEvents(fromSeq))
        {
            if (session.IsReverted(evt.Seq))
                continue;
            if (evt.Data is not AgentEnvelopePayload payload)
                continue;
            if (string.Equals(payload.Envelope.EnvelopeId, envelope.EnvelopeId, StringComparison.Ordinal))
                return true;
            if (envelope.IdempotencyKey is { Length: > 0 } key
                && string.Equals(payload.Envelope.IdempotencyKey, key, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static UserMessage CreateEnvelopeUserMessage(AgentEnvelope envelope)
    {
        var senderLabel = envelope.Sender.DisplayName ?? envelope.Sender.Id;
        var text = $"[AGENT MESSAGE from {senderLabel} ({envelope.Sender.Kind}, trust={envelope.TrustLevel}, intent={envelope.Intent})]\n{envelope.Body}";
        return MessageFactory.CreateUserText(
            text,
            new PluginMessageSource(MessagePluginName, envelope.Intent.ToString().ToLowerInvariant()));
    }

    private Task PublishDeliveryEventAsync(
        AgentEnvelope envelope,
        SessionId sessionId,
        AgentDeliveryStatus status,
        CancellationToken cancellationToken)
        => PublishEventAsync(
            new AgentRuntimeEvent(
                $"evt-{Guid.NewGuid():N}",
                envelope.TargetAgentId,
                sessionId,
                AgentRuntimeEventKind.MessageDelivered,
                $"Envelope {envelope.EnvelopeId} ({envelope.Intent}) -> {status}",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                envelope.CorrelationId),
            cancellationToken);

    private bool TryReserve(AgentEnvelope envelope)
    {
        lock (_dedupGate)
        {
            if (_seenEnvelopeIds.Contains((envelope.TargetAgentId, envelope.EnvelopeId)))
                return false;
            if (envelope.IdempotencyKey is { Length: > 0 } key
                && _seenIdempotencyKeys.Contains((envelope.TargetAgentId, key)))
                return false;

            foreach (var existing in PeekOffline(envelope.TargetAgentId))
            {
                if (string.Equals(existing.EnvelopeId, envelope.EnvelopeId, StringComparison.Ordinal))
                    return false;
                if (envelope.IdempotencyKey is { Length: > 0 } offlineKey
                    && string.Equals(existing.IdempotencyKey, offlineKey, StringComparison.Ordinal))
                    return false;
            }

            _seenEnvelopeIds.Add((envelope.TargetAgentId, envelope.EnvelopeId));
            if (envelope.IdempotencyKey is { Length: > 0 } reservedKey)
                _seenIdempotencyKeys.Add((envelope.TargetAgentId, reservedKey));
            return true;
        }
    }

    private void ReleaseReservation(AgentEnvelope envelope)
    {
        lock (_dedupGate)
        {
            _seenEnvelopeIds.Remove((envelope.TargetAgentId, envelope.EnvelopeId));
            if (envelope.IdempotencyKey is { Length: > 0 } key)
                _seenIdempotencyKeys.Remove((envelope.TargetAgentId, key));
        }
    }

    private void MarkSeen(AgentEnvelope envelope)
    {
        lock (_dedupGate)
        {
            _seenEnvelopeIds.Add((envelope.TargetAgentId, envelope.EnvelopeId));
            if (envelope.IdempotencyKey is { Length: > 0 } key)
                _seenIdempotencyKeys.Add((envelope.TargetAgentId, key));
        }
    }

    private bool EnqueueOffline(AgentEnvelope envelope)
    {
        if (Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false) is { } store)
            return store.Enqueue(envelope);
        lock (_fallbackMailboxGate)
        {
            if (!_fallbackMailbox.TryGetValue(envelope.TargetAgentId, out var queue))
            {
                queue = [];
                _fallbackMailbox[envelope.TargetAgentId] = queue;
            }
            if (queue.Any(item =>
                string.Equals(item.EnvelopeId, envelope.EnvelopeId, StringComparison.Ordinal)
                || (envelope.IdempotencyKey is { Length: > 0 } key && string.Equals(item.IdempotencyKey, key, StringComparison.Ordinal))))
            {
                return false;
            }
            queue.Add(envelope);
            return true;
        }
    }

    private void RemoveOffline(AgentId agentId, string envelopeId)
    {
        if (Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false) is { } store)
        {
            store.Remove(agentId, envelopeId);
            return;
        }
        lock (_fallbackMailboxGate)
        {
            if (_fallbackMailbox.TryGetValue(agentId, out var queue))
            {
                queue.RemoveAll(item => string.Equals(item.EnvelopeId, envelopeId, StringComparison.Ordinal));
                if (queue.Count == 0)
                    _fallbackMailbox.Remove(agentId);
            }
        }
    }

}
