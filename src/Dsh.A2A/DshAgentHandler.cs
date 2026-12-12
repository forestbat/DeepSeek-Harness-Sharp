using System.Text;
using System.Text.Json;
using A2A;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using A2AMessage = A2A.Message;
using A2APart = A2A.Part;
using A2ARole = A2A.Role;

namespace Dsh.A2A;

/**
 * DSH 侧 A2A agent 处理器: 把 SDK 的 IAgentHandler 桥到 AgentRegistry/IPersistentAgentManager/IAgentMessageBus。
 * 优先解析既有 live/suspended AgentId 或 SessionId 并向其注入消息, 仅在 contextId 全新时创建新会话。
 */
public sealed class DshAgentHandler(Context ctx, string? provider = null, string? model = null)
    : IAgentHandler, IDisposable
{
    private const int MaxPreCanceledTasks = 1024;
    private const int MaxTrackedSessions = 512;

    private sealed record ExposedTarget(AgentId? AgentId, SessionId? SessionId, string? OwnerClientId);

    private sealed class SessionRecord
    {
        public required AgentId AgentId { get; init; }
        public SessionId? TargetSessionId { get; set; }
        public AgentHandle? Handle { get; init; }
        public IAgent? Agent { get; set; }
        public bool Owned { get; init; }
        public string? OwnerClientId { get; init; }
        public long LastUsedTicks { get; set; } = Environment.TickCount64;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class TaskExecution
    {
        public CancellationTokenSource Cts { get; } = new();
        public IAgent? Agent { get; set; }
        public MessageId? QueuedMessageId { get; set; }
        public int? ClaimedTurn { get; set; }
        public bool OwnsActiveTurn { get; set; }
        public bool CancelRequested { get; set; }
    }

    private readonly Context _ctx = ctx;
    private readonly string? _provider = provider;
    private readonly string? _model = model;
    private readonly Dictionary<string, SessionRecord> _sessions = [];
    private readonly Dictionary<string, ExposedTarget> _exposedTargets = [];
    /** task id -> 任务执行隔离状态: 取消只停本任务, 等待与结果采集只认本任务认领的 turn。 */
    private readonly Dictionary<string, TaskExecution> _byTask = [];
    private readonly BoundedSet<string> _preCanceledTasks = new(MaxPreCanceledTasks);
    private readonly Lock _gate = new();

    public IDisposable ExposeSession(SessionId sessionId, string? ownerClientId = null)
        => ExposeTarget(sessionId.Value, sessionId: sessionId, ownerClientId: ownerClientId);

    public IDisposable ExposeAgent(AgentId agentId, string? ownerClientId = null)
        => ExposeTarget(agentId.Value, agentId: agentId, ownerClientId: ownerClientId);

    public IDisposable ExposeTarget(
        string contextId,
        AgentId? agentId = null,
        SessionId? sessionId = null,
        string? ownerClientId = null)
    {
        var normalizedId = A2aContextMapping.NormalizeContextId(contextId)
            ?? throw new ArgumentException("Exposed A2A contextId cannot be empty.", nameof(contextId));
        if (agentId is null && sessionId is null)
            throw new ArgumentException("Exposed A2A target must specify AgentId or SessionId.");

        var normalizedOwner = A2aContextMapping.NormalizeContextId(ownerClientId);
        var entry = new ExposedTarget(agentId, sessionId, normalizedOwner);
        lock (_gate)
            _exposedTargets[normalizedId] = entry;

        return new CallbackDisposable(() =>
        {
            lock (_gate)
            {
                if (_exposedTargets.TryGetValue(normalizedId, out var current) && ReferenceEquals(current, entry))
                    _exposedTargets.Remove(normalizedId);
            }
        });
    }

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        try
        {
            var text = context.UserText;
            if (string.IsNullOrEmpty(text))
                throw new A2AException("message has no text parts", A2AErrorCode.ContentTypeNotSupported);

            var taskState = new TaskExecution();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, taskState.Cts.Token);
            var linkedToken = linkedCts.Token;
            bool preCanceled;
            lock (_gate)
            {
                preCanceled = _preCanceledTasks.Remove(context.TaskId);
                if (preCanceled)
                {
                    taskState.CancelRequested = true;
                    taskState.Cts.Cancel();
                }
                _byTask[context.TaskId] = taskState;
            }
            try
            {
                if (preCanceled || linkedToken.IsCancellationRequested)
                    throw new OperationCanceledException(linkedToken);

                var record = await ResolveSessionAsync(context, linkedToken).ConfigureAwait(false);
                await updater.SubmitAsync(cancellationToken: linkedToken).ConfigureAwait(false);
                await updater.StartWorkAsync(cancellationToken: linkedToken).ConfigureAwait(false);
                await record.Gate.WaitAsync(linkedToken).ConfigureAwait(false);
                try
                {
                    var agents = _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
                    var preLive = ResolveLiveAgent(record, agents);
                    if (preLive is not null)
                        await preLive.WhenIdle().WaitAsync(linkedToken).ConfigureAwait(false);
                    long? startSeq = preLive?.Session.Seq;

                    var (agent, effectiveStartSeq, queuedMessageId, rejectedReason) = await InjectMessageAsync(
                        record, context, text, preLive, startSeq, linkedToken).ConfigureAwait(false);
                    if (rejectedReason is not null)
                    {
                        await updater.FailAsync(AgentMessage(rejectedReason), cancellationToken: linkedToken).ConfigureAwait(false);
                        return;
                    }

                    bool cancelRequested;
                    lock (_gate)
                    {
                        taskState.Agent = agent;
                        taskState.QueuedMessageId = queuedMessageId;
                        cancelRequested = taskState.CancelRequested || linkedToken.IsCancellationRequested;
                    }

                    if (cancelRequested)
                    {
                        CancelTaskMessage(taskState);
                        throw new OperationCanceledException(linkedToken);
                    }

                    var claimedTurn = await TrackAndWaitTurnAsync(
                        agent!, taskState, effectiveStartSeq, queuedMessageId, linkedToken).ConfigureAwait(false);
                    var outcome = CollectOutcome(agent!, effectiveStartSeq, claimedTurn);
                    if (outcome.Canceled)
                    {
                        await updater.CancelAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    if (outcome.Error is { } error)
                    {
                        await updater.FailAsync(AgentMessage(error), cancellationToken: linkedToken).ConfigureAwait(false);
                        return;
                    }
                    await updater.CompleteAsync(
                        outcome.Text is { Length: > 0 } final ? AgentMessage(final) : null,
                        cancellationToken: linkedToken).ConfigureAwait(false);
                }
                finally
                {
                    record.Gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                CancelTaskMessage(taskState);
                throw;
            }
            finally
            {
                lock (_gate)
                {
                    if (_byTask.TryGetValue(context.TaskId, out var current) && ReferenceEquals(current, taskState))
                        _byTask.Remove(context.TaskId);
                }
                taskState.Cts.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            await updater.CancelAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (A2AException)
        {
            throw;
        }
        catch (Exception error)
        {
            await updater.FailAsync(AgentMessage($"agent run failed: {error.Message}"), cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    /**
     * 让这个任务停手: 始终取消任务自身令牌; 仅当本任务已认领活动回合时才中断共享 agent, 否则只摘除尚未消费的排队消息。
     * 必须在 A2A SDK 的取消路径之前调用, 以免与事件通知器互相等待锁。
     */
    public bool CancelAgentForTask(string taskId)
    {
        TaskExecution? taskState;
        IAgent? agent;
        MessageId? queuedId;
        bool ownsActiveTurn;
        lock (_gate)
        {
            if (!_byTask.TryGetValue(taskId, out taskState))
                return false;
            taskState.CancelRequested = true;
            taskState.Cts.Cancel();
            agent = taskState.Agent;
            queuedId = taskState.QueuedMessageId;
            ownsActiveTurn = taskState.OwnsActiveTurn;
        }
        CancelResolvedMessage(agent, queuedId, ownsActiveTurn);
        return true;
    }

    public async Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        if (!CancelAgentForTask(context.TaskId)
            && context.Task?.Status.State is not (TaskState.Completed or TaskState.Failed or TaskState.Canceled or TaskState.Rejected))
        {
            lock (_gate)
                _preCanceledTasks.Add(context.TaskId);
        }
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.CancelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        List<SessionRecord> records;
        lock (_gate)
        {
            records = [.. _sessions.Values];
            _sessions.Clear();
            _byTask.Clear();
            _preCanceledTasks.Clear();
        }
        foreach (var record in records)
        {
            if (record.Owned && record.Handle is not null)
            {
                record.Agent?.Cancel(new AgentCancelCause.Disposed());
                record.Handle.Dispose.Dispose();
            }
            record.Gate.Dispose();
        }
    }

    private async Task<SessionRecord> ResolveSessionAsync(RequestContext context, CancellationToken cancellationToken)
    {
        var callerClientId = ExtractCallerClientId(context);
        var requestedContextId = A2aContextMapping.NormalizeContextId(context.Message?.ContextId);
        if (requestedContextId is not null)
        {
            ExposedTarget? exposed;
            lock (_gate)
            {
                if (_sessions.TryGetValue(requestedContextId, out var existing))
                {
                    EnsureClientOwnership(existing.OwnerClientId, callerClientId, requestedContextId);
                    existing.LastUsedTicks = Environment.TickCount64;
                    return existing;
                }
                _exposedTargets.TryGetValue(requestedContextId, out exposed);
            }

            if (exposed is null)
                throw new A2AException($"Unknown or unexposed A2A contextId '{requestedContextId}'.", A2AErrorCode.InvalidParams);

            EnsureClientOwnership(exposed.OwnerClientId, callerClientId, requestedContextId);
            var matched = TryResolveExistingTarget(exposed.AgentId, exposed.SessionId, exposed.OwnerClientId ?? callerClientId)
                ?? throw new A2AException($"Exposed A2A target '{requestedContextId}' does not exist.", A2AErrorCode.InvalidParams);

            SessionRecord? evictedMatched = null;
            lock (_gate)
            {
                if (_sessions.TryGetValue(requestedContextId, out var existing))
                {
                    EnsureClientOwnership(existing.OwnerClientId, callerClientId, requestedContextId);
                    existing.LastUsedTicks = Environment.TickCount64;
                    return existing;
                }
                evictedMatched = EvictIdleSessionIfFullLocked();
                _sessions[requestedContextId] = matched;
            }
            DisposeEvictedRecord(evictedMatched);
            return matched;
        }

        lock (_gate)
        {
            if (_sessions.TryGetValue(context.ContextId, out var existing))
            {
                EnsureClientOwnership(existing.OwnerClientId, callerClientId, context.ContextId);
                existing.LastUsedTicks = Environment.TickCount64;
                return existing;
            }
        }

        var agents = _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new A2AException("the A2A handler requires the agents service", A2AErrorCode.InternalError);
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create(context.ContextId),
            Cwd(),
            new AgentOptions(_provider, _model)), cancellationToken).ConfigureAwait(false);
        var created = new SessionRecord
        {
            AgentId = handle.Agent.AgentId,
            TargetSessionId = handle.Agent.Id,
            Handle = handle,
            Agent = handle.Agent,
            Owned = true,
            OwnerClientId = callerClientId,
        };
        SessionRecord? evictedCreated = null;
        lock (_gate)
        {
            if (_sessions.TryGetValue(context.ContextId, out var raced))
            {
                handle.Dispose.Dispose();
                EnsureClientOwnership(raced.OwnerClientId, callerClientId, context.ContextId);
                raced.LastUsedTicks = Environment.TickCount64;
                return raced;
            }
            evictedCreated = EvictIdleSessionIfFullLocked();
            _sessions[context.ContextId] = created;
        }
        DisposeEvictedRecord(evictedCreated);
        return created;
    }

    private SessionRecord? EvictIdleSessionIfFullLocked()
    {
        if (_sessions.Count < MaxTrackedSessions)
            return null;
        string? oldestKey = null;
        SessionRecord? oldestRecord = null;
        foreach (var (key, record) in _sessions)
        {
            if (record.Gate.CurrentCount == 0)
                continue;
            if (record.Agent is { Status: AgentStatus.Running })
                continue;
            if (oldestRecord is null || record.LastUsedTicks < oldestRecord.LastUsedTicks)
            {
                oldestKey = key;
                oldestRecord = record;
            }
        }
        if (oldestKey is not null)
            _sessions.Remove(oldestKey);
        return oldestRecord;
    }

    private static void DisposeEvictedRecord(SessionRecord? record)
    {
        if (record is null)
            return;
        if (record.Owned && record.Handle is not null)
            record.Handle.Dispose.Dispose();
        record.Gate.Dispose();
    }

    private SessionRecord? TryResolveExistingTarget(AgentId? targetAgentId, SessionId? targetSessionId, string? ownerClientId)
    {
        if (AgentTargetResolver.ResolveLiveAgent(_ctx, targetAgentId, targetSessionId) is { } liveTarget)
        {
            return new SessionRecord
            {
                AgentId = liveTarget.AgentId,
                TargetSessionId = liveTarget.Id,
                Agent = liveTarget,
                Owned = false,
                OwnerClientId = ownerClientId,
            };
        }

        if (AgentTargetResolver.ResolveProfile(_ctx, targetAgentId, targetSessionId) is not { } profile)
            return null;

        var live = AgentTargetResolver.ResolveLiveAgent(_ctx, profile.AgentId, profile.ActiveSessionId);
        return new SessionRecord
        {
            AgentId = profile.AgentId,
            TargetSessionId = live?.Id ?? profile.ActiveSessionId,
            Agent = live,
            Owned = false,
            OwnerClientId = ownerClientId,
        };
    }

    private static void EnsureClientOwnership(string? ownerClientId, string? callerClientId, string contextId)
    {
        if (string.IsNullOrEmpty(ownerClientId))
            return;
        if (!string.Equals(ownerClientId, callerClientId, StringComparison.Ordinal))
            throw new A2AException($"Client is not authorized to access A2A contextId '{contextId}'.", A2AErrorCode.InvalidParams);
    }

    private static string? ExtractCallerClientId(RequestContext context)
        => TryMetadataString(context.Message?.Metadata, "clientId")
            ?? TryMetadataString(context.Message?.Metadata, "callerId")
            ?? TryMetadataString(context.Metadata, "clientId")
            ?? TryMetadataString(context.Metadata, "callerId");

    private static string? TryMetadataString(IReadOnlyDictionary<string, JsonElement>? metadata, string key)
    {
        if (metadata is null || !metadata.TryGetValue(key, out var element))
            return null;
        return element.ValueKind == JsonValueKind.String
            ? A2aContextMapping.NormalizeContextId(element.GetString())
            : null;
    }

    private async Task<(IAgent? Agent, long StartSeq, MessageId? QueuedMessageId, string? RejectedReason)> InjectMessageAsync(
        SessionRecord record,
        RequestContext context,
        string text,
        IAgent? preLive,
        long? startSeq,
        CancellationToken cancellationToken)
    {
        var agents = _ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        var persistent = _ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        var bus = _ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);

        var liveAgent = preLive ?? ResolveLiveAgent(record, agents);
        startSeq ??= liveAgent?.Session.Seq;

        var sender = new MessagePrincipal(
            PrincipalKind.Agent,
            $"a2a:{context.ContextId}",
            DisplayName: "a2a-client",
            ChannelId: "a2a");

        if (bus is not null)
        {
            var envelope = new AgentEnvelope(
                EnvelopeId: $"a2a-{context.TaskId}",
                TargetAgentId: record.AgentId,
                TargetSessionId: liveAgent?.Id ?? record.TargetSessionId,
                Sender: sender,
                TrustLevel: MessageTrustLevel.ExternalAgent,
                Intent: AgentMessageIntent.Task,
                Body: text,
                CorrelationId: context.TaskId,
                IdempotencyKey: $"a2a:{context.TaskId}",
                CreatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                WakeIfSuspended: true);
            var delivery = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            if (delivery.Status == AgentDeliveryStatus.Rejected)
                return (null, 0, null, delivery.Reason ?? "inbound A2A message was rejected");

            var deliveredAgent = (delivery.DeliveredSessionId is { } deliveredId ? agents?.Get(deliveredId) : null)
                ?? ResolveLiveAgent(record, agents);
            if (deliveredAgent is null && persistent is not null)
            {
                deliveredAgent = await persistent.WakeAsync(record.AgentId, cancellationToken).ConfigureAwait(false);
                _ = await bus.FlushOfflineAsync(record.AgentId, cancellationToken).ConfigureAwait(false);
            }
            if (deliveredAgent is null)
                return (null, 0, null, $"target agent \"{record.AgentId}\" could not be woken");

            if (!ReferenceEquals(deliveredAgent, preLive))
                startSeq = null;
            record.Agent = deliveredAgent;
            record.TargetSessionId = deliveredAgent.Id;
            var effectiveStartSeq = startSeq ?? ResolveInjectedStartSeq(deliveredAgent.Session, context.TaskId, preLive?.Session.Seq);
            var queuedMessageId = delivery.DeliveredMessageId
                ?? ResolveQueuedMessageId(deliveredAgent.Session, effectiveStartSeq, context.TaskId);
            return (deliveredAgent, effectiveStartSeq, queuedMessageId, null);
        }

        if (liveAgent is null && persistent is not null)
        {
            liveAgent = await persistent.WakeAsync(record.AgentId, cancellationToken).ConfigureAwait(false);
            startSeq = liveAgent.Session.Seq;
        }
        if (liveAgent is null)
            return (null, 0, null, $"target agent \"{record.AgentId}\" is not live");

        record.Agent = liveAgent;
        record.TargetSessionId = liveAgent.Id;
        var attribution = new MessageAttribution(
            sender,
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task,
            EnvelopeId: $"a2a-{context.TaskId}",
            CorrelationId: context.TaskId);
        var userMessage = MessageFactory.CreateUserText(text);
        if (liveAgent is AgentLoopAgent loopAgent)
            loopAgent.SetMessageAttribution(userMessage.Id, attribution);
        var seqBeforeSend = startSeq ?? liveAgent.Session.Seq;
        liveAgent.Followup(userMessage);
        return (liveAgent, seqBeforeSend, userMessage.Id, null);
    }

    private void CancelTaskMessage(TaskExecution taskState)
    {
        IAgent? agent;
        MessageId? queuedId;
        bool ownsActiveTurn;
        lock (_gate)
        {
            agent = taskState.Agent;
            queuedId = taskState.QueuedMessageId;
            ownsActiveTurn = taskState.OwnsActiveTurn;
        }
        CancelResolvedMessage(agent, queuedId, ownsActiveTurn);
    }

    private static void CancelResolvedMessage(IAgent? agent, MessageId? queuedId, bool ownsActiveTurn)
    {
        if (agent is null)
            return;
        if (queuedId is { } id && agent is AgentLoopAgent loop)
        {
            loop.CancelMessage(id, new AgentCancelCause.User(), keepInbox: true);
            return;
        }
        if (ownsActiveTurn)
            agent.Cancel(new AgentCancelCause.User(), keepInbox: true);
    }

    private async Task<int> TrackAndWaitTurnAsync(
        IAgent agent,
        TaskExecution taskState,
        long startSeq,
        MessageId? queuedMessageId,
        CancellationToken cancellationToken)
    {
        var turnDone = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateLock = new Lock();
        int? activeTurn = null;
        int? claimedTurn = null;
        var ended = false;
        var lastScannedSeq = startSeq - 1;

        void ClaimTurn(int turn)
        {
            if (ended)
                return;
            claimedTurn ??= turn;
            lock (_gate)
            {
                taskState.ClaimedTurn = claimedTurn;
                taskState.OwnsActiveTurn = true;
            }
        }

        void ProcessEvent(SessionEvent sessionEvent)
        {
            switch (sessionEvent.Data)
            {
                case TurnStartPayload turnStart:
                    activeTurn = turnStart.Turn;
                    if (queuedMessageId is null && claimedTurn is null)
                        ClaimTurn(turnStart.Turn);
                    break;
                case UserMessagePayload userMessage when queuedMessageId is { } qid && userMessage.Message.Id == qid:
                    if (activeTurn is { } turn)
                        ClaimTurn(turn);
                    break;
                case TurnEndPayload turnEnd:
                    if (claimedTurn == turnEnd.Turn)
                    {
                        ended = true;
                        lock (_gate)
                            taskState.OwnsActiveTurn = false;
                        turnDone.TrySetResult(turnEnd.Turn);
                    }
                    if (activeTurn == turnEnd.Turn)
                        activeTurn = null;
                    break;
            }
        }

        void OnSessionAppended(Session _, SessionEvent sessionEvent)
        {
            lock (stateLock)
            {
                if (sessionEvent.Seq <= lastScannedSeq)
                    return;
                lastScannedSeq = sessionEvent.Seq;
                ProcessEvent(sessionEvent);
            }
        }

        var offClaimed = agent.Ctx.On<AgentInboxClaimedNotification>(notification =>
        {
            if (!ReferenceEquals(notification.Agent, agent) || queuedMessageId is not { } qid || notification.Message.Id != qid)
                return;
            lock (stateLock)
                ClaimTurn(notification.Turn);
        });
        agent.Session.Appended += OnSessionAppended;
        try
        {
            lock (stateLock)
            {
                foreach (var sessionEvent in agent.Session.SnapshotEvents(startSeq))
                {
                    if (sessionEvent.Seq <= lastScannedSeq)
                        continue;
                    lastScannedSeq = sessionEvent.Seq;
                    ProcessEvent(sessionEvent);
                }
                if (!ended && claimedTurn is null && activeTurn is { } runningTurn
                    && queuedMessageId is { } qid && agent is AgentLoopAgent loop
                    && !IsMessagePendingInInbox(loop.Inbox, qid)
                    && !cancellationToken.IsCancellationRequested)
                {
                    ClaimTurn(runningTurn);
                }
            }
            return await turnDone.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            agent.Session.Appended -= OnSessionAppended;
            offClaimed();
        }
    }

    private static bool IsMessagePendingInInbox(Inbox inbox, MessageId messageId)
        => inbox.SnapshotPending().Any(message => message.Id == messageId);

    private static MessageId? ResolveQueuedMessageId(Session session, long startSeq, string taskId)
    {
        var envelopeId = $"a2a-{taskId}";
        var events = session.SnapshotEvents(startSeq);
        foreach (var sessionEvent in events)
        {
            if (sessionEvent.Data is InboxSplicePayload { Inserted.Count: > 0, Attributions: { Count: > 0 } attributions } splice)
            {
                foreach (var message in splice.Inserted)
                {
                    if (attributions.TryGetValue(message.Id.Value, out var attr)
                        && string.Equals(attr.EnvelopeId, envelopeId, StringComparison.Ordinal))
                    {
                        return message.Id;
                    }
                }
            }
        }
        var seenEnvelope = false;
        foreach (var sessionEvent in events)
        {
            if (sessionEvent.Data is AgentEnvelopePayload payload && payload.Envelope.EnvelopeId == envelopeId)
            {
                seenEnvelope = true;
                continue;
            }
            if (seenEnvelope && sessionEvent.Data is InboxSplicePayload { Inserted.Count: > 0 } splice)
                return splice.Inserted[0].Id;
        }
        foreach (var sessionEvent in events)
        {
            if (sessionEvent.Data is InboxSplicePayload { Inserted.Count: > 0 } splice)
                return splice.Inserted[0].Id;
        }
        return null;
    }

    private IAgent? ResolveLiveAgent(SessionRecord record, AgentRegistry? agents)
    {
        if (agents is null)
            return record.Agent;
        if (record.Agent is { } current && agents.Get(current.Id) is { } liveCurrent)
            return liveCurrent;
        return AgentTargetResolver.ResolveLiveAgent(_ctx, record.AgentId, record.TargetSessionId);
    }

    private static long ResolveInjectedStartSeq(Session session, string taskId, long? minSeq = null)
    {
        var envelopeId = $"a2a-{taskId}";
        var events = minSeq is { } floor ? session.SnapshotEvents(floor) : session.ResidentEvents();
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Data is AgentEnvelopePayload payload && payload.Envelope.EnvelopeId == envelopeId)
                return events[i].Seq;
        }
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Data is InboxSplicePayload { Attributions: { Count: > 0 } attributions }
                && attributions.Values.Any(attr => string.Equals(attr.EnvelopeId, envelopeId, StringComparison.Ordinal)))
                return events[i].Seq;
        }
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].Data is TurnStartPayload)
                return events[i].Seq;
        }
        return minSeq ?? session.ResidentFrom;
    }

    private string Cwd()
        => (_ctx.GetProp("harnessOptions") as HarnessOptions)?.Cwd ?? Directory.GetCurrentDirectory();

    private static (string? Text, string? Error, bool Canceled) CollectOutcome(IAgent agent, long startSeq, int claimedTurn)
    {
        var events = agent.Session.SnapshotEvents(startSeq);
        TurnEndReason? reason = null;
        var text = new StringBuilder();
        foreach (var sessionEvent in events)
        {
            switch (sessionEvent.Data)
            {
                case TurnEndPayload turnEnd when turnEnd.Turn == claimedTurn:
                    reason = turnEnd.Reason;
                    break;
                case AssistantMessagePayload assistant when assistant.Turn == claimedTurn:
                    foreach (var block in assistant.Message.Content.OfType<TextBlock>())
                        text.Append(block.Text);
                    break;
            }
        }
        var (outcome, _) = AgentTurnOutcomeReader.ClassifyTurnEnd(reason, includeStatusErrorText: false);
        if (outcome == AgentExecutionOutcome.Cancelled)
            return (null, null, true);
        if (outcome != AgentExecutionOutcome.Completed)
            return (null, $"turn ended without completion ({reason?.ToString() ?? "no turn end"})", false);
        return (text.ToString(), null, false);
    }

    private static A2AMessage AgentMessage(string text)
        => new()
        {
            Role = A2ARole.Agent,
            MessageId = Guid.NewGuid().ToString("N"),
            Parts = [A2APart.FromText(text)],
        };

    private sealed class BoundedSet<T>(int maxEntries) where T : notnull
    {
        private readonly Dictionary<T, LinkedListNode<T>> _nodes = [];
        private readonly LinkedList<T> _order = [];

        public void Add(T item)
        {
            if (_nodes.ContainsKey(item))
                return;
            if (_order.Count >= maxEntries && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _nodes.Remove(oldest.Value);
            }
            _nodes[item] = _order.AddLast(item);
        }

        public bool Remove(T item)
        {
            if (!_nodes.Remove(item, out var node))
                return false;
            _order.Remove(node);
            return true;
        }

        public void Clear()
        {
            _nodes.Clear();
            _order.Clear();
        }
    }
}
