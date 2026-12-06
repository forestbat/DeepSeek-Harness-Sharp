using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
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

public sealed class HostCollabChannelsRegressionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task F1_InviteScopedOwnerAndApprover_AreBlockedFromHostMutationsAndUnrelatedSessions()
    {
        var harness = MeshHostAndGuiTests.MeshTestHarness.Create();
        await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness.Ctx, token: "host-secret", Ct);
        await using var owner = await host.ConnectAsync("owner", token: "host-secret", cancellationToken: Ct);
        var ownerMesh = owner.GetCapability<IWorkspaceMesh>()!;

        var roomSession = await owner.CreateSessionAsync(host.Directory, Ct);
        var otherSession = await owner.CreateSessionAsync(host.Directory, Ct);
        var roomAgent = await ownerMesh.CreateAgentAsync(
            new AgentProfileRegistration("room-agent", InitialSessionId: SessionId.Create(roomSession.SessionId)),
            Ct);
        var otherAgent = await ownerMesh.CreateAgentAsync(
            new AgentProfileRegistration("other-agent", InitialSessionId: SessionId.Create(otherSession.SessionId)),
            Ct);

        var rooms = harness.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName)!;
        var room = await ownerMesh.CreateRoomAsync("scoped-room", new RoomPolicy(), Ct);
        await rooms.AddAgentAsync(room.Id, new MessagePrincipal(PrincipalKind.Human, room.OwnerPrincipalId, "Owner"), roomAgent.AgentId, roomAgent.Name, Ct);

        // Even an invite with RoomRole.Approver must NOT gain HostAction.Admin or host-wide mutation capabilities.
        var ownerInvite = await ownerMesh.CreateInviteAsync(room.Id.Value, RoomRole.Approver, cancellationToken: Ct);
        await using var invitedOwner = await host.ConnectAsync("invited-owner", principalId: "guest-owner", inviteToken: ownerInvite.Token, cancellationToken: Ct);
        Assert.Equal(nameof(RoomRole.Approver), invitedOwner.Hello.Role);
        var invitedOwnerMesh = invitedOwner.GetCapability<IWorkspaceMesh>()!;

        // Admin RPCs denied.
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.CreateInviteAsync(room.Id.Value, RoomRole.Observer, cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.GrantTrustAsync("card-peer-1", new AgentTrustPermissions(AllowMessaging: true), cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.RevokeTrustAsync("card-peer-1", cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.BindChannelAsync(new ChannelBinding("b-inv", "webhook", "k", roomAgent.AgentId), Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.ListChannelsAsync(Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.ListTriggersAsync(Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.ListTrustAsync(Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.DiscoverAgentsAsync(cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.ListTargetsAsync(Ct));

        // Host-wide OS/machine/session/mesh mutations denied.
        await AssertUnauthorizedAsync(() => invitedOwner.CreateSessionAsync(host.Directory, Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.ResumeSessionAsync(roomSession.SessionId, Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Pty.StartPtyAsync(new RemotePtyStartRequest("sh", []), Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.ForwardAsync(
            PtyProtocol.MethodPtyWrite,
            JsonSerializer.SerializeToElement(new RemotePtyInput("pty-1", "AA=="), PtyProtocolJsonContext.Default.RemotePtyInput),
            Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.ForwardAsync(
            PtyProtocol.MethodPtyResize,
            JsonSerializer.SerializeToElement(new RemotePtyResize("pty-1", 80, 24), PtyProtocolJsonContext.Default.RemotePtyResize),
            Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Pty.StopPtyAsync("pty-1", Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.ForwardAsync(
            PtyProtocol.MethodPtyAttach,
            JsonSerializer.SerializeToElement(new RemotePtyAttachRequest("pty-1", "sub-1"), PtyProtocolJsonContext.Default.RemotePtyAttachRequest),
            Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Files.WriteFileAsync(Path.Combine(host.Directory, "pwn.txt"), new byte[] { 1 }, Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Files.DeleteAsync(Path.Combine(host.Directory, "pwn.txt"), cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Files.CreateDirectoryAsync(Path.Combine(host.Directory, "sub"), Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Files.BeginUploadAsync(Path.Combine(host.Directory, "up.txt"), cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Agent.StartAgentAsync(new RemoteAgentStartRequest(AgentKinds.Terminal, host.Directory), Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Agent.PromptAgentAsync(roomSession.SessionId, "hi", Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Agent.CancelAgentAsync(roomSession.SessionId, Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.Agent.StopAgentAsync(roomSession.SessionId, Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.CreateAgentAsync(new AgentProfileRegistration("bad"), Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.WakeAgentAsync(roomAgent.AgentId.Value, Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.SuspendAgentAsync(roomAgent.AgentId.Value, Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.CreateRoomAsync("rogue-room", new RoomPolicy(), Ct));

        // Scoped room session actions succeed; unrelated session actions fail with -32003.
        await invitedOwner.SendMessageAsync(roomSession.SessionId, "allowed in room", [], Ct);
        await invitedOwner.InterruptAsync(roomSession.SessionId, Ct);
        var roomSend = await invitedOwnerMesh.SendToAgentAsync(new RemoteMeshSendRequest(roomAgent.AgentId.Value, "allowed mesh"), Ct);
        Assert.Equal(AgentDeliveryStatus.DeliveredLive, roomSend.Status);

        await AssertUnauthorizedAsync(() => invitedOwner.SendMessageAsync(otherSession.SessionId, "blocked", [], Ct));
        await AssertUnauthorizedAsync(() => invitedOwner.InterruptAsync(otherSession.SessionId, Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.SendToAgentAsync(new RemoteMeshSendRequest(otherAgent.AgentId.Value, "blocked"), Ct));
        await AssertUnauthorizedAsync(() => invitedOwnerMesh.SendToAgentAsync(
            new RemoteMeshSendRequest(roomAgent.AgentId.Value, "control blocked", AgentMessageIntent.Control),
            Ct));

        // Pending decisions (approval & question) are strictly scoped to the room's sessions.
        var approverInvite = await ownerMesh.CreateInviteAsync(room.Id.Value, RoomRole.Approver, cancellationToken: Ct);
        await using var approver = await host.ConnectAsync("approver", principalId: "app-1", inviteToken: approverInvite.Token, cancellationToken: Ct);

        var unrelatedApproval = host.Backend.Pending.AskApprovalAsync(
            new RemoteApprovalRequest("req-other-app", otherSession.SessionId, "bash", "id", "check"),
            cancellationToken: Ct);
        var unrelatedQuestion = host.Backend.Pending.AskQuestionAsync(
            new RemoteQuestionRequest("req-other-q", otherSession.SessionId, [new RemoteQuestionItem("q1", "Pick", null, "Pick", [new RemoteQuestionOption("A", "A")], false, false)]),
            cancellationToken: Ct);

        await AssertUnauthorizedAsync(() => approver.RespondApprovalAsync("req-other-app", true, cancellationToken: Ct));
        await AssertUnauthorizedAsync(() => approver.RespondQuestionAsync("req-other-q", [new RemoteQuestionAnswerItem("q1", ["A"], null)], Ct));

        Assert.True(await owner.RespondApprovalAsync("req-other-app", false, cancellationToken: Ct));
        Assert.True(await owner.RespondQuestionAsync("req-other-q", [new RemoteQuestionAnswerItem("q1", ["A"], null)], Ct));
        Assert.False((await unrelatedApproval)?.Allow);
        Assert.Equal("answered", (await unrelatedQuestion)?.Status);

        var roomApproval = host.Backend.Pending.AskApprovalAsync(
            new RemoteApprovalRequest("req-room-app", roomSession.SessionId, "read", "f", "check"),
            cancellationToken: Ct);
        Assert.True(await approver.RespondApprovalAsync("req-room-app", true, cancellationToken: Ct));
        Assert.True((await roomApproval)?.Allow);
    }

    [Fact]
    public async Task F1_HostPendingDecisions_CanResolveSessionPredicateBlocksMismatchedSession()
    {
        using var pending = new HostPendingDecisions();
        var approvalTask = pending.AskApprovalAsync(
            new RemoteApprovalRequest("req-p1", "session-b", "bash", "ls", "check"),
            cancellationToken: Ct);

        Assert.Equal("session-b", pending.GetSessionId("req-p1", PendingKinds.Approval));
        Assert.False(pending.RespondApproval(
            new RemoteApprovalResponse("req-p1", true, null),
            PendingResolver.Host,
            sid => sid == "session-a"));
        Assert.Equal(1, pending.CountFor("session-b"));

        Assert.True(pending.RespondApproval(
            new RemoteApprovalResponse("req-p1", true, null),
            PendingResolver.Host,
            sid => sid == "session-b"));
        Assert.True((await approvalTask)?.Allow);
    }

    [Fact]
    public async Task F1_GitAndSessionEditingMutations_RejectInviteScopedConnections()
    {
        var dir = TempTree.CreateDirectory("r1-git-edit");
        try
        {
            var ctx = new Context();
            var bus = new StubBus();
            var agents = new StubAgents();
            ctx.Provide(IPersistentAgentManager.ServiceName, agents);
            ctx.Provide(IAgentMessageBus.ServiceName, bus);
            var rooms = new CollaborationRoomService(ctx);

            var ownerPrincipal = new MessagePrincipal(PrincipalKind.Human, "owner", "Owner");
            var room = await rooms.CreateRoomAsync("git-edit-room", ownerPrincipal, cancellationToken: Ct);
            var invite = await rooms.CreateInviteAsync(room.Id, ownerPrincipal, RoomRole.Approver, cancellationToken: Ct);

            using var pending = new HostPendingDecisions();
            await using var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(dir, "sessions.json"), pending, Ct);
            await using var notifications = await HostNotificationCenter.OpenAsync(Path.Combine(dir, HostNotificationCenter.FileName), sessions, pending, Ct);
            using var mesh = new HarnessRemoteMeshBackend(ctx);
            var backend = new FullDomainStubBackend(dir, pending, sessions, notifications, mesh);

            var server = new RemoteHostServer(new RemoteHostServerOptions(Token: "master"), backend);
            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            var serverTask = server.ServeAsync(serverStream, Ct);
            await using var guest = await RemoteHostClient.ConnectAsync(clientStream, token: null, "guest", "guest-label", invite.Token, Ct);

            await AssertUnauthorizedAsync(() => guest.Git.AddWorktreeAsync(new RemoteGitWorktreeAdd(dir, Path.Combine(dir, "wt"), "feat/x"), Ct));
            await AssertUnauthorizedAsync(() => guest.Git.RemoveWorktreeAsync(new RemoteGitWorktreeRemove(dir, Path.Combine(dir, "wt"), false), Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.ExecuteSessionCommandAsync("s1", "/help", Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.RenameSessionAsync("s1", "new-name", Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.DeleteSessionAsync("s1", Ct));
            await AssertUnauthorizedAsync(() => guest.SessionEditing.SetSessionApprovalPolicyAsync("s1", "auto", Ct));
            await AssertUnauthorizedAsync(() => guest.ForwardAsync(
                EditorProtocol.MethodOpen,
                JsonSerializer.SerializeToElement(
                    new RemoteEditorOpen(Guid.NewGuid(), new EditorRequest { WorkspaceRoot = dir, Path = Path.Combine(dir, "a.cs") }),
                    EditorProtocolJsonContext.Default.RemoteEditorOpen),
                Ct));

            clientStream.Dispose();
            await serverTask;
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task F2_InviteRedemption_NeverImpersonatesOwnerOrOverwritesExistingParticipants()
    {
        var dir = TempTree.CreateDirectory("r1-f2");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            var bus = new StubBus();
            var agents = new StubAgents();
            ctx.Provide(IPersistentAgentManager.ServiceName, agents);
            ctx.Provide(IAgentMessageBus.ServiceName, bus);
            using var rooms = new CollaborationRoomService(ctx);
            using var mesh = new HarnessRemoteMeshBackend(ctx);

            var owner = new MessagePrincipal(PrincipalKind.Human, "owner-real", "Real Owner");
            var existingMember = new MessagePrincipal(PrincipalKind.RemoteUser, "member-1", "Existing Member");
            var room = await rooms.CreateRoomAsync("f2-room", owner, cancellationToken: Ct);
            var memberInvite = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Approver, maxUses: 1, cancellationToken: Ct);
            await rooms.RedeemInviteAsync(memberInvite.Token, existingMember, cancellationToken: Ct);

            var guestInvite = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Observer, maxUses: 2, cancellationToken: Ct);

            // Direct service redemption must reject owner or existing participant IDs BEFORE incrementing UsedCount.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rooms.RedeemInviteAsync(guestInvite.Token, owner, cancellationToken: Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rooms.RedeemInviteAsync(guestInvite.Token, new MessagePrincipal(PrincipalKind.RemoteUser, "member-1", "Spoof"), cancellationToken: Ct));
            Assert.Equal(0, rooms.ListInvites(room.Id).Single(i => i.InviteId == guestInvite.InviteId).UsedCount);

            // Host invite resolution must assign a server-prefixed guest principal ID even if caller claims "owner-real".
            var identity = await mesh.ResolveInviteAsync(guestInvite.Token, "owner-real", null, Ct);
            Assert.NotNull(identity);
            Assert.StartsWith("guest:", identity.PrincipalId, StringComparison.Ordinal);
            Assert.NotEqual("owner-real", identity.PrincipalId);
            Assert.Equal(RoomRole.Observer, identity.Role);

            var updatedRoom = rooms.GetRoom(room.Id)!;
            Assert.Equal(RoomRole.Approver, updatedRoom.Participants.Single(p => p.PrincipalId == "member-1").Role);
            Assert.Equal(RoomRole.Owner, updatedRoom.Participants.Single(p => p.PrincipalId == "owner-real").Role);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task F3_MeshSnapshotsAndListAgents_AreStrictlyScopedPerSubscriberCaller()
    {
        var harness = MeshHostAndGuiTests.MeshTestHarness.Create();
        await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness.Ctx, token: "host-secret", Ct);
        await using var owner = await host.ConnectAsync("owner", token: "host-secret", cancellationToken: Ct);
        var ownerMesh = owner.GetCapability<IWorkspaceMesh>()!;

        var agentA = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("agent-room-a"), Ct);
        var agentB = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("agent-room-b"), Ct);
        var rooms = harness.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName)!;

        var roomA = await ownerMesh.CreateRoomAsync("room-a", new RoomPolicy(), Ct);
        var roomB = await ownerMesh.CreateRoomAsync("room-b", new RoomPolicy(), Ct);
        await rooms.AddAgentAsync(roomA.Id, new MessagePrincipal(PrincipalKind.Human, roomA.OwnerPrincipalId, "Owner"), agentA.AgentId, agentA.Name, Ct);
        await rooms.AddAgentAsync(roomB.Id, new MessagePrincipal(PrincipalKind.Human, roomB.OwnerPrincipalId, "Owner"), agentB.AgentId, agentB.Name, Ct);

        var cards = await ownerMesh.DiscoverAgentsAsync(cancellationToken: Ct);
        await ownerMesh.GrantTrustAsync(cards[0].CardId, new AgentTrustPermissions(AllowMessaging: true), "ok", Ct);
        await ownerMesh.BindChannelAsync(new ChannelBinding("secret-hook", "webhook", "org/secret", agentB.AgentId, roomB.Id, OutboundUrl: "https://hooks.example.invalid/token=secret"), Ct);

        var inviteA = await ownerMesh.CreateInviteAsync(roomA.Id.Value, RoomRole.Collaborator, cancellationToken: Ct);
        await using var guestA = await host.ConnectAsync("guest-a", principalId: "guest-a", inviteToken: inviteA.Token, cancellationToken: Ct);
        var guestMesh = guestA.GetCapability<IWorkspaceMesh>()!;

        // ListAgents is filtered to agentA only.
        var visibleAgents = await guestMesh.ListAgentsAsync(Ct);
        Assert.Single(visibleAgents);
        Assert.Equal(agentA.AgentId, visibleAgents[0].AgentId);

        // Initial snapshot pushed to guestA excludes roomB, agentB, targets, discovered, trust, channels, and triggers.
        using var guestUpdatesCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var guestUpdates = guestMesh.MeshChangesAsync(guestUpdatesCts.Token).GetAsyncEnumerator(guestUpdatesCts.Token);
        Assert.True(await guestUpdates.MoveNextAsync());
        var initial = guestUpdates.Current.Snapshot;
        Assert.NotNull(initial);
        Assert.Single(initial.Rooms);
        Assert.Equal(roomA.Id, initial.Rooms[0].Id);
        Assert.Single(initial.Agents);
        Assert.Equal(agentA.AgentId, initial.Agents[0].AgentId);
        Assert.Empty(initial.Targets);
        Assert.Empty(initial.Discovered);
        Assert.Empty(initial.TrustRecords);
        Assert.Empty(initial.Channels);
        Assert.Empty(initial.Triggers);

        // Subsequent out-of-scope mutations (channels / roomB) must NOT push to guestA, while in-room roomA changes DO push scoped updates.
        await ownerMesh.BindChannelAsync(new ChannelBinding("secret-hook-2", "slack", "C_SECRET", agentB.AgentId, roomB.Id), Ct);
        await ownerMesh.PostRoomMessageAsync(roomA.Id.Value, "in-room update", cancellationToken: Ct);
        Assert.True(await guestUpdates.MoveNextAsync());
        Assert.Equal("rooms", guestUpdates.Current.Area);
        Assert.Equal(roomA.Id.Value, guestUpdates.Current.EntityId);
        var livePush = guestUpdates.Current.Snapshot;
        Assert.NotNull(livePush);
        Assert.Single(livePush.Rooms);
        Assert.Equal(roomA.Id, livePush.Rooms[0].Id);
        Assert.Single(livePush.Agents);
        Assert.Equal(agentA.AgentId, livePush.Agents[0].AgentId);
        Assert.Empty(livePush.Channels);
        Assert.Empty(livePush.Triggers);
        Assert.Empty(livePush.TrustRecords);

        // Meanwhile non-invite Owner still receives full snapshot (both on live push and fresh connect).
        await using var owner2 = await host.ConnectAsync("owner-2", token: "host-secret", cancellationToken: Ct);
        var owner2Mesh = owner2.GetCapability<IWorkspaceMesh>()!;
        using var ownerUpdatesCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var ownerUpdates = owner2Mesh.MeshChangesAsync(ownerUpdatesCts.Token).GetAsyncEnumerator(ownerUpdatesCts.Token);
        Assert.True(await ownerUpdates.MoveNextAsync());
        var ownerSnapshot = ownerUpdates.Current.Snapshot!;
        Assert.Equal(2, ownerSnapshot.Rooms.Count);
        Assert.Equal(2, ownerSnapshot.Agents.Count);
        Assert.NotEmpty(ownerSnapshot.Channels);
        Assert.NotEmpty(ownerSnapshot.Triggers);
        Assert.NotEmpty(ownerSnapshot.TrustRecords);

        await guestUpdates.DisposeAsync();
        await ownerUpdates.DisposeAsync();
    }

    [Fact]
    public void F4_HostPathPolicy_CanonicalizesHomeRelativeTraversal()
    {
        var dir = TempTree.CreateDirectory("r1-f4");
        try
        {
            var policy = new HostPathPolicy([dir], () => []);
            var expanded = HostPathPolicy.Expand("~/../../etc/passwd");
            Assert.DoesNotContain("..", expanded, StringComparison.Ordinal);

            Assert.Throws<UnauthorizedAccessException>(() => policy.Resolve("~/../../etc/passwd"));
            Assert.Throws<UnauthorizedAccessException>(() => policy.Resolve("~/subdir/../../../etc/passwd"));
            Assert.Throws<UnauthorizedAccessException>(() => policy.ResolveEntry("~/../../etc/passwd"));
            Assert.False(policy.IsAllowed(Path.Combine(dir, "..", "outside.txt")));

            var allowed = policy.Resolve(Path.Combine(dir, "sub", "..", "ok.txt"));
            Assert.Equal(Path.GetFullPath(Path.Combine(dir, "ok.txt")), allowed);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task F11_And_F12_CollaborationRoomServiceAndTools_EnforceParticipantAndReadAccess()
    {
        var dir = TempTree.CreateDirectory("r1-f11-f12");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            _ = new SessionStore(ctx);
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            var tools = new ToolRuntime(ctx);
            var bus = new StubBus();
            var agents = new StubAgents();
            ctx.Provide(IPersistentAgentManager.ServiceName, agents);
            ctx.Provide(IAgentMessageBus.ServiceName, bus);

            var inRoomAgent = AgentId.Create("agent-in-room");
            var outsideAgent = AgentId.Create("agent-outside");
            await agents.CreateAsync(new AgentProfileRegistration("InRoom", AgentId: inRoomAgent), Ct);
            await agents.CreateAsync(new AgentProfileRegistration("Outside", AgentId: outsideAgent), Ct);

            using var rooms = new CollaborationRoomService(ctx);
            using var discovery = new AgentDiscoveryService(ctx);
            using var toolReg = CollabTools.Apply(ctx, rooms, discovery);

            var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
            var room = await rooms.CreateRoomAsync("private-room", owner, new RoomPolicy(AllowObserverRead: false), Ct);
            await rooms.AddAgentAsync(room.Id, owner, inRoomAgent, "InRoom", Ct);
            await rooms.PostMessageAsync(room.Id, owner, "secret room message", cancellationToken: Ct);

            // F11: Prompting an outside agent explicitly must fail before saving or dispatching.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                rooms.PostMessageAsync(room.Id, owner, "hijack", targetAgentId: outsideAgent, cancellationToken: Ct));
            Assert.Single(rooms.ReadMessages(room.Id));
            Assert.Empty(bus.Sent);

            // Prompting the participant agent succeeds.
            await rooms.PostMessageAsync(room.Id, owner, "run check", targetAgentId: inRoomAgent, cancellationToken: Ct);
            Assert.Single(bus.Sent);

            // F12: room_read must reject principals who cannot read the room.
            using (AgentTurnAttribution.Enter(new MessageAttribution(
                new MessagePrincipal(PrincipalKind.RemoteUser, "outsider-1", "Outsider"),
                MessageTrustLevel.DelegatedHuman,
                AgentMessageIntent.Task)))
            {
                var denied = await tools.Execute(new ToolExecutionInput
                {
                    CallId = ToolCallId.Create("read-denied"),
                    Name = CollabTools.RoomReadTool,
                    Arguments = JsonDocument.Parse($$"""{"room_id":"{{room.Id.Value}}"}""").RootElement,
                    Signal = Ct,
                });
                var err = Assert.IsType<ToolExecutionResult.Failure>(denied);
                Assert.Contains("not permitted", err.Error.Message, StringComparison.OrdinalIgnoreCase);
            }

            // Authorized owner can read via room_read.
            using (AgentTurnAttribution.Enter(new MessageAttribution(owner, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Task)))
            {
                var allowed = await tools.Execute(new ToolExecutionInput
                {
                    CallId = ToolCallId.Create("read-allowed"),
                    Name = CollabTools.RoomReadTool,
                    Arguments = JsonDocument.Parse($$"""{"room_id":"{{room.Id.Value}}"}""").RootElement,
                    Signal = Ct,
                });
                Assert.IsType<ToolExecutionResult.Success>(allowed);
            }
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task F13_F23_F24_F25_F34_ChannelsRouterAdaptersAndIpv6Listener_WorkEndToEnd()
    {
        var dir = TempTree.CreateDirectory("r1-channels");
        try
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", dir);
            var bus = new StubBus();
            var agents = new StubAgents();
            ctx.Provide(IPersistentAgentManager.ServiceName, agents);
            ctx.Provide(IAgentMessageBus.ServiceName, bus);

            var agentA = AgentId.Create("agent-a");
            var agentB = AgentId.Create("agent-b");
            var agentWatch = AgentId.Create("agent-watch");
            await agents.CreateAsync(new AgentProfileRegistration("A", AgentId: agentA), Ct);
            await agents.CreateAsync(new AgentProfileRegistration("B", AgentId: agentB), Ct);
            await agents.CreateAsync(new AgentProfileRegistration("Watch", AgentId: agentWatch), Ct);

            using var router = new ExternalChannelRouter(ctx);
            var outboundPosts = new ConcurrentQueue<ChannelOutboundMessage>();
            var githubAdapter = new WebhookChannelAdapter(router, () => new HttpClient());
            var slackAdapter = new SlackChannelAdapter(router, () => new HttpClient());
            var discordAdapter = new DiscordChannelAdapter(router, () => new HttpClient());
            using var r1 = router.RegisterAdapter(githubAdapter);
            using var r2 = router.RegisterAdapter(new RecordingSlackAdapter(outboundPosts));
            using var r3 = router.RegisterAdapter(discordAdapter);

            router.SetSecret("shared-secret", "top-secret-value");
            router.Bind(new ChannelBinding("slack-a", "slack", "C_A", agentA, SecretRef: "shared-secret", OutboundUrl: "https://slack.example.invalid/post"));
            router.Bind(new ChannelBinding("slack-b", "slack", "C_B", agentB, SecretRef: "shared-secret", OutboundUrl: "https://slack.example.invalid/post"));
            router.Bind(new ChannelBinding("gh-a", "github", "org/repo-a", agentA, SecretRef: "shared-secret"));
            router.AddTrigger(new AutomationTriggerRule("trig-gh", "GH", "github", "push", agentWatch, "Push: {summary}"));

            // F13: explicit bindingId must still match adapterKind and channelKey.
            Assert.Empty(router.FindBindings("github", "org/repo-a", "slack-a"));
            Assert.Empty(router.FindBindings("slack", "C_B", "slack-a"));
            var mismatchedDispatch = await router.DispatchInboundAsync(new ChannelInboundMessage(
                "slack-a", "slack", "C_B", "m-mismatch", "u1", "u1", "hi", 1000), Ct);
            Assert.Equal(AgentDeliveryStatus.Rejected, mismatchedDispatch.Status);

            // Signed Slack event for channel C_B claiming X-Dsh-Binding-Id: slack-a must get 401.
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var crossChannelBody = """{"type":"event_callback","event_id":"EvCross1","event":{"type":"message","channel":"C_B","user":"U1","text":"hi","ts":"1700.1"}}""";
            var crossSig = "v0=" + V050TestHelpers.ComputeHmacHex("top-secret-value", $"v0:{ts}:{crossChannelBody}");
            var crossRes = await slackAdapter.HandleInboundAsync(
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["x-slack-request-timestamp"] = ts,
                    ["x-slack-signature"] = crossSig,
                    ["x-dsh-binding-id"] = "slack-a",
                },
                Encoding.UTF8.GetBytes(crossChannelBody),
                Ct);
            Assert.Equal(401, crossRes.StatusCode);

            // F23: GitHub retry with same X-GitHub-Delivery fires trigger only once.
            var ghBody = """{"repository":{"full_name":"org/repo-a"},"sender":{"login":"octo"},"head_commit":{"message":"fix"}}""";
            var ghSig = "sha256=" + V050TestHelpers.ComputeHmacHex("top-secret-value", ghBody);
            var ghHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["x-github-event"] = "push",
                ["x-github-delivery"] = "deliv-f23",
                ["x-hub-signature-256"] = ghSig,
            };
            var firstGh = await githubAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
            Assert.Equal(200, firstGh.StatusCode);
            Assert.Contains("\"triggersFired\":1", firstGh.JsonBody, StringComparison.Ordinal);

            var triggerEnvelope = bus.Sent.Last(e => e.TargetAgentId == agentWatch);
            Assert.Equal("trigger:trig-gh:deliv-f23", triggerEnvelope.IdempotencyKey);

            var countBeforeRetry = bus.Sent.Count;
            var retryGh = await githubAdapter.HandleInboundAsync(ghHeaders, Encoding.UTF8.GetBytes(ghBody), Ct);
            Assert.Equal(200, retryGh.StatusCode);
            Assert.Contains("\"status\":\"Deduplicated\"", retryGh.JsonBody, StringComparison.Ordinal);
            Assert.Contains("\"triggersFired\":0", retryGh.JsonBody, StringComparison.Ordinal);
            Assert.Equal(countBeforeRetry, bus.Sent.Count);

            // F24: Cancelled/rejected bus delivery must not persist dedup, allowing legitimate retry.
            bus.NextException = new OperationCanceledException("simulated cancel");
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                router.DispatchInboundAsync(new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "first try", 1000, "thread-f24"), Ct));
            bus.NextStatus = AgentDeliveryStatus.Rejected;
            var rejectedAttempt = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "second try", 1000, "thread-f24"),
                Ct);
            Assert.Equal(AgentDeliveryStatus.Rejected, rejectedAttempt.Status);
            bus.NextStatus = null;

            var acceptedRetry = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "third try", 1000, "thread-f24"),
                Ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, acceptedRetry.Status);

            var dupAfterAccept = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-a", "slack", "C_A", "EvRetry1", "U1", "U1", "fourth try", 1000, "thread-f24"),
                Ct);
            Assert.Equal(AgentDeliveryStatus.Deduplicated, dupAfterAccept.Status);

            // F25: Two distinct messages in the same Slack thread each get their own automatic reply.
            var msg1 = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-a", "slack", "C_A", "EvThread1", "U1", "U1", "q1", 1000, "1700.77"),
                Ct);
            var msg2 = await router.DispatchInboundAsync(
                new ChannelInboundMessage("slack-a", "slack", "C_A", "EvThread2", "U1", "U1", "q2", 1000, "1700.77"),
                Ct);
            var env1 = bus.Sent.Last(e => e.EnvelopeId == msg1.EnvelopeId);
            var env2 = bus.Sent.Last(e => e.EnvelopeId == msg2.EnvelopeId);
            Assert.NotEqual(env1.CorrelationId, env2.CorrelationId);

            await bus.PublishEventAsync(new AgentRuntimeEvent("e1", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d1", 1001, env1.CorrelationId, "reply 1"), Ct);
            await bus.PublishEventAsync(new AgentRuntimeEvent("e2", agentA, null, AgentRuntimeEventKind.TurnCompleted, "d2", 1002, env2.CorrelationId, "reply 2"), Ct);

            await V050TestHelpers.WaitUntilAsync(() => outboundPosts.Count >= 2, Ct);
            Assert.Equal(2, outboundPosts.Count);
            Assert.Contains(outboundPosts, item => item.Body == "reply 1" && item.ThreadId == "1700.77");
            Assert.Contains(outboundPosts, item => item.Body == "reply 2" && item.ThreadId == "1700.77");

            // F34: IPv6 listener constructs valid bracketed BaseUri and serves /health.
            if (Socket.OSSupportsIPv6)
            {
                await using var listener = new ChannelWebhookListener(githubAdapter, slackAdapter, discordAdapter);
                var v6Port = await listener.StartListenerAsync(0, "::1", Ct);
                Assert.True(v6Port > 0);
                Assert.True(listener.IsListening);
                Assert.Equal($"http://[::1]:{v6Port}/", listener.BaseUri?.ToString());
                using var http = new HttpClient();
                var health = await http.GetAsync($"{listener.BaseUri}health", Ct);
                Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            }
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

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
        var sessionSummary = await backend.Session.CreateSessionAsync(env.App.Home.Root, route: null, provider: null, Ct);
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
            var slackSig = "v0=" + V050TestHelpers.ComputeHmacHex("secret-val", $"v0:{ts}:{slackBody}");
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
            var ghSig = "sha256=" + V050TestHelpers.ComputeHmacHex("secret-val", ghBody);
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
                Route: new RemoteModelRoute("deepseek", "deepseek-reasoner", "high"),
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

    private sealed class RecordingSlackAdapter(ConcurrentQueue<ChannelOutboundMessage> posts) : IExternalChannelAdapter
    {
        public string AdapterKind => SlackChannelAdapter.Kind;

        public Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
        {
            posts.Enqueue(message);
            return Task.CompletedTask;
        }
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
        public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(_profiles[id]);
        public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default)
            => Task.FromResult(_profiles.TryRemove(id, out _));
    }

    private sealed class StubBus : IAgentMessageBus
    {
        private readonly Lock _gate = new();
        private readonly List<Func<AgentRuntimeEvent, ValueTask>> _handlers = [];

        public ConcurrentQueue<AgentEnvelope> Sent { get; } = new();
        public Exception? NextException { get; set; }
        public AgentDeliveryStatus? NextStatus { get; set; }

        public Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (NextException is { } error)
            {
                NextException = null;
                throw error;
            }
            if (NextStatus is { } status)
                return Task.FromResult(new AgentDeliveryResult(envelope.EnvelopeId, status, envelope.TargetAgentId));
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

        private sealed class Unsub(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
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
        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null) => V050TestHelpers.NoopDisposable;
        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null) => [];
        public Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FullDomainStubBackend(
        string directory,
        HostPendingDecisions pending,
        HostSessionRegistry sessions,
        HostNotificationCenter notifications,
        IRemoteMeshBackend mesh)
        : IRemoteHostBackend, IRemoteSessionBackend, IRemoteSessionEditingBackend, IRemoteEditorBackend
    {
        public HostPendingDecisions Pending => pending;
        public HostSessionRegistry Sessions => sessions;
        public IRemoteSessionBackend Session => this;
        public IRemoteAgentBackend? Agent => null;
        public IRemotePtyBackend? Pty => null;
        public HostFileSystem? Files => null;
        public HostGitService? Git { get; } = new(new HostPathPolicy([directory], () => []), new StubGitService());
        public HostNotificationCenter Notifications => notifications;
        public IRemoteSessionEditingBackend SessionEditing => this;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => null;
        public IRemoteEditorBackend Editor => this;
        public IRemoteMeshBackend Mesh => mesh;
        public IEditorService Service { get; } = new StubEditorService();
        public Dsh.Ide.Bridge.EditorClientDispatcher? Clients => null;

        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
            => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", directory));
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => throw new NotSupportedException();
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
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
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
            public IDisposable Register(EditorDescriptor descriptor) => V050TestHelpers.NoopDisposable;
            public ValueTask<IReadOnlyList<EditorInstallation>> DetectAsync(bool refresh = false, CancellationToken cancellationToken = default)
                => ValueTask.FromResult<IReadOnlyList<EditorInstallation>>([]);
        }
    }
}
