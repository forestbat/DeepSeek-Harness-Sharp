using Dsh.Core;
using Dsh.Llm;
using Dsh.Tui;
using Dsh.Workspace;

namespace Dsh.Tests;

/**
 * TUI 在客户端模式下必须看得见宿主的会话: `/session` 的目录、删除与分叉都问会话持有者。
 *
 * 守的是"TUI 只是 UI"这条线: 本进程没有会话库, 一切会话数据都得从宿主来。
 */
public sealed class TuiRemoteSessionsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task SessionCatalogComesFromTheHost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("tui-sessions", cancellationToken);
        var client = await fixture.ConnectAsync("tui", cancellationToken);
        var created = await client.CreateSessionAsync(fixture.Environment.App.Home.Root, cancellationToken);
        await client.SessionEditing.RenameSessionAsync(created.Id, "目录里的名字", cancellationToken);

        var sessions = new RemoteTuiSessions(client, fixture.Environment.App.Ctx);
        var listed = await sessions.ListAsync(cancellationToken);
        var entry = Assert.Single(listed, session => session.Id == created.Id);
        Assert.Equal("目录里的名字", entry.Title);
    }

    [Fact]
    public async Task DeletingASessionGoesThroughTheHost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("tui-delete", cancellationToken);
        var client = await fixture.ConnectAsync("tui", cancellationToken);
        var created = await client.CreateSessionAsync(fixture.Environment.App.Home.Root, cancellationToken);

        var sessions = new RemoteTuiSessions(client, fixture.Environment.App.Ctx);
        await sessions.DeleteAsync(created.Id, cancellationToken);

        await WaitUntilAsync(
            async () => (await client.ListSessionsAsync(cancellationToken)).All(session => session.Id != created.Id),
            cancellationToken);
    }

    [Fact]
    public async Task ForkingASessionHappensOnTheHost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("tui-fork", cancellationToken);
        var client = await fixture.ConnectAsync("tui", cancellationToken);
        var created = await client.CreateSessionAsync(fixture.Environment.App.Home.Root, cancellationToken);
        // 分叉点要落在一条真实用户消息上: 宿主按"这条消息所属回合之前"切前缀。
        await client.SendMessageAsync(created.Id, "分叉点", [], cancellationToken);
        await WaitUntilAsync(
            async () => (await client.GetSessionSnapshotAsync(created.Id, cancellationToken)).Events
                .Any(sessionEvent => sessionEvent.Data is UserMessagePayload),
            cancellationToken);
        var snapshot = await client.GetSessionSnapshotAsync(created.Id, cancellationToken);
        var seq = snapshot.Events.First(sessionEvent => sessionEvent.Data is UserMessagePayload).Seq;

        var sessions = new RemoteTuiSessions(client, fixture.Environment.App.Ctx);
        var forked = await sessions.ForkAsync(created.Id, seq, cancellationToken);

        Assert.NotEqual(created.Id, forked);
        var listed = await client.ListSessionsAsync(cancellationToken);
        Assert.Contains(listed, session => session.Id == forked);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(100, cancellationToken);
        }
        Assert.Fail("condition was not met before the deadline");
    }
}
