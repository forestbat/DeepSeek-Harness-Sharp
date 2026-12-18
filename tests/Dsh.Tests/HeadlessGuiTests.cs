using Avalonia.Threading;

namespace Dsh.Tests;

/**
 * headless 会话只有一条调度线程, 而且进程里只有一个 Dispatcher.UIThread。
 * 用例卡住时若不把调度线程放回队列, 之后每个 GUI 用例都会撞在一条不属于自己的线程上(并报线程归属异常),
 * 一次超时会变成整片假失败 —— 这里守住"到点就让调度线程回到队列"这件事。
 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class HeadlessGuiTests
{
    [Fact]
    public async Task StalledBody_ReleasesTheDispatcher_SoLaterTestsKeepRunning()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => HeadlessGui.RunAsync(
            async () => await Task.Delay(Timeout.Infinite, TestContext.Current.CancellationToken),
            TimeSpan.FromMilliseconds(200)));

        await HeadlessGui.RunAsync(() =>
        {
            Assert.True(Dispatcher.UIThread.CheckAccess(), "卡住的用例之后, 调度线程必须仍然属于 Dispatcher.UIThread");
            return Task.CompletedTask;
        });
    }
}
