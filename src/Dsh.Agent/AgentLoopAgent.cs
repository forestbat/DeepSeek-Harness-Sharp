using System.Collections.Concurrent;
using System.Text.Json;
using Dsh.Runtime;
using Dsh.Llm;
using Message = Dsh.Llm.Message;
using Dsh.Core;

namespace Dsh.Agent;

public sealed class AgentLoopAgent : IAgent, IDisposable
{
    /** 日志分类名: 取消与回合结算行都挂在这里, 便于 grep 出"谁停了谁"。 */
    private const string LogName = "agent";

    private abstract class Phase
    {
        public sealed class Idle : Phase
        {
            public int LastTurn { get; set; }
        }

        public sealed class Maintenance : Phase
        {
            public CancellationTokenSource Abort { get; } = new();
            public int LastTurn { get; set; }
            public bool WakeRequested { get; set; }

            /** 谁取消了这段工作; 首个取消者决定它, 后续取消不覆盖(第一个才是真正让它停下来的人)。 */
            public AgentCancelCause? Cause { get; set; }
        }

        public sealed class Running : Phase
        {
            public CancellationTokenSource Abort { get; set; } = new();
            public int Turn { get; set; }
            public int Step { get; set; }
            public bool WakeRequested { get; set; }
            public HashSet<MessageId> ClaimedMessages { get; } = [];
            public int ClaimingInFlight;

            /** 谁取消了这一回合; 结算时据此写 TurnEndPayload, 而不是一律当成用户按停。 */
            public AgentCancelCause? Cause { get; set; }
        }
    }

    public enum StepOutcome
    {
        Completed,
        MaxTokens,
    }

    private readonly Context _loopCtx;
    private readonly Lock _phaseGate = new();
    private Phase _phase;
    private Task _activityDone = Task.CompletedTask;
    private bool _requestHeaderLogged;
    private bool _incompleteToolHistoryWarned;
    private int? _requestSurfaceGeneration;
    private readonly RuntimeContextProjection _runtimeContext;
    private readonly SystemPromptProjection _systemPrompt;
    private readonly ConcurrentDictionary<MessageId, MessageAttribution> _attributions = [];
    private volatile MessageAttribution? _activeTurnAttribution;
    private readonly Action<Session, SessionEvent> _onSessionAppended;
    private readonly ReferencedPluginsProjection _referencedPlugins;

    public MessageAttribution? ActiveTurnAttribution => _activeTurnAttribution;
    private PromptAssembly? _pendingAssembly;
    private string? _pendingReminder;
    private string? _lastDynamicText;
    private IReadOnlyList<AssembledSection>? _lastSections;

    /** in-history 路由下单次追加进历史的段文本上限; 超过就重发整份 prompt 重建基线。 */
    private const int MaxInlinePromptUpdateChars = 16000;

    /** 按停之后留给在途工具自己收尾的时间: 理会取消信号的工具(杀进程、撤请求)都在这之内返回。 */
    private static readonly TimeSpan CancelGrace = TimeSpan.FromMilliseconds(500);

    public AgentLoopAgent(
        Context loopCtx,
        SessionId id,
        AgentOptions options,
        Session session,
        Func<Session, int> lastTurnOf,
        AgentId? agentId = null)
    {
        _loopCtx = loopCtx;
        Id = id;
        AgentId = agentId ?? session.Header.AgentId ?? AgentId.FromSession(id);
        Options = options;
        Session = session;
        Dispatch = new AgentEventDispatch(loopCtx, this);
        ScopeKey = new ScopeKey();
        Ctx = DshScope.CreateScope(loopCtx, ScopeKey).Extend((AgentContextKey, this));
        Inbox = new Inbox(session, new InboxNotifications
        {
            Inserted = message => Dispatch.Emit(new AgentInboxInsertedNotification(this, message)),
            Discarded = message => Dispatch.Emit(new AgentInboxDiscardedNotification(this, message)),
            Claimed = (message, turn) => Dispatch.Emit(new AgentInboxClaimedNotification(this, message, turn)),
        });
        _phase = new Phase.Idle { LastTurn = lastTurnOf(session) };
        _runtimeContext = new RuntimeContextProjection(Ctx, session);
        _systemPrompt = new SystemPromptProjection(session);
        _onSessionAppended = OnSessionAppended;
        session.Appended += _onSessionAppended;
        _referencedPlugins = new ReferencedPluginsProjection(Ctx);
        SessionWorkingDirectory.TrackLinkedWorktree(session, ScopeKey);
    }

    internal static readonly object AgentContextKey = new();

    /** 退订本 agent 挂在共享事件表上的投影;会话本身的释放由持有者(AgentLoop / 子代理 run)决定。 */
    public void Dispose()
    {
        Session.Appended -= _onSessionAppended;
        Inbox.Dispose();
        _referencedPlugins.Dispose();
        _runtimeContext.Dispose();
        SessionWorkingDirectory.UntrackLinkedWorktree(Session, ScopeKey);
    }

    public SessionId Id { get; }
    public AgentId AgentId { get; }
    public AgentOptions Options { get; }
    public Session Session { get; }
    public ScopeKey ScopeKey { get; }
    public Context Ctx { get; }
    public Inbox Inbox { get; }
    public AgentEventDispatch Dispatch { get; }

    public AgentStatus Status => Volatile.Read(ref _phase) is Phase.Running ? AgentStatus.Running : AgentStatus.Idle;

    private (bool Changed, AgentStatus Current) SetPhaseLocked(Phase next)
    {
        var previousStatus = _phase is Phase.Running ? AgentStatus.Running : AgentStatus.Idle;
        Volatile.Write(ref _phase, next);
        var currentStatus = next is Phase.Running ? AgentStatus.Running : AgentStatus.Idle;
        return (currentStatus != previousStatus, currentStatus);
    }

    private void EmitStatusIfChanged((bool Changed, AgentStatus Current) transition)
    {
        if (transition.Changed)
            Dispatch.Emit(new AgentStatusNotification(this, transition.Current));
    }

    private static CancellationTokenSource? PhaseAbort(Phase phase) => phase switch
    {
        Phase.Maintenance maintenance => maintenance.Abort,
        Phase.Running running => running.Abort,
        _ => null,
    };

    public void SetMessageAttribution(MessageId messageId, MessageAttribution attribution)
    {
        ArgumentNullException.ThrowIfNull(attribution);
        _attributions[messageId] = attribution;
    }

    private MessageAttribution? PeekPendingAttribution()
    {
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) as AgentMessageBus;
        return Inbox.FindFirstPending(candidate =>
        {
            if (_attributions.TryGetValue(candidate.Id, out var local))
                return local;
            if (Inbox.PeekAttribution(candidate.Id) is { } inboxAttr)
                return inboxAttr;
            return bus?.PeekAttribution(candidate.Id);
        });
    }

    private MessageAttribution? TakeStepAttribution(IReadOnlyList<UserMessage> messages)
    {
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) as AgentMessageBus;
        MessageAttribution? selected = null;
        foreach (var message in messages)
        {
            var inboxAttr = Inbox.TakeAttribution(message.Id);
            var busAttr = bus?.TakeAttribution(message.Id);
            var found = _attributions.TryRemove(message.Id, out var local)
                ? local
                : inboxAttr ?? busAttr;
            if (found is null)
                continue;
            if (selected is null || found.TrustLevel.IsAtLeastAsRestrictiveAs(selected.TrustLevel))
                selected = found;
        }
        return selected;
    }

    private void OnSessionAppended(Session session, SessionEvent sessionEvent)
    {
        if (sessionEvent.Type == "approval/asked")
            _ = PublishRuntimeEventAsync(AgentRuntimeEventKind.ApprovalRequested, $"Approval requested in session {session.Id}", _activeTurnAttribution?.CorrelationId ?? AgentTurnAttribution.Current?.CorrelationId);
    }

    private async Task PublishRuntimeEventAsync(AgentRuntimeEventKind kind, string summary, string? correlationId = null, string? detail = null)
    {
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return;
        try
        {
            var runtimeEvent = new AgentRuntimeEvent(
                $"evt-{Guid.NewGuid():N}",
                AgentId,
                Id,
                kind,
                summary,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                correlationId,
                detail);
            await bus.PublishEventAsync(runtimeEvent).ConfigureAwait(false);
        }
        catch
        {
            // Runtime telemetry/notifications must not break the agent turn lifecycle.
        }
    }

    public void Send(UserMessage message, string target, bool wakeup)
    {
        var wakingAfterAbort = false;
        if (wakeup)
        {
            lock (_phaseGate)
                wakingAfterAbort = _phase is not Phase.Idle && PhaseAbort(_phase)?.IsCancellationRequested == true;
        }
        var resolvedTarget = wakingAfterAbort ? InboxTargets.NextTurn : target;
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) as AgentMessageBus;
        var attribution = _attributions.TryGetValue(message.Id, out var local)
            ? local
            : bus?.PeekAttribution(message.Id);
        IReadOnlyDictionary<MessageId, MessageAttribution>? attributions = attribution is not null
            ? new Dictionary<MessageId, MessageAttribution> { [message.Id] = attribution }
            : null;
        Inbox.Splice(resolvedTarget, int.MaxValue, 0, [message], attributions);
        if (wakeup)
            WakeDriver();
    }

    public void Followup(UserMessage message) => Send(message, InboxTargets.NextTurn, true);

    public void Steer(UserMessage message) => Send(message, InboxTargets.NextStep, true);

    public void Inject(UserMessage message) => Send(message, InboxTargets.NextStep, false);

    /**
     * 取消当前工作。cause 必须落到相位上 —— 结算时要用它写 TurnEndPayload;
     * 丢弃它(旧实现)会让"父会话连坐取消"和"用户按停"在日志与界面上一模一样。
     */
    public void Cancel(AgentCancelCause cause, bool keepInbox = false)
    {
        if (!keepInbox)
        {
            // 照常清空待办提示词, 但保住"后台任务已完成"的通知: 它是按停之后用户最需要看到的结果。
            Inbox.Clear(BackgroundResultNotice.IsNotice);
        }
        Phase phase;
        CancellationTokenSource? abort = null;
        lock (_phaseGate)
        {
            phase = _phase;
            if (!keepInbox)
            {
                switch (phase)
                {
                    case Phase.Maintenance maintenance:
                        maintenance.WakeRequested = false;
                        break;
                    case Phase.Running running:
                        running.WakeRequested = false;
                        break;
                }
            }
            // 首个取消者决定原因: 后续取消(例如父会话连带取消)不覆盖, 否则真正让人停手的那一方会被掩盖。
            switch (phase)
            {
                case Phase.Maintenance maintenance:
                    maintenance.Cause ??= cause;
                    abort = maintenance.Abort;
                    break;
                case Phase.Running running:
                    running.Cause ??= cause;
                    abort = running.Abort;
                    break;
            }
        }
        if (abort is not null)
        {
            try { abort.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        Ctx.LoggerFor(LogName).Info($"cancel: agent={Id} phase={Describe(phase)} cause={cause.Kind}");
    }

    /** Removes a specific pending message from the inbox or aborts only the active turn that claimed it. */
    public bool CancelMessage(MessageId messageId, AgentCancelCause cause, bool keepInbox = true)
    {
        _ = keepInbox;
        while (true)
        {
            if (Inbox.Remove(messageId))
                return true;
            Phase.Running? toCancel = null;
            CancellationTokenSource? abort = null;
            var retryDuringClaim = false;
            lock (_phaseGate)
            {
                if (_phase is not Phase.Running running)
                    return false;
                if (running.ClaimedMessages.Contains(messageId))
                {
                    running.Cause ??= cause;
                    abort = running.Abort;
                    toCancel = running;
                }
                else if (Volatile.Read(ref running.ClaimingInFlight) > 0)
                {
                    retryDuringClaim = true;
                }
            }
            if (toCancel is not null)
            {
                try { abort?.Cancel(); }
                catch (ObjectDisposedException) { }
                Ctx.LoggerFor(LogName).Info($"cancel-message: agent={Id} message={messageId} phase={Describe(toCancel)} cause={cause.Kind}");
                return true;
            }
            if (!retryDuringClaim)
                return false;
            Thread.SpinWait(1);
        }
    }

    private static string Describe(Phase phase) => phase switch
    {
        Phase.Running running => $"running(turn={running.Turn})",
        Phase.Maintenance => "maintenance",
        _ => "idle",
    };

    /** 回合结束的原因写进日志: 区分"谁取消的"和"结算点抛错", 这是排查连坐/误停的唯一线索。 */
    private void LogTurnEnd(int turn, TurnEndReason reason)
    {
        var tag = reason switch
        {
            TurnEndReason.Aborted aborted => $"aborted(handle={aborted.Reason.Kind})",
            // 带上原因: 只打 code 时, 未归类的上游错误(detail=UNKNOWN)事后完全看不出是网关的什么错。
            TurnEndReason.Error error => $"failed(handle=scheduler, code={error.Failure.Code}, detail={error.Failure.Message})",
            TurnEndReason.Blocked => "blocked",
            TurnEndReason.MaxTokens => "max-tokens",
            _ => "completed",
        };
        Ctx.LoggerFor(LogName).Info($"turn-end: agent={Id} turn={turn} {tag}");
    }

    public async Task<T> RunMaintenance<T>(Func<CancellationToken, Task<T>> job)
    {
        Phase.Maintenance maintenance;
        TaskCompletionSource done;
        (bool Changed, AgentStatus Current) startTransition;
        lock (_phaseGate)
        {
            if (_phase is not Phase.Idle idle)
                throw new InvalidOperationException($"agent \"{Id}\" already has active work");
            maintenance = new Phase.Maintenance { LastTurn = idle.LastTurn };
            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _activityDone, done.Task);
            startTransition = SetPhaseLocked(maintenance);
        }
        EmitStatusIfChanged(startTransition);
        try
        {
            return await job(maintenance.Abort.Token);
        }
        finally
        {
            bool wakeRequested;
            (bool Changed, AgentStatus Current) endTransition;
            lock (_phaseGate)
            {
                wakeRequested = maintenance.WakeRequested;
                endTransition = SetPhaseLocked(new Phase.Idle { LastTurn = maintenance.LastTurn });
            }
            EmitStatusIfChanged(endTransition);
            if (wakeRequested && Inbox.HasPending)
                WakeDriver();
            done.SetResult();
        }
    }

    /**
     * 叫醒驱动。回合在跑时只记下唤醒请求, 由回合收尾时决定要不要再开一回合。
     *
     * 必须记: 一条消息可能落在"本回合最后一次看待办的检查"之后, 回合随即收尾进 idle;
     * 不记这个请求, 那条消息就永远停在队列里, 界面只能一直显示"已排队"。
     */
    private void WakeDriver()
    {
        Phase.Running running;
        TaskCompletionSource done;
        (bool Changed, AgentStatus Current) transition;
        lock (_phaseGate)
        {
            if (_phase is not Phase.Idle idle)
            {
                switch (_phase)
                {
                    case Phase.Maintenance maintenancePhase:
                        maintenancePhase.WakeRequested = true;
                        break;
                    case Phase.Running runningPhase:
                        runningPhase.WakeRequested = true;
                        break;
                }
                return;
            }
            running = new Phase.Running { Turn = idle.LastTurn, Step = 0 };
            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _activityDone, done.Task);
            transition = SetPhaseLocked(running);
        }
        EmitStatusIfChanged(transition);
        Kick(running).ContinueWith(_ => done.SetResult(), TaskContinuationOptions.ExecuteSynchronously);
    }

    public async Task WhenIdle()
    {
        while (true)
        {
            var activity = Volatile.Read(ref _activityDone);
            await activity;
            if (ReferenceEquals(activity, Volatile.Read(ref _activityDone)))
                return;
        }
    }

    private Exception ReportError(Exception error)
    {
        var phase = Volatile.Read(ref _phase);
        var turn = phase switch
        {
            Phase.Running running => running.Turn,
            Phase.Idle idle => idle.LastTurn,
            Phase.Maintenance maintenance => maintenance.LastTurn,
            _ => 0,
        };
        var step = phase is Phase.Running runningStep ? runningStep.Step : 0;
        Dispatch.Emit(new AgentErrorNotification(this, turn, step, error));
        return error;
    }

    private Task Kick(Phase.Running running)
    {
        var agents = _loopCtx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        return agents is null ? KickCore(running) : agents.WithInitiator(this, () => KickCore(running));
    }

    private async Task KickCore(Phase.Running running)
    {
        using var _ = AgentTurnAttribution.Enter(null);
        try
        {
            while (await Turn(running))
            {
            }
        }
        catch
        {
            // Reported failures and cancellation are contained at the driver boundary.
        }
        finally
        {
            bool wakeRequested = false;
            (bool Changed, AgentStatus Current) transition = default;
            var exited = false;
            lock (_phaseGate)
            {
                if (ReferenceEquals(_phase, running))
                {
                    exited = true;
                    wakeRequested = running.WakeRequested;
                    transition = SetPhaseLocked(new Phase.Idle { LastTurn = running.Turn });
                }
            }
            if (exited)
            {
                EmitStatusIfChanged(transition);
                if (wakeRequested && Inbox.HasPending)
                    WakeDriver();
            }
        }
    }

    private async Task<PreStepDecision> PreStep(Phase.Running phase, string target)
    {
        var signal = phase.Abort.Token;
        Interlocked.Increment(ref phase.ClaimingInFlight);
        List<UserMessage> claimed;
        try
        {
            claimed = Inbox.Claim(target, phase.Turn);
            if (claimed.Count > 0)
            {
                lock (_phaseGate)
                {
                    foreach (var message in claimed)
                        phase.ClaimedMessages.Add(message.Id);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref phase.ClaimingInFlight);
        }
        var systemPrompt = _loopCtx.Get<SystemPrompt>(SystemPrompt.ServiceName)
            ?? throw new InvalidOperationException("agent loop requires the systemPrompt service");
        var assembly = await systemPrompt.Assemble(new AssembleContext(ScopeKey, signal, this));
        signal.ThrowIfCancellationRequested();
        _pendingAssembly = assembly;
        var sections = PromptRender.RenderContextSections(assembly);
        var context = _runtimeContext.Project(PromptRender.JoinContextSections(sections), sections);
        var payload = new PreStepPayload(this, claimed, phase.Turn, phase.Step + 1, signal);
        var decision = await Dispatch.Waterfall(
            new AgentPreStepNotification(payload),
            () => new ValueTask<object?>(new PreStepDecision.Enter(
                context is null ? payload.Messages : [.. payload.Messages, context]))) as PreStepDecision;
        signal.ThrowIfCancellationRequested();
        return decision ?? new PreStepDecision.Enter(claimed);
    }

    private async Task<bool> Turn(Phase.Running phase)
    {
        var signal = phase.Abort.Token;
        signal.ThrowIfCancellationRequested();
        var turn = phase.Turn + 1;
        TurnEndReason? turnEnds = null;
        MessageAttribution? activeAttribution = null;
        IDisposable? attributionScope = null;
        try
        {
            Session.Append(new TurnStartPayload(turn));
        }
        catch (Exception error)
        {
            throw ReportError(error);
        }
        phase.Turn = turn;
        var initialAttribution = PeekPendingAttribution();
        _activeTurnAttribution = initialAttribution;
        await PublishRuntimeEventAsync(AgentRuntimeEventKind.TurnStarted, $"Turn {turn} started", initialAttribution?.CorrelationId);
        var target = InboxTargets.NextTurn;
        try
        {
            while (true)
            {
                signal.ThrowIfCancellationRequested();
                var decision = await PreStep(phase, target);
                if (decision is PreStepDecision.Reject)
                {
                    turnEnds = new TurnEndReason.Blocked();
                    return false;
                }
                var enter = (PreStepDecision.Enter)decision;
                if (TakeStepAttribution(enter.Messages) is { } stepAttribution
                    && (activeAttribution is null || stepAttribution.TrustLevel.IsAtLeastAsRestrictiveAs(activeAttribution.TrustLevel)))
                {
                    attributionScope?.Dispose();
                    activeAttribution = stepAttribution;
                    _activeTurnAttribution = activeAttribution;
                    attributionScope = AgentTurnAttribution.Enter(activeAttribution);
                }
                if (turnEnds is not null && enter.Messages.Count == 0)
                    break;
                if (phase.Step == 0 && enter.Messages.Count == 0)
                {
                    turnEnds = new TurnEndReason.Completed();
                    return false;
                }
                signal.ThrowIfCancellationRequested();
                var step = phase.Step + 1;
                Session.Append(new StepStartPayload(turn, step));
                phase.Step = step;
                try
                {
                    CommitSystemPrompt(turn, step, enter.StartsRequestSeries);
                    if (_pendingReminder is { } reminder && enter.Messages.Count > 0)
                    {
                        var targetIndex = LastReminderHostIndex(enter.Messages);
                        var last = enter.Messages[targetIndex];
                        enter.Messages[targetIndex] = last with { Content = [.. last.Content, new TextBlock($"\n\n{reminder}")] };
                        _pendingReminder = null;
                    }
                    foreach (var message in enter.Messages)
                        Session.Append(new UserMessagePayload(message), new SurfaceOp.Append());
                    var stepEnd = await Step(phase, enter.StartsRequestSeries);
                    if (turnEnds is not TurnEndReason.MaxTokens)
                        turnEnds = stepEnd switch
                        {
                            StepOutcome.Completed => new TurnEndReason.Completed(),
                            StepOutcome.MaxTokens => new TurnEndReason.MaxTokens(),
                            _ => null,
                        };
                }
                finally
                {
                    Session.Append(new StepEndPayload(turn, step));
                }
                signal.ThrowIfCancellationRequested();
                if (turnEnds is not null && Inbox.NextStepCount == 0)
                {
                    await Dispatch.Serial(new AgentTurnStoppingNotification(new AgentTurnStoppingPayload(this, turn, signal)));
                    signal.ThrowIfCancellationRequested();
                }
                if (turnEnds is not null && Inbox.NextStepCount == 0)
                    break;
                target = InboxTargets.NextStep;
            }
        }
        catch (Exception error)
        {
            if (signal.IsCancellationRequested)
            {
                // 用相位上记录的真实原因: 父会话连坐、进程销毁、用户按停必须能区分开。
                turnEnds = new TurnEndReason.Aborted(phase.Cause ?? new AgentCancelCause.User());
                throw;
            }
            turnEnds = new TurnEndReason.Error(error is LlmException llm
                ? llm.Failure
                : new LlmFailure(LlmFailureClassifiers.ErrorChain(error), "UNKNOWN"));
            throw ReportError(error);
        }
        finally
        {
            var reason = turnEnds ?? new TurnEndReason.Error(new LlmFailure("turn ended without a reason", "UNKNOWN"));
            try
            {
                Session.Append(new TurnEndPayload(turn, reason));
            }
            catch (Exception error)
            {
                ReportError(error);
            }
            LogTurnEnd(turn, reason);
            var (eventKind, summary, detail) = reason switch
            {
                TurnEndReason.Completed => (AgentRuntimeEventKind.TurnCompleted, $"Turn {turn} completed", (string?)null),
                TurnEndReason.MaxTokens => (AgentRuntimeEventKind.TurnCompleted, $"Turn {turn} reached max tokens", (string?)null),
                TurnEndReason.Error err => (AgentRuntimeEventKind.TurnFailed, $"Turn {turn} failed", err.Failure.Message),
                TurnEndReason.Aborted aborted => (AgentRuntimeEventKind.TurnFailed, $"Turn {turn} aborted", aborted.Reason.Kind),
                TurnEndReason.Blocked => (AgentRuntimeEventKind.TurnFailed, $"Turn {turn} blocked", "blocked"),
                _ => (AgentRuntimeEventKind.TurnFailed, $"Turn {turn} ended", "unknown"),
            };
            await PublishRuntimeEventAsync(eventKind, summary, activeAttribution?.CorrelationId ?? initialAttribution?.CorrelationId, detail);
            _activeTurnAttribution = null;
            attributionScope?.Dispose();
        }
        if (!Inbox.HasPending)
            return false;
        lock (_phaseGate)
        {
            phase.ClaimedMessages.Clear();
            var previousAbort = phase.Abort;
            phase.Abort = new CancellationTokenSource();
            phase.WakeRequested = false;
            phase.Step = 0;
            previousAbort.Dispose();
        }
        return true;
    }

    private async Task<StepOutcome?> Step(Phase.Running phase, bool startsRequestSeries)
    {
        var signal = phase.Abort.Token;
        signal.ThrowIfCancellationRequested();
        var (turn, step) = (phase.Turn, phase.Step);
        var assembly = _pendingAssembly
            ?? throw new InvalidOperationException("agent loop stepped without a prompt assembly");

        var attempts = 0;
        while (true)
        {
            var surfaceGeneration = Session.SurfaceManager.ReplaceGeneration;
            var (request, preparedCall, stats) = await BuildRequest(phase, assembly.Tools, Session.DeriveMessages(), startsRequestSeries, surfaceGeneration, signal);
            startsRequestSeries = false;
            var assembler = new BlockAssembler();
            var chunkSeqs = new List<long>();
            LlmFailure? thrownFailure = null;
            try
            {
                if (preparedCall is not null)
                    LogRequestStats(turn, step, stats);
                var stream = preparedCall is not null
                    ? preparedCall.Stream(request, signal)
                    : throw new InvalidOperationException(
                        $"no LLM adapter is registered for provider \"{request.Provider}\" (providers missing an API key are skipped at startup; see the startup WARN)");
                await foreach (var chunk in stream.WithCancellation(signal))
                {
                    signal.ThrowIfCancellationRequested();
                    chunkSeqs.Add(Session.Append(new AssistantChunkPayload(turn, step, chunk)).Seq);
                    assembler.Push(chunk);
                }
                signal.ThrowIfCancellationRequested();
            }
            catch (LlmException llm) when (!signal.IsCancellationRequested && preparedCall is not null)
            {
                thrownFailure = llm.Failure;
            }
            catch (Exception)
            {
                if (signal.IsCancellationRequested)
                {
                    var content = assembler.InterruptedBlocks();
                    if (content.Count > 0)
                    {
                        Session.Append(new AssistantMessagePayload(
                            turn,
                            step,
                            MessageFactory.CreateAssistantMessage(content, request.Provider, request.Model),
                            assembler.Usage,
                            true), new SurfaceOp.Append(), chunkSeqs);
                    }
                }
                throw;
            }

            var finish = assembler.Finish;
            var failure = thrownFailure ?? FailureOf(finish);
            var blocks = assembler.Blocks();
            if (failure is null && finish is FinishReason.Stop && !HasAnswerContent(blocks))
                failure = new LlmFailure(
                    "model returned a completed response with no content",
                    LlmFailureCodes.EmptyResponse);
            if (failure is not null)
            {
                var action = await Dispatch.Waterfall(
                    new AgentRequestErrorNotification(new AgentRequestErrorPayload(this, turn, step, request.Provider, failure, preparedCall.RetryPolicy, signal)),
                    () => new ValueTask<object?>()) as RequestErrorAction;
                signal.ThrowIfCancellationRequested();
                if (action is RequestErrorAction.Retry)
                {
                    Session.Append(new AssistantAttemptPayload(turn, step, assembler.Usage, failure.Code));
                    continue;
                }
                // waterfall 没有接管时, 按适配器声明的重试策略重试中断/瞬时失败; 中断绝不静默当作完成。
                if (preparedCall.RetryPolicy is ResolvedRetryPolicy.Normal policy
                    && policy.RetryableCodes.Contains(failure.Code)
                    && attempts < policy.MaxRetries)
                {
                    Session.Append(new AssistantAttemptPayload(turn, step, assembler.Usage, failure.Code));
                    var delay = policy.Delay(attempts, failure.ProviderRetryAfterMs);
                    attempts++;
                    Dispatch.Emit(new AgentStreamInterruptedNotification(
                        this,
                        turn,
                        step,
                        request.Provider,
                        failure,
                        attempts,
                        policy.MaxRetries + 1));
                    await Task.Delay(delay, signal);
                    continue;
                }
                // Refusal attempts retain metered billing in assistant/attempt and never write assistant/message into surface history.
                if (failure.Code == LlmFailureCodes.ContentRefused)
                    Session.Append(new AssistantAttemptPayload(turn, step, assembler.Usage, failure.Code));
                else
                    PersistInterrupted(turn, step, request, assembler, chunkSeqs);
                throw new LlmException(new LlmFailure(
                    attempts == 0
                        ? failure.Message
                        : $"response interrupted after {attempts + 1} attempt(s): {failure.Message}",
                    failure.Code));
            }

            var message = MessageFactory.CreateAssistantMessage(blocks, request.Provider, request.Model, assembler.ReplayState?.Response);
            Session.Append(
                new AssistantMessagePayload(turn, step, message, assembler.Usage),
                new SurfaceOp.Append(),
                chunkSeqs);
            if (finish is FinishReason.MaxTokens)
                return StepOutcome.MaxTokens;

            var toolCalls = message.Content.OfType<ToolCallBlock>().ToList();
            if (toolCalls.Count == 0)
                return StepOutcome.Completed;
            var concluded = await ExecuteToolCalls(turn, step, toolCalls, signal);
            return concluded ? StepOutcome.Completed : null;
        }
    }

    /** 把 finish 归一成失败: Unknown/Incomplete 视为可重试的中断, Stop/ToolCalls/MaxTokens 不是失败。 */
    private static LlmFailure? FailureOf(FinishReason finish) => finish switch
    {
        FinishReason.Error error => error.Failure,
        FinishReason.Aborted aborted => aborted.Failure,
        FinishReason.Unknown unknown => new LlmFailure(
            $"unrecognized finish reason \"{unknown.RawKind}\"", LlmFailureCodes.IncompleteStream),
        FinishReason.Incomplete incomplete => new LlmFailure(incomplete.Detail, LlmFailureCodes.IncompleteStream),
        _ => null,
    };

    /** 思维链不是给用户或下一步用的输出: 只有思维链的 stop 等于什么都没答出来, 不能算正常完成。 */
    private static bool HasAnswerContent(IReadOnlyList<ContentBlock> blocks)
        => blocks.Any(block => block is ToolCallBlock
            || block is TextBlock text && !string.IsNullOrWhiteSpace(text.Text));

    /** 重试耗尽时把已经流出的半截文本落库并标注中断, 让用户至少能看到"已经说了什么"。 */
    private void PersistInterrupted(int turn, int step, GenerateOptions request, BlockAssembler assembler, IReadOnlyList<long> chunkSeqs)
    {
        var content = assembler.InterruptedBlocks();
        if (content.Count == 0)
            return;
        Session.Append(
            new AssistantMessagePayload(
                turn,
                step,
                MessageFactory.CreateAssistantMessage(content, request.Provider, request.Model),
                assembler.Usage,
                true),
            new SurfaceOp.Append(),
            chunkSeqs);
    }

    private void CommitSystemPrompt(int turn, int step, bool startsRequestSeries)
    {
        if (_pendingAssembly is not { } assembly)
            return;
        if (ResolveInHistory())
        {
            var startsSeries = startsRequestSeries || _requestSurfaceGeneration != Session.SurfaceManager.ReplaceGeneration;
            var sections = PromptRender.RenderSectionTexts(assembly);
            var delta = startsSeries ? null : SectionDelta(sections);
            _lastSections = sections;
            if (delta is { Length: 0 })
                return;
            CommitProjected(turn, step, delta ?? PromptRender.RenderPrompt(assembly), inHistory: true, startsSeries);
            return;
        }
        CommitProjected(turn, step, RenderSections(assembly, false));
        var dynamicText = RenderSections(assembly, true);
        if (dynamicText != _lastDynamicText)
        {
            _lastDynamicText = dynamicText;
            _pendingReminder = dynamicText.Length == 0 ? null : $"<system-reminder>\n{dynamicText}\n</system-reminder>";
        }
    }

    /**
     * 与上一次渲染逐段比对: 返回 null 表示必须重发整份 prompt(首次/有段消失/变化过大),
     * 返回空串表示没有变化, 否则返回变化段的拼接文本。
     */
    private string? SectionDelta(IReadOnlyList<AssembledSection> sections)
    {
        if (_lastSections is null)
            return null;
        if (_lastSections.Any(previous => sections.All(current => current.Name != previous.Name)))
            return null;
        var changed = sections
            .Where(current => _lastSections.All(previous => previous.Name != current.Name || previous.Text != current.Text))
            .Select(section => section.Text)
            .ToList();
        if (changed.Count == 0)
            return "";
        var text = string.Join("\n\n", changed);
        return text.Length > MaxInlinePromptUpdateChars ? null : text;
    }

    private void CommitProjected(int turn, int step, string rendered, bool inHistory = false, bool startsSeries = false)
    {
        foreach (var commit in _systemPrompt.Project(rendered, inHistory, startsSeries))
            Session.Append(new SystemMessagePayload(turn, step, commit.Message), commit.Op, commit.SourceSeqs);
    }

    private static string RenderSections(PromptAssembly assembly, bool dynamic)
        => PromptRender.RenderPrompt(assembly with
        {
            Sections = [.. assembly.Sections.Where(section => section.Dynamic == dynamic)],
        });

    private bool ResolveInHistory()
    {
        var persistedConfig = Session.RequestHeader()?.Config;
        var provider = Options.Provider ?? persistedConfig?.Provider;
        var model = Options.Model ?? persistedConfig?.Model;
        var llm = _loopCtx.Get<LlmRuntime>(LlmRuntime.ServiceName);
        if (provider is null || model is null || llm is null)
            return false;
        try
        {
            return llm.ResolveModelInfo(provider, model, Id.Value).SystemPromptUpdate == SystemPromptUpdateModes.InHistory;
        }
        catch (LlmException)
        {
            return false;
        }
    }

    private async Task<(GenerateOptions Request, PreparedLlmCall? PreparedCall, PromptRequestStats Stats)> BuildRequest(
        Phase.Running phase,
        IReadOnlyList<ToolSchema> tools,
        IReadOnlyList<Message> boundaryMessages,
        bool startsRequestSeries,
        int surfaceGeneration,
        CancellationToken signal)
    {
        var session = Session;
        var persistedHeader = session.RequestHeader();
        var persistedConfig = persistedHeader?.Config;
        var provider = Options.Provider ?? "";
        var model = Options.Model ?? "";
        var persistedReasoningEffort = persistedConfig is not null
            && persistedConfig.Provider == provider
            && persistedConfig.Model == model
            && persistedHeader?.AdapterDefaults?.ReasoningEffort != true
                ? persistedConfig.ReasoningEffort
                : null;
        var reasoningEffort = Options.ReasoningEffort ?? persistedReasoningEffort;
        // 会话已有的请求头(/model、/reasoning 或上一轮的配置)优先于 agent 创建时的 Options;
        // 否则用户在首轮前用 /model 选择的模型会被全局默认 Options 覆盖。
        var seedConfig = persistedHeader is not null
            ? RequestProposal(persistedHeader)
            : new LlmCallConfig(provider, model, reasoningEffort, null, Options.MaxTokens);
        var proposedConfig = await Dispatch.Waterfall(
            new AgentRequestNotification(new AgentRequestPayload(this, phase.Turn, phase.Step, signal)),
            () => new ValueTask<object?>(seedConfig)) as LlmCallConfig ?? seedConfig;
        signal.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(proposedConfig.Provider) || string.IsNullOrEmpty(proposedConfig.Model))
        {
            throw new InvalidOperationException(
                "no LLM provider/model is configured: set them in settings.yaml (`global_default_model` as provider/model, "
                + "or a `providers` entry), or supply them via AgentOptions/the agent-request waterfall");
        }
        var llm = _loopCtx.Get<LlmRuntime>(LlmRuntime.ServiceName)
            ?? throw new InvalidOperationException("agent loop requires the llm service");
        LlmCallConfig config;
        PreparedLlmCall? preparedCall;
        try
        {
            preparedCall = await llm.PrepareCall(proposedConfig, signal, Id.Value);
            config = preparedCall.Config;
        }
        catch (LlmException error) when (error.Code == LlmFailureCodes.NoAdapter)
        {
            preparedCall = null;
            config = proposedConfig;
        }
        signal.ThrowIfCancellationRequested();

        var header = RequestHeader.Canonicalize(new EpochHeader(
            config,
            preparedCall?.AdapterDefaults,
            tools.Count > 0 ? tools : null));
        var baseline = session.RequestHeader();
        var startsSeries = startsRequestSeries || _requestSurfaceGeneration != surfaceGeneration;
        long? headerSeq = null;
        if (!_requestHeaderLogged)
        {
            headerSeq = session.Append(new RequestHeaderPayload(
                header,
                baseline is null ? RequestHeaderReasons.Initial : RequestHeaderReasons.Resume,
                startsSeries)).Seq;
            _requestHeaderLogged = true;
        }
        else if (baseline is null || !RequestHeader.Equals(baseline, header))
        {
            headerSeq = session.Append(new RequestHeaderPayload(header, RequestHeaderReasons.Change, startsSeries)).Seq;
        }
        else if (startsSeries)
        {
            session.Append(new RequestHeaderPayload(header, RequestHeaderReasons.Series));
        }

        if (!startsSeries && baseline is not null && headerSeq is { } committedHeaderSeq)
        {
            var previousTools = baseline.Tools ?? [];
            if (!ToolNamesMatch(previousTools, tools))
            {
                var deltaBlocks = BuildToolDeltaBlocks(previousTools, tools);
                if (deltaBlocks.Count > 0)
                {
                    var hasAdditions = deltaBlocks.Any(static block => block is ToolAdditionBlock);
                    session.Append(
                        new DeveloperMessagePayload(
                            phase.Turn,
                            phase.Step,
                            MessageFactory.CreateDeveloperMessage(deltaBlocks, new PluginMessageSource("tool-registry")),
                            hasAdditions ? committedHeaderSeq : null),
                        new SurfaceOp.Append());
                    boundaryMessages = session.DeriveMessages();
                }
            }
        }
        _requestSurfaceGeneration = surfaceGeneration;

        // 修补之前的派生消息序列: 统计里的 dropped 要和表面节点表对上, 所以先留住这一份。
        var derived = boundaryMessages;
        boundaryMessages = EnvironmentDetails.Append(session, MergeRuntimeContext(boundaryMessages));
        // 请求投影的配对不变量: 历史缺一段时(停写的尾巴、取不回的页、回退/压缩切在配对中间)不能让
        // "assistant 带 tool_calls 却没有 tool 消息"原样发给供应商 —— 那是 INVALID_REQUEST。
        var pairing = ToolCallPairing.Repair(boundaryMessages);
        if (pairing.Patched > 0 || pairing.Dropped > 0)
        {
            Ctx.LoggerFor(LogName).Warn(
                $"request tool pairing repaired: agent={Id} patched={pairing.Patched} dropped={pairing.Dropped} "
                + "(会话日志未改动, 只改这一次请求)");
            boundaryMessages = pairing.Messages;
        }

        var requestContext = new RequestContextPayload(
            config.Provider,
            config.Model,
            preparedCall?.ContextWindow,
            preparedCall?.SystemPromptUpdate,
            preparedCall?.ToolUpdate);
        var previousContext = session.RequestContext();
        if (previousContext?.Provider != requestContext.Provider
            || previousContext.Model != requestContext.Model
            || previousContext.ContextWindow != requestContext.ContextWindow
            || previousContext.SystemPromptUpdate != requestContext.SystemPromptUpdate
            || previousContext.ToolUpdate != requestContext.ToolUpdate)
        {
            session.Append(requestContext);
        }
        signal.ThrowIfCancellationRequested();

        var attachments = AttachmentHydration.Collect(
            boundaryMessages,
            _loopCtx.Get<IAttachmentStore>(FileAttachmentStore.ServiceName, false));
        var toolHistory = !string.IsNullOrEmpty(preparedCall?.ToolUpdate)
            ? session.ToolHistory(additionOnly: preparedCall.ToolUpdate == ToolUpdateModes.AdditionOnly)
            : null;
        if (toolHistory is { IsComplete: false } && !_incompleteToolHistoryWarned)
        {
            _incompleteToolHistoryWarned = true;
            Ctx.LoggerFor(LogName).Warn(
                $"tool history prefix recovery was incomplete for agent={Id}; projecting conservatively without tool deltas");
        }
        var request = AgentLoopRequestMarker.Mark(new GenerateOptions
        {
            Provider = config.Provider,
            Model = config.Model,
            ReasoningEffort = config.ReasoningEffort,
            Messages = boundaryMessages,
            Tools = header.Tools,
            ToolHistory = toolHistory,
            Temperature = config.Temperature,
            MaxTokens = config.MaxTokens,
            Stop = config.Stop,
            SessionId = session.Id,
            Cancellation = signal,
            Attachments = attachments,
        });
        return (request, preparedCall, PromptRequestStats.Measure(session, derived, request.Messages, pairing));
    }

    /**
     * 每发一次请求前记一条统计(验收 O1): 条数、字符数、覆盖的事件号范围与检查点位置。
     * 只进运行日志, 不进会话事件日志(那是用户可见的转录)。
     */
    private void LogRequestStats(int turn, int step, PromptRequestStats stats)
        => Ctx.LoggerFor(LogName).Info(
            $"request prompt: agent={Id} turn={turn} step={step} messages={stats.Messages} chars={stats.Chars} "
            + $"firstSeq={stats.FirstSeq} lastSeq={stats.LastSeq} checkpointSeq={stats.CheckpointSeq} dropped={stats.Dropped}");

    private static bool ToolNamesMatch(IReadOnlyList<ToolSchema> previous, IReadOnlyList<ToolSchema> current)
    {
        if (ReferenceEquals(previous, current))
            return true;
        if (previous.Count != current.Count)
            return false;
        for (var i = 0; i < previous.Count; i++)
        {
            if (previous[i].Name != current[i].Name)
                return false;
        }
        return true;
    }

    private static List<ContentBlock> BuildToolDeltaBlocks(
        IReadOnlyList<ToolSchema> previousTools,
        IReadOnlyList<ToolSchema> currentTools)
    {
        var previousNames = new HashSet<string>(previousTools.Count, StringComparer.Ordinal);
        for (var i = 0; i < previousTools.Count; i++)
            previousNames.Add(previousTools[i].Name);
        var currentNames = new HashSet<string>(currentTools.Count, StringComparer.Ordinal);
        for (var i = 0; i < currentTools.Count; i++)
            currentNames.Add(currentTools[i].Name);

        var deltaBlocks = new List<ContentBlock>();
        for (var i = 0; i < currentTools.Count; i++)
        {
            if (!previousNames.Contains(currentTools[i].Name))
                deltaBlocks.Add(new ToolAdditionBlock(currentTools[i].Name));
        }
        for (var i = 0; i < previousTools.Count; i++)
        {
            if (!currentNames.Contains(previousTools[i].Name))
                deltaBlocks.Add(new ToolRemovalBlock(previousTools[i].Name));
        }
        return deltaBlocks;
    }

    private static LlmCallConfig RequestProposal(EpochHeader header)
    {
        if (header.AdapterDefaults is null)
            return header.Config;
        return header.Config with
        {
            ReasoningEffort = header.AdapterDefaults.ReasoningEffort ? null : header.Config.ReasoningEffort,
            MaxTokens = header.AdapterDefaults.MaxTokens ? null : header.Config.MaxTokens,
        };
    }

    private async Task<bool> ExecuteToolCalls(int turn, int step, List<ToolCallBlock> toolCalls, CancellationToken signal)
    {
        var tools = _loopCtx.Get<ToolRuntime>(ToolRuntime.ServiceName)
            ?? throw new InvalidOperationException("agent loop requires the tools service");
        var planned = toolCalls.Select(block => new ToolExecutionInput
        {
            CallId = block.Id,
            Name = block.Name,
            Arguments = ParseArguments(block.Arguments),
            RawArguments = block.Arguments,
            Agent = this,
            Signal = signal,
        }).ToList();

        var next = 0;
        var concluded = false;
        while (next < planned.Count)
        {
            var first = planned[next];
            var mode = tools.ExecutionModeKind(first);
            var group = mode == ToolExecutionModeKind.Parallel ? planned.GetRange(next, planned.Count - next) : [first];
            var (consumed, aborted, groupConcluded) = await RunGroup(tools, turn, step, group, mode, signal);
            next += consumed;
            concluded = concluded || groupConcluded;
            if (aborted)
            {
                foreach (var call in planned.GetRange(next, planned.Count - next))
                    AppendSkippedToolCall(turn, step, call);
                return concluded;
            }
        }
        return concluded;
    }

    private async Task<(int Consumed, bool Aborted, bool Concluded)> RunGroup(
        ToolRuntime tools,
        int turn,
        int step,
        List<ToolExecutionInput> group,
        ToolExecutionModeKind mode,
        CancellationToken signal)
    {
        // 子代理与测试可能不经 AgentLoop 构造 agent, 此时沿用配置默认值。
        var maxParallel = _loopCtx.Get<AgentLoop>(AgentLoop.ServiceName)?.MaxParallelToolCalls
            ?? AgentLoopConfig.DefaultMaxParallelToolCalls;
        var slots = new (ToolRunContext Exec, ToolExecutionResult Result, bool NeedsPost)?[group.Count];
        var callSeqs = new long?[group.Count];
        var nextToStart = 0;
        var committed = 0;
        var started = 0;
        var concluded = false;
        Exception? schedulerFailure = null;

        async Task CommitReady()
        {
            while (committed < group.Count)
            {
                var slot = slots[committed];
                if (slot is null)
                    break;
                var result = slot.Value.NeedsPost
                    ? await tools.FinalizeScheduledExecution(slot.Value.Exec, slot.Value.Result)
                    : await tools.FinishScheduledExecution(slot.Value.Exec, slot.Value.Result);
                AppendToolResult(turn, step, group[committed], result, callSeqs[committed]!.Value);
                foreach (var context in result.AdditionalContexts ?? [])
                    Inbox.Splice(InboxTargets.NextStep, int.MaxValue, 0, [context]);
                concluded = concluded || result is ToolExecutionResult.Success { ConcludesTurn: true };
                committed++;
            }
        }

        var inFlight = new Dictionary<int, Task<int>>();

        async Task StartCall(int index)
        {
            callSeqs[index] = Session.Append(new ToolCallPayload(turn, step, group[index].CallId, group[index].Name, group[index].RawArguments)).Seq;
            started++;
            var prepared = await tools.PrepareScheduledExecution(group[index]);
            if (schedulerFailure is not null)
                throw schedulerFailure;
            switch (prepared)
            {
                case ScheduledToolPreparation.Dispatch dispatch:
                    inFlight[index] = Task.Run(async () =>
                    {
                        try
                        {
                            var outcome = await tools.DispatchScheduledExecution(dispatch.Exec);
                            slots[index] = outcome switch
                            {
                                ScheduledToolDispatch.PostResult postResult => (dispatch.Exec, postResult.Result, true),
                                ScheduledToolDispatch.FinalResult finalResult => (dispatch.Exec, finalResult.Result, false),
                                _ => throw new InvalidOperationException(),
                            };
                            return index;
                        }
                        catch (Exception error)
                        {
                            schedulerFailure ??= error;
                            return index;
                        }
                    });
                    break;
                case ScheduledToolPreparation.PostResult postResult:
                    slots[index] = (postResult.Exec, postResult.Result, true);
                    break;
                case ScheduledToolPreparation.FinalResult finalResult:
                    slots[index] = (finalResult.Exec, finalResult.Result, false);
                    break;
            }
        }

        async Task FillPool()
        {
            while (!signal.IsCancellationRequested && nextToStart < group.Count && inFlight.Count < maxParallel)
            {
                if (nextToStart > 0 && mode == ToolExecutionModeKind.Parallel
                    && tools.ExecutionModeKind(group[nextToStart]) != ToolExecutionModeKind.Parallel)
                    break;
                await StartCall(nextToStart);
                nextToStart++;
                if (schedulerFailure is not null)
                    throw schedulerFailure;
                await CommitReady();
            }
        }

        await FillPool();
        // 按停之后先给在途工具一段收尾宽限: 理会 signal 的工具(杀进程、撤请求)会在这之内自己返回, 仍按原路结算。
        // 宽限过完还不返回的(同步检索、卡死的 IO)就不再等 —— 否则回合被吊到工具自己跑完,
        // 用户按停后紧接着发的那条消息只能一直停在队列里显示"已排队"。
        using var abandon = new CancellationTokenSource();
        using var cancelRegistration = signal.Register(() =>
        {
            try { abandon.CancelAfter(CancelGrace); }
            catch (ObjectDisposedException) { }
        });
        while (inFlight.Count > 0)
        {
            Task<int> settled;
            try
            {
                settled = await Task.WhenAny(inFlight.Values).WaitAsync(abandon.Token);
            }
            catch (OperationCanceledException) when (abandon.IsCancellationRequested)
            {
                break;
            }
            var settledIndex = await settled;
            inFlight.Remove(settledIndex);
            if (schedulerFailure is not null)
                throw schedulerFailure;
            await CommitReady();
            await FillPool();
        }

        if (signal.IsCancellationRequested)
        {
            // 宽限过完还在跑的那几条按放弃记账: 它们迟到的结果与通知不再进这一回合。
            for (var index = committed; index < started; index++)
                AppendToolResult(turn, step, group[index], ToolRuntime.AbortedResult(), callSeqs[index]!.Value);
            for (var index = started; index < group.Count; index++)
                AppendSkippedToolCall(turn, step, group[index]);
            return (group.Count, true, concluded);
        }
        if (committed != started)
            throw new InvalidOperationException("tool-call scheduler: uncommitted settled calls");
        return (started, false, concluded);
    }

    private void AppendSkippedToolCall(int turn, int step, ToolExecutionInput call)
    {
        var callSeq = Session.Append(new ToolCallPayload(turn, step, call.CallId, call.Name, call.RawArguments)).Seq;
        AppendToolResult(turn, step, call, ToolRuntime.AbortedBeforeDispatchResult(), callSeq);
    }

    private void AppendToolResult(int turn, int step, ToolExecutionInput call, ToolExecutionResult result, long callSeq)
    {
        var content = _pendingReminder is { } reminder
            ? [.. result.Content, new TextBlock($"\n\n{reminder}")]
            : result.Content;
        if (_pendingReminder is not null)
            _pendingReminder = null;
        content = SpillLargeText(content, call.CallId);
        var message = MessageFactory.CreateToolResultMessage(call.CallId, content, result.IsError);
        Session.Append(new ToolResultPayload(
            turn,
            step,
            message,
            result is ToolExecutionResult.Failure { Error.Info: { } info } ? new ToolResultErrorInfo(info.Name, info.Code) : null,
            result.Meta), new SurfaceOp.Append(), [callSeq]);
    }

    private IReadOnlyList<ContentBlock> SpillLargeText(IReadOnlyList<ContentBlock> content, ToolCallId callId)
    {
        var spill = _loopCtx.Get<ToolResultSpill>(ToolResultSpill.ServiceName, false);
        if (spill is null)
            return content;
        var changed = false;
        var mapped = new List<ContentBlock>(content.Count);
        foreach (var block in content)
        {
            if (block is TextBlock { Text: { } text } && spill.ShouldSpill(text))
            {
                mapped.Add(new TextBlock(spill.Spill(text, callId.ToString())));
                changed = true;
            }
            else
            {
                mapped.Add(block);
            }
        }
        return changed ? mapped : content;
    }

    private static int LastReminderHostIndex(IReadOnlyList<UserMessage> messages)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            if (messages[index].Source is UserMessageSource)
                return index;
        }
        return messages.Count - 1;
    }

    /**
     * 把运行期上下文快照与最新提醒并入它前面的那条 user 消息, 而不是作为独立 user 消息发出去。
     * Kilo 把环境细节放在用户消息末尾; 单独一条"Current runtime context"会让模型把最后看到的
     * 元信息当成当前任务, 退回逐项自述的 Let me 风格。会话里仍保留独立事件, 只改变请求投影。
     */
    private static IReadOnlyList<Message> MergeRuntimeContext(IReadOnlyList<Message> messages)
    {
        var merged = new List<Message>(messages.Count);
        foreach (var message in messages)
        {
            if (message.Source is PluginMessageSource { Plugin: RuntimeContextProjection.Source or LatestReminder.PluginName }
                && merged.Count > 0
                && merged[^1] is UserMessage previous)
            {
                merged[^1] = AppendSnapshotBlocks(previous, message);
                continue;
            }
            merged.Add(message);
        }
        return merged;
    }

    private static UserMessage AppendSnapshotBlocks(UserMessage target, Message snapshot)
    {
        var blocks = new List<ContentBlock>(target.Content);
        foreach (var block in snapshot.Content.OfType<TextBlock>())
        {
            if (string.IsNullOrWhiteSpace(block.Text))
                continue;
            var trimmed = block.Text.TrimStart();
            var formatted = trimmed.StartsWith("<system-reminder>", StringComparison.OrdinalIgnoreCase)
                ? $"\n\n{trimmed}"
                : $"\n\n<system-reminder>\n{block.Text}\n</system-reminder>";
            blocks.Add(new TextBlock(formatted));
        }
        return target with { Content = blocks };
    }

    private static JsonElement ParseArguments(string raw)
    {
        try
        {
            using var doc = string.IsNullOrWhiteSpace(raw)
                ? JsonDocument.Parse("{}")
                : JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? doc.RootElement.Clone()
                : EmptyJsonObject();
        }
        catch (JsonException)
        {
            return EmptyJsonObject();
        }
    }

    private static JsonElement EmptyJsonObject()
    {
        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }
}
