using System.Collections.Concurrent;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Workspace;

/**
 * 端点起来后把首个请求要付的会话冷启动成本提前付掉。
 *
 * 候选语言来自工作区本身(LspLanguageDiscovery); 真实调用命中的语言由 Promote 插到队首。
 * 只做 spawn + initialize: 解决方案载入随仓库规模增长, 留给真实请求。
 * 起不来的语言只跳过, 真实请求会给出安装提示。
 */
internal sealed class LspWarmup : IDisposable
{
    private readonly LspToolSession _session;
    private readonly string _root;
    private readonly ConcurrentQueue<string> _promoted = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;

    private LspWarmup(LspToolSession session, string root)
    {
        _session = session;
        _root = root;
        _worker = Task.Run(() => RunAsync(_stop.Token));
    }

    /** 只有项目根才预热; 返回 null 表示这个目录不值得扫。 */
    public static LspWarmup? Start(LspToolSession session, string root)
        => LspLanguageDiscovery.HasProjectMarkers(root) ? new LspWarmup(session, root) : null;

    public void Promote(string language) => _promoted.Enqueue(language);

    private async Task RunAsync(CancellationToken stop)
    {
        var started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var language in await CandidatesAsync(stop).ConfigureAwait(false))
            {
                if (stop.IsCancellationRequested)
                    return;
                await WarmAsync(Next(language), started, stop).ConfigureAwait(false);
            }

            while (!stop.IsCancellationRequested && _promoted.TryDequeue(out var language))
                await WarmAsync(language, started, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 端点关闭: 预热到此结束。
        }
    }

    private Task<IReadOnlyList<string>> CandidatesAsync(CancellationToken stop)
        => Task.Run(() => LspLanguageDiscovery.Candidates(_root), stop);

    private string Next(string fallback) => _promoted.TryDequeue(out var promoted) ? promoted : fallback;

    private async Task WarmAsync(string language, HashSet<string> started, CancellationToken stop)
    {
        if (!started.Add(language))
            return;
        try
        {
            await _session.WarmAsync(_root, language, stop).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _ = error;
        }
    }

    /** 关闭不等在途会话: 进程随端点退出, 阻塞关闭只会拖慢退出。 */
    public void Dispose()
    {
        _stop.Cancel();
        _ = _worker.ContinueWith(_ => _stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
