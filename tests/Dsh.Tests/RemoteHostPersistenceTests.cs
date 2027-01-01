using System.Text.Json;
using Dsh.Host;
using Dsh.RemoteHost;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class RemoteHostPersistenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;


    [Theory]
    [InlineData("[")]
    [InlineData("null")]
    public async Task InvalidSessionRegistry_FailsWithoutReplacingTheStoredSessions(string contents)
    {
        var root = TempTree.CreateDirectory("registry");
        try
        {
            var storePath = Path.Combine(root, "sessions.json");
            await File.WriteAllTextAsync(storePath, contents, Ct);

            await Assert.ThrowsAsync<JsonException>(async () =>
            {
                await using var registry = await HostSessionRegistry.OpenAsync(storePath, new HostPendingDecisions(), Ct);
            });

            Assert.Equal(contents, await File.ReadAllTextAsync(storePath, Ct));
            Assert.False(File.Exists($"{storePath}.tmp"));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 常驻 daemon + stdio 桥: 客户端断开后再接回来, 会话仍在(脱钩/重连)。 */
    [Fact(Explicit = true)]
    public async Task SessionsSurviveClientReconnectThroughBridge()
    {
        // 套接字路径有 108 字符上限: 用仓库内浅目录, 否则 <root>/run/host.sock 超长, daemon 绑不上。
        var root = TempTree.CreateSocketDirectory("rh");
        TempTree.AssertFitsMacOsSocketLimit(RemoteHostEndpoint.SocketPath(root));
        await using var backend = await TestRemoteHostBackend.CreateAsync(new() { Root = root }, Ct);
        var server = new RemoteHostServer(new RemoteHostServerOptions(null), backend);
        using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var daemon = Task.Run(() => RemoteHostListener.ServeLoopbackAsync(server, root, daemonCts.Token), Ct);
        try
        {
            await using (var first = await ConnectViaBridgeAsync(root, Ct))
            {
                var created = await first.Client.CreateSessionAsync("/work", cancellationToken: Ct);
                Assert.Equal("/work", created.Cwd);
            }

            // 第一次的客户端/桥都已断开, daemon 仍在; 重新连入应看到同一会话。
            await using var second = await ConnectViaBridgeAsync(root, Ct);
            var sessions = await second.Client.ListSessionsAsync(Ct);
            Assert.Contains(sessions, session => session.Cwd == "/work");
        }
        finally
        {
            await daemonCts.CancelAsync();
            try
            {
                await daemon;
            }
            catch (OperationCanceledException)
            {
            }

            TempTree.Delete(root);
        }
    }

    /** 半开/卡住的连接不能阻塞后续连接: 每条连接必须独立服务。 */
    [Fact(Explicit = true)]
    public async Task StuckConnectionDoesNotBlockNewConnections()
    {
        // 套接字路径有 108 字符上限: 用仓库内浅目录, 否则 <root>/run/host.sock 超长, daemon 绑不上。
        var root = TempTree.CreateSocketDirectory("rh");
        TempTree.AssertFitsMacOsSocketLimit(RemoteHostEndpoint.SocketPath(root));
        await using var backend = await TestRemoteHostBackend.CreateAsync(new() { Root = root }, Ct);
        var server = new RemoteHostServer(new RemoteHostServerOptions(null), backend);
        using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var daemon = Task.Run(() => RemoteHostListener.ServeLoopbackAsync(server, root, daemonCts.Token), Ct);
        try
        {
            // 第一条连接建立后不发任何数据(半开): 旧实现串行服务, 会让 daemon 卡在这条连接上。
            await using var stuck = await RemoteHostConnector.ConnectAsync(root, Ct);

            // 第二条连接应能正常完成握手与请求。
            await using var stream = await RemoteHostConnector.ConnectAsync(root, Ct);
            await using var client = await RemoteHostClient.ConnectAsync(stream, null, Ct);
            var info = await client.InfoAsync(Ct);
            Assert.Equal(HostProtocol.Version, info.ProtocolVersion);
        }
        finally
        {
            await daemonCts.CancelAsync();
            try
            {
                await daemon;
            }
            catch (OperationCanceledException)
            {
            }

            TempTree.Delete(root);
        }
    }

    /** 模拟 stdio-over-SSH: 一端是“ssh 客户端”, 另一端交给桥转发到 daemon。 */
    private static Task<LoopbackHostConnection> ConnectViaBridgeAsync(string root, CancellationToken cancellationToken)
        => LoopbackHostConnection.CreateAsync((stream, ct) => HostBridge.RunAsync(stream, root, ct), cancellationToken: cancellationToken);
}
