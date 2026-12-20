using System.Threading.Channels;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Workspace;

/**
 * 端点起来后把真实调用命中的语言的会话冷启动成本提前付掉。
 *
 * 只预热 Promote 过的语言, 不再扫描根目录把每门候选语言都拉起来: 一个成型的项目里可能同时有
 * Go/Python/Lua 服务的源码, 预先拉起全部语言会同时占住多份内存, 与容量淘汰的初衷相悖。
 * 只做 spawn + initialize: 解决方案载入随仓库规模增长, 留给真实请求。
 * 起不来的语言只跳过, 真实请求会给出安装提示。
 */
internal sealed class LspWarmup : IDisposable
{
    private readonly LspToolSession _session;
    private readonly string _root;
    private readonly Channel<string> _promoted = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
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

    public void Promote(string language) => _promoted.Writer.TryWrite(language);

    private async Task RunAsync(CancellationToken stop)
    {
        var started = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await foreach (var language in _promoted.Reader.ReadAllAsync(stop).ConfigureAwait(false))
                await WarmAsync(language, started, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 端点关闭: 预热到此结束。
        }
    }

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
