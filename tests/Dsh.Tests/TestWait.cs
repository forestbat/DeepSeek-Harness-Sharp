namespace Dsh.Tests;

/** 测试里的等待收口到这一处: 轮询条件到成立为止, 调用点只声明自己的预算、间隔与失败文案。 */
internal static class TestWait
{
    /** 轮询到条件成立; 超时返回 false, 不做断言。 */
    public static async Task<bool> EventuallyAsync(Func<bool> condition, CancellationToken cancellationToken, TimeSpan timeout,
        TimeSpan? interval = null, Action? pump = null)
    {
        var step = interval ?? TimeSpan.FromMilliseconds(10);
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            pump?.Invoke();
            if (condition())
                return true;
            if (Environment.TickCount64 >= deadline)
                return false;
            await Task.Delay(step, cancellationToken);
        }
    }

    /** 异步条件版本: 每轮 await condition()。 */
    public static async Task<bool> EventuallyAsync(Func<Task<bool>> condition, CancellationToken cancellationToken,
        TimeSpan timeout, TimeSpan? interval = null)
    {
        var step = interval ?? TimeSpan.FromMilliseconds(10);
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (true)
        {
            if (await condition())
                return true;
            if (Environment.TickCount64 >= deadline)
                return false;
            await Task.Delay(step, cancellationToken);
        }
    }

    /** 条件必须成立: 超时以断言失败结束, 文案是 failure 加可选的现场诊断。 */
    public static async Task RequiredAsync(Func<bool> condition, CancellationToken cancellationToken, TimeSpan timeout,
        string failure, TimeSpan? interval = null, Action? pump = null, Func<string>? diagnostics = null)
    {
        if (await EventuallyAsync(condition, cancellationToken, timeout, interval, pump))
            return;
        Assert.Fail(diagnostics is null ? failure : $"{failure} {diagnostics()}");
    }

    /** 异步条件版本。 */
    public static async Task RequiredAsync(Func<Task<bool>> condition, CancellationToken cancellationToken, TimeSpan timeout,
        string failure, TimeSpan? interval = null)
    {
        if (await EventuallyAsync(condition, cancellationToken, timeout, interval))
            return;
        Assert.Fail(failure);
    }

    /** 条件必须成立: 超时抛 TimeoutException, 给按异常语义断言的调用方。 */
    public static async Task ThrowOnTimeoutAsync(Func<bool> condition, CancellationToken cancellationToken, TimeSpan timeout,
        string failure, TimeSpan? interval = null)
    {
        if (!await EventuallyAsync(condition, cancellationToken, timeout, interval))
            throw new TimeoutException(failure);
    }
}
