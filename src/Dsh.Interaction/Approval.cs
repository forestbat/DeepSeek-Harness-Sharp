using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Agent;

namespace Dsh.Interaction;

public enum ApprovalPolicy
{
    Ask,
    Never,
    Auto,
}

public static class ApprovalEvents
{
    public const string Asked = "approval/asked";
    public const string Decided = "approval/decided";
    public const string Policy = "approval/policy";
    public const string Granted = "approval/granted";
}

public sealed record ApprovalAskedPayload(
    string Id,
    string ToolName,
    ToolCallId? CallId = null,
    string? Reason = null,
    string? Arguments = null)
    : SessionEventPayload
{
    public override string Type => ApprovalEvents.Asked;
}

public sealed record ApprovalDecidedPayload(string Id, ApprovalOutcome Outcome) : SessionEventPayload
{
    public override string Type => ApprovalEvents.Decided;
}

/** 用户在弹窗里选择「本会话内不再询问」后写入; 同一会话内该工具直接放行。 */
public sealed record ApprovalGrantedPayload(string ToolName) : SessionEventPayload
{
    public override string Type => ApprovalEvents.Granted;
}

public sealed record ApprovalPolicyPayload(ApprovalPolicy Policy, string? Source = null) : SessionEventPayload
{
    public override string Type => ApprovalEvents.Policy;
}

public sealed record ApprovalConfig(ApprovalPolicy Policy = ApprovalPolicy.Ask);

public sealed class ApprovalService : Service, IApprovalService
{
    public const string ServiceName = "approval";

    private const string NeverSentence = "Approval prompts are disabled in this session: actions that require approval are rejected automatically — do not request sandbox escalation (do not set `sandbox_permissions`).";
    private const string AskSentence = "Approval policy: ask. Operations that require approval may ask through the configured answerers; without an available answerer, the request fails closed.";
    private const string AutoSentence = "Approval policy: full access. Operations that require approval are approved automatically in this session (still subject to safety.blacklist); ask the user before anything destructive.";

    private readonly ApprovalConfig _config;

    /** 上一次算出来的有效策略: 事件只追加, 所以同一条会话上 Seq 没变就还是那个答案。 */
    private readonly Lock _policyGate = new();
    private Session? _policySession;
    private long _policySeq = -1;
    private ApprovalPolicy _policyValue;

    public ApprovalService(Context ctx, ApprovalConfig? config = null) : base(ctx, ServiceName)
    {
        _config = config ?? new ApprovalConfig();
        var systemPrompt = ctx.Get<SystemPrompt>(SystemPrompt.ServiceName, false);
        systemPrompt?.Context(PromptContext.Literal(
            "approval:policy",
            _config.Policy switch
            {
                ApprovalPolicy.Never => NeverSentence,
                ApprovalPolicy.Auto => AutoSentence,
                _ => AskSentence,
            }));
    }

    public static ApprovalService Register(Context ctx, ApprovalConfig? config = null) => new(ctx, config);

    public static void SetApprovalPolicy(Session session, ApprovalPolicy policy)
        => session.Append(new ApprovalPolicyPayload(policy));

    /**
     * 会话里最后一次显式设置过的策略; 只看常驻尾窗。
     * 窗口化恢复的会话往前扫到 seq 0 等于把整份日志按页读回来(实测 26s), 而策略是会话级设置, 最近的就在尾巴上。
     *
     * 先按 `Type` 筛再取 `Data`: 负载是惰性回读的, 对尾窗里每条事件都取一次 `Data` 就是每条一次解压+解码
     * (实测 10 万条尾窗上单次 `EffectivePolicy` 要 107ms, host 给每片日志配策略时乘上片数就是几十秒)。
     */
    public static ApprovalPolicy? OverrideOf(Session session)
        => session.LastResidentEventWhere(sessionEvent => sessionEvent.Type == ApprovalEvents.Policy)?.Data
            is ApprovalPolicyPayload payload
            ? payload.Policy
            : null;

    /**
     * 会话级授权: 只要该工具在本会话被「总是允许」过, 后续调用不再询问。
     *
     * 只认本会话自己的事件: fork 出来的会话带着父会话的历史, 但那是别的会话的授权, 不该跟着搬过来;
     * 同一会话恢复时要认得自己此前的授权, 因此下界是继承条数而不是恢复点。
     * 尾窗之外的授权查不到就再问一次, 方向是更保守而不是更松。
     * 同样先按 `Type` 筛: 这个谓词要扫到尾窗下界, 每条都取 `Data` 等于把尾窗整段解压一遍。
     */
    public static bool HasGrant(Session session, string toolName)
        => session.LastOwnEventWhere(sessionEvent =>
                sessionEvent.Type == ApprovalEvents.Granted
                && sessionEvent.Data is ApprovalGrantedPayload payload
                && string.Equals(payload.ToolName, toolName, StringComparison.Ordinal))
            is not null;

    /**
     * 有效策略 = 会话里最后一次显式设置 ?? 启动配置。
     *
     * 会话里没有"策略"事件时这次查找要扫完整个常驻区间: 百万条全驻留的会话上单次要 38ms,
     * 而 host 给每一片日志都配一次策略(百万条会话 522 片)—— 522 次全扫就是 20 秒。
     * 事件只追加, 所以"同一条会话、Seq 没变"时答案一定没变: 记住上一次的结果。
     */
    public ApprovalPolicy EffectivePolicy(Session session)
    {
        lock (_policyGate)
        {
            if (ReferenceEquals(_policySession, session) && _policySeq == session.Seq)
                return _policyValue;
        }
        var value = OverrideOf(session) ?? _config.Policy;
        lock (_policyGate)
        {
            _policySession = session;
            _policySeq = session.Seq;
            _policyValue = value;
        }
        return value;
    }

    public bool IsDenied(IAgent agent) => EffectivePolicy(agent.Session) == ApprovalPolicy.Never;
    /**
     * 只看事件流也能算出有效策略: 调用方(例如 host 给未加载会话出快照)手里只有事件,
     * 为了一个策略值去 Session.FromRestore 重建整篇派生状态不值得。
     */
    public ApprovalPolicy EffectivePolicy(IReadOnlyList<SessionEvent> events) => OverrideOf(events) ?? _config.Policy;

    public static ApprovalPolicy? OverrideOf(IReadOnlyList<SessionEvent> events)
    {
        for (var index = events.Count - 1; index >= 0; index--)
        {
            if (events[index].Type != ApprovalEvents.Policy)
                continue;
            if (events[index].Data is ApprovalPolicyPayload payload)
                return payload.Policy;
        }
        return null;
    }

    public void SetPolicy(IAgent agent, ApprovalPolicy policy)
    {
        var previous = EffectivePolicy(agent.Session);
        if (previous == policy)
            return;
        SetApprovalPolicy(agent.Session, policy);
        agent.Inject(MessageFactory.CreateUserText(
            $"The approval policy changed from \"{WireName(previous)}\" to \"{WireName(policy)}\" (changed by the user).",
            new PluginMessageSource("user-approval")));
    }

    public async Task<ApprovalOutcome> Request(ApprovalRequest request, CancellationToken signal)
    {
        var session = request.Agent.Session;
        if (!HasOpenTurn(session))
        {
            throw new InvalidOperationException(
                "approval.request() outside an open turn: the approval/asked + approval/decided audit pair "
                + "must be turn-enclosed (a bare event between turns is crash-tail garbage on reload). "
                + "Ask from inside the turn that needs the decision.");
        }
        var id = Guid.NewGuid().ToString("N");
        session.Append(new ApprovalAskedPayload(id, request.ToolName, request.CallId, request.Reason, request.Arguments));
        var outcome = await Decide(request, session, signal);
        session.Append(new ApprovalDecidedPayload(id, outcome));
        if (outcome == ApprovalOutcome.AllowedForSession)
            session.Append(new ApprovalGrantedPayload(request.ToolName));
        return outcome;
    }

    private async Task<ApprovalOutcome> Decide(ApprovalRequest request, Session session, CancellationToken signal)
    {
        if (signal.IsCancellationRequested)
            return ApprovalOutcome.Cancelled;
        if (EffectivePolicy(session) == ApprovalPolicy.Never)
            return ApprovalOutcome.Rejected;
        var isExternalAgent = AgentTurnAttribution.MostRestrictiveWith((request.Agent as AgentLoopAgent)?.ActiveTurnAttribution)?.TrustLevel == MessageTrustLevel.ExternalAgent;
        if (!isExternalAgent && (EffectivePolicy(session) == ApprovalPolicy.Auto || HasGrant(session, request.ToolName)))
            return ApprovalOutcome.AllowedOnce;
        var answer = DispatchAnswerers(request, signal);
        if (!signal.CanBeCanceled)
            return await answer;
        var cancelled = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = signal.Register(
            static state => ((TaskCompletionSource<ApprovalOutcome>)state!).TrySetResult(ApprovalOutcome.Cancelled),
            cancelled);
        var completed = await Task.WhenAny(answer, cancelled.Task);
        return completed == answer ? await answer : ApprovalOutcome.Cancelled;
    }

    private async Task<ApprovalOutcome> DispatchAnswerers(ApprovalRequest request, CancellationToken signal)
    {
        try
        {
            var carrier = DshScope.ScopeTarget(Ctx, request.Agent.ScopeKey);
            var result = await Ctx.Events.Waterfall(
                carrier, new ApprovalRequestNotification(request, signal),
                () => new ValueTask<object?>(ApprovalOutcome.Unavailable));
            return result is ApprovalOutcome outcome ? outcome : ApprovalOutcome.Unavailable;
        }
        catch
        {
            return ApprovalOutcome.Unavailable;
        }
    }

    private static bool HasOpenTurn(Session session)
    {
        for (var seq = session.Seq - 1; seq >= 0; seq--)
        {
            switch (session.EventAt(seq)?.Type)
            {
                case SessionEventTypes.TurnStart:
                    return true;
                case SessionEventTypes.TurnEnd:
                    return false;
            }
        }
        return false;
    }

    private static string WireName(ApprovalPolicy policy) => policy switch
    {
        ApprovalPolicy.Never => "never",
        ApprovalPolicy.Auto => "full access",
        _ => "ask",
    };
}

public static class ApprovalAnswerers
{
    public static IDisposable AutoApprove(Context ctx)
        => Answerer(ctx, ApprovalOutcome.AllowedOnce);

    public static IDisposable DenyAll(Context ctx)
        => Answerer(ctx, ApprovalOutcome.Rejected);

    public static IDisposable AutoApproveScoped(Context scopeCtx)
    {
        var remove = scopeCtx.OnWaterfall<ApprovalRequestNotification>(
            (_, _) => ValueTask.FromResult<object?>(ApprovalOutcome.AllowedOnce),
            new EventOptions { Prepend = true });
        return new DisposeAction(() => remove());
    }

    private static DisposeAction Answerer(Context ctx, ApprovalOutcome outcome)
    {
        var remove = ctx.OnWaterfall<ApprovalRequestNotification>(
            (_, _) => ValueTask.FromResult<object?>(outcome),
            new EventOptions { Global = true });
        return new DisposeAction(() => remove());
    }
}

internal sealed class DisposeAction(Action dispose) : IDisposable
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

internal static class ApprovalCodecRegistration
{
    // 启动时由生成目录显式调用：审批事件可能在 ApprovalService 构造之前被日志读写。
    [DshPluginInitializer]
    internal static void Register()
    {
        SessionEventCodec.Register<ApprovalAskedPayload>(ApprovalEvents.Asked);
        SessionEventCodec.Register<ApprovalDecidedPayload>(ApprovalEvents.Decided);
        SessionEventCodec.Register<ApprovalPolicyPayload>(ApprovalEvents.Policy);
        SessionEventCodec.Register<ApprovalGrantedPayload>(ApprovalEvents.Granted);
        SessionEventRelations.Register<ApprovalAskedPayload>(ApprovalEvents.Asked, payload => payload.CallId is { } callId
            ? [new SessionEventRelation.Opens(Asked(payload.Id)), new SessionEventRelation.RefersTo(SessionEventRelations.ToolCall(callId), SessionEventEdgeKind.Approves)]
            : [new SessionEventRelation.Opens(Asked(payload.Id))]);
        SessionEventRelations.Register<ApprovalDecidedPayload>(
            ApprovalEvents.Decided,
            payload => [new SessionEventRelation.RefersTo(Asked(payload.Id), SessionEventEdgeKind.Completes)]);
    }

    private static SessionEventCorrelation Asked(string id) => new(ApprovalEvents.Asked, id);
}
