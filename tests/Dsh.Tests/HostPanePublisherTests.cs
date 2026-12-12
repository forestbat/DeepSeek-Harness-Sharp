using Dsh.RemoteHost;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * 真实的 TUI(跑在工程自身 PTY 里)连上真实宿主之后, 宿主应该看得见它的窗格:
 * 这条用例守的是端到端的那一段 —— TuiRunner 挂 PanePublisher → host.pane.publish → 宿主把 pane_* 放进工具表。
 */
public sealed class HostPanePublisherTests
{
    private static readonly TimeSpan Ready = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_running_tui_publishes_its_panes_to_the_host()
    {
        using var harness = await PtyTuiHarness.StartAsync();
        var text = await harness.WaitForAsync("Enter 发送", Ready);
        Assert.Contains("Enter 发送", text);

        var client = await ConnectAsync(harness.Home);
        try
        {
            var sessionId = await WaitForSessionAsync(client);
            // 发布是节流的(1 s 一拍): 等宿主把窗口登记进来, 工具才会出现在这张表里。
            var tools = await WaitForToolsAsync(client, sessionId);
            Assert.Contains("pane_list", tools);
            Assert.Contains("pane_read", tools);
            Assert.Contains("pane_send", tools);
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    /** TUI 启动即建会话: 会话要等宿主把它登记进会话表, 之后才谈得上"这张表里有哪些工具"。 */
    private static async Task<string> WaitForSessionAsync(RemoteHostClient client)
    {
        var deadline = DateTime.UtcNow + Ready;
        while (DateTime.UtcNow < deadline)
        {
            var sessions = await client.ListSessionsAsync(TestContext.Current.CancellationToken);
            if (sessions.Count == 0)
                sessions = await client.ListHostSessionsAsync(TestContext.Current.CancellationToken);
            if (sessions.Count > 0)
                return sessions[0].Id;
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
        Assert.Fail("the running TUI registered no session on its host before the deadline");
        return "";
    }

    private static async Task<RemoteHostClient> ConnectAsync(string home)
    {
        var deadline = DateTime.UtcNow + Ready;
        while (true)
        {
            try
            {
                var stream = await RemoteHostConnector.ConnectAsync(home, TestContext.Current.CancellationToken);
                return await RemoteHostClient.ConnectAsync(stream, null, "pane-publisher", TestContext.Current.CancellationToken);
            }
            catch (Exception error) when (DateTime.UtcNow < deadline && error is IOException or System.Net.Sockets.SocketException)
            {
                // 宿主还在启动: 端点文件就绪之前连不上是正常的。
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
        }
    }

    private static async Task<IReadOnlyList<string>> WaitForToolsAsync(RemoteHostClient client, string sessionId)
    {
        var deadline = DateTime.UtcNow + Ready;
        IReadOnlyList<string> tools = [];
        while (DateTime.UtcNow < deadline)
        {
            tools = await client.ListToolsAsync(sessionId, TestContext.Current.CancellationToken);
            if (tools.Contains("pane_list"))
                return tools;
            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
        return tools;
    }
}

