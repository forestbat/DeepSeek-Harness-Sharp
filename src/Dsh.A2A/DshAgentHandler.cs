using A2A;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Microsoft.Extensions.Caching.Memory;
using A2AMessage = A2A.Message;
using A2APart = A2A.Part;
using A2ARole = A2A.Role;

namespace Dsh.A2A;

/**
 * DSH 侧 A2A agent 处理器: 把 SDK 的 IAgentHandler 桥到 AgentRegistry/IPersistentAgentManager/IAgentMessageBus。
 * 仅允许续接由本处理器建立的 contextId 会话, 拒绝未知或客户端伪造的 contextId。
 */
public sealed class DshAgentHandler(Context ctx, string? provider = null, string? model = null)
    : IAgentHandler, IDisposable
{
    private const int MaxPreCanceledTasks = 1024;
    private const int MaxTrackedSessions = 512;

    private sealed class SessionRecord
    {
        public required AgentId AgentId { get; init; }
        public SessionId? TargetSessionId { get; set; }
        public AgentHandle? Handle { get; init; }
        public IAgent? Agent { get; set; }
        public bool Owned { get; init; }
        public long LastUsedTicks { get; set; } = Environment.TickCount64;
        public int ActiveCalls { get; set; }
        public bool Disposed { get; set; }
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
    private static readonly MemoryCacheEntryOptions PreCanceledEntryOptions = new() { Size = 1 };
    private readonly Dictionary<string, SessionRecord> _sessions = [];
    /** task id -> 任务执行隔离状态: 取消只停本任务, 等待与结果采集只认本任务认领的 turn。 */
    private readonly Dictionary<string, TaskExecution> _byTask = [];
    private readonly MemoryCache _preCanceledTasks = new(new MemoryCacheOptions { SizeLimit = MaxPreCanceledTasks });
    private readonly Lock _gate = new();
    private bool _disposed;

    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        try
        {
            var taskState = new TaskExecution();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, taskState.Cts.Token);
            var linkedToken = linkedCts.Token;
            bool preCanceled;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                preCanceled = _preCanceledTasks.TryGetValue(context.TaskId, out _);
                if (preCanceled)
                {
                    _preCanceledTasks.Remove(context.TaskId);
                    taskState.CancelRequested = true;
                    taskState.Cts.Cancel();
                }
                _byTask[context.TaskId] = taskState;
            }
            try
            {
                if (preCanceled || linkedToken.IsCancellationRequested)
                    throw new OperationCanceledException(linkedToken);

                var (record, text) = await ResolveSessionAndTextAsync(context, linkedToken).ConfigureAwait(false);
                try
                {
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
                            CancelLockedTask(taskState);
                            throw new OperationCanceledException(linkedToken);
                        }

                        var claimedTurn = await TrackAndWaitTurnAsync(
                            agent!, taskState, effectiveStartSeq, queuedMessageId, linkedToken).ConfigureAwait(false);
                        var turn = AgentTurnOutcomeReader.ReadEventsTurnOutcome(agent!.Session.SnapshotEvents(effectiveStartSeq), claimedTurn);
                        var (outcomeKind, _) = AgentTurnOutcomeReader.ClassifyTurnEnd(turn.Reason, includeStatusErrorText: false);
                        if (outcomeKind == AgentExecutionOutcome.Cancelled)
                        {
                            await updater.CancelAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
                            return;
                        }
                        if (outcomeKind != AgentExecutionOutcome.Completed)
                        {
                            await updater.FailAsync(
                                AgentMessage($"turn ended without completion ({turn.Reason?.ToString() ?? "no turn end"})"),
                                cancellationToken: linkedToken).ConfigureAwait(false);
                            return;
                        }
                        await updater.CompleteAsync(
                            turn.Output is { Length: > 0 } final ? AgentMessage(final) : null,
                            cancellationToken: linkedToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        record.Gate.Release();
                    }
                }
                finally
                {
                    ReleaseSessionCall(record);
                }
            }
            catch (OperationCanceledException)
            {
                CancelLockedTask(taskState);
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
        lock (_gate)
        {
            if (!_byTask.TryGetValue(taskId, out taskState))
                return false;
            taskState.CancelRequested = true;
            taskState.Cts.Cancel();
        }
        CancelLockedTask(taskState);
        return true;
    }

    public async Task CancelAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        if (!CancelAgentForTask(context.TaskId)
            && context.Task?.Status.State is not (TaskState.Completed or TaskState.Failed or TaskState.Canceled or TaskState.Rejected))
        {
            lock (_gate)
            {
                if (!_disposed)
                    _preCanceledTasks.Set(context.TaskId, (byte)0, PreCanceledEntryOptions);
            }
        }
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.CancelAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        List<SessionRecord> recordsToDispose;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            recordsToDispose = [];
            foreach (var record in _sessions.Values)
            {
                if (record.ActiveCalls == 0)
                    recordsToDispose.Add(record);
                else
                {
                    record.Disposed = true;
                    if (record.Owned && record.Handle is not null)
                    {
                        record.Agent?.Cancel(new AgentCancelCause.Disposed());
                        record.Handle.Dispose.Dispose();
                    }
                }
            }
            _sessions.Clear();
            _byTask.Clear();
        }
        _preCanceledTasks.Dispose();
        foreach (var record in recordsToDispose)
        {
            if (record.Owned && record.Handle is not null)
            {
                record.Agent?.Cancel(new AgentCancelCause.Disposed());
                record.Handle.Dispose.Dispose();
            }
            record.Gate.Dispose();
        }
    }

    private async Task<(SessionRecord Record, string Text)> ResolveSessionAndTextAsync(
        RequestContext context,
        CancellationToken cancellationToken)
    {
        var requestedContextId = A2aContextMapping.NormalizeContextId(context.IncomingMessage?.ContextId);
        var lookupContextId = requestedContextId ?? context.ContextId;

        lock (_gate)
        {
            if (_sessions.TryGetValue(lookupContextId, out var existing))
            {
                var existingText = ExtractIncomingTextOrThrow(context);
                existing.LastUsedTicks = Environment.TickCount64;
                existing.ActiveCalls++;
                return (existing, existingText);
            }
        }

        if (context.IsContinuation || context.ClientProvidedContextId || requestedContextId is not null)
            throw new A2AException($"unknown contextId: {lookupContextId}", A2AErrorCode.InvalidParams);

        var text = ExtractIncomingTextOrThrow(context);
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
            ActiveCalls = 1,
        };
        SessionRecord? evictedCreated = null;
        lock (_gate)
        {
            if (_sessions.TryGetValue(context.ContextId, out var raced))
            {
                handle.Dispose.Dispose();
                raced.LastUsedTicks = Environment.TickCount64;
                raced.ActiveCalls++;
                return (raced, text);
            }
            evictedCreated = EvictIdleSessionIfFullLocked();
            _sessions[context.ContextId] = created;
        }
        DisposeEvictedRecord(evictedCreated);
        return (created, text);
    }

    private static string ExtractIncomingTextOrThrow(RequestContext context)
    {
        var text = context.IncomingMessage is null ? null : context.UserText;
        if (string.IsNullOrEmpty(text))
            throw new A2AException("message has no text parts", A2AErrorCode.ContentTypeNotSupported);
        return text;
    }

    private void ReleaseSessionCall(SessionRecord record)
    {
        bool disposeGate;
        lock (_gate)
        {
            if (record.ActiveCalls > 0)
                record.ActiveCalls--;
            disposeGate = record.Disposed && record.ActiveCalls == 0;
        }
        if (disposeGate)
            record.Gate.Dispose();
    }

    private SessionRecord? EvictIdleSessionIfFullLocked()
    {
        if (_sessions.Count < MaxTrackedSessions)
            return null;
        string? oldestKey = null;
        SessionRecord? oldestRecord = null;
        foreach (var (key, record) in _sessions)
        {
            if (record.ActiveCalls > 0 || record.Gate.CurrentCount == 0)
                continue;
            if (record.Agent is { Status: AgentStatus.Running } || HasActiveTaskLocked(record.Agent))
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

    private bool HasActiveTaskLocked(IAgent? agent)
        => agent is not null && _byTask.Values.Any(task => ReferenceEquals(task.Agent, agent));

    private static void DisposeEvictedRecord(SessionRecord? record)
    {
        if (record is null)
            return;
        if (record.Owned && record.Handle is not null && record.Agent is not { Status: AgentStatus.Running })
            record.Handle.Dispose.Dispose();
        if (record.ActiveCalls == 0)
            record.Gate.Dispose();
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
            var (effectiveStartSeq, queuedMessageId) = ResolveInjectedTurnInfo(
                deliveredAgent.Session,
                context.TaskId,
                startSeq,
                delivery.DeliveredMessageId);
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

    private void CancelLockedTask(TaskExecution taskState)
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

    private static (long StartSeq, MessageId? QueuedMessageId) ResolveInjectedTurnInfo(
        Session session,
        string taskId,
        long? knownStartSeq,
        MessageId? deliveredMessageId)
    {
        if (knownStartSeq is { } knownSeq && deliveredMessageId is not null)
            return (knownSeq, deliveredMessageId);

        var envelopeId = $"a2a-{taskId}";
        var floor = knownStartSeq ?? session.ResidentFrom;
        var events = session.SnapshotEvents(floor);

        long? envelopeSeq = null;
        long? attributedSpliceSeq = null;
        long? lastTurnStartSeq = null;
        var seenEnvelope = false;
        MessageId? firstAttributedSinceFloor = null;
        MessageId? attributedAfterLastEnvelope = null;
        MessageId? latestAttributedMessageId = null;
        MessageId? afterAnyEnvelopeSinceFloor = null;
        MessageId? afterLastEnvelopeId = null;
        MessageId? firstSpliceSinceFloor = null;
        MessageId? firstSpliceAfterLastTurnStart = null;

        foreach (var evt in events)
        {
            switch (evt.Data)
            {
                case AgentEnvelopePayload payload
                    when string.Equals(payload.Envelope.EnvelopeId, envelopeId, StringComparison.Ordinal):
                    envelopeSeq = evt.Seq;
                    seenEnvelope = true;
                    afterLastEnvelopeId = null;
                    attributedAfterLastEnvelope = null;
                    break;
                case TurnStartPayload:
                    lastTurnStartSeq = evt.Seq;
                    firstSpliceAfterLastTurnStart = null;
                    break;
                case InboxSplicePayload { Inserted.Count: > 0 } splice:
                    firstSpliceSinceFloor ??= splice.Inserted[0].Id;
                    firstSpliceAfterLastTurnStart ??= splice.Inserted[0].Id;
                    if (seenEnvelope)
                    {
                        afterAnyEnvelopeSinceFloor ??= splice.Inserted[0].Id;
                        afterLastEnvelopeId ??= splice.Inserted[0].Id;
                    }
                    if (FindAttributedMessageId(splice, envelopeId) is { } matchedId)
                    {
                        attributedSpliceSeq = evt.Seq;
                        latestAttributedMessageId = matchedId;
                        firstAttributedSinceFloor ??= matchedId;
                        if (seenEnvelope)
                            attributedAfterLastEnvelope ??= matchedId;
                    }
                    break;
            }
        }

        if (knownStartSeq is { } fixedStart)
        {
            var resolvedId = deliveredMessageId
                ?? firstAttributedSinceFloor
                ?? afterAnyEnvelopeSinceFloor
                ?? firstSpliceSinceFloor;
            return (fixedStart, resolvedId);
        }

        if (envelopeSeq is { } envSeq)
            return (envSeq, deliveredMessageId ?? attributedAfterLastEnvelope ?? afterLastEnvelopeId);
        if (attributedSpliceSeq is { } attrSeq)
            return (attrSeq, deliveredMessageId ?? latestAttributedMessageId);
        if (lastTurnStartSeq is { } turnSeq)
            return (turnSeq, deliveredMessageId ?? firstSpliceAfterLastTurnStart);
        return (floor, deliveredMessageId ?? firstSpliceSinceFloor);
    }

    private static MessageId? FindAttributedMessageId(InboxSplicePayload splice, string envelopeId)
    {
        if (splice.Attributions is not { Count: > 0 } attributions)
            return null;
        foreach (var message in splice.Inserted)
        {
            if (attributions.TryGetValue(message.Id.Value, out var attr)
                && string.Equals(attr.EnvelopeId, envelopeId, StringComparison.Ordinal))
            {
                return message.Id;
            }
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

    private string Cwd()
        => (_ctx.GetProp("harnessOptions") as HarnessOptions)?.Cwd ?? Directory.GetCurrentDirectory();

    private static A2AMessage AgentMessage(string text)
        => new()
        {
            Role = A2ARole.Agent,
            MessageId = Guid.NewGuid().ToString("N"),
            Parts = [A2APart.FromText(text)],
        };
}
