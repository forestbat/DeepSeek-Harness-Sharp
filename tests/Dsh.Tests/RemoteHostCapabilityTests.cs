using StreamJsonRpc.Protocol;
using StreamJsonRpc;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dsh.Boot;
using Dsh.Runtime;
using Dsh.Core;
using Dsh.Host;
using Dsh.GitInspect;
using Dsh.Interaction;
using Dsh.Transport;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class RemoteHostCapabilityTests
{
    /** 旧代理收到的是 JSON-RPC 位置参数数组, 转发前要拆回单个载荷。 */
    private static JsonElement? Single(JsonElement? parameters)
        => parameters is { ValueKind: JsonValueKind.Array } array
            ? array.GetArrayLength() == 0 ? null : array[0]
            : parameters;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 5000)]
    public async Task SessionsToolsFilesAndMessageFlowOverTheWire()
    {
        await using var backend = await TestRemoteHostBackend.CreateAsync(Ct);
        await using var fixture = await ConnectHostAsync(backend, TestContext.Current.CancellationToken);
        var client = fixture.Client;

        Assert.Empty(await client.ListSessionsAsync(Ct));
        var created = await client.CreateSessionAsync("/work", cancellationToken: Ct);
        Assert.Equal("/work", created.Cwd);
        Assert.Single(await client.ListSessionsAsync(Ct));
        Assert.Equal(["read", "write"], await client.ListToolsAsync(created.Id, Ct));

        var work = Path.Combine(backend.Root, "work");
        Directory.CreateDirectory(Path.Combine(work, "sub"));
        await client.Files.WriteFileAsync(Path.Combine(work, "a.txt"), "hello"u8.ToArray(), Ct);
        Assert.Equal("hello"u8.ToArray(), await client.Files.ReadFileAsync(Path.Combine(work, "a.txt"), Ct));

        var listing = await client.Files.ListDirectoryAsync(work, Ct);
        // host 回的路径由文件系统统一过, 与测试拼出来的字符串只差目录分隔符风格
        Assert.Equal(Path.GetFullPath(work), Path.GetFullPath(listing.Path));
        Assert.Equal(Path.GetFullPath(backend.Root), Path.GetFullPath(listing.Parent!));
        Assert.Contains(listing.Entries, entry => entry is { Name: "sub", IsDirectory: true });

        var received = new TaskCompletionSource<RemoteSessionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = Task.Run(async () =>
        {
            await foreach (var item in client.SubscribeAsync(created.Id, 0, subscription.Token))
                received.TrySetResult(item);
        }, Ct);
        // host 应答 subscribe 之前后端已挂好订阅: 等后端看到订阅即可发消息, 不靠固定延时。
        await backend.Subscribed.Task.WaitAsync(Ct);
        await client.SendMessageAsync(created.Id, "hi", [], Ct);
        var item = await received.Task.WaitAsync(Ct);
        var message = item.Event!;
        Assert.Equal(0L, message.Seq);
        Assert.Equal("hi", Assert.IsType<TextBlock>(Assert.Single(Assert.IsType<UserMessagePayload>(message.Data).Message.Content)).Text);
        await subscription.CancelAsync();
        try
        {
            await pump;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact(Timeout = 5000)]
    public async Task ApprovalRequestRoundTripsBack()
    {
        await using var backend = await TestRemoteHostBackend.CreateAsync(Ct);
        await using var fixture = await ConnectHostAsync(backend, TestContext.Current.CancellationToken);
        var received = new TaskCompletionSource<RemoteApprovalRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = Task.Run(async () =>
        {
            await foreach (var change in fixture.Client.PendingChangesAsync(subscription.Token))
            {
                foreach (var request in change.Pending.Approvals)
                    received.TrySetResult(request);
            }
        }, Ct);

        var decision = backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-1", "session-1", "bash", null, "allow?"), cancellationToken: Ct);
        var approval = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(await fixture.Client.RespondApprovalAsync(approval.RequestId, true, "ok", Ct));
        Assert.True((await decision.WaitAsync(TimeSpan.FromSeconds(5), Ct))?.Allow);
        await subscription.CancelAsync();
        try
        {
            await pump;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact(Timeout = 5000)]
    public async Task PtyEchoesInputOverTheWire()
    {
        await using var backend = await TestRemoteHostBackend.CreateAsync(Ct);
        await using var fixture = await ConnectHostAsync(backend, TestContext.Current.CancellationToken);
        var ptyId = await fixture.Client.Pty.StartPtyAsync(new RemotePtyStartRequest("/bin/sh", []), Ct);

        var pipe = new System.IO.Pipelines.Pipe();
        var input = pipe.Reader.AsStream();
        var output = new MemoryStream();
        using var attachCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var attach = fixture.Client.Pty.AttachPtyAsync(ptyId, input, output, attachCts.Token);

        await pipe.Writer.WriteAsync("ping"u8.ToArray(), Ct);
        await pipe.Writer.FlushAsync(Ct);
        await WaitForAsync(() => output.Length >= 4, Ct);
        Assert.Equal("ping", Encoding.UTF8.GetString(output.ToArray()));

        await attachCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await attach);
    }

    [Fact(Timeout = 5000)]
    public async Task QuestionRequestRoundTripsBack()
    {
        await using var backend = await TestRemoteHostBackend.CreateAsync(Ct);
        await using var fixture = await ConnectHostAsync(backend, TestContext.Current.CancellationToken);
        var received = new TaskCompletionSource<RemoteQuestionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var pump = Task.Run(async () =>
        {
            await foreach (var change in fixture.Client.PendingChangesAsync(subscription.Token))
            {
                foreach (var request in change.Pending.Questions)
                    received.TrySetResult(request);
            }
        }, Ct);

        var answer = backend.Pending.AskQuestionAsync(new RemoteQuestionRequest("q-1", "session-1",
            [new RemoteQuestionItem("q1", "pick?", null, null, [new RemoteQuestionOption("A", null)], false)]), cancellationToken: TestContext.Current.CancellationToken);
        var question = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(await fixture.Client.RespondQuestionAsync(question.RequestId, [new RemoteQuestionAnswerItem("q1", ["A"], null)], Ct));
        Assert.Equal(["A"], (await answer.WaitAsync(TimeSpan.FromSeconds(5), Ct))!.Answers[0].Selected);
        await subscription.CancelAsync();
        try
        {
            await pump;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact(Timeout = 30000)]
    public async Task GenericApprovalCancellationKeepsOldHostPendingUntilOrdinaryReject()
    {
        await using var backend = await TestRemoteHostBackend.CreateAsync(TestContext.Current.CancellationToken);
        // 同一个真实 host, 只是握手时不通告决策取消能力。
        await using var fixture = await ConnectHostAsync(new RemoteHostServerOptions(null, [DecisionProtocol.Capability]), backend, TestContext.Current.CancellationToken);
        Assert.False(fixture.Client.Supports(DecisionProtocol.Capability));
        var waiting = backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("legacy-approval", "session-1", "bash", null, "Approve?"), cancellationToken: Ct);
        var parameters = JsonSerializer.SerializeToElement(
            new RemoteApprovalResponse("legacy-approval", false, null, Cancelled: true),
            HostProtocolJsonContext.Default.RemoteApprovalResponse);
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Client.ForwardAsync(HostProtocol.MethodApprovalRespond, parameters, Ct));
        Assert.False(waiting.IsCompleted);
        Assert.Contains((await fixture.Client.ListPendingAsync(Ct)).Approvals, request => request.RequestId == "legacy-approval");
        Assert.True(await fixture.Client.RespondApprovalAsync("legacy-approval", false, cancellationToken: Ct));
        var result = Assert.IsType<RemoteApprovalResponse>(await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.False(result.Allow);
        Assert.False(result.Cancelled);
    }

    [Fact(Timeout = 30000)]
    public async Task GenericQuestionDismissalKeepsOldHostPendingUntilOrdinaryAnswer()
    {
        await using var backend = await TestRemoteHostBackend.CreateAsync(TestContext.Current.CancellationToken);
        // 同一个真实 host, 只是握手时不通告决策取消能力。
        await using var fixture = await ConnectHostAsync(new RemoteHostServerOptions(null, [DecisionProtocol.Capability]), backend, TestContext.Current.CancellationToken);
        Assert.False(fixture.Client.Supports(DecisionProtocol.Capability));
        var waiting = backend.Pending.AskQuestionAsync(new RemoteQuestionRequest("legacy-question", "session-1",
            [new RemoteQuestionItem("choice", "Choose.", null, null, [new RemoteQuestionOption("A", null), new RemoteQuestionOption("B", null)], false)]), cancellationToken: TestContext.Current.CancellationToken);
        var parameters = JsonSerializer.SerializeToElement(
            new RemoteQuestionResponse("legacy-question", [], "dismissed", "user_cancelled"),
            HostProtocolJsonContext.Default.RemoteQuestionResponse);
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.Client.ForwardAsync(HostProtocol.MethodQuestionRespond, parameters, Ct));
        Assert.False(waiting.IsCompleted);
        Assert.Contains((await fixture.Client.ListPendingAsync(Ct)).Questions, request => request.RequestId == "legacy-question");
        Assert.True(await fixture.Client.RespondQuestionAsync("legacy-question", [new RemoteQuestionAnswerItem("choice", ["B"], null)], Ct));
        var result = Assert.IsType<RemoteQuestionResponse>(await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal("answered", result.Status);
        Assert.Equal(["B"], Assert.Single(result.Answers).Selected);
    }

    [Theory(Timeout = 5000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealHarnessCoreWorksWithOrWithoutOptionalDomains(bool includeOptional)
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(environment.App, TestContext.Current.CancellationToken);
        IRemoteHostBackend composed = includeOptional ? backend : new CoreOnlyBackend(backend);
        await using var fixture = await ConnectHostAsync(composed, Ct);
        var client = fixture.Client;
        var info = await client.InfoAsync(Ct);
        Assert.Equal(client.Hello.Capabilities, info.Capabilities);
        Assert.Contains(HostProtocol.PendingBroadcastCapability, info.Capabilities!);
        Assert.Contains(HostProtocol.SessionRegistryCapability, info.Capabilities!);

        var created = await client.CreateSessionAsync(info.HomeRoot, cancellationToken: Ct);
        Assert.Equal(created.Id, (await client.ResumeSessionAsync(created.Id, cancellationToken: Ct)).Id);
        Assert.NotNull(await client.GetSessionSnapshotAsync(created.Id, Ct));
        Assert.Empty((await client.ListPendingAsync(Ct)).Approvals);

        var file = Path.Combine(info.HomeRoot, "domain-contract.txt");
        if (includeOptional)
        {
            Assert.Contains(FilesProtocol.Capability, info.Capabilities!);
            Assert.Contains(NetworkProtocol.Capability, info.Capabilities!);
            await client.Files.WriteFileAsync(file, "domain"u8.ToArray(), Ct);
            Assert.Equal("domain"u8.ToArray(), await client.Files.ReadFileAsync(file, Ct));
            await client.SessionEditing.RenameSessionAsync(created.Id, "domain title", Ct);
            Assert.Contains(await client.ListSessionsAsync(Ct), session => session.Id == created.Id && session.Title == "domain title");
        }
        else
        {
            var denied = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(() => client.Files.WriteFileAsync(file, "denied"u8.ToArray(), Ct));
            Assert.Equal(JsonRpcErrorCode.MethodNotFound, denied.ErrorCode);
            Assert.False(File.Exists(file));
            var editDenied = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(() => client.SessionEditing.RenameSessionAsync(created.Id, "denied", Ct));
            Assert.Equal(JsonRpcErrorCode.MethodNotFound, editDenied.ErrorCode);
            Func<Task>[] otherDomains =
            [
                () => client.Agent.AgentCatalogAsync(Ct),
                () => client.Pty.StartPtyAsync(new RemotePtyStartRequest("unused", []), Ct),
                () => client.Git.GitStatusAsync(info.HomeRoot, Ct),
                () => client.Notifications.ListNotificationsAsync(cancellationToken: Ct),
                () => client.Plugins.ListPluginsAsync(Ct),
                () => client.Network.GetOutboundAsync(Ct),
                () => client.Network.SetOutboundAsync(new RemoteOutboundProxySetRequest("unsupported", new RemoteOutboundProxySettings()), Ct),
                () => client.Network.ProbeOutboundAsync(new RemoteOutboundProxyProbeRequest(), Ct),
            ];
            foreach (var operation in otherDomains)
            {
                var unsupported = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(operation);
                Assert.Equal(JsonRpcErrorCode.MethodNotFound, unsupported.ErrorCode);
            }
            Assert.Equal(created.Id, (await client.ResumeSessionAsync(created.Id, cancellationToken: Ct)).Id);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task NetworkReload_ReadsOnlyTheHostsFile_RetiresItsOldPool_AndRejectsSnapshots()
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(environment.App, TestContext.Current.CancellationToken);
        await using var fixture = await ConnectHostAsync(backend, Ct);
        await using var first = new TestForwardProxy(keepAlive: true);
        await using var second = new TestForwardProxy(keepAlive: true);
        var home = environment.App.Home;
        var proxy = OutboundProxy.FromContext(environment.App.Ctx);
        HarnessSettings.SaveOutboundProxy(home, new OutboundProxySettings { Url = $"http://127.0.0.1:{first.Port}" }, proxy);
        using var consumer = new HttpClient(proxy.CreateHandler());
        Assert.Equal(TestForwardProxy.ProxiedBody, await consumer.GetStringAsync("http://example.com/before-host-reload", Ct));
        using var unrelated = new OutboundProxy();
        HarnessSettings.SaveOutboundProxy(home, new OutboundProxySettings { Url = $"http://127.0.0.1:{second.Port}" }, unrelated);
        var saved = await File.ReadAllTextAsync(home.SettingsFile, Ct);
        Assert.True(fixture.Client.Supports(NetworkProtocol.ReloadCapability));

        await fixture.Client.Network.ReloadAsync(Ct);

        await FleetConnectionTests.WaitForAsync(() => first.ActiveConnections == 0);
        Assert.Equal(TestForwardProxy.ProxiedBody, await consumer.GetStringAsync("http://example.com/after-host-reload", Ct));
        Assert.Equal(saved, await File.ReadAllTextAsync(home.SettingsFile, Ct));
        Assert.Equal(["GET http://example.com/before-host-reload HTTP/1.1"], first.Requests);
        Assert.Equal(["GET http://example.com/after-host-reload HTTP/1.1"], second.Requests);
        using var snapshot = JsonDocument.Parse("""{"network":{"outbound_proxy":{"url":"http://unexpected.invalid:3128"}}}""");
        var rejected = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(() => fixture.Client.ForwardAsync(NetworkProtocol.MethodReload, snapshot.RootElement, Ct));
        Assert.Equal(JsonRpcErrorCode.InvalidParams, rejected.ErrorCode);
        Assert.Equal(saved, await File.ReadAllTextAsync(home.SettingsFile, Ct));
        Assert.Equal(TestForwardProxy.ProxiedBody, await consumer.GetStringAsync("http://example.com/snapshot-did-not-apply", Ct));
        Assert.Single(first.Requests);
    }

    [Fact(Timeout = 5000)]
    public async Task OutboundOnlyHost_RejectsReload_WhileRealGetSetAndProbeRemainUsable()
    {
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(environment.App, TestContext.Current.CancellationToken);
        await using var forwarding = new TestForwardProxy();
        var outbound = new OutboundOnlyNetwork(backend.Network!);
        await using var fixture = await ConnectHostAsync(new CoreOnlyBackend(backend, outbound), Ct);
        var client = fixture.Client;
        Assert.True(client.Supports(NetworkProtocol.Capability));
        Assert.False(client.Supports(NetworkProtocol.ReloadCapability));
        var state = await client.Network.GetOutboundAsync(Ct);
        await client.Network.SetOutboundAsync(new(state.Revision, new($"http://127.0.0.1:{forwarding.Port}")), Ct);
        var saved = await File.ReadAllTextAsync(environment.App.Home.SettingsFile, Ct);
        Assert.True((await client.Network.ProbeOutboundAsync(new(ProbeUrl: "http://example.com/old-host-probe"), Ct)).Reachable);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.Network.ReloadAsync(Ct));
        var unsupported = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(() => client.ForwardAsync(NetworkProtocol.MethodReload, null, Ct));
        Assert.Equal(JsonRpcErrorCode.MethodNotFound, unsupported.ErrorCode);
        Assert.Equal(saved, await File.ReadAllTextAsync(environment.App.Home.SettingsFile, Ct));
        Assert.Equal(["GET http://example.com/old-host-probe HTTP/1.1"], forwarding.Requests);
    }

    private sealed class OutboundOnlyNetwork(IRemoteNetworkBackend backend) : IRemoteNetworkBackend
    {
        public Task<RemoteOutboundProxyState> GetOutboundAsync(CancellationToken ct) => backend.GetOutboundAsync(ct);
        public Task<RemoteOutboundProxyState> SetOutboundAsync(RemoteOutboundProxySetRequest request, CancellationToken ct) => backend.SetOutboundAsync(request, ct);
        public Task<RemoteOutboundProxyProbeResult> ProbeOutboundAsync(RemoteOutboundProxyProbeRequest request, CancellationToken ct) => backend.ProbeOutboundAsync(request, ct);
    }

    private sealed class CoreOnlyBackend(IRemoteHostBackend backend, IRemoteNetworkBackend? network = null) : IRemoteHostBackend
    {
        public HostPendingDecisions Pending => backend.Pending;
        public HostSessionRegistry Sessions => backend.Sessions;
        public IRemoteSessionBackend Session => backend.Session;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => backend.InfoAsync(cancellationToken);
        public IRemoteAgentBackend? Agent => null;
        public IRemotePtyBackend? Pty => null;
        public HostFileSystem? Files => null;
        public HostGitService? Git => null;
        public HostNotificationCenter? Notifications => null;
        public IRemoteSessionEditingBackend? SessionEditing => null;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => network;
    }

    private static Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken) => TestWait.RequiredAsync(condition, cancellationToken, TimeSpan.FromMilliseconds(5000), "condition not met in time");

    /** 旧名字: EditorBridgeTests/WebBridgeTests 按 RemoteHostCapabilityTests.FakeBackend 取替身; 实现在 TestRemoteHostBackend。 */
    internal sealed class FakeBackend : TestRemoteHostBackend
    {
        private FakeBackend(TestRemoteHostBackendOptions options, Opened opened) : base(options, opened)
        {
        }

        public static new async Task<FakeBackend> CreateAsync(CancellationToken cancellationToken)
            => new(FullOptions, await OpenAsync(FullOptions, cancellationToken));
    }

    private static Task<LoopbackHostConnection> ConnectHostAsync(IRemoteHostBackend backend, CancellationToken cancellationToken)
        => ConnectHostAsync(new RemoteHostServerOptions(null), backend, cancellationToken);

    private static Task<LoopbackHostConnection> ConnectHostAsync(RemoteHostServerOptions options, IRemoteHostBackend backend, CancellationToken cancellationToken)
    {
        var server = new RemoteHostServer(options, backend);
        return LoopbackHostConnection.CreateAsync(server.ServeAsync, token: options.Token, cancellationToken: cancellationToken);
    }
}







