using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Agent;

/** Routes agent-to-agent envelopes (live steer/followup, wake-on-demand, offline mailbox) and runtime event subscriptions. */
public sealed class AgentMessageBus : Service, IAgentMessageBus, IDisposable
{
    public const string MessagePluginName = "agent-bus";
    private const int MaxSeenEntries = 10_000;

    private sealed class BoundedSet<T>(int maxEntries) where T : notnull
    {
        private readonly HashSet<T> _set = [];
        private readonly Queue<T> _order = new();

        public bool Contains(T item) => _set.Contains(item);

        public void Add(T item)
        {
            if (!_set.Add(item))
                return;
            _order.Enqueue(item);
            while (_set.Count > maxEntries && _order.Count > 0)
                _set.Remove(_order.Dequeue());
        }

        public void Remove(T item) => _set.Remove(item);
    }

    private sealed record SubscriptionEntry(
        AgentEventSubscription Subscription,
        HashSet<AgentRuntimeEventKind>? KindSet,
        Func<AgentRuntimeEvent, ValueTask>? Handler);

    private static readonly AsyncLocal<ImmutableHashSet<AgentId>?> CausalChainSlot = new();

    private readonly Lock _subscriptionGate = new();
    private readonly Lock _dedupGate = new();
    private readonly Lock _attributionGate = new();
    private readonly List<SubscriptionEntry> _subscriptions = [];
    private readonly BoundedSet<(AgentId Agent, string EnvelopeId)> _seenEnvelopeIds = new(MaxSeenEntries);
    private readonly BoundedSet<(AgentId Agent, string Key)> _seenIdempotencyKeys = new(MaxSeenEntries);
    private readonly Dictionary<MessageId, (SessionId SessionId, MessageAttribution Attribution)> _attributions = [];
    private readonly Queue<MessageId> _attributionOrder = new();
    private readonly ConcurrentDictionary<AgentId, SemaphoreSlim> _flushLocks = [];
    private readonly Func<bool> _disposeSubscription;

    public AgentMessageBus(Context ctx) : base(ctx, IAgentMessageBus.ServiceName)
    {
        _disposeSubscription = ctx.On<AgentDisposedNotification>(OnAgentDisposed);
    }

    public void Dispose() => _disposeSubscription();

    internal MessageAttribution? PeekAttribution(MessageId messageId)
    {
        lock (_attributionGate)
            return _attributions.TryGetValue(messageId, out var entry) ? entry.Attribution : null;
    }

    internal MessageAttribution? TakeAttribution(MessageId messageId)
    {
        lock (_attributionGate)
            return _attributions.Remove(messageId, out var entry) ? entry.Attribution : null;
    }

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
                var ownerAgentId = persistedStat.Header.AgentId ?? ResolveIndexedSessionOwner(explicitSessionId);
                if (ownerAgentId is { } owner && owner != envelope.TargetAgentId)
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

            if (Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false) is not { } store)
            {
                return new AgentDeliveryResult(
                    envelope.EnvelopeId,
                    AgentDeliveryStatus.Rejected,
                    envelope.TargetAgentId,
                    envelope.TargetSessionId,
                    "offline mailbox store is not configured");
            }

            switch (store.Enqueue(envelope))
            {
                case OfflineMailboxEnqueueStatus.Duplicate:
                    committed = true;
                    return new AgentDeliveryResult(
                        envelope.EnvelopeId,
                        AgentDeliveryStatus.Deduplicated,
                        envelope.TargetAgentId,
                        envelope.TargetSessionId,
                        "Duplicate offline envelope or idempotency key.");
                case OfflineMailboxEnqueueStatus.QuotaExceeded:
                    return new AgentDeliveryResult(
                        envelope.EnvelopeId,
                        AgentDeliveryStatus.Rejected,
                        envelope.TargetAgentId,
                        envelope.TargetSessionId,
                        "offline mailbox quota exceeded");
                case OfflineMailboxEnqueueStatus.Enqueued:
                    committed = true;
                    return new AgentDeliveryResult(
                        envelope.EnvelopeId,
                        AgentDeliveryStatus.QueuedOffline,
                        envelope.TargetAgentId,
                        envelope.TargetSessionId,
                        "Target agent is offline or suspended.");
                default:
                    throw new InvalidOperationException("Unsupported offline mailbox enqueue status.");
            }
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

            var offlineStore = Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false);
            var sessionsStore = Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
            Dictionary<SessionId, (HashSet<string> EnvelopeIds, HashSet<string> IdempotencyKeys)> sessionDeliveredCache = [];
            Dictionary<SessionId, (Session Session, List<AgentEnvelope> Delivered)> pendingFlushes = [];
            List<string> toRemoveIds = [];
            var delivered = 0;

            Exception? failure = null;
            try
            {
                foreach (var envelope in queued)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var target = ResolveLiveTarget(agentId, envelope.TargetSessionId);
                    if (target is null)
                        continue;

                    if (!sessionDeliveredCache.TryGetValue(target.Id, out var seenKeys))
                    {
                        seenKeys = CollectDeliveredKeys(target.Session);
                        sessionDeliveredCache[target.Id] = seenKeys;
                    }

                    if (seenKeys.EnvelopeIds.Contains(envelope.EnvelopeId)
                        || (envelope.IdempotencyKey is { Length: > 0 } idemKey && seenKeys.IdempotencyKeys.Contains(idemKey)))
                    {
                        MarkSeen(envelope);
                        toRemoveIds.Add(envelope.EnvelopeId);
                        continue;
                    }

                    DeliverToLiveAgent(target, envelope, AgentDeliveryStatus.WokeAndDelivered);
                    seenKeys.EnvelopeIds.Add(envelope.EnvelopeId);
                    if (envelope.IdempotencyKey is { Length: > 0 } key)
                        seenKeys.IdempotencyKeys.Add(key);

                    if (!pendingFlushes.TryGetValue(target.Id, out var flushEntry))
                    {
                        flushEntry = (target.Session, []);
                        pendingFlushes[target.Id] = flushEntry;
                    }
                    flushEntry.Delivered.Add(envelope);
                    delivered++;

                    await PublishDeliveryEventAsync(envelope, target.Id, AgentDeliveryStatus.WokeAndDelivered, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                failure = error;
            }

            foreach (var (_, (session, batch)) in pendingFlushes)
            {
                try
                {
                    if (sessionsStore is not null)
                        await sessionsStore.Flush(session).ConfigureAwait(false);
                    foreach (var envelope in batch)
                    {
                        MarkSeen(envelope);
                        toRemoveIds.Add(envelope.EnvelopeId);
                    }
                }
                catch (Exception error) when (failure is null)
                {
                    failure = error;
                }
                catch
                {
                    // Preserve the primary loop failure when flush cleanup also fails.
                }
            }

            if (toRemoveIds.Count > 0)
                offlineStore?.RemoveRange(agentId, toRemoveIds);

            if (failure is not null)
                ExceptionDispatchInfo.Throw(failure);

            return delivered;
        }
        finally
        {
            flushLock.Release();
        }
    }

    public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId)
        => Ctx.Get<IOfflineMailboxStore>(IOfflineMailboxStore.ServiceName, false) is { } store
            ? store.Peek(agentId)
            : [];

    public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        HashSet<AgentRuntimeEventKind>? kindSet = subscription.Kinds is { Count: > 0 } kinds ? [.. kinds] : null;
        var entry = new SubscriptionEntry(subscription, kindSet, handler);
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
            if (_subscriptions.Count == 0)
                return [];
            List<AgentEventSubscription> result = [];
            foreach (var entry in _subscriptions)
            {
                if (publisher is not { } publisherId || entry.Subscription.PublisherAgentId == publisherId)
                    result.Add(entry.Subscription);
            }
            return result;
        }
    }

    public async Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtimeEvent);
        cancellationToken.ThrowIfCancellationRequested();

        List<SubscriptionEntry>? matched = null;
        lock (_subscriptionGate)
        {
            foreach (var entry in _subscriptions)
            {
                if ((entry.Subscription.PublisherAgentId == runtimeEvent.AgentId || IsWildcardObserver(entry))
                    && (entry.KindSet is null || entry.KindSet.Contains(runtimeEvent.Kind)))
                {
                    (matched ??= []).Add(entry);
                }
            }
        }
        if (matched is null)
            return;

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

    private AgentId? ResolveIndexedSessionOwner(SessionId sessionId)
    {
        if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } directory)
            return directory.FindBySession(sessionId)?.AgentId;
        var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        if (manager is PersistentAgentManager concrete)
            return concrete.FindBySession(sessionId)?.AgentId;
        return manager?.List()
            .FirstOrDefault(profile => profile.ActiveSessionId == sessionId || profile.SessionIds.Contains(sessionId))
            ?.AgentId;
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
        TrackAttribution(userMessage.Id, target.Id, attribution);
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

    private void TrackAttribution(MessageId messageId, SessionId sessionId, MessageAttribution attribution)
    {
        lock (_attributionGate)
        {
            if (!_attributions.ContainsKey(messageId))
                _attributionOrder.Enqueue(messageId);
            _attributions[messageId] = (sessionId, attribution);
            while (_attributions.Count > MaxSeenEntries && _attributionOrder.Count > 0)
            {
                var oldest = _attributionOrder.Dequeue();
                if (_attributions.TryGetValue(oldest, out _))
                    _attributions.Remove(oldest);
            }
        }
    }

    private void OnAgentDisposed(AgentDisposedNotification notification)
    {
        var agent = notification.Agent;
        lock (_attributionGate)
        {
            if (_attributions.Count > 0)
            {
                List<MessageId>? staleIds = null;
                foreach (var pair in _attributions)
                {
                    if (pair.Value.SessionId == agent.Id)
                        (staleIds ??= []).Add(pair.Key);
                }
                if (staleIds is not null)
                {
                    foreach (var id in staleIds)
                        _attributions.Remove(id);
                }
            }
        }

        var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (agents?.ListByAgent(agent.AgentId).Count > 0)
            return;
        var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        if (manager?.Get(agent.AgentId) is null or { State: AgentLifecycleState.Disposed })
            _flushLocks.TryRemove(agent.AgentId, out _);
    }

    internal static bool IsAlreadyInSession(Session session, AgentEnvelope envelope)
    {
        foreach (var delivered in EnumerateDeliveredEnvelopes(session))
        {
            if (string.Equals(delivered.EnvelopeId, envelope.EnvelopeId, StringComparison.Ordinal))
                return true;
            if (envelope.IdempotencyKey is { Length: > 0 } key
                && string.Equals(delivered.IdempotencyKey, key, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static (HashSet<string> EnvelopeIds, HashSet<string> IdempotencyKeys) CollectDeliveredKeys(Session session)
    {
        HashSet<string> envelopeIds = new(StringComparer.Ordinal);
        HashSet<string> idempotencyKeys = new(StringComparer.Ordinal);
        foreach (var delivered in EnumerateDeliveredEnvelopes(session))
        {
            envelopeIds.Add(delivered.EnvelopeId);
            if (delivered.IdempotencyKey is { Length: > 0 } key)
                idempotencyKeys.Add(key);
        }
        return (envelopeIds, idempotencyKeys);
    }

    private static IEnumerable<AgentEnvelope> EnumerateDeliveredEnvelopes(Session session)
    {
        var revertedRanges = session.RevertedRanges;
        var fromSeq = Math.Max(session.InheritedEventCount, session.ResidentFrom);
        foreach (var evt in session.SnapshotEvents(fromSeq))
        {
            if (evt.Type != SessionEventTypes.AgentEnvelope)
                continue;
            if (IsRevertedSeq(revertedRanges, evt.Seq))
                continue;
            if (evt.Data is AgentEnvelopePayload payload)
                yield return payload.Envelope;
        }
    }

    private static bool IsRevertedSeq(IReadOnlyList<(long From, long To)> revertedRanges, long seq)
    {
        for (var i = 0; i < revertedRanges.Count; i++)
        {
            var (from, to) = revertedRanges[i];
            if (seq >= from && seq <= to)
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
}
