using System.Text.Json;
using Dsh.Agent;
using Dsh.Host;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tests;

/**
 * 窗格工具跑在宿主里, 数据来自 UI 发布上来的窗格快照(见 plans/会话库与宿主拓扑-2026-12-08.md §8.3)。
 * 这组用例走真实 host + 真实连接: 发布目录、调用工具、下发 pane_send 的输入、断连后目录一并消失。
 */
public sealed class HostPaneToolsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Published_pane_catalog_is_readable_through_the_host_tools()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("panes", cancellationToken);
        await PublishAsync(fixture, "window-a", cancellationToken);

        var rows = await ExecuteAsync(fixture, "pane_list", new { });
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("window-a", rows[0].GetProperty("window").GetString());
        Assert.Equal("chat", rows[0].GetProperty("kind").GetString());
        Assert.True(rows[0].GetProperty("focused").GetBoolean());
        Assert.Equal("pty-1", rows[1].GetProperty("ptyId").GetString());
    }

    [Fact]
    public async Task Pane_read_returns_the_published_tail_lines()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("panes-reading", cancellationToken);
        await PublishAsync(fixture, "window-b", cancellationToken);

        var read = await ExecuteAsync(fixture, "pane_read", new { paneId = 1, lines = 2 });
        Assert.Equal("shell", read.GetProperty("kind").GetString());
        Assert.True(read.GetProperty("truncated").GetBoolean());
        Assert.Equal(
            ["a.txt", "b.txt"],
            read.GetProperty("lines").EnumerateArray().Select(line => line.GetString()).ToArray());
    }

    [Fact]
    public async Task Pane_send_queues_input_to_the_window_that_published_the_pane()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("panes-sending", cancellationToken);
        var panes = await PublishAsync(fixture, "window-c", cancellationToken);

        var sent = await ExecuteAsync(fixture, "pane_send", new { paneId = 1, kind = "text", text = "echo hi\r" });
        Assert.Equal("window-c", sent.GetProperty("window").GetString());

        // 输入排在队列里, 由所属窗口下一次 poll 取走 —— 这正是 UI 侧 PanePublisher 的循环。
        var input = Assert.Single(await panes.PollPaneInputsAsync("window-c", cancellationToken));
        Assert.Equal(1, input.PaneId);
        Assert.Equal("text", input.Kind);
        Assert.Equal("echo hi\r", input.Payload);
    }

    [Fact]
    public async Task Unknown_panes_are_reported_instead_of_silently_ignored()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("panes-missing", cancellationToken);
        await PublishAsync(fixture, "window-d", cancellationToken);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ExecuteAsync(fixture, "pane_read", new { paneId = 42 }));
        Assert.Contains("not published by any UI window", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disconnecting_the_window_retracts_its_catalog_and_hides_the_tools()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var fixture = await HarnessHostFixture.CreateAsync("panes-drop", cancellationToken);
        var stream = await RemoteHostConnector.ConnectAsync(fixture.Root, cancellationToken);
        var client = await RemoteHostClient.ConnectAsync(stream, null, "pane-drop", cancellationToken);
        var panes = client.GetCapability<IWorkspacePanes>()
            ?? throw new InvalidOperationException("the host advertises no pane registry");
        await panes.PublishPanesAsync(
            new RemotePaneWindow("window-e", "session-main", [new RemotePane(0, "chat", "main", Focused: true)]),
            cancellationToken);
        var tools = fixture.Environment.App.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
        Assert.Contains(tools.Schemas(), schema => schema.Name == "pane_list");

        // 断连即撤掉窗口表: 没有 UI 时窗格工具从工具表里消失, 无 UI 的会话不必为这份 schema 付上下文。
        await client.DisposeAsync();
        await WaitUntilAsync(() => !tools.Schemas().Any(schema => schema.Name == "pane_list"), cancellationToken);
        Assert.DoesNotContain(tools.Schemas(), schema => schema.Name is "pane_read" or "pane_send");

    }

    /** 发布一份两窗格的目录: 0 号聊天窗格(有焦点) + 1 号 shell 窗格(有尾行)。 */    private static async Task<IWorkspacePanes> PublishAsync(
        HarnessHostFixture fixture, string windowId, CancellationToken cancellationToken)
    {
        var client = await fixture.ConnectAsync("pane-test", cancellationToken);
        var panes = client.GetCapability<IWorkspacePanes>()
            ?? throw new InvalidOperationException("the host advertises no pane registry");
        await panes.PublishPanesAsync(new RemotePaneWindow(windowId, "session-main",
        [
            new RemotePane(0, "chat", "main", Focused: true, SessionId: "session-main"),
            new RemotePane(1, "shell", "shell", Focused: false, PtyId: "pty-1", Command: "bash", Lines: ["$ ls", "a.txt", "b.txt"]),
        ]), cancellationToken);
        return panes;
    }

    /** 执行一个宿主侧工具并返回它的结构化输出(与 agent 循环拿到的同一个值)。 */
    private static async Task<JsonElement> ExecuteAsync(HarnessHostFixture fixture, string tool, object arguments)
    {
        var definition = fixture.Environment.App.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!.Get(tool)
            ?? throw new InvalidOperationException($"tool {tool} is not registered");
        var callId = ToolCallId.Create(Guid.NewGuid().ToString("N"));
        var context = new ToolRunContext
        {
            Name = tool,
            CallId = callId,
            RootCallIdValue = callId,
            Arguments = JsonSerializer.SerializeToElement(arguments),
            Signal = TestContext.Current.CancellationToken,
        };
        var value = await definition.Execute(JsonSerializer.SerializeToElement(arguments), context);
        return JsonSerializer.SerializeToElement(value);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(50, cancellationToken);
        }
        Assert.Fail("the pane catalog was not retracted before the deadline");
    }
}


