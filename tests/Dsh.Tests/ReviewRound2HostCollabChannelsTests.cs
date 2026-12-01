using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Channels;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Host;
using Dsh.Ide;
using Dsh.Ide.Bridge;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Notifications;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.Runtime;
using Dsh.Transport;
using Dsh.Workspace;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace Dsh.Tests;

public sealed class ReviewRound2HostCollabChannelsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task R2_F1_InviteGuest_IsDeniedHostReadsAndOutOfScopeSessionAndPendingPushes()
    {
        var dir = TempTree.CreateDirectory("r2-f1");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            var bus = new StubBus();
            var agents = new StubAgents();
            ctx.Provide(IPersistentAgentManager.ServiceName, agents);
            ctx.Provide(IAgentMessageBus.ServiceName, bus);
            using var rooms = new CollaborationRoomService(ctx);

            var roomAgent = await agents.CreateAsync(
                new AgentProfileRegistration("room-agent", InitialSessionId: SessionId.Create("s-room")),
                Ct);
            var otherAgent = await agents.CreateAsync(
                new AgentProfileRegistration("other-agent", InitialSessionId: SessionId.Create("s-other")),
                Ct);

            var ownerPrincipal = new MessagePrincipal(PrincipalKind.Human, "owner", "Owner");
            var room = await rooms.CreateRoomAsync("room-a", ownerPrincipal, cancellationToken: Ct);
            await rooms.AddAgentAsync(room.Id, ownerPrincipal, roomAgent.AgentId, roomAgent.Name, Ct);
            var invite = await rooms.CreateInviteAsync(room.Id, ownerPrincipal, RoomRole.Approver, cancellationToken: Ct);

            using var pending = new HostPendingDecisions();
            await using var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(dir, "sessions.json"), pending, Ct);
            await using var notifications = await HostNotificationCenter.OpenAsync(Path.Combine(dir, HostNotificationCenter.FileName), sessions, pending, Ct);
            sessions.Register(new RemoteSessionSummary("s-room", HostSessionKinds.Harness, HostAgentKinds.Dsharp, dir, "Room", HostSessionStatuses.Idle, 10, 10, 0, null));
            sessions.Register(new RemoteSessionSummary("s-other", HostSessionKinds.Harness, HostAgentKinds.Dsharp, dir, "Other", HostSessionStatuses.Idle, 11, 11, 0, null));

            using var mesh = new HarnessRemoteMeshBackend(ctx);
            var backend = new FullDomainBackend(dir, pending, sessions, notifications, mesh);
            var server = new RemoteHostServer(new RemoteHostServerOptions(Token: "master"), backend);

            var (guestClientStream, guestServerStream) = FullDuplexStream.CreatePair();
            var serverTask = server.ServeAsync(guestServerStream, Ct);
            await using var guest = await RemoteHostClient.ConnectAsync(guestClientStream, token: null, "guest", "guest-1", invite.Token, Ct);

            // Capabilities and Info are strictly scoped for invite guests.
            Assert.DoesNotContain(FilesProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(GitProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(AgentProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(NotificationsProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(PluginsProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(NetworkProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(SessionEditingProtocol.Capability, guest.Hello.Capabilities ?? []);
            Assert.DoesNotContain(HostProtocol.SessionOptionsCapability, guest.Hello.Capabilities ?? []);
            Assert.Contains(HostProtocol.MessageCorrelationCapability, guest.Hello.Capabilities ?? []);
            Assert.Contains(MeshProtocol.CapabilityMesh, guest.Hello.Capabilities ?? []);
            Assert.Contains(MeshProtocol.CapabilityRooms, guest.Hello.Capabilities ?? []);

            var guestInfo = await guest.InfoAsync(Ct);
            Assert.Equal("", guestInfo.HomeRoot);
            Assert.Equal(guest.Hello.Capabilities, guestInfo.Capabilities);

            // HostRead operations are denied with -32003.
            await AssertUnauthorizedAsync(() => guest.Files.ReadFileAsync(Path.Combine(dir, "secret.txt"), Ct));
            await AssertUnauthorizedAsync(() => guest.Files.ListDirectoryAsync(dir, Ct));
            await AssertUnauthorizedAsync(() => guest.Files.StatAsync(dir, Ct));
            await AssertUnauthorizedAsync(() => guest.Files.DownloadChunkAsync(Path.Combine(dir, "secret.txt"), 0, cancellationToken: Ct));

            await AssertUnauthorizedAsync(() => guest.Git.GitStatusAsync(dir, Ct));
            await AssertUnauthorizedAsync(() => guest.Git.GitDiffAsync(new RemoteGitDiffRequest(dir, GitInspect.GitDiffTarget.WorkingTree), Ct));
            await AssertUnauthorizedAsync(() => guest.Git.GitLogAsync(new RemoteGitLogRequest(dir), Ct));
            await AssertUnauthorizedAsync(() => guest.Git.ListWorktreesAsync(dir, Ct));

            await AssertUnauthorizedAsync(() => guest.Agent.AgentCatalogAsync(Ct));
            await AssertUnauthorizedAsync(() => guest.Notifications.ListNotificationsAsync(new RemoteNotifyQuery(), Ct));
            await AssertUnauthorizedAsync(() => guest.Notifications.MarkNotificationsReadAsync(new RemoteNotifyMarkRead(All: true), Ct));
            await AssertUnauthorizedAsync(() => guest.Plugins.ListPluginsAsync(Ct));
            await AssertUnauthorizedAsync(() => guest.Network.GetOutboundAsync(Ct));
            await AssertUnauthorizedAsync(() => guest.Network.ProbeOutboundAsync(new RemoteOutboundProxyProbeRequest(), Ct));
            await AssertUnauthorizedAsync(() => guest.ForwardAsync(
                NetworkProtocol.MethodOutboundProbeCancel,
                JsonSerializer.SerializeToElement(new RemoteOutboundProxyProbeCancelRequest(Guid.NewGuid()), NetworkProtocolJsonContext.Default.RemoteOutboundProxyProbeCancelRequest),
                Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.ListSessionCommandsAsync("s-room", Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.SessionTimelineAsync("s-room", Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.ListSubagentsAsync("s-room", Ct));
            await AssertUnauthorizedAsync(() => guest.ForwardAsync(
                EditorProtocol.MethodList,
                JsonSerializer.SerializeToElement(new RemoteEditorList(false), EditorProtocolJsonContext.Default.RemoteEditorList),
                Ct));
            await AssertUnauthorizedAsync(() => guest.ForwardAsync(
                EditorProtocol.MethodStatus,
                JsonSerializer.SerializeToElement(new RemoteEditorWorkspace(dir), EditorProtocolJsonContext.Default.RemoteEditorWorkspace),
                Ct));
            await AssertUnauthorizedAsync(() => guest.ForwardAsync(
                EditorProtocol.MethodDoctor,
                JsonSerializer.SerializeToElement(new RemoteEditorWorkspace(dir), EditorProtocolJsonContext.Default.RemoteEditorWorkspace),
                Ct));

            // Session reads are scoped to room sessions only.
            var listed = await guest.ListSessionsAsync(Ct);
            Assert.Single(listed);
            Assert.Equal("s-room", listed[0].SessionId);
            var registry = await guest.ListHostSessionsAsync(Ct);
            Assert.Single(registry);
            Assert.Equal("s-room", registry[0].SessionId);

            Assert.NotNull(await guest.GetSessionSnapshotAsync("s-room", Ct));
            await AssertUnauthorizedAsync(() => guest.GetSessionSnapshotAsync("s-other", Ct));
            await AssertUnauthorizedAsync(() => guest.ListToolsAsync("s-other", Ct));
            await AssertUnauthorizedAsync(() => guest.GetSessionLogSliceAsync("s-other", 0, 10, Ct));
            await AssertUnauthorizedAsync(async () =>
            {
                await foreach (var _ in guest.SubscribeAsync("s-other", 0, Ct))
                    break;
            });

            // Pending list & pushes filter out unrelated sessions without emitting empty noise pushes.
            var otherApproval = pending.AskApprovalAsync(new RemoteApprovalRequest("req-other", "s-other", "bash", "ls", "check"), cancellationToken: Ct);
            Assert.Empty((await guest.ListPendingAsync(Ct)).Approvals);

            await using var pendingStream = guest.PendingChangesAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await pendingStream.MoveNextAsync());
            Assert.Empty(pendingStream.Current.Pending.Approvals);

            // Resolve unrelated approval and trigger unrelated session change; neither should push to guest.
            Assert.True(pending.RespondApproval(new RemoteApprovalResponse("req-other", false, null), PendingResolver.Host));
            await otherApproval;
            sessions.SetTitle("s-other", "Secret Update");

            // Now ask and resolve a room-scoped approval; guest should receive ONLY the room-scoped pushes.
            var roomApproval = pending.AskApprovalAsync(new RemoteApprovalRequest("req-room", "s-room", "read", "a", "check"), cancellationToken: Ct);
            Assert.True(await pendingStream.MoveNextAsync());
            var askedPush = Assert.Single(pendingStream.Current.Pending.Approvals);
            Assert.Equal("req-room", askedPush.RequestId);

            Assert.True(pending.RespondApproval(new RemoteApprovalResponse("req-room", true, null), PendingResolver.Host));
            await roomApproval;
            Assert.True(await pendingStream.MoveNextAsync());
            Assert.Equal("req-room", pendingStream.Current.Resolution?.RequestId);

            // Session change push also filters initial snapshot & suppresses unrelated updates.
            await using var sessionStream = guest.HostSessionChangesAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await sessionStream.MoveNextAsync());
            Assert.Single(sessionStream.Current.Snapshot!);
            Assert.Equal("s-room", sessionStream.Current.Snapshot![0].SessionId);

            sessions.SetTitle("s-other", "Secret Update 2");
            sessions.SetTitle("s-room", "Room Update");
            var sawUpdatedTitle = false;
            while (await sessionStream.MoveNextAsync())
            {
                Assert.Equal("s-room", sessionStream.Current.Session?.SessionId);
                if (sessionStream.Current.Session?.Title == "Room Update")
                {
                    sawUpdatedTitle = true;
                    break;
                }
            }
            Assert.True(sawUpdatedTitle);

            guestClientStream.Dispose();
            await serverTask;
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task R2_F6_InviteGuestPrompt_AlwaysUsesRemoteUserDelegatedHumanAttribution_EvenWithOwnerInviteAndImages()
    {
        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(env.App, HostPtyDaemonForTests.Unused, Ct);
        var rooms = env.App.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName)!;
        var bus = env.App.Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName)!;
        var registry = env.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;

        // Create a real harness session and register it as a persistent agent in a room.
        var sessionSummary = await backend.Session.CreateSessionAsync(env.App.Home.Root, Ct);
        var agents = env.App.Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName)!;
        var agentProfile = await agents.CreateAsync(
            new AgentProfileRegistration("room-worker", InitialSessionId: SessionId.Create(sessionSummary.SessionId)),
            Ct);
        var realOwner = new MessagePrincipal(PrincipalKind.Human, "real-owner", "Real Owner");
        var room = await rooms.CreateRoomAsync("r2-f6-room", realOwner, cancellationToken: Ct);
        await rooms.AddAgentAsync(room.Id, realOwner, agentProfile.AgentId, agentProfile.Name, Ct);

        // Even a RoomRole.Approver invite must map to RemoteUser + DelegatedHuman across both room and direct session messaging.
        var ownerInvite = await rooms.CreateInviteAsync(room.Id, realOwner, RoomRole.Approver, cancellationToken: Ct);
        var server = new RemoteHostServer(new RemoteHostServerOptions(Token: "master"), backend);
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        var serverTask = server.ServeAsync(serverStream, Ct);
        await using var guest = await RemoteHostClient.ConnectAsync(clientStream, token: null, "GuestAlice", "alice-1", ownerInvite.Token, Ct);

        // Both room prompt and mesh SendToAgent must carry RemoteUser + DelegatedHuman on the real AgentMessageBus.
        var guestMesh = guest.GetCapability<IWorkspaceMesh>()!;
        await guestMesh.PostRoomMessageAsync(room.Id.Value, "room prompt from guest", agentProfile.AgentId.Value, cancellationToken: Ct);
        await guestMesh.SendToAgentAsync(new RemoteMeshSendRequest(agentProfile.AgentId.Value, "mesh prompt from guest"), Ct);

        var liveAgent = Assert.IsAssignableFrom<AgentLoopAgent>(registry.Get(SessionId.Create(sessionSummary.SessionId)));
        var envelopes = liveAgent.Session.SnapshotEvents()
            .Select(ev => ev.Data)
            .OfType<AgentEnvelopePayload>()
            .Select(payload => payload.Envelope)
            .ToList();
        Assert.Equal(2, envelopes.Count);
        foreach (var envItem in envelopes)
        {
            Assert.Equal(PrincipalKind.RemoteUser, envItem.Sender.Kind);
            Assert.Equal(MessageTrustLevel.DelegatedHuman, envItem.TrustLevel);
            Assert.Equal(room.Id.Value, envItem.Sender.ChannelId);
        }

        Assert.NotNull(bus);

        var png1x1 = Convert.ToBase64String(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var sentMessageId = "msg-r2-f6-img";
        await guest.SendMessageAsync(
            sessionSummary.SessionId,
            "",
            [new RemoteImageBlock("image/png", 1, 1, "pixel.png", png1x1)],
            sentMessageId,
            Ct);

        var splice = liveAgent.Session.SnapshotEvents()
            .Select(ev => ev.Data)
            .OfType<InboxSplicePayload>()
            .Single(payload => payload.Inserted.Any(m => m.Id == MessageId.Create(sentMessageId)));
        var queued = splice.Inserted.Single(m => m.Id == MessageId.Create(sentMessageId));
        Assert.NotNull(splice.Attributions);
        Assert.True(splice.Attributions.TryGetValue(sentMessageId, out var imageAttribution));
        Assert.Equal(PrincipalKind.RemoteUser, imageAttribution.Sender.Kind);
        Assert.Equal(MessageTrustLevel.DelegatedHuman, imageAttribution.TrustLevel);
        Assert.Equal(room.Id.Value, imageAttribution.Sender.ChannelId);
        var pluginSource = Assert.IsType<PluginMessageSource>(queued.Source);
        Assert.Equal("remote-room", pluginSource.Plugin);
        Assert.Equal("prompt", pluginSource.Form);
        Assert.Contains(queued.Content, block => block is TextBlock text && text.Text.Contains("GuestAlice", StringComparison.Ordinal));
        Assert.Contains(queued.Content, block => block is ImageBlock);

        clientStream.Dispose();
        await serverTask;
    }

    [Fact]
    public async Task R2_F7_ChannelReplySafety_DropsStalePendingOnRebindDisableUnbindAndRequiresConcreteSlackChannel()
    {
        var dir = TempTree.CreateDirectory("r2-f7");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            var bus = new StubBus();
            ctx.Provide(IAgentMessageBus.ServiceName, bus);
            using var router = new ExternalChannelRouter(ctx);

            var posted = new ConcurrentQueue<(string ChannelKey, ChannelOutboundMessage Message)>();
            var httpFactory = () => new HttpClient(new StubHttpHandler(async req =>
            {
                var body = await req.Content!.ReadAsStringAsync(Ct);
                using var doc = JsonDocument.Parse(body);
                var ch = doc.RootElement.GetProperty("channel").GetString() ?? "";
                posted.Enqueue((ch, new ChannelOutboundMessage("slack-wild", doc.RootElement.GetProperty("text").GetString() ?? "",
                    doc.RootElement.TryGetProperty("thread_ts", out var th) ? th.GetString() : null)));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }));

            var slackAdapter = new SlackChannelAdapter(router, httpFactory);
            using var reg = router.RegisterAdapter(slackAdapter);
            var agentA = AgentId.Create("agent-a");
            var agentB = AgentId.Create("agent-b");

            // Wildcard Slack binding routes reply to the concrete inbound ChannelKey.
            router.Bind(new ChannelBinding("slack-wild", "slack", "*", agentA, OutboundUrl: "https://slack.example.invalid/post"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                router.SendOutboundAsync(new ChannelOutboundMessage("slack-wild", "direct wildcard"), Ct));

            var d1 = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-wild", "slack", "C_CONCRETE", "m1", "u1", "U1", "hello", 1000, "t1"), Ct);
            var corr1 = bus.Sent.Last(e => e.EnvelopeId == d1.EnvelopeId).CorrelationId!;
            await bus.PublishEventAsync(new AgentRuntimeEvent("e1", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d", 1001, corr1, "reply concrete"), Ct);
            await V050TestHelpers.WaitUntilAsync(() => !posted.IsEmpty, Ct);
            Assert.Single(posted);
            Assert.Equal("C_CONCRETE", posted.TryDequeue(out var firstPost) ? firstPost.ChannelKey : null);

            // Rebinding drops prior pending reply routes.
            var d2 = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-wild", "slack", "C_OLD", "m2", "u1", "U1", "hello 2", 1002, "t2"), Ct);
            var corr2 = bus.Sent.Last(e => e.EnvelopeId == d2.EnvelopeId).CorrelationId!;
            router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post"));
            await bus.PublishEventAsync(new AgentRuntimeEvent("e2", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d", 1003, corr2, "stale"), Ct);
            await Task.Delay(50, Ct);
            Assert.Empty(posted);

            // Disabling blocks both SendOutboundAsync and pending reply forwarding.
            var d3 = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-wild", "slack", "C_NEW", "m3", "u1", "U1", "hello 3", 1004, "t3"), Ct);
            var corr3 = bus.Sent.Last(e => e.EnvelopeId == d3.EnvelopeId).CorrelationId!;
            router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post", Enabled: false));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                router.SendOutboundAsync(new ChannelOutboundMessage("slack-wild", "blocked", ChannelKey: "C_NEW"), Ct));
            await bus.PublishEventAsync(new AgentRuntimeEvent("e3", agentB, null, AgentRuntimeEventKind.TurnCompleted, "d", 1005, corr3, "disabled"), Ct);
            await Task.Delay(50, Ct);
            Assert.Empty(posted);

            // Unbinding drops pending reply routes.
            router.Bind(new ChannelBinding("slack-wild", "slack", "C_NEW", agentB, OutboundUrl: "https://slack.example.invalid/post", Enabled: true));
            var d4 = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-wild", "slack", "C_NEW", "m4", "u1", "U1", "hello 4", 1006, "t4"), Ct);
            var corr4 = bus.Sent.Last(e => e.EnvelopeId == d4.EnvelopeId).CorrelationId!;
            Assert.True(router.Unbind("slack-wild"));
            await bus.PublishEventAsync(new AgentRuntimeEvent("e4", agentB, null, AgentRuntimeEventKind.TurnCompleted, "d", 1007, corr4, "unbound"), Ct);
            await Task.Delay(50, Ct);
            Assert.Empty(posted);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task R2_F10_F11_F16_F17_AcpExecutionBackend_ApprovalWaitingStaysActiveAndEnforcesConstraints()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("uses a POSIX shell script as the ACP peer");

        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(env.App, HostPtyDaemonForTests.Unused, Ct);
        var router = env.App.Ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName)!;

        // Constraint enforcement: Reject EnforceDelegationDepth and explicit AgentOptions.
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            router.DispatchAsync(new AgentDispatchRequest(PreferredBackend: AgentBackendKind.Acp, EnforceDelegationDepth: true), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            router.DispatchAsync(new AgentDispatchRequest(PreferredBackend: AgentBackendKind.Acp, AgentOptions: new AgentOptions(Model: "deepseek-chat")), Ct));

        var peerScript = """
            while IFS= read -r line; do
              id=${line#*\"id\":}
              id=${id%%,*}
              id=${id%%\}*}
              case "$line" in
                *'"method":"initialize"'*)
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":1,"agentCapabilities":{}}}\n' "$id"
                  ;;
                *'"method":"session/new"'*)
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"sessionId":"acp-wait-1"}}\n' "$id"
                  ;;
                *'"method":"session/prompt"'*)
                  prompt_id=$id
                  printf '{"jsonrpc":"2.0","id":"perm-1","method":"session/request_permission","params":{"sessionId":"acp-wait-1","toolCall":{"toolCallId":"tc-1","title":"Run tool","kind":"execute","name":"bash"},"options":[{"optionId":"allow-once","name":"Allow once","kind":"allow_once"},{"optionId":"reject-once","name":"Reject once","kind":"reject_once"}]}}\n'
                  ;;
                *'"id":"perm-1"'*)
                  printf '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"acp-wait-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"approved-done"}}}}\n'
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$prompt_id"
                  ;;
              esac
            done
            """;

        var scriptPath = Path.Combine(env.App.Home.Root, "acp-peer-f10.sh");
        await File.WriteAllTextAsync(scriptPath, peerScript, Ct);

        var handle = await router.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"acp:{AgentKinds.Acp}",
            Prompt: "run gated work",
            Cwd: env.App.Home.Root,
            WaitForCompletion: false,
            Metadata: new Dictionary<string, string>
            {
                ["executable"] = "/bin/sh",
                ["arguments"] = scriptPath,
            }), Ct);

        // Wait until the ACP turn asks for permission (WaitingForUser).
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        RemotePendingList pendingList;
        do
        {
            pendingList = backend.Pending.List();
            if (pendingList.Approvals.Count > 0)
                break;
            await Task.Delay(25, Ct);
        } while (DateTimeOffset.UtcNow < deadline);

        var approval = Assert.Single(pendingList.Approvals);
        var waitingSnapshot = await handle.GetStatusAsync(Ct);
        Assert.Equal(AgentLifecycleState.Active, waitingSnapshot.State);
        Assert.False(waitingSnapshot.Completed);
        Assert.Null(waitingSnapshot.Outcome);

        // Approve and verify completion + Outcome.
        Assert.True(backend.Pending.RespondApproval(new RemoteApprovalResponse(approval.RequestId, true, null), PendingResolver.Host));
        AgentExecutionSnapshot doneSnapshot;
        do
        {
            doneSnapshot = await handle.GetStatusAsync(Ct);
            if (doneSnapshot.Completed)
                break;
            await Task.Delay(25, Ct);
        } while (DateTimeOffset.UtcNow < deadline);

        Assert.True(doneSnapshot.Completed);
        Assert.Equal(AgentLifecycleState.Idle, doneSnapshot.State);
        Assert.Equal(AgentExecutionOutcome.Completed, doneSnapshot.Outcome);

        // Also verify MessageId correlation on ACP prompt via SendMessageAsync.
        var correlatedId = "acp-msg-corr-1";
        await backend.Session.SendMessageAsync(handle.SessionId!.Value.Value, "second turn", [], null, correlatedId, Ct);
        var snapshot = await backend.Session.GetSessionSnapshotAsync(handle.SessionId.Value.Value, 0, 100, Ct);
        Assert.Contains(snapshot.Events, ev => ev.Data is UserMessagePayload user && user.Message.Id == MessageId.Create(correlatedId));
    }

    [Fact]
    public async Task R2_F21_F22_MeshBackend_PushesBusEventsAndBoundsSlowSubscribers()
    {
        var harness = MeshHostAndGuiTests.MeshTestHarness.Create();
        await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness.Ctx, token: null, Ct);
        await using var client = await host.ConnectAsync("owner", cancellationToken: Ct);
        var mesh = client.GetCapability<IWorkspaceMesh>()!;
        var bus = harness.Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName)!;

        var agent = await mesh.CreateAgentAsync(new AgentProfileRegistration("bus-agent"), Ct);

        // R2-F21: Direct bus event emits a live "agents" push.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var updates = mesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await updates.MoveNextAsync()); // initial snapshot

        await bus.PublishEventAsync(
            new AgentRuntimeEvent("evt-f21", agent.AgentId, null, AgentRuntimeEventKind.TurnCompleted, "turn done", 1000, Detail: "ok"),
            Ct);
        Assert.True(await updates.MoveNextAsync());
        Assert.Equal("agents", updates.Current.Area);
        Assert.Equal(agent.AgentId.Value, updates.Current.EntityId);

        // R2-F22: Slow subscriber on HarnessRemoteMeshBackend drops oldest beyond capacity 16.
        var caller = new HostMeshCaller("slow-1", "owner", "owner", RoomRole.Owner);
        using var slowSub = await host.Backend.Mesh!.SubscribeAsync(caller, Ct);
        for (var i = 0; i < 30; i++)
        {
            await bus.PublishEventAsync(
                new AgentRuntimeEvent($"evt-slow-{i}", agent.AgentId, null, AgentRuntimeEventKind.Custom, $"s{i}", 2000 + i),
                Ct);
        }

        var received = new List<HostNotification>();
        while (slowSub.Reader.TryRead(out var item))
            received.Add(item);
        Assert.InRange(received.Count, 1, 16);
    }

    [Fact]
    public async Task R2_F24_CollaborationRoomService_SerializesCrossInstanceReadsAndWrites()
    {
        var dir = TempTree.CreateDirectory("r2-f24");
        try
        {
            var ctx1 = new Context();
            ctx1.SetOwn("dshHomePath", dir);
            var ctx2 = new Context();
            ctx2.SetOwn("dshHomePath", dir);

            using var svc1 = new CollaborationRoomService(ctx1);
            using var svc2 = new CollaborationRoomService(ctx2);

            var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
            var room = await svc1.CreateRoomAsync("shared-room", owner, cancellationToken: Ct);

            // svc2 was constructed BEFORE svc1 created the room and must still see it via disk reload.
            Assert.NotNull(svc2.GetRoom(room.Id));
            Assert.Single(svc2.ListRooms());

            // Single-use invite created by svc1 can only be redeemed once across svc1 and svc2.
            var singleInvite = await svc1.CreateInviteAsync(room.Id, owner, RoomRole.Collaborator, maxUses: 1, cancellationToken: Ct);
            var joinerA = new MessagePrincipal(PrincipalKind.RemoteUser, "joiner-a", "A");
            var joinerB = new MessagePrincipal(PrincipalKind.RemoteUser, "joiner-b", "B");

            var t1 = svc1.RedeemInviteAsync(singleInvite.Token, joinerA, cancellationToken: Ct);
            var t2 = svc2.RedeemInviteAsync(singleInvite.Token, joinerB, cancellationToken: Ct);
            var results = await Task.WhenAll(
                t1.ContinueWith(t => t.IsCompletedSuccessfully, Ct),
                t2.ContinueWith(t => t.IsCompletedSuccessfully, Ct));
            Assert.Equal(1, results.Count(ok => ok));

            // Concurrent message posts across two service instances produce monotonic non-overwriting sequence numbers.
            var p1 = svc1.PostMessageAsync(room.Id, owner, "msg-from-1", cancellationToken: Ct);
            var p2 = svc2.PostMessageAsync(room.Id, owner, "msg-from-2", cancellationToken: Ct);
            await Task.WhenAll(p1, p2);

            var msgs1 = svc1.ReadMessages(room.Id);
            var msgs2 = svc2.ReadMessages(room.Id);
            Assert.Equal(2, msgs1.Count);
            Assert.Equal(2, msgs2.Count);
            Assert.Equal([1L, 2L], msgs1.Select(m => m.Seq).ToArray());
            Assert.Equal(msgs1.Select(m => m.MessageId), msgs2.Select(m => m.MessageId));
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task R2_F27_ConcurrentDuplicateWebhookJoinsFailure_AndGitHubPartialTriggerRetriesCleanly()
    {
        var dir = TempTree.CreateDirectory("r2-f27");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            var bus = new BlockingStubBus();
            ctx.Provide(IAgentMessageBus.ServiceName, bus);
            using var router = new ExternalChannelRouter(ctx);

            var agentMain = AgentId.Create("agent-main");
            var agentT1 = AgentId.Create("agent-t1");
            var agentT2 = AgentId.Create("agent-t2");
            router.SetSecret("wh-sec", "secret-val");
            router.Bind(new ChannelBinding("gh-b", "github", "org/repo", agentMain, SecretRef: "wh-sec"));
            router.Bind(new ChannelBinding("sl-b", "slack", "C1", agentMain, SecretRef: "wh-sec"));
            router.Bind(new ChannelBinding("dc-b", "discord", "D1", agentMain, SecretRef: "wh-sec"));

            // 1. Concurrent Slack duplicate joins leader's Rejected outcome and returns 503 (never false 200).
            var slackAdapter = new SlackChannelAdapter(router, () => new HttpClient());
            var discordAdapter = new DiscordChannelAdapter(router, () => new HttpClient());
            var ghAdapter = new WebhookChannelAdapter(router, () => new HttpClient());

            var ts = router.Clock.GetUtcNow().ToUnixTimeSeconds().ToString();
            var slackBody = """{"type":"event_callback","event_id":"EvJoinFail","event":{"type":"message","channel":"C1","user":"U1","text":"hi","ts":"1.1"}}""";
            var slackSig = "v0=" + ComputeHmacHex("secret-val", $"v0:{ts}:{slackBody}");
            var slackHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-slack-request-timestamp"] = ts,
                ["x-slack-signature"] = slackSig,
            };

            bus.Gate = new TaskCompletionSource<AgentDeliveryStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var leaderTask = slackAdapter.HandleInboundAsync(slackHeaders, Encoding.UTF8.GetBytes(slackBody), Ct);
            await bus.Entered.Task.WaitAsync(Ct);
            var followerTask = slackAdapter.HandleInboundAsync(slackHeaders, Encoding.UTF8.GetBytes(slackBody), Ct);

            bus.Gate.SetResult(AgentDeliveryStatus.Rejected);
            var leaderRes = await leaderTask;
            var followerRes = await followerTask;
            Assert.Equal(503, leaderRes.StatusCode);
            Assert.Equal(503, followerRes.StatusCode);

            // Discord also returns 503 on Rejected.
            bus.Gate = null;
            bus.DefaultStatus = AgentDeliveryStatus.Rejected;
            var discordRes = await discordAdapter.HandleInboundAsync(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["x-webhook-token"] = "secret-val" },
                Encoding.UTF8.GetBytes("""{"id":"dc-1","channel_id":"D1","content":"hi","author":{"id":"u1","username":"u1"}}"""),
                Ct);
            Assert.Equal(503, discordRes.StatusCode);

            // 2. GitHub partial trigger failure returns 503, and retry resumes only the failed trigger.
            bus.DefaultStatus = AgentDeliveryStatus.DeliveredLive;
            router.AddTrigger(new AutomationTriggerRule("t1", "T1", "github", "push", agentT1, "T1: {summary}"));
            router.AddTrigger(new AutomationTriggerRule("t2", "T2", "github", "push", agentT2, "T2: {summary}"));
            bus.RejectTarget = agentT2;

            var ghBody = """{"repository":{"full_name":"org/repo"},"sender":{"login":"octo"},"head_commit":{"message":"fix"}}""";
            var ghSig = "sha256=" + ComputeHmacHex("secret-val", ghBody);
            var ghHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-github-event"] = "push",
                ["x-github-delivery"] = "deliv-partial-1",
                ["x-hub-signature-256"] = ghSig,
            };

            var firstGh = await ghAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
            Assert.Equal(503, firstGh.StatusCode);
            Assert.Equal(1, bus.Sent.Count(e => e.TargetAgentId == agentT1));
            Assert.Equal(0, bus.Sent.Count(e => e.TargetAgentId == agentT2));

            // Clear rejection on t2 and retry with same delivery ID: main delivery & t1 dedup, t2 fires!
            bus.RejectTarget = null;
            var retryGh = await ghAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
            Assert.Equal(200, retryGh.StatusCode);
            Assert.Contains("\"triggersFired\":1", retryGh.JsonBody, StringComparison.Ordinal);
            Assert.Equal(1, bus.Sent.Count(e => e.TargetAgentId == agentMain));
            Assert.Equal(1, bus.Sent.Count(e => e.TargetAgentId == agentT1));
            Assert.Equal(1, bus.Sent.Count(e => e.TargetAgentId == agentT2));
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task R2_F28_PersistenceOrdering_TrustRevocationAndChannelMutationsNeverRevertOnDisk()
    {
        var dir = TempTree.CreateDirectory("r2-f28");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);

            using (var discovery = new AgentDiscoveryService(ctx))
            {
                discovery.ImportCard("""{"cardId":"card-race","name":"RacePeer","description":"peer","backendKind":"A2a","endpoint":"https://peer.local"}""");
                for (var round = 0; round < 15; round++)
                {
                    var tGrant = Task.Run(() => discovery.GrantTrust("card-race", new AgentTrustPermissions(AllowMessaging: true), "owner"), Ct);
                    var tRevoke = Task.Run(() => discovery.RevokeTrust("card-race", "owner", "revoked"), Ct);
                    await Task.WhenAll(tGrant, tRevoke);

                    // Force final state to Revoked and verify persisted disk matches in-memory state.
                    discovery.RevokeTrust("card-race", "owner", $"final-{round}");
                    var reloadCtx = new Context();
                    reloadCtx.SetOwn("dshHomePath", dir);
                    using var reloaded = new AgentDiscoveryService(reloadCtx);
                    Assert.Equal(AgentTrustStatus.Revoked, reloaded.GetTrust("card-race")?.Status);
                }
            }

            using (var router = new ExternalChannelRouter(ctx))
            {
                var agent = AgentId.Create("agent-order");
                for (var round = 0; round < 15; round++)
                {
                    var tBind = Task.Run(() => router.Bind(new ChannelBinding("b-race", "slack", $"C_{round}", agent)), Ct);
                    var tUnbind = Task.Run(() => router.Unbind("b-race"), Ct);
                    await Task.WhenAll(tBind, tUnbind);

                    router.Bind(new ChannelBinding("b-race", "slack", $"C_FINAL_{round}", agent, Enabled: false));
                    var reloadCtx = new Context();
                    reloadCtx.SetOwn("dshHomePath", dir);
                    using var reloaded = new ExternalChannelRouter(reloadCtx);
                    var persisted = Assert.Single(reloaded.ListBindings(), b => b.BindingId == "b-race");
                    Assert.False(persisted.Enabled);
                    Assert.Equal($"C_FINAL_{round}", persisted.ChannelKey);
                }
            }
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task R2_F32_F33_RoomChangedEmitsScopedUpdates_AndChannelSecretRefsValidated()
    {
        var harness = MeshHostAndGuiTests.MeshTestHarness.Create();
        var dir = TempTree.CreateDirectory("r2-f32-f33");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            ctx.Provide(IPersistentAgentManager.ServiceName, harness.Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName)!);
            ctx.Provide(IAgentMessageBus.ServiceName, harness.Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName)!);
            ctx.Provide(IAgentExecutionRouter.ServiceName, harness.Router);
            ctx.Provide(IAgentDiscoveryService.ServiceName, harness.Ctx.Get<IAgentDiscoveryService>(IAgentDiscoveryService.ServiceName)!);
            using var rooms = new CollaborationRoomService(ctx);
            using var channels = new ExternalChannelRouter(ctx);
            channels.SetSecret("z-hook-sec", "val1");
            channels.SetSecret("a-hook-sec", "val2");
            channels.SetSecret("slack-b1:botToken", "xoxb-excluded");

            await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(ctx, token: "host-secret", Ct);
            await using var owner = await host.ConnectAsync("owner", token: "host-secret", cancellationToken: Ct);
            var ownerMesh = owner.GetCapability<IWorkspaceMesh>()!;

            await using var updates = ownerMesh.MeshChangesAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await updates.MoveNextAsync());
            Assert.Equal(["a-hook-sec", "z-hook-sec"], updates.Current.Snapshot?.ChannelSecretRefs);

            // R2-F33: Unconfigured SecretRef rejected with InvalidParams.
            var rpcError = await Assert.ThrowsAnyAsync<RemoteRpcException>(() =>
                ownerMesh.BindChannelAsync(new ChannelBinding("bad-sec", "webhook", "org/repo", AgentId.Create("a1"), SecretRef: "missing-ref"), Ct));
            Assert.Equal(Dsh.Transport.JsonRpcException.InvalidParams, (int?)rpcError.ErrorCode);

            // Configured SecretRef succeeds.
            var bound = await ownerMesh.BindChannelAsync(new ChannelBinding("ok-sec", "webhook", "org/repo", AgentId.Create("a1"), SecretRef: "a-hook-sec"), Ct);
            Assert.Equal("ok-sec", bound.BindingId);
            Assert.True(await updates.MoveNextAsync());

            // R2-F32: Direct CollaborationRoomService mutation triggers RoomChanged -> MeshChanged push.
            var observedEvents = new ConcurrentQueue<RoomId>();
            rooms.RoomChanged += roomId =>
            {
                // Must fire outside locks so reading rooms inside handler never deadlocks.
                _ = rooms.GetRoom(roomId);
                observedEvents.Enqueue(roomId);
            };
            var ownerPrincipal = new MessagePrincipal(PrincipalKind.Human, "owner", "Owner");
            var created = await rooms.CreateRoomAsync("direct-room", ownerPrincipal, cancellationToken: Ct);
            Assert.Contains(created.Id, observedEvents);
            Assert.True(await updates.MoveNextAsync());
            Assert.Equal("rooms", updates.Current.Area);
            Assert.Equal(created.Id.Value, updates.Current.EntityId);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task R2_F9_F11_F17_CreateSessionOptionsAndAgentPromptMessageId_AreForwarded()
    {
        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var backend = await HarnessRemoteHostBackend.CreateAsync(env.App, HostPtyDaemonForTests.Unused, Ct);
        var server = new RemoteHostServer(new RemoteHostServerOptions(Token: "master"), backend);
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        var serverTask = server.ServeAsync(serverStream, Ct);
        await using var owner = await RemoteHostClient.ConnectAsync(clientStream, token: "master", "owner", Ct);

        Assert.Contains(HostProtocol.SessionOptionsCapability, owner.Hello.Capabilities ?? []);
        Assert.Contains(HostProtocol.MessageCorrelationCapability, owner.Hello.Capabilities ?? []);

        var created = await owner.CreateSessionAsync(
            new RemoteSessionCreateRequest(
                env.App.Home.Root,
                Provider: "deepseek",
                Model: "deepseek-reasoner",
                ReasoningEffort: "high",
                DelegationDepth: 2),
            Ct);
        var registry = env.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var liveAgent = registry.Get(SessionId.Create(created.SessionId))!;
        Assert.Equal("deepseek", liveAgent.Options.Provider);
        Assert.Equal("deepseek-reasoner", liveAgent.Options.Model);
        Assert.Equal(ReasoningEffortId.Create("high"), liveAgent.Options.ReasoningEffort);
        Assert.Equal(2, liveAgent.Session.Header.DelegationDepth);

        clientStream.Dispose();
        await serverTask;

        // Also verify RoleGuardedAgentRpc.PromptAsync forwards MessageId to IRemoteAgentBackend.PromptAgentAsync.
        using var pending = new HostPendingDecisions();
        await using var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(env.App.Home.Root, "reg-prompt.json"), pending, Ct);
        await using var notifications = await HostNotificationCenter.OpenAsync(Path.Combine(env.App.Home.Root, "notif-prompt.json"), sessions, pending, Ct);
        using var mesh = new HarnessRemoteMeshBackend(env.App.Ctx);
        var stubBackend = new FullDomainBackend(env.App.Home.Root, pending, sessions, notifications, mesh);
        var stubServer = new RemoteHostServer(new RemoteHostServerOptions(Token: "master"), stubBackend);
        var (sClient, sServer) = FullDuplexStream.CreatePair();
        var sTask = stubServer.ServeAsync(sServer, Ct);
        await using var stubOwner = await RemoteHostClient.ConnectAsync(sClient, token: "master", "owner", Ct);

        await stubOwner.Agent.PromptAgentAsync("s-1", "hello", "agent-msg-42", Ct);
        Assert.Equal(("s-1", "hello", "agent-msg-42"), Assert.Single(stubBackend.AgentPrompts));

        sClient.Dispose();
        await sTask;
    }

    [Fact]
    public async Task R2_F35_HostListen_WithSandboxEnabled_BootsPluginRuntimeAndServes()
    {
        var root = TempTree.CreateSocketDirectory("r2-f35");
        Process? process = null;
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(root, "settings.yaml"),
                """
                logging:
                  file: false
                sandbox:
                  enabled: true
                """,
                Ct);

            var psi = new ProcessStartInfo
            {
                FileName = RealHostProcesses.Executable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("host");
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("--listen");
            psi.ArgumentList.Add("127.0.0.1:0");
            psi.Environment[HarnessHome.HomeEnv] = root;

            process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dsharp host --listen.");
            IPEndPoint? boundEndpoint = null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            while (!timeoutCts.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(timeoutCts.Token);
                if (line is null)
                {
                    var err = await process.StandardError.ReadToEndAsync(timeoutCts.Token);
                    throw new InvalidOperationException($"dsharp exited before listening (exit={process.ExitCode}): {err}");
                }
                const string prefix = "dsharp host listening on ";
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    boundEndpoint = IPEndPoint.Parse(line[prefix.Length..].Trim());
                    break;
                }
            }

            Assert.NotNull(boundEndpoint);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(boundEndpoint, Ct);
            await using var stream = tcp.GetStream();
            await using var client = await RemoteHostClient.ConnectAsync(stream, null, "r2-f35-client", Ct);
            var info = await client.InfoAsync(Ct);
            Assert.Equal(HostProtocol.Version, info.ProtocolVersion);
        }
        finally
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            process?.Dispose();
            TempTree.Delete(root);
        }
    }

    private static async Task AssertUnauthorizedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<RemoteRpcException>(action);
        Assert.Equal(RemoteHostServer.Unauthorized, (int?)error.ErrorCode);
    }

    private static string ComputeHmacHex(string secret, string payload)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class StubAgents : IPersistentAgentManager
    {
        private readonly ConcurrentDictionary<AgentId, AgentProfile> _profiles = new();

        public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
        {
            var id = registration.AgentId ?? AgentId.New();
            var profile = new AgentProfile(
                id,
                registration.Name,
                registration.Description,
                registration.BackendKind,
                registration.InitialSessionId,
                registration.InitialSessionId is { } sid ? [sid] : [],
                AgentLifecycleState.Idle);
            _profiles[id] = profile;
            return Task.FromResult(profile);
        }

        public AgentProfile? Get(AgentId id) => _profiles.GetValueOrDefault(id);
        public IReadOnlyList<AgentProfile> List() => [.. _profiles.Values];
        public Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default) => Task.FromResult<IAgent>(null!);
        public Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default) => Task.FromResult(_profiles[id]);
        public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default) => Task.FromResult(_profiles.TryRemove(id, out _));
    }

    private sealed class StubBus : IAgentMessageBus
    {
        private readonly Lock _gate = new();
        private readonly List<Func<AgentRuntimeEvent, ValueTask>> _handlers = [];

        public ConcurrentQueue<AgentEnvelope> Sent { get; } = new();

        public Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(envelope);
            return Task.FromResult(new AgentDeliveryResult(envelope.EnvelopeId, AgentDeliveryStatus.DeliveredLive, envelope.TargetAgentId));
        }

        public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];

        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
        {
            if (handler is null)
                return new Unsub(() => { });
            lock (_gate)
                _handlers.Add(handler);
            return new Unsub(() =>
            {
                lock (_gate)
                    _handlers.Remove(handler);
            });
        }

        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null) => [];

        public async Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default)
        {
            List<Func<AgentRuntimeEvent, ValueTask>> copy;
            lock (_gate)
                copy = [.. _handlers];
            foreach (var handler in copy)
                await handler(runtimeEvent).ConfigureAwait(false);
        }

        private sealed class Unsub(Action dispose) : IDisposable { public void Dispose() => dispose(); }
    }

    private sealed class BlockingStubBus : IAgentMessageBus
    {
        public ConcurrentQueue<AgentEnvelope> Sent { get; } = new();
        public TaskCompletionSource<AgentDeliveryStatus>? Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentDeliveryStatus DefaultStatus { get; set; } = AgentDeliveryStatus.DeliveredLive;
        public AgentId? RejectTarget { get; set; }

        public async Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (Gate is { } gate)
            {
                Entered.TrySetResult();
                var status = await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (status != AgentDeliveryStatus.Rejected)
                    Sent.Enqueue(envelope);
                return new AgentDeliveryResult(envelope.EnvelopeId, status, envelope.TargetAgentId);
            }
            if (RejectTarget == envelope.TargetAgentId || DefaultStatus == AgentDeliveryStatus.Rejected)
                return new AgentDeliveryResult(envelope.EnvelopeId, AgentDeliveryStatus.Rejected, envelope.TargetAgentId);
            Sent.Enqueue(envelope);
            return new AgentDeliveryResult(envelope.EnvelopeId, DefaultStatus, envelope.TargetAgentId);
        }

        public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];
        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null) => new Noop();
        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null) => [];
        public Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class FullDomainBackend : IRemoteHostBackend, IRemoteSessionBackend, IRemoteLogSliceBackend,
        IRemoteAgentBackend, IRemoteSessionEditingBackend, IRemotePluginsBackend, IRemoteNetworkBackend, IRemoteEditorBackend
    {
        private readonly string _directory;
        private readonly HostFileSystem _files;
        private readonly HostGitService _git;
        private readonly StubEditorService _editor = new();

        public FullDomainBackend(
            string directory,
            HostPendingDecisions pending,
            HostSessionRegistry sessions,
            HostNotificationCenter notifications,
            IRemoteMeshBackend mesh)
        {
            _directory = directory;
            Pending = pending;
            Sessions = sessions;
            Notifications = notifications;
            Mesh = mesh;
            _files = new HostFileSystem(new HostPathPolicy([directory], () => []));
            _git = new HostGitService(_files.Policy, new StubGitService());
        }

        public HostPendingDecisions Pending { get; }
        public HostSessionRegistry Sessions { get; }
        public IRemoteSessionBackend Session => this;
        public IRemoteAgentBackend Agent => this;
        public IRemotePtyBackend? Pty => null;
        public HostFileSystem Files => _files;
        public HostGitService Git => _git;
        public HostNotificationCenter Notifications { get; }
        public IRemoteSessionEditingBackend SessionEditing => this;
        public IRemotePluginsBackend Plugins => this;
        public IRemoteNetworkBackend Network => this;
        public IRemoteEditorBackend Editor => this;
        public IRemoteMeshBackend Mesh { get; }
        public IEditorService Service => _editor;
        public EditorClientDispatcher? Clients => null;

        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
            => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", _directory));
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => Task.FromResult(Sessions.List());
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSessionSnapshot(Sessions.Get(sessionId)!.Header, [], 0));
        public Task<RemoteLogSlice> GetSessionLogSliceAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteLogSlice([], Sessions.Get(sessionId)!.Header, 0, 0, 0));
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(["bash"]);
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteHostStream<RemoteSessionEvent>(EmptyEvents()));
        public List<(string SessionId, string Text, string? MessageId)> AgentPrompts { get; } = [];

        public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteAgentCatalogEntry>>([]);
        public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task PromptAgentAsync(string sessionId, string text, CancellationToken cancellationToken)
            => PromptAgentAsync(sessionId, text, null, cancellationToken);
        public Task PromptAgentAsync(string sessionId, string text, string? messageId, CancellationToken cancellationToken)
        {
            AgentPrompts.Add((sessionId, text, messageId));
            return Task.CompletedTask;
        }
        public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteCommandResult(true, "ok", null, true));
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteCommandDescriptor>>([]);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteSubagentInfo>>([]);
        public Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteTimelineEntry>>([]);
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemotePluginInfo>>([]);
        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken)
            => Task.FromResult("ok");
        public Task<RemoteOutboundProxyState> GetOutboundAsync(CancellationToken cancellationToken)
            => Task.FromResult(new RemoteOutboundProxyState("o", _directory, "1", new RemoteOutboundProxySettings()));
        public Task<RemoteOutboundProxyState> SetOutboundAsync(RemoteOutboundProxySetRequest request, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteOutboundProxyProbeResult> ProbeOutboundAsync(RemoteOutboundProxyProbeRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteOutboundProxyProbeResult(true, "ok", null, 200, _directory));

        private static async IAsyncEnumerable<RemoteSessionEvent> EmptyEvents()
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class StubGitService : IGitService
    {
        public Task<GitInspect.GitStatus> StatusAsync(string projectPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GitInspect.GitDiff> DiffAsync(string projectPath, GitInspect.GitDiffTarget target, GitInspect.GitDiffLimits? limits = null, IReadOnlyList<string>? paths = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GitInspect.GitDiffSummary> DiffSummaryAsync(string projectPath, GitInspect.GitDiffTarget target, IReadOnlyList<string>? paths = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GitInspect.GitCommitSummary>> LogAsync(string projectPath, int maxCount, string? revision = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<GitInspect.GitWorktree>> ListWorktreesAsync(string projectPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GitInspect.GitWorktree> AddWorktreeAsync(string projectPath, GitInspect.GitWorktreeAddRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveWorktreeAsync(string projectPath, string path, bool force = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubEditorService : IEditorService
    {
        public IEditorCatalog Catalog { get; } = new StubEditorCatalog();
        public EditorDecision? LastDecision => null;
        public ValueTask<EditorResult> LaunchAsync(EditorRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public EditorWorkspace InspectWorkspace(string root) => throw new NotSupportedException();
        public EditorBinding? GetBinding(string root, string? sessionId = null) => null;
        public void Bind(EditorBinding binding) { }
        public ValueTask<IReadOnlyList<EditorDiagnostic>> DoctorAsync(string workspaceRoot, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<EditorDiagnostic>>([]);
        private sealed class StubEditorCatalog : IEditorCatalog
        {
            public IReadOnlyList<EditorDescriptor> Descriptors => [];
            public EditorDescriptor? Find(EditorId id) => null;
            public IDisposable Register(EditorDescriptor descriptor) => new Noop();
            public ValueTask<IReadOnlyList<EditorInstallation>> DetectAsync(bool refresh = false, CancellationToken cancellationToken = default)
                => ValueTask.FromResult<IReadOnlyList<EditorInstallation>>([]);
            private sealed class Noop : IDisposable { public void Dispose() { } }
        }
    }
}
