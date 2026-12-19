using System.Text.Json;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Client;

/**
 * 服务器工作量进度 ($/progress) 的本机视图。
 *
 * begin 开一段, end 收一段, report 只更新说明; 服务器加载解决方案期间照样回答请求,
 * 所以工具面要据此把结果标成 partial, 而不是当成完整答案。
 */
public sealed class LspProgressTracker
{
    private const string ServerStatusToken = "serverStatus";
    private readonly object _gate = new();
    private readonly HashSet<string> _tokens = new(StringComparer.Ordinal);
    private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsWorking
    {
        get
        {
            lock (_gate)
                return _tokens.Count > 0;
        }
    }

    /** 最近一次 begin/report 的标题或说明; 没有进行中的工作时为 null。 */
    public string? Detail { get; private set; }

    /** 进度文本里点名"正在加载 N 个项目"时的 N; 没有这类说明时为 null。 */
    public int? PendingProjects { get; private set; }

    /** 等手头这段工作结束: 最后一段 progress 结束的同一刻完成, 不靠定时轮询。 */
    public Task WaitForIdleAsync(CancellationToken cancellationToken)
    {
        Task wait;
        lock (_gate)
            wait = _tokens.Count == 0 ? Task.CompletedTask : _idle.Task;
        return wait.WaitAsync(cancellationToken);
    }

    public void Apply(JsonElement? parameters)
    {
        var value = LspJson.Property(parameters, "value");
        var token = TokenKey(LspJson.Property(parameters, "token"));
        var kind = LspJson.String(value, "kind");
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            switch (kind)
            {
                case "begin":
                    if (token is not null)
                    {
                        if (_tokens.Count == 0)
                            _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _tokens.Add(token);
                    }
                    Detail = LspJson.String(value, "title") ?? LspJson.String(value, "message") ?? Detail;
                    break;
                case "report":
                    Detail = LspJson.String(value, "message") ?? Detail;
                    break;
                case "end":
                    if (token is not null)
                        _tokens.Remove(token);
                    if (_tokens.Count == 0)
                    {
                        Detail = null;
                        idle = _idle;
                    }
                    break;
            }
            PendingProjects = ProjectCount(Detail);
        }
        idle?.TrySetResult();
    }

    /**
     * rust-analyzer 的 experimental/serverStatus: quiescent=false 表示还在载入, true 表示就绪。
     * 它不挂 $/progress token, 没有这一条时, 初始化后的第一段等待会漏掉。
     */
    public void ApplyServerStatus(JsonElement? parameters)
    {
        var health = LspJson.String(parameters, "health");
        var message = LspJson.String(parameters, "message");
        var quiescent = LspJson.Boolean(parameters, "quiescent");
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            if (quiescent)
            {
                _tokens.Remove(ServerStatusToken);
                if (_tokens.Count == 0)
                {
                    Detail = null;
                    idle = _idle;
                }
            }
            else
            {
                if (_tokens.Count == 0)
                    _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _tokens.Add(ServerStatusToken);
                Detail = message ?? health ?? Detail;
            }
            PendingProjects = ProjectCount(Detail);
        }
        idle?.TrySetResult();
    }

    private static int? ProjectCount(string? detail)
    {
        if (string.IsNullOrEmpty(detail))
            return null;
        if (!detail.Contains("project", StringComparison.OrdinalIgnoreCase) && !detail.Contains("项目", StringComparison.Ordinal))
            return null;
        var index = 0;
        while (index < detail.Length && !char.IsDigit(detail[index]))
            index++;
        var start = index;
        while (index < detail.Length && char.IsDigit(detail[index]))
            index++;
        return index > start && int.TryParse(detail.AsSpan(start, index - start), out var count) ? count : null;
    }

    private static string? TokenKey(JsonElement? token)
        => token is { } value
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;
}
