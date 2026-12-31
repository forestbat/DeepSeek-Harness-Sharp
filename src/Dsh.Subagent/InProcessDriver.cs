using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Sdk;
using Dsh.Agent;

namespace Dsh.Subagent;

public static class InProcessDriver
{
    /** 日志分类名: 与 agent 的取消行同一套命名, 便于把父子的停摆串起来看。 */
    private const string LogName = "subagent";

    public static Task<ISubagentRun> StartAsync(ResolvedSubagentStartRequest request, IReadOnlyList<SessionEvent>? seed, bool standalone = false)
    {
        DelegationDepth.AssertSubagentMaxDepth(request.Request.MaxDepth);
        if (request.Request.Signal.IsCancellationRequested)
            throw new InvalidOperationException("subagent request was aborted before child publication");
        var parent = request.Parent;
        var childDepth = DelegationDepth.ResolveChildDepth(parent, request.Request.MaxDepth);
        var childId = SessionId.Create(Guid.NewGuid().ToString());
        var activationBoundary = seed?.Count ?? 0;
        var inherited = ChildCompositionSupport.CaptureDelegatedPolicyOverrides(parent);
        var header = ChildCompositionSupport.ChildSessionHeader(request.Request, childDepth, childId, seed is not null, request.Descriptor);
        // standalone（无头）会话不进 SessionStore：无持久化订阅、无 session 级事件发布，transcript 纯内存。
        var session = standalone
            ? Session.Create(childId, seed, header, seed is null ? null : activationBoundary)
            : (parent.Ctx.Get<SessionStore>(SessionStore.ServiceName)
                ?? throw new SubagentException(
                    "in-process subagents require the sessions service", SubagentErrorCodes.SessionStoreUnavailable))
                .Create(childId, seed, header, seed is null ? null : activationBoundary);
        var child = new AgentLoopAgent(
            parent.Ctx.Root,
            childId,
            ChildCompositionSupport.ResolveChildAgentOptions(parent, request.Request.AgentOptions),
            session,
            SessionRepair.LastTurnOf);
        (parent.Ctx.Get(SubagentRuntime.ServiceName, false) as SubagentRuntime)?.NoteChildScope(child.ScopeKey);
        var run = new InProcessRun(child, activationBoundary, request, inherited);
        if (!standalone)
            parent.Ctx.Root.Emit(new AgentSessionStartNotification(child, "startup"));
        return Task.FromResult<ISubagentRun>(run);
    }

    /** 续跑一个已停止的本地子代理: 复用它的会话与组合, 新回合从这次消息开始。 */
    internal static InProcessRun Resume(
        IAgent parent,
        Session session,
        SubagentDescriptorPayload descriptor,
        ChildComposition composition,
        AgentOptions agentOptions,
        Func<IAgent, Task<bool>> confirmQuiet)
    {
        var root = parent.Ctx.Root;
        var child = new AgentLoopAgent(root, session.Id, agentOptions, session, SessionRepair.LastTurnOf);
        (parent.Ctx.Get(SubagentRuntime.ServiceName, false) as SubagentRuntime)?.NoteChildScope(child.ScopeKey);
        if (parent.Ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(session.Id) is not null)
            root.Emit(new AgentSessionStartNotification(child, "resume"));
        return new InProcessRun(child, parent, descriptor, composition, confirmQuiet);
    }

    internal static SubagentStopReason ToStopReason(TurnEndReason reason) => reason switch
    {
        TurnEndReason.Completed => SubagentStopReason.Completed,
        TurnEndReason.MaxTokens => SubagentStopReason.MaxTokens,
        TurnEndReason.Aborted => SubagentStopReason.Aborted,
        TurnEndReason.Blocked => SubagentStopReason.Refusal,
        _ => SubagentStopReason.Error,
    };

    internal sealed class InProcessRun : ISubagentRun
    {
        private readonly AgentLoopAgent _child;
        private readonly long _activationBoundary;
        private readonly List<IDisposable> _composition = [];
        private readonly CancellationTokenRegistration _abortRegistration;
        /** 后台/续跑运行自己的取消源: 父回合取消不再经过它, 只有控制面(停止该子代理)才会触发。 */
        private readonly CancellationTokenSource? _ownAbort;
        private readonly StructuredOutputAttachment? _structured;
        private readonly TaskCompletionSource<SubagentResult>? _resumedResult;
        private readonly Func<IAgent, Task<bool>>? _confirmQuiet;
        private readonly Lock _disposeGate = new();
        private Task? _disposal;
        private volatile bool _cancelled;
        private bool _driveStarted;

        public InProcessRun(
            AgentLoopAgent child,
            long activationBoundary,
            ResolvedSubagentStartRequest request,
            DelegatedPolicyOverrides inherited)
        {
            _child = child;
            _activationBoundary = activationBoundary;
            ChildCompositionSupport.AppendDelegatedPolicyOverrides(child.Session, inherited);
            if (request.Request.OutputSchema is { } schema)
                _structured = StructuredOutputAttachment.Attach(child.Ctx, child, schema);
            _composition.Add(ChildCompositionSupport.ApplyChildComposition(
                child.Ctx,
                request.Parent,
                child,
                new ChildComposition(request.Request.Persona, request.Request.ToolFilter, request.Request.OutputSchema),
                _structured));
            AttachDescriptorAppend(child, request.Descriptor);
            // 后台运行刻意不挂父回合的信号: 用户在主会话按停只结束父自己的回合, 子代理要继续跑完。
            // 它改挂自己的取消源, 由控制面(CancelChild)或处置触发。
            var signal = request.Request.Background
                ? (_ownAbort = new CancellationTokenSource()).Token
                : request.Request.Signal;
            _abortRegistration = signal.Register(() =>
            {
                _cancelled = true;
                child.Ctx.LoggerFor(LogName).Info(
                    $"subagent cancel: child={child.Id} parent={request.Parent.Id} cause={(request.Request.Background ? "user" : "parent")}");
                child.Cancel(request.Request.Background
                    ? new AgentCancelCause.User()
                    : new AgentCancelCause.Parent());
            });
            Result = DriveAsync(request.Request);
        }

        public InProcessRun(
            AgentLoopAgent child,
            IAgent parent,
            SubagentDescriptorPayload descriptor,
            ChildComposition composition,
            Func<IAgent, Task<bool>> confirmQuiet)
        {
            _child = child;
            _activationBoundary = child.Session.Seq;
            _confirmQuiet = confirmQuiet;
            _resumedResult = new TaskCompletionSource<SubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _composition.Add(ChildCompositionSupport.ApplyChildComposition(
                child.Ctx,
                parent,
                child,
                composition,
                structured: null));
            AttachDescriptorAppend(child, descriptor);
            _ownAbort = new CancellationTokenSource();
            _abortRegistration = _ownAbort.Token.Register(() =>
            {
                _cancelled = true;
                child.Ctx.LoggerFor(LogName).Info(
                    $"subagent cancel: child={child.Id} parent={parent.Id} cause=user");
                child.Cancel(new AgentCancelCause.User());
            });
            Result = _resumedResult.Task;
        }

        public SessionId Id => _child.Id;

        public IAgent LocalAgent => _child;

        public Task<SubagentResult> Result { get; }

        /** 给已停止的子代理投递唤醒消息: 空闲时开新回合, 在跑时进入下一步边界。 */
        internal void ResumeWith(UserMessage message)
        {
            if (_driveStarted)
                throw new InvalidOperationException("resumed subagent run was already started");
            _driveStarted = true;
            try
            {
                _child.Steer(message);
            }
            catch (Exception error)
            {
                _resumedResult!.TrySetException(error);
                throw;
            }
            _ = DriveResumedAsync();
        }

        private async Task<SubagentResult> DriveAsync(SubagentStartRequest request)
        {
            if (!_cancelled)
            {
                _child.Followup(MessageFactory.CreateUserMessage(request.Prompt));
                await _child.WhenIdle();
            }
            return ReadResult();
        }

        private async Task DriveResumedAsync()
        {
            try
            {
                while (true)
                {
                    await _child.WhenIdle().ConfigureAwait(false);
                    if (await _confirmQuiet!(_child).ConfigureAwait(false))
                        break;
                }
                _resumedResult!.TrySetResult(ReadResult());
            }
            catch (Exception error)
            {
                _resumedResult!.TrySetException(error);
            }
        }

        private SubagentResult ReadResult()
        {
            var own = _child.Session.SnapshotEvents(_activationBoundary);
            var folded = ConsumedWorkFold.Fold(own);
            var recorded = folded.End?.Data is TurnEndPayload turnEnd
                ? ToStopReason(turnEnd.Reason)
                : SubagentStopReason.Error;
            var output = AssistantOutput.FinalAssistantOutput(own) ?? [];
            var stopReason = _cancelled && recorded != SubagentStopReason.Completed
                ? SubagentStopReason.Aborted
                : recorded;
            var captured = _structured?.Captured;
            if (_structured is not null && captured is null && stopReason == SubagentStopReason.Completed)
                stopReason = _cancelled ? SubagentStopReason.Aborted : SubagentStopReason.Error;
            return new SubagentResult
            {
                Output = output,
                StopReason = stopReason,
                Structured = captured,
                Interruption = InterruptionSnapshotFold.Fold(own, _child.Id, stopReason),
            };
        }

        public Task DisposeAsync()
        {
            lock (_disposeGate)
                return _disposal ??= DisposeCoreAsync();
        }

        private async Task DisposeCoreAsync()
        {
            _cancelled = true;
            if (_ownAbort is not null)
                await _ownAbort.CancelAsync().ConfigureAwait(false);
            if (_resumedResult is not null && !_driveStarted)
                _resumedResult.TrySetResult(new SubagentResult { Output = [], StopReason = SubagentStopReason.Aborted });
            await _abortRegistration.DisposeAsync().ConfigureAwait(false);
            _ownAbort?.Dispose();
            _child.Cancel(new AgentCancelCause.Disposed());
            try
            {
                await Result.ConfigureAwait(false);
            }
            catch
            {
                // 结果通道自有运行故障的所有权；处置只负责退绕。
            }
            foreach (var disposable in _composition)
                disposable.Dispose();
            _structured?.Dispose();
            _child.Dispose();
        }

        private void AttachDescriptorAppend(AgentLoopAgent child, SubagentDescriptorPayload descriptor)
        {
            if (SubagentDescriptorPayload.IdentityOf(child.Session) is not null)
                return;
            var appended = false;
            _composition.Add(new FuncDispose(child.Ctx.OnWaterfall<AgentPreStepNotification>(async (_, next) =>
            {
                var decision = await next();
                if (!appended && decision is PreStepDecision.Enter)
                {
                    appended = true;
                    child.Session.Append(descriptor);
                }
                return decision;
            })));
        }

        private sealed class FuncDispose(Func<bool> dispose) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                dispose();
            }
        }
    }
}
