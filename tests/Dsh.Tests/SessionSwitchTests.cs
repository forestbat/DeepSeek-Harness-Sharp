using Dsh.Agent;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Tests;

/** 切换会话的并发契约: 被取代的那一次即使晚完成, 也不许把打点写进当前会话。 */
[Collection(SerialProcessCollection.Name)]
public sealed class SessionSwitchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /**
     * 先切向被挡住的会话 A, 再切向会话 B; A 随后才完成。
     * 当前会话与它的打开耗时打点都必须是 B 的 —— 旧实现里 A 会在派发前就改写共享的计时字段, 日志里两行串数。
     */
    [Fact(Timeout = 120000)]
    public async Task SupersededSwitch_DoesNotOverwriteTheCurrentSwitchPhase() => await HeadlessGui.RunAsync(async () =>
    {
        var gate = new ResumeGateProbe();
        await using var host = await HarnessHostFixture.CreateAsync("sw1", Ct, decorateBackend: gate.Decorate);
        var first = host.Environment.Agent.Session;
        first.Append(new TurnStartPayload(1));
        var second = await CreateSessionAsync(host.Environment, first);
        await FlushAsync(host.Environment);
        gate.Gate(second.Id);

        var chat = await HostChatSession.OpenAsync(Fleet(host), first.Header.Cwd ?? host.Environment.App.Home.Root, first.Id.Value, Ct);
        try
        {
            Assert.Equal(first.Id, chat.Id);
            var superseded = chat.SwitchToAsync(MachineSpec.LocalName, second.Id.Value, HostSessionKinds.Harness, Ct);
            await gate.WaitStartedAsync(Ct);
            await chat.SwitchToAsync(MachineSpec.LocalName, first.Id.Value, HostSessionKinds.Harness, Ct);
            gate.Release();
            await superseded;

            Assert.Equal(first.Id, chat.Id);
            Assert.Contains($"events={first.Seq}", chat.OpenPhaseText, StringComparison.Ordinal);
            Assert.DoesNotContain($"events={second.Seq}", chat.OpenPhaseText, StringComparison.Ordinal);
        }
        finally
        {
            chat.Dispose();
        }
    });

    private static async Task<Session> CreateSessionAsync(GuiTestEnvironment environment, Session seed)
    {
        var registry = environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var handle = await registry.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid()}"),
            seed.Header.Cwd ?? environment.App.Home.Root,
            new AgentOptions("test", "test-model")), Ct);
        var session = handle.Agent.Session;
        session.Append(new TurnStartPayload(1));
        session.Append(new StepStartPayload(1, 1));
        session.Append(new UserMessagePayload(new UserMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("第二个会话")],
        }), new SurfaceOp.Append());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        return session;
    }

    private static async Task FlushAsync(GuiTestEnvironment environment)
    {
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        foreach (var live in store.List())
            await store.Flush(live);
    }

    private static FleetWorkspace Fleet(HarnessHostFixture host)
    {
        var options = FleetConnectionTests.TestOptions with { ClientName = "session-switch-gui" };
        return new FleetWorkspace(new FleetWorkspaceServices(
            new MachineStore(host.Environment.App.Home), options, () => new FleetClient([MachineSpec.Local(host.Root)], options)));
    }

    /** 宿主后端探针: 指定会话的 resume 被闸住直到测试放行。 */
    private sealed class ResumeGateProbe
    {
        private SessionId? _target;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Gate(SessionId target) => _target = target;

        public Task WaitStartedAsync(CancellationToken cancellationToken) => _started.Task.WaitAsync(cancellationToken);

        public void Release() => _release.TrySetResult();

        public IRemoteHostBackend Decorate(IRemoteHostBackend inner) => new Backend(inner, this);

        private sealed class Backend(IRemoteHostBackend inner, ResumeGateProbe probe) : IRemoteHostBackend
        {
            public HostPendingDecisions Pending => inner.Pending;
            public HostSessionRegistry Sessions => inner.Sessions;
            public IRemoteSessionBackend Session { get; } = new GateSession(inner.Session, probe);
            public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => inner.InfoAsync(cancellationToken);
            public IRemoteAgentBackend? Agent => inner.Agent;
            public IRemotePtyBackend? Pty => inner.Pty;
            public HostFileSystem? Files => inner.Files;
            public HostGitService? Git => inner.Git;
            public HostNotificationCenter? Notifications => inner.Notifications;
            public IRemoteSessionEditingBackend? SessionEditing => inner.SessionEditing;
            public IRemotePluginsBackend? Plugins => inner.Plugins;
            public IRemoteNetworkBackend? Network => inner.Network;
            public IRemoteEditorBackend? Editor => inner.Editor;
        }

        private sealed class GateSession(IRemoteSessionBackend inner, ResumeGateProbe probe) : IRemoteSessionBackend
        {
            public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
                => inner.ListSessionsAsync(cancellationToken);

            public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
                => inner.CreateSessionAsync(cwd, route, provider, cancellationToken);

            public async Task<RemoteSessionSummary> ResumeSessionAsync(
                string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            {
                if (probe._target is { } target && target.Value == sessionId)
                {
                    probe._started.TrySetResult();
                    await probe._release.Task.WaitAsync(cancellationToken);
                }
                return await inner.ResumeSessionAsync(sessionId, route, provider, cancellationToken);
            }

            public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(
                string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
                => inner.GetSessionSnapshotAsync(sessionId, fromEvent, maxEvents, cancellationToken);

            public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
                => inner.SendMessageAsync(sessionId, text, images, cancellationToken);

            public Task InterruptAsync(string sessionId, CancellationToken cancellationToken)
                => inner.InterruptAsync(sessionId, cancellationToken);

            public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
                => inner.ListToolsAsync(sessionId, cancellationToken);

            public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
                => inner.SubscribeAsync(sessionId, fromSeq, cancellationToken);
        }
    }
}
