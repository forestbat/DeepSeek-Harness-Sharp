using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 远端会话在本进程的替身: 会话内容由 host 推送, 输入转发给 host。
 *
 * TUI 因此可以只做 UI —— 会话本体(agent、工具、模型调用)在 host 进程里, TUI 崩了或换一个前端都不影响它。
 * 这里只实现 `IAgent` 的界面所需部分: 窗格读 `Session`, 输入走 `Send/Followup/Steer/Inject`, 打断走 `Cancel`。
 */
internal sealed class RemoteAgent : IAgent, IDisposable
{
    private readonly IWorkspaceAgents _agents;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private volatile AgentStatus _status = AgentStatus.Idle;
    /** 一轮结束前一直是未完成状态; 空闲时为空, `WhenIdle` 直接返回。 */
    private TaskCompletionSource? _idle;
    private bool _disposed;

    private RemoteAgent(Context ctx, IWorkspaceAgents agents, Session session, AgentOptions options)
    {
        Ctx = ctx;
        _agents = agents;
        Session = session;
        Options = options;
        ScopeKey = new ScopeKey();
    }

    public SessionId Id => Session.Id;

    public Session Session { get; }

    public ScopeKey ScopeKey { get; }

    public Context Ctx { get; }

    public AgentStatus Status => _status;

    public AgentOptions Options { get; }

    /**
     * 接管一个已在 host 里活着的会话: 先取整份快照落到本地 `Session`, 再从快照末尾订阅实时事件。
     * `cancellationToken` 只约束这段握手, 之后的推送活到 `Dispose`。
     */
    public static async Task<RemoteAgent> OpenAsync(
        Context ctx,
        IWorkspaceHost host,
        string sessionId,
        AgentOptions options,
        CancellationToken cancellationToken)
    {
        var snapshot = await host.GetSessionSnapshotAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var session = Session.FromRestore(
            SessionId.Create(sessionId), snapshot.Events, snapshot.Header, inheritedEventCount: 0);
        var agent = new RemoteAgent(ctx, host.Agent, session, options);
        _ = Task.Run(() => agent.PumpAsync(host, sessionId, snapshot.Events.Count));
        return agent;
    }

    /** 实时事件: 逐条追加到本地会话。连接断了就把状态落回 Idle —— UI 不再显示"正在生成"。 */
    private async Task PumpAsync(IWorkspaceHost host, string sessionId, long fromSeq)
    {
        try
        {
            await foreach (var frame in host.SubscribeAsync(sessionId, fromSeq, _lifetime.Token).ConfigureAwait(false))
            {
                if (frame.Event is not { } sessionEvent)
                    continue;
                lock (_gate)
                {
                    if (sessionEvent.Seq < Session.Seq)
                        continue;
                    // 序号对齐时直接追加; 出现空洞说明本地与宿主错位, 交给下一次 Resume 重建。
                    if (sessionEvent.Seq > Session.Seq)
                        continue;
                    Session.Append(sessionEvent.Data, sessionEvent.SurfaceOp);
                }
            }
        }
        catch (Exception)
        {
            // 宿主断开/被重启: 会话来源没了, 这里只把状态收干净。
        }
        BecomeIdle();
    }

    public void Send(UserMessage message, string target, bool wakeup) => Prompt(message);

    public void Followup(UserMessage message) => Prompt(message);

    public void Steer(UserMessage message) => Prompt(message);

    public void Inject(UserMessage message) => Prompt(message);

    private void Prompt(UserMessage message)
    {
        var text = Flatten(message);
        if (text.Length == 0)
            return;
        lock (_gate)
        {
            _status = AgentStatus.Running;
            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _agents.PromptAgentAsync(Id.Value, text, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                BecomeIdle();
            }
        });
    }

    /** 一轮结束的标志来自宿主推来的事件; UI 只关心"能不能再发"。 */
    public void MarkIdle() => BecomeIdle();

    private void BecomeIdle()
    {
        TaskCompletionSource? idle;
        lock (_gate)
        {
            _status = AgentStatus.Idle;
            idle = _idle;
            _idle = null;
        }
        idle?.TrySetResult();
    }

    public void Cancel(AgentCancelCause cause, bool keepInbox = false)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _agents.CancelAgentAsync(Id.Value, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 宿主已经不认这个会话: 没有可打断的对象。
            }
        });
        MarkIdle();
    }

    /** 空闲时立即完成; 正在跑就等这一轮结束。 */
    public Task WhenIdle()
    {
        lock (_gate)
            return _idle?.Task ?? Task.CompletedTask;
    }

    private static string Flatten(UserMessage message)
        => string.Join("\n", message.Content.OfType<TextBlock>().Select(block => block.Text));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}


