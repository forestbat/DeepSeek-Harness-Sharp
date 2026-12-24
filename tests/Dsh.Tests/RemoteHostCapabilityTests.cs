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
using Dsh.Tui;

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
        await using var backend = await FakeBackend.CreateAsync(Ct);
        await using var fixture = await HostFixture.CreateAsync(backend, TestContext.Current.CancellationToken);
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
        await using var backend = await FakeBackend.CreateAsync(Ct);
        await using var fixture = await HostFixture.CreateAsync(backend, TestContext.Current.CancellationToken);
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
        await using var backend = await FakeBackend.CreateAsync(Ct);
        await using var fixture = await HostFixture.CreateAsync(backend, TestContext.Current.CancellationToken);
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
        await using var backend = await FakeBackend.CreateAsync(Ct);
        await using var fixture = await HostFixture.CreateAsync(backend, TestContext.Current.CancellationToken);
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
        await using var backend = await FakeBackend.CreateAsync(TestContext.Current.CancellationToken);
        // 同一个真实 host, 只是握手时不通告决策取消能力。
        await using var fixture = await HostFixture.CreateAsync(new RemoteHostServerOptions(null, [DecisionProtocol.Capability]), backend, TestContext.Current.CancellationToken);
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
        await using var backend = await FakeBackend.CreateAsync(TestContext.Current.CancellationToken);
        // 同一个真实 host, 只是握手时不通告决策取消能力。
        await using var fixture = await HostFixture.CreateAsync(new RemoteHostServerOptions(null, [DecisionProtocol.Capability]), backend, TestContext.Current.CancellationToken);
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
        await using var fixture = await HostFixture.CreateAsync(composed, Ct);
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
        await using var fixture = await HostFixture.CreateAsync(backend, Ct);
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
        await using var fixture = await HostFixture.CreateAsync(new CoreOnlyBackend(backend, outbound), Ct);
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

    [Fact(Timeout = 5000)]
    public async Task LegacySessionEditingHost_RejectsInboxAndReadState_WithoutCapabilities()
    {
        var token = TestContext.Current.CancellationToken;
        await using var environment = await GuiTestEnvironment.CreateAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(environment.App, token);
        var editingOnly = new LegacySessionEditingBackend(backend.SessionEditing!);
        await using var fixture = await HostFixture.CreateAsync(new CoreOnlyBackend(backend, sessionEditing: editingOnly), token);
        var client = fixture.Client;
        Assert.True(client.Supports(SessionEditingProtocol.Capability));
        Assert.False(client.Supports(SessionEditingProtocol.InboxCapability));
        Assert.False(client.Supports(SessionEditingProtocol.ReadStateCapability));

        var created = await client.CreateSessionAsync(environment.App.Home.Root, token);
        await client.SessionEditing.RenameSessionAsync(created.Id, "legacy edit title", token);

        await Assert.ThrowsAsync<NotSupportedException>(() => client.SessionEditing.EditQueuedMessageAsync(created.Id, "msg-1", "edited", token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SessionEditing.CancelQueuedMessageAsync(created.Id, "msg-1", token));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SessionEditing.SetSessionReadStateAsync(created.Id, 1, null, token));

        using var editArgs = JsonDocument.Parse($$$$"""{"sessionId":{{{{JsonSerializer.Serialize(created.Id)}}}},"messageId":"msg-1","text":"edited"}""");
        var wireInbox = await Assert.ThrowsAsync<RemoteMethodNotFoundException>(() => client.ForwardAsync(SessionEditingProtocol.MethodSessionInboxEdit, editArgs.RootElement, token));
        Assert.Equal(JsonRpcErrorCode.MethodNotFound, wireInbox.ErrorCode);

        // TUI /queue edit and /queue cancel on legacy host report unsupported instead of "no matching queued message".
        var clientCtx = new Context();
        _ = new SessionStore(clientCtx);
        using var remoteAgent = await RemoteAgent.OpenAsync(clientCtx, client, created.Id, new AgentOptions("test-provider", "test-model"), token);
        using var tuiAgents = new RemoteTuiAgents(client, clientCtx);
        using var tuiSessions = new RemoteTuiSessions(client, clientCtx);
        using var chat = new ChatWindow(clientCtx, remoteAgent, environment.App.Home, agents: tuiAgents, sessions: tuiSessions);
        chat.DrainUi();

        chat.RunSlashCommand(chat.InputPane, "/queue edit");
        chat.RunSlashCommand(chat.InputPane, "/queue cancel");
        for (var attempt = 0; attempt < 500
            && !chat.InputPane.SnapshotLines().Any(line => line.Contains("queued message cancellation is not supported by this host", StringComparison.Ordinal));
            attempt++)
        {
            chat.DrainUi();
            await Task.Delay(10, token);
        }
        chat.DrainUi();
        var lines = chat.InputPane.SnapshotLines();
        Assert.Contains(lines, line => line.Contains("queued message editing is not supported by this host", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("no matching queued message", StringComparison.Ordinal));
    }

    private sealed class LegacySessionEditingBackend(IRemoteSessionEditingBackend backend) : IRemoteSessionEditingBackend
    {
        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken ct) => backend.ExecuteSessionCommandAsync(sessionId, line, ct);
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken ct) => backend.ListSessionCommandsAsync(sessionId, ct);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken ct) => backend.RenameSessionAsync(sessionId, title, ct);
        public Task DeleteSessionAsync(string sessionId, CancellationToken ct) => backend.DeleteSessionAsync(sessionId, ct);
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken ct) => backend.SetSessionApprovalPolicyAsync(sessionId, policy, ct);
        public Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken ct) => backend.ListSessionTimelineAsync(sessionId, ct);
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken ct) => backend.ListSubagentsAsync(rootSessionId, ct);
        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken ct) => backend.SearchSessionsAsync(query, limit, ct);
    }

    private sealed class OutboundOnlyNetwork(IRemoteNetworkBackend backend) : IRemoteNetworkBackend
    {
        public Task<RemoteOutboundProxyState> GetOutboundAsync(CancellationToken ct) => backend.GetOutboundAsync(ct);
        public Task<RemoteOutboundProxyState> SetOutboundAsync(RemoteOutboundProxySetRequest request, CancellationToken ct) => backend.SetOutboundAsync(request, ct);
        public Task<RemoteOutboundProxyProbeResult> ProbeOutboundAsync(RemoteOutboundProxyProbeRequest request, CancellationToken ct) => backend.ProbeOutboundAsync(request, ct);
    }

    private sealed class CoreOnlyBackend(IRemoteHostBackend backend, IRemoteNetworkBackend? network = null, IRemoteSessionEditingBackend? sessionEditing = null) : IRemoteHostBackend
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
        public IRemoteSessionEditingBackend? SessionEditing => sessionEditing;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => network;
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 500 && !condition(); attempt++)
            await Task.Delay(10, cancellationToken);
        Assert.True(condition(), "condition not met in time");
    }

    /** 记录/回放式的远端后端替身; 不依赖 harness。待决策队列、会话登记表、文件系统(限于 Root)与通知历史用真实实现。 */
    internal sealed class FakeBackend : IRemoteHostBackend, IRemoteSessionBackend, IRemotePtyBackend, IAsyncDisposable
    {
        private readonly string _directory;
        private readonly Dictionary<string, RemoteSessionSummary> _sessions = [];
        private readonly Dictionary<string, Channel<RemoteSessionEvent>> _events = [];
        private readonly Dictionary<string, long> _sequences = [];
        private readonly Dictionary<string, Channel<RemotePtyOutput>> _pty = [];

        private FakeBackend(string directory, HostPendingDecisions pending, HostSessionRegistry sessions, HostNotificationCenter notifications)
        {
            _directory = directory;
            Pending = pending;
            Sessions = sessions;
            Notifications = notifications;
            Files = new HostFileSystem(new HostPathPolicy([directory], () => []));
        Git = new HostGitService(Files.Policy, new GitService());
        }

        public static async Task<FakeBackend> CreateAsync(CancellationToken cancellationToken)
        {
            var directory = TempTree.CreateDirectory("rh-cap");
            var pending = new HostPendingDecisions();
            var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(directory, "sessions.json"), pending, cancellationToken);
            var notifications = await HostNotificationCenter.OpenAsync(Path.Combine(directory, HostNotificationCenter.FileName), sessions, pending, cancellationToken);
            return new FakeBackend(directory, pending, sessions, notifications);
        }

        /** The only directory the fake host's file system may touch. */
        public string Root => _directory;

        public HostPendingDecisions Pending { get; }

        public HostSessionRegistry Sessions { get; }

        public HostFileSystem Files { get; }

        public IRemoteSessionBackend Session => this;
        public IRemotePtyBackend Pty => this;
        public IRemoteAgentBackend? Agent => null;
        public HostGitService Git { get; }
        public IRemoteSessionEditingBackend? SessionEditing => null;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => null;

        public HostNotificationCenter Notifications { get; }

        /** 后端完成订阅(挂好事件通道)时置位。 */
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
            => Task.FromResult(new HostInfo(HostProtocol.Version, "fake", "test", "/home"));

        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([.. _sessions.Values]);

        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
        {
            var session = new RemoteSessionSummary($"session-{_sessions.Count + 1}", cwd, "Idle", 0, null, null, 0);
            _sessions[session.Id] = session;
            // Events are kept from creation on, like a real session log that a subscription from seq 0 replays.
            _events[session.Id] = Channel.CreateUnbounded<RemoteSessionEvent>();
            return Task.FromResult(session);
        }

        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
        {
            return Task.FromResult(_sessions.TryGetValue(sessionId, out var session) ? session : throw new KeyNotFoundException(sessionId));
        }

        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
        {
            var seq = _sequences.GetValueOrDefault(sessionId);
            _sequences[sessionId] = seq + 1;
            var item = new SessionEvent
            {
                Type = SessionEventTypes.UserMessage,
                Seq = seq,
                Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = new UserMessagePayload(MessageFactory.CreateUserText(text)),
                SurfaceOp = new SurfaceOp.Append(),
            };
            _events[sessionId].Writer.TryWrite(new RemoteSessionEvent(sessionId, item));
            return Task.CompletedTask;
        }

        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(["read", "write"]);

        public Task<string> StartPtyAsync(RemotePtyStartRequest request, CancellationToken cancellationToken)
        {
            var id = $"pty-{Guid.NewGuid():N}";
            _pty[id] = Channel.CreateUnbounded<RemotePtyOutput>();
            return Task.FromResult(id);
        }

        public Task WritePtyAsync(string ptyId, byte[] data, CancellationToken cancellationToken)
        {
            if (_pty.TryGetValue(ptyId, out var channel))
                channel.Writer.TryWrite(new RemotePtyOutput(ptyId, Convert.ToBase64String(data), false));
            return Task.CompletedTask;
        }

        public Task ResizePtyAsync(string ptyId, int columns, int rows, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopPtyAsync(string ptyId, CancellationToken cancellationToken)
        {
            if (_pty.Remove(ptyId, out var channel))
                channel.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
        {
            var channel = _events.TryGetValue(sessionId, out var existing)
                ? existing
                : _events[sessionId] = Channel.CreateUnbounded<RemoteSessionEvent>();
            Subscribed.TrySetResult();
            return Task.FromResult(new RemoteHostStream<RemoteSessionEvent>(channel.Reader.ReadAllAsync(cancellationToken)));
        }

        public Task<RemoteHostStream<RemotePtyOutput>> AttachPtyAsync(string ptyId, CancellationToken cancellationToken)
            => _pty.TryGetValue(ptyId, out var channel)
                ? Task.FromResult(new RemoteHostStream<RemotePtyOutput>(channel.Reader.ReadAllAsync(cancellationToken)))
                : throw new InvalidOperationException($"PTY session not found: {ptyId}");

        /** Every live host connection holds one pending-decision subscription, so this counts open host connections. */
        public int OpenConnections => Pending.SubscriberCount;

        public async ValueTask DisposeAsync()
        {
            await Notifications.DisposeAsync();
            Pending.Dispose();
            await Sessions.DisposeAsync();
            TempTree.Delete(_directory);
        }
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly TcpClient _serverClient;
        private readonly TcpClient _client;
        private readonly Task _serve;

        private HostFixture(TcpClient serverClient, TcpClient client, Task serve, RemoteHostClient hostClient)
        {
            _serverClient = serverClient;
            _client = client;
            _serve = serve;
            Client = hostClient;
        }

        public RemoteHostClient Client { get; }

        public static Task<HostFixture> CreateAsync(IRemoteHostBackend backend, CancellationToken cancellationToken)
            => CreateAsync(new RemoteHostServerOptions(null), backend, cancellationToken);

        public static async Task<HostFixture> CreateAsync(RemoteHostServerOptions options, IRemoteHostBackend backend, CancellationToken cancellationToken)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var acceptTask = listener.AcceptTcpClientAsync(cancellationToken);
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            var serverClient = await acceptTask;
            listener.Stop();

            var server = new RemoteHostServer(options, backend);
            var serve = Task.Run(() => server.ServeAsync(serverClient.GetStream(), cancellationToken), cancellationToken);
            var hostClient = await RemoteHostClient.ConnectAsync(client.GetStream(), options.Token, cancellationToken);
            return new HostFixture(serverClient, client, serve, hostClient);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            _serverClient.Dispose();
            _client.Dispose();
            try
            {
                await _serve.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException)
            {
            }
        }
    }
}







