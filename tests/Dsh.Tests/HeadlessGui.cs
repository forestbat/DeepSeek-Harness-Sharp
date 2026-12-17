using Avalonia.Headless;

namespace Dsh.Tests;

/** AvaloniaFact 的自托管替代: 在 headless 会话的 UI 线程上异步执行测试体。 */
/** Avalonia.Headless.XUnit 12.1.2 依赖 xunit.v3.extensibility.core 3.2.2, 与本仓库 xunit.v3 4.0.1 不兼容(发现阶段 MissingMethodException), 故自行实现等价集成。 */
internal static class HeadlessGui
{
    /**
     * 用例限时必须比用例内部的等待保护更宽松(GuiTestEnvironment.PumpAsync 是 30s)。
     * 先到点会把"本来能报出条件不满足"的慢用例压成一句干瘪的 TimeoutException。
     */
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    /** 限时落在调度线程里: 到点后调度线程就该回到队列, 这段宽限只留给"连限时都发不出来"的同步卡死。 */
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(10);

    /**
     * 跑在 HeadlessGui 里的用例可以挂在 [Fact(Timeout = ...)] 上的看门狗。
     *
     * 必须**大于** Timeout + ExitGrace: xunit 的看门狗到点会直接打断测试体, 而 HeadlessGui 只有自己兜底失败时
     * 才能把调度线程放回队列; 看门狗更早就等于把一条卡住的调度线程留在原地, 之后每个 GUI 用例都跟着失败。
     * 这里留出夹具准备(真实宿主进程/文件仓库)的余量, 与被测行为无关。
     */
    public const int FactTimeoutMilliseconds = 60_000;

    private static readonly Lock Gate = new();

    private static HeadlessUnitTestSession? _sharedSession;

    /** 把调度线程同步卡死的用例名: 到了这一步换会话也救不回来, 后面的用例直接报出原因。 */
    private static string? _stuckBy;

    /** 整个进程只跑一条 headless 调度线程; 所有用例经 GuiSerialCollection 串行, 不会并发进队列。 */
    private static HeadlessUnitTestSession AcquireSession()
    {
        lock (Gate)
        {
            return _sharedSession ??= HeadlessUnitTestSession.StartNew(
                typeof(GuiHeadlessAppBuilder),
                AvaloniaTestIsolationLevel.PerTest);
        }
    }

    /**
     * 连限时都发不出来(测试体把调度线程同步卡死)时的收尾: 记下是谁, 并把这条会话丢掉。
     * 换新会话并不能把 Avalonia 的 UI 调度线程换掉(Dispatcher.UIThread 是进程唯一的), 所以后续用例不再往新会话里投,
     * 直接报出这件事, 而不是撞一堆"这个对象属于另一个线程"的假失败。
     */
    private static void DiscardIfUnsettled(HeadlessUnitTestSession active, Task dispatched)
    {
        if (dispatched.IsCompleted)
            return;

        Volatile.Write(ref _stuckBy, Culprit());
        lock (Gate)
        {
            if (!ReferenceEquals(_sharedSession, active))
                return;
            _sharedSession = null;
        }

        // 卡住的会话要 await 一条永不结束的调度线程, 因此不能同步 Dispose; 丢给线程池自行了结。
        _ = Task.Run(async () => await active.DisposeAsync().ConfigureAwait(false));
    }

    private static string Culprit()
        => TestContext.Current.Test?.TestDisplayName ?? TestContext.Current.TestCase?.TestClassName ?? "前一个用例";

    public static Task RunAsync(Action test)
        => RunAsync(() =>
        {
            test();
            return Task.CompletedTask;
        });

    /**
     * 异步执行测试体并 await, 不回退为同步阻塞。
     * Dispatch 的 Task 在 headless dispatcher 线程上完成; 若把它的续体交给 xunit 直接在 dispatcher 线程上内联执行,
     * xunit 的测试收尾逻辑会占住该线程, 此后任何 Dispatch 都永不返回(整套测试挂死)。
     * 故经 RunContinuationsAsynchronously 的桥接 Task 把消费方续体甩回线程池。
     * 限时套在被投递体**里面**: 测试体没在限时内结束就让它失败并返回, 调度线程回到队列, 后面的用例照常跑。
     * timeout 只给"要跑整段真实会话矩阵"的用例使用: 默认值会把这些用例判成超时而不是失败。
     */
    public static async Task RunAsync(Func<Task> test, TimeSpan? timeout = null)
    {
        if (Volatile.Read(ref _stuckBy) is { } stuck)
            throw new InvalidOperationException($"headless 调度线程被 {stuck} 同步卡死, 本进程剩余的 GUI 用例无法运行");
        var active = AcquireSession();
        var limit = timeout ?? Timeout;
        var dispatched = active.Dispatch(async () =>
        {
            var body = test();
            try
            {
                await body.WaitAsync(limit).ConfigureAwait(true);
            }
            catch (TimeoutException) when (!body.IsCompleted)
            {
                throw new TimeoutException($"用例在 {limit.TotalSeconds:0}s 内没有结束; 调度线程已放回队列, 后续用例继续运行");
            }
            return true;
        }, TestContext.Current.CancellationToken);
        try
        {
            await BridgeToPool(dispatched).WaitAsync(limit + ExitGrace, TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            DiscardIfUnsettled(active, dispatched);
            throw;
        }
    }

    /** 续体调度到线程池: 桥接 Task 完成于 dispatcher 线程, 但 RunContinuationsAsynchronously 保证等待方在线程池上继续。 */
    private static Task BridgeToPool(Task dispatched)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = dispatched.ContinueWith(
            finished =>
            {
                if (finished.IsCanceled)
                    completion.TrySetCanceled(TestContext.Current.CancellationToken);
                else if (finished.IsFaulted)
                    completion.TrySetException(finished.Exception!.InnerExceptions);
                else
                    completion.TrySetResult();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return completion.Task;
    }
}
