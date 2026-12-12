using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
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
    private readonly IWorkspaceHost _host;
    private readonly RemoteSessionView _view;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private volatile AgentStatus _status = AgentStatus.Idle;
    /** 一轮结束前一直是未完成状态; 空闲时为空, `WhenIdle` 直接返回。 */
    private TaskCompletionSource? _idle;
    private bool _disposed;

    private RemoteAgent(Context ctx, IWorkspaceHost host, RemoteSessionView view, AgentOptions options)
    {
        Ctx = ctx;
        _host = host;
        _view = view;
        Options = options;
        ScopeKey = new ScopeKey();
    }

    public SessionId Id => Session.Id;

    public AgentId AgentId => Session.Header.AgentId ?? AgentId.FromSession(Id);

    public Session Session => _view.Session;

    public ScopeKey ScopeKey { get; }

    public Context Ctx { get; }

    public AgentStatus Status => _status;

    public AgentOptions Options { get; }

    /**
     * 接管一个已在 host 里的会话: 视图负责快照 + 实时订阅, 这里只包一层 `IAgent` 的发送/打断语义。
     * `cancellationToken` 只约束握手, 之后的推送活到 `Dispose`。
     */
    public static async Task<RemoteAgent> OpenAsync(
        Context ctx,
        IWorkspaceHost host,
        string sessionId,
        AgentOptions options,
        CancellationToken cancellationToken)
    {
        var view = await RemoteSessionView.OpenAsync(ctx, host, sessionId, cancellationToken).ConfigureAwait(false);
        var agent = new RemoteAgent(ctx, host, view, options);
        agent.BecomeIdle();
        return agent;
    }

    public void Send(UserMessage message, string target, bool wakeup) => Prompt(message);

    public void Followup(UserMessage message) => Prompt(message);

    public void Steer(UserMessage message) => Prompt(message);

    public void Inject(UserMessage message) => Prompt(message);

    /** 文本与图片一起发给宿主: 附件字节在本进程按内容寻址存着, 这里只把引用换成宿主认的 base64。 */
    private void Prompt(UserMessage message)
    {
        var text = Flatten(message);
        var images = ImagesOf(message);
        if (text.Length == 0 && images.Count == 0)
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
                await _host.SendMessageAsync(Id.Value, text, images, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                BecomeIdle();
            }
        });
    }

    private IReadOnlyList<RemoteImageBlock> ImagesOf(UserMessage message)
    {
        if (Ctx.Get<IAttachmentStore>(FileAttachmentStore.ServiceName, false) is not { } store)
            return [];
        var images = new List<RemoteImageBlock>();
        foreach (var image in message.Content.OfType<ImageBlock>())
        {
            if (!store.TryRead(image.Attachment.AttachmentId, out var bytes))
                continue;
            images.Add(new RemoteImageBlock(
                image.Attachment.MediaType, image.Attachment.Width, image.Attachment.Height,
                image.Attachment.Name, Convert.ToBase64String(bytes)));
        }
        return images;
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
                await _host.InterruptAsync(Id.Value, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 宿主已经不认这个会话: 没有可打断的对象。
            }
        });
        MarkIdle();
    }

    /** 空闲时立即完成; 正在跑就等这一轮结束 —— 轮次结束由宿主推来的 TurnEnd 事件驱动。 */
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
        _view.Dispose();
    }
}
