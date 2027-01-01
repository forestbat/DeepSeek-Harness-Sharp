using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Gui;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;
using Dsh.Host;
using Dsh.Ide.Bridge;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using Dsh.Transport;
using Dsh.WebBridge;
using Dsh.Workspace;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace Dsh.Tests;

public sealed class MeshHostAndGuiTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HarnessRemoteMeshBackend_RoundTripAndNotifications_WorkOverFullDuplexStream()
    {
        var directory = TempTree.CreateDirectory("mesh-rt");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            await using var client = await host.ConnectAsync("owner-gui", cancellationToken: Ct);

            Assert.True(client.Hello.Ok);
            Assert.False(client.Hello.ShareScoped);
            Assert.True(client.Supports(MeshProtocol.CapabilityMesh));
            Assert.True(client.Supports(MeshProtocol.CapabilityRooms));
            Assert.True(client.Supports(MeshProtocol.CapabilityChannels));

            var mesh = client.GetCapability<IWorkspaceMesh>();
            Assert.NotNull(mesh);

            using var updatesCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var updates = mesh.MeshChangesAsync(updatesCts.Token).GetAsyncEnumerator(updatesCts.Token);
            Assert.True(await updates.MoveNextAsync());
            Assert.Equal(MeshChangeArea.Snapshot, updates.Current.Area);
            Assert.Equal(["webhook", "github"], updates.Current.Snapshot?.ChannelAdapterKinds);
            Assert.Equal(["sec-webhook"], updates.Current.Snapshot?.ChannelSecretRefs);

            var createdAgent = await mesh.CreateAgentAsync(new AgentProfileRegistration("planner", "Plans work", AgentBackendKind.Local), Ct);
            Assert.Equal("planner", createdAgent.Name);
            Assert.Single(await mesh.ListAgentsAsync(Ct));

            var woken = await mesh.WakeAgentAsync(createdAgent.AgentId.Value, Ct);
            Assert.Equal(AgentLifecycleState.Idle, woken.State);

            var delivery = await mesh.SendToAgentAsync(new RemoteMeshSendRequest(createdAgent.AgentId.Value, "run check"), Ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, delivery.Status);
            Assert.True(await mesh.SuspendAgentAsync(createdAgent.AgentId.Value, Ct));

            var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "mesh-space");
            var room = await mesh.CreateRoomAsync("design-room", new RoomPolicy(), space.SpaceId, Ct);
            Assert.Equal(space.SpaceId, room.SpaceId);
            Assert.Single(await mesh.ListRoomsAsync(Ct));

            using var peerId = CreatePeerIdentity(directory, "peer-member");
            var (_, inviteToken) = harness.ShareControl.Store.CreateInvitation(
                harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            harness.ShareControl.Store.RedeemInvitation(
                harness.ShareControl.Identity, space.SpaceId,
                HostShareInviteTokens.Decode(inviteToken).InviteId,
                HostShareInviteTokens.Decode(inviteToken).Secret,
                peerId.NodeId, "Peer");

            var updated = await mesh.AddAgentToRoomAsync(room.Id.Value, createdAgent.AgentId.Value, createdAgent.Name, Ct);
            Assert.Contains(updated.Participants, p => p.AgentId == createdAgent.AgentId);

            updated = await mesh.SetRoomParticipantRoleAsync(room.Id.Value, peerId.NodeId, RoomRole.Collaborator, "Peer", Ct);
            Assert.Contains(updated.Participants, p => p.PrincipalId == peerId.NodeId && p.Role == RoomRole.Collaborator);

            var posted = await mesh.PostRoomMessageAsync(room.Id.Value, "hello mesh", createdAgent.AgentId.Value, cancellationToken: Ct);
            Assert.Equal("hello mesh", posted.Body);
            Assert.Single(await mesh.ReadRoomMessagesAsync(room.Id.Value, cancellationToken: Ct));

            var removalResult = await mesh.RemoveRoomParticipantAsync(room.Id.Value, peerId.NodeId, Ct);
            Assert.True(removalResult.Removal.Removed);
            Assert.True(removalResult.Removal.SpaceAccessStillActive);
            Assert.Equal(RoomRole.Collaborator, removalResult.Removal.RemainingRole);
            Assert.False(string.IsNullOrWhiteSpace(removalResult.Removal.Notice));
            updated = removalResult.Room;
            Assert.DoesNotContain(updated.Participants, p => p.PrincipalId == peerId.NodeId);

            var binding = await mesh.BindChannelAsync(new ChannelBinding("b1", "webhook", "github:pr", createdAgent.AgentId, SecretRef: "sec-webhook"), Ct);
            Assert.Equal("b1", binding.BindingId);
            Assert.Single(await mesh.ListChannelsAsync(Ct));
            Assert.Single(await mesh.ListTriggersAsync(Ct));

            Assert.True(await updates.MoveNextAsync());
            Assert.NotNull(updates.Current.Snapshot);
            await updates.DisposeAsync();
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task RemoteHostServer_HostShareSpacesAndRoles_EnforcePermissionsAttributionAndRevocation()
    {
        var directory = TempTree.CreateDirectory("mesh-roles");
        var otherRoot = TempTree.CreateDirectory("mesh-roles-other");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            var shutdownRequested = false;
            await using var host = await MeshServerFixture.StartAsync(harness, token: "host-master-token", Ct, () => shutdownRequested = true);

            await using var owner = await host.ConnectAsync("owner-app", token: "host-master-token", cancellationToken: Ct);
            Assert.False(owner.Hello.ShareScoped);
            var ownerMesh = owner.GetCapability<IWorkspaceMesh>()!;
            var session = await owner.CreateSessionAsync(directory, Ct);
            var unrelatedSession = await owner.CreateSessionAsync(directory, Ct);
            var approvalSession = await owner.CreateSessionAsync(directory, Ct);
            var agent = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("worker", InitialSessionId: SessionId.Create(session.SessionId)), Ct);
            var approvalAgent = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("approval-worker", InitialSessionId: SessionId.Create(approvalSession.SessionId)), Ct);
            harness.RegisterSessionOwnership(agent.AgentId, SessionId.Create(session.SessionId));
            harness.RegisterSessionOwnership(approvalAgent.AgentId, SessionId.Create(approvalSession.SessionId));

            var store = harness.ShareControl.Store;
            var ownerId = harness.ShareControl.Identity;
            var space = store.CreateSpace(ownerId, "collab-space");
            var otherSpace = store.CreateSpace(ownerId, "other-space");

            using var obsIdentity = CreatePeerIdentity(directory, "obs");
            using var collabIdentity = CreatePeerIdentity(directory, "collab");
            using var implicitIdentity = CreatePeerIdentity(directory, "implicit");
            using var approverIdentity = CreatePeerIdentity(directory, "approver");
            using var collabApproverIdentity = CreatePeerIdentity(directory, "collab-app");
            using var crossSpaceIdentity = CreatePeerIdentity(directory, "cross-space");
            using var noAgentCapIdentity = CreatePeerIdentity(directory, "files-only");

            var (_, obsInvite) = store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            var (_, collabInvite) = store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            var (_, implicitInvite) = store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            var (_, approverInvite) = store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            var (_, collabApproverInvite) = store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            var (_, filesOnlyInvite) = store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.FilesRead, [directory], TimeSpan.FromMinutes(10));
            var (_, crossSpaceInvite) = store.CreateInvitation(ownerId, otherSpace.SpaceId, HostShareCapabilities.Agent, [otherRoot], TimeSpan.FromMinutes(10));

            var restrictedRoom = await ownerMesh.CreateRoomAsync("restricted", new RoomPolicy(AllowCollaboratorApprovals: false), space.SpaceId, Ct);
            await ownerMesh.AddAgentToRoomAsync(restrictedRoom.Id.Value, agent.AgentId.Value, agent.Name, Ct);

            var approvalPolicyRoom = await ownerMesh.CreateRoomAsync("collab-approvals", new RoomPolicy(AllowCollaboratorApprovals: true), space.SpaceId, Ct);
            await ownerMesh.AddAgentToRoomAsync(approvalPolicyRoom.Id.Value, approvalAgent.AgentId.Value, approvalAgent.Name, Ct);

            // Failed handshake (invalid token or protocol mismatch) must not expose host capabilities.
            var (probeClientStream, probeServerStream) = FullDuplexStream.CreatePair();
            var probeServerTask = host.Server.ServeAsync(probeServerStream, Ct);
            await using (var probeLink = await MultiplexedRpcLink.DialAsync(
                probeClientStream,
                HostRpcFormatter.CreateJson(),
                contracts: [],
                methods: [],
                cancellationToken: Ct))
            {
                var probeRpc = probeLink.Channel.AttachGenerated<IHostRpc>();
                var wrongTokenHello = await probeRpc.HelloAsync(new HostHelloRequest("wrong-token", HostProtocol.Version, "probe"), Ct);
                Assert.False(wrongTokenHello.Ok);
                Assert.Empty(wrongTokenHello.Capabilities ?? []);
                var wrongVersionHello = await probeRpc.HelloAsync(new HostHelloRequest("host-master-token", HostProtocol.Version + 1, "probe"), Ct);
                Assert.False(wrongVersionHello.Ok);
                Assert.Empty(wrongVersionHello.Capabilities ?? []);
            }
            await probeClientStream.DisposeAsync();
            await probeServerTask;

            // Bogus HostShare proof fails handshake.
            using var untrustedId = CreatePeerIdentity(directory, "rogue");
            await Assert.ThrowsAsync<IOException>(() =>
                host.ConnectScopedAsync("rogue-client", HostShareIdentity.SignHelloAuth(untrustedId, space.SpaceId), Ct));

            // Peer holding only FilesRead cannot access sessions or mesh APIs.
            await using var filesOnly = await host.ConnectScopedAsync("files-only", HostShareIdentity.SignHelloAuth(noAgentCapIdentity, space.SpaceId, filesOnlyInvite), Ct);
            Assert.True(filesOnly.Hello.ShareScoped);
            Assert.DoesNotContain(MeshProtocol.CapabilityMesh, filesOnly.Hello.Capabilities!);
            Assert.DoesNotContain(MeshProtocol.CapabilityChannels, filesOnly.Hello.Capabilities!);
            await AssertNotAuthorizedAsync(() => filesOnly.ListSessionsAsync(Ct));
            await AssertNotAuthorizedAsync(() => filesOnly.Mesh.ListRoomsAsync(Ct));

            // Cross-space peer cannot read or post in rooms belonging to another HostShare space.
            await using var crossPeer = await host.ConnectScopedAsync("cross-peer", HostShareIdentity.SignHelloAuth(crossSpaceIdentity, otherSpace.SpaceId, crossSpaceInvite), Ct);
            var crossMesh = crossPeer.GetCapability<IWorkspaceMesh>()!;
            Assert.Empty(await crossMesh.ListRoomsAsync(Ct));
            await AssertUnauthorizedAsync(() => crossMesh.ReadRoomMessagesAsync(restrictedRoom.Id.Value, cancellationToken: Ct));
            await AssertUnauthorizedAsync(() => crossMesh.PostRoomMessageAsync(restrictedRoom.Id.Value, "blocked", cancellationToken: Ct));
            await AssertNotAuthorizedAsync(() => crossPeer.SendMessageAsync(session.SessionId, "blocked", [], Ct));

            // Observer reads succeed; owner-only and mutating calls fail fail-closed.
            await using var observer = await host.ConnectScopedAsync("obs-client", HostShareIdentity.SignHelloAuth(obsIdentity, space.SpaceId, obsInvite), Ct);
            await ownerMesh.SetRoomParticipantRoleAsync(restrictedRoom.Id.Value, obsIdentity.NodeId, RoomRole.Observer, "Observer", Ct);
            await ownerMesh.SetRoomParticipantRoleAsync(approvalPolicyRoom.Id.Value, obsIdentity.NodeId, RoomRole.Observer, "Observer", Ct);
            Assert.True(observer.Hello.ShareScoped);
            Assert.Equal("", (await observer.InfoAsync(Ct)).HomeRoot);
            Assert.NotEmpty(await observer.ListSessionsAsync(Ct));
            Assert.NotNull(await observer.GetSessionSnapshotAsync(session.SessionId, Ct));
            Assert.NotNull(await observer.ListPendingAsync(Ct));
            var obsMesh = observer.GetCapability<IWorkspaceMesh>()!;
            Assert.NotEmpty(await obsMesh.ListAgentsAsync(Ct));
            Assert.NotEmpty(await obsMesh.ListRoomsAsync(Ct));
            await obsMesh.ReadRoomMessagesAsync(restrictedRoom.Id.Value, cancellationToken: Ct);

            Assert.False(observer.Supports(HostProtocol.LifecycleCapability));
            Assert.False(await observer.ShutdownAsync(Ct));
            Assert.False(shutdownRequested);
            await AssertNotAuthorizedAsync(() => observer.Share.CreateSpaceAsync(new("hacked"), Ct));
            await AssertNotAuthorizedAsync(() => observer.CreateSessionAsync(directory, Ct));
            await AssertNotAuthorizedAsync(() => observer.Agent.StartAgentAsync(new RemoteAgentStartRequest(AgentKinds.Terminal, directory), Ct));
            await AssertNotAuthorizedAsync(() => observer.Agent.CancelAgentAsync(session.SessionId, Ct));
            await AssertNotAuthorizedAsync(() => observer.Agent.StopAgentAsync(session.SessionId, Ct));
            await AssertNotAuthorizedAsync(() => observer.Files.WriteFileAsync(Path.Combine(directory, "blocked.txt"), new byte[] { 1 }, Ct));
            await AssertNotAuthorizedAsync(() => observer.Pty.StartPtyAsync(new RemotePtyStartRequest("sh", []), Ct));
            await AssertNotAuthorizedAsync(() => obsMesh.CreateAgentAsync(new AgentProfileRegistration("blocked"), Ct));
            await AssertNotAuthorizedAsync(() => obsMesh.WakeAgentAsync(agent.AgentId.Value, Ct));
            await AssertNotAuthorizedAsync(() => obsMesh.SuspendAgentAsync(agent.AgentId.Value, Ct));
            await AssertNotAuthorizedAsync(() => obsMesh.BindChannelAsync(new ChannelBinding("b", "webhook", "k", agent.AgentId), Ct));
            await AssertNotAuthorizedAsync(() => obsMesh.ListChannelsAsync(Ct));
            await AssertNotAuthorizedAsync(() => obsMesh.ListTriggersAsync(Ct));
            await AssertUnauthorizedAsync(() => observer.SendMessageAsync(session.SessionId, "blocked", [], Ct));
            await AssertUnauthorizedAsync(() => observer.Agent.PromptAgentAsync(session.SessionId, "blocked", Ct));
            await AssertUnauthorizedAsync(() => observer.InterruptAsync(session.SessionId, Ct));
            await AssertUnauthorizedAsync(() => obsMesh.SendToAgentAsync(new RemoteMeshSendRequest(agent.AgentId.Value, "blocked"), Ct));
            await AssertUnauthorizedAsync(() => obsMesh.PostRoomMessageAsync(restrictedRoom.Id.Value, "blocked", cancellationToken: Ct));

            // Collaborator prompts via both host.session.sendMessage and host.agent.prompt with verified PeerNodeId attribution.
            await using var collab = await host.ConnectScopedAsync("collab-client", HostShareIdentity.SignHelloAuth(collabIdentity, space.SpaceId, collabInvite), Ct);
            await ownerMesh.SetRoomParticipantRoleAsync(restrictedRoom.Id.Value, collabIdentity.NodeId, RoomRole.Collaborator, "Collaborator", Ct);
            var collabMesh = collab.GetCapability<IWorkspaceMesh>()!;
            await collab.SendMessageAsync(session.SessionId, "from collaborator", [], Ct);
            var sent = Assert.Single(host.Backend.SentMessages);
            Assert.Equal("from collaborator", sent.Text);
            Assert.NotNull(sent.Attribution);
            Assert.Equal(collabIdentity.NodeId, sent.Attribution.Sender.Id);
            Assert.Equal(space.SpaceId, sent.Attribution.Sender.ChannelId);
            Assert.Equal(MessageTrustLevel.DelegatedHuman, sent.Attribution.TrustLevel);

            await collab.Agent.PromptAgentAsync(session.SessionId, "via agent prompt", Ct);
            Assert.Equal(2, host.Backend.SentMessages.Count);
            var prompted = host.Backend.SentMessages[^1];
            Assert.Equal("via agent prompt", prompted.Text);
            Assert.NotNull(prompted.Attribution);
            Assert.Equal(PrincipalKind.RemoteUser, prompted.Attribution.Sender.Kind);
            Assert.Equal(collabIdentity.NodeId, prompted.Attribution.Sender.Id);
            Assert.Equal(space.SpaceId, prompted.Attribution.Sender.ChannelId);
            Assert.Equal(MessageTrustLevel.DelegatedHuman, prompted.Attribution.TrustLevel);
            Assert.Equal(AgentMessageIntent.Task, prompted.Attribution.Intent);

            var collabMsg = await collabMesh.PostRoomMessageAsync(restrictedRoom.Id.Value, "collab post", cancellationToken: Ct);
            Assert.Equal("collab post", collabMsg.Body);
            await AssertUnauthorizedAsync(() => collab.SendMessageAsync(unrelatedSession.SessionId, "blocked", [], Ct));
            await AssertUnauthorizedAsync(() => collabMesh.SendToAgentAsync(new RemoteMeshSendRequest(agent.AgentId.Value, "ctl", AgentMessageIntent.Control), Ct));

            var restrictedPending = host.Backend.Pending.AskApprovalAsync(
                new RemoteApprovalRequest("req-collab-denied", session.SessionId, "bash", "ls", "check"), cancellationToken: Ct);
            await AssertUnauthorizedAsync(() => collab.RespondApprovalAsync("req-collab-denied", true, cancellationToken: Ct));
            Assert.True(await owner.RespondApprovalAsync("req-collab-denied", false, cancellationToken: Ct));
            Assert.False((await restrictedPending)?.Allow);

            // Approver resolves room pending approvals and records Peer kind + PeerNodeId + Approver role.
            await using var approver = await host.ConnectScopedAsync("approver-app", HostShareIdentity.SignHelloAuth(approverIdentity, space.SpaceId, approverInvite), Ct);
            await ownerMesh.SetRoomParticipantRoleAsync(restrictedRoom.Id.Value, approverIdentity.NodeId, RoomRole.Approver, "Approver", Ct);
            var unrelatedTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-unrelated", unrelatedSession.SessionId, "bash", "ls", "check"), cancellationToken: Ct);
            await AssertUnauthorizedAsync(() => approver.RespondApprovalAsync("req-unrelated", true, cancellationToken: Ct));
            Assert.True(await owner.RespondApprovalAsync("req-unrelated", false, cancellationToken: Ct));
            Assert.False((await unrelatedTask)?.Allow);

            await using var ownerPendingEnumerator = owner.PendingChangesAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await ownerPendingEnumerator.MoveNextAsync());
            var approvalTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-approver", session.SessionId, "bash", "ls", "check"), cancellationToken: Ct);
            while (await ownerPendingEnumerator.MoveNextAsync())
            {
                if (ownerPendingEnumerator.Current.Pending.Approvals.Count > 0)
                    break;
            }
            Assert.True(await approver.RespondApprovalAsync("req-approver", true, cancellationToken: Ct));
            Assert.True((await approvalTask)?.Allow);
            RemotePendingResolved? resolvedByApprover = null;
            while (await ownerPendingEnumerator.MoveNextAsync())
            {
                if (ownerPendingEnumerator.Current.Resolution is { RequestId: "req-approver" } hit)
                {
                    resolvedByApprover = hit;
                    break;
                }
            }
            Assert.NotNull(resolvedByApprover);
            Assert.Equal(PendingActorKinds.Peer, resolvedByApprover.ResolvedByKind);
            Assert.Contains("approver-app", resolvedByApprover.ResolvedBy, StringComparison.Ordinal);
            Assert.Contains(approverIdentity.NodeId, resolvedByApprover.ResolvedBy, StringComparison.Ordinal);
            Assert.Contains(nameof(RoomRole.Approver), resolvedByApprover.ResolvedBy, StringComparison.Ordinal);

            // Owner preserves PendingActorKinds.Owner and ClientName attribution.
            var ownerApprovalTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-owner-chk", session.SessionId, "read", "b", "check"), cancellationToken: Ct);
            Assert.True(await owner.RespondApprovalAsync("req-owner-chk", true, cancellationToken: Ct));
            Assert.True((await ownerApprovalTask)?.Allow);
            RemotePendingResolved? resolvedByOwner = null;
            while (await ownerPendingEnumerator.MoveNextAsync())
            {
                if (ownerPendingEnumerator.Current.Resolution is { RequestId: "req-owner-chk" } hit)
                {
                    resolvedByOwner = hit;
                    break;
                }
            }
            Assert.NotNull(resolvedByOwner);
            Assert.Equal(PendingActorKinds.Owner, resolvedByOwner.ResolvedByKind);
            Assert.Equal("owner-app", resolvedByOwner.ResolvedBy);

            // Collaborator in room with AllowCollaboratorApprovals = true can approve.
            await using var collabApprover = await host.ConnectScopedAsync("collab-approver", HostShareIdentity.SignHelloAuth(collabApproverIdentity, space.SpaceId, collabApproverInvite), Ct);
            await ownerMesh.SetRoomParticipantRoleAsync(approvalPolicyRoom.Id.Value, collabApproverIdentity.NodeId, RoomRole.Collaborator, "CollabApprover", Ct);
            var collabApprovalTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-collab-allow", approvalSession.SessionId, "read", "a", "check"), cancellationToken: Ct);
            Assert.True(await collabApprover.RespondApprovalAsync("req-collab-allow", true, cancellationToken: Ct));
            Assert.True((await collabApprovalTask)?.Allow);

            // Implicit HostShare space member (with Agent capability, never explicitly added to rooms) can read, prompt, send, and approve where policy allows.
            await using var implicitPeer = await host.ConnectScopedAsync("implicit-peer", HostShareIdentity.SignHelloAuth(implicitIdentity, space.SpaceId, implicitInvite), Ct);
            var implicitMesh = implicitPeer.GetCapability<IWorkspaceMesh>()!;
            await implicitMesh.ReadRoomMessagesAsync(restrictedRoom.Id.Value, cancellationToken: Ct);
            await implicitPeer.SendMessageAsync(session.SessionId, "implicit send", [], Ct);
            await implicitPeer.Agent.PromptAgentAsync(session.SessionId, "implicit agent prompt", Ct);
            var implicitDelivery = await implicitMesh.SendToAgentAsync(new RemoteMeshSendRequest(agent.AgentId.Value, "implicit mesh send", TargetSessionId: session.SessionId), Ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, implicitDelivery.Status);
            var implicitPrompted = host.Backend.SentMessages[^1];
            Assert.Equal("implicit agent prompt", implicitPrompted.Text);
            Assert.NotNull(implicitPrompted.Attribution);
            Assert.Equal(implicitIdentity.NodeId, implicitPrompted.Attribution.Sender.Id);
            Assert.Equal(MessageTrustLevel.DelegatedHuman, implicitPrompted.Attribution.TrustLevel);

            var implicitDeniedTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-implicit-denied", session.SessionId, "bash", "ls", "check"), cancellationToken: Ct);
            await AssertUnauthorizedAsync(() => implicitPeer.RespondApprovalAsync("req-implicit-denied", true, cancellationToken: Ct));
            Assert.True(await owner.RespondApprovalAsync("req-implicit-denied", false, cancellationToken: Ct));
            Assert.False((await implicitDeniedTask)?.Allow);

            var implicitApproveTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-implicit-allow", approvalSession.SessionId, "read", "a", "check"), cancellationToken: Ct);
            Assert.True(await implicitPeer.RespondApprovalAsync("req-implicit-allow", true, cancellationToken: Ct));
            Assert.True((await implicitApproveTask)?.Allow);
            RemotePendingResolved? resolvedByImplicit = null;
            while (await ownerPendingEnumerator.MoveNextAsync())
            {
                if (ownerPendingEnumerator.Current.Resolution is { RequestId: "req-implicit-allow" } hit)
                {
                    resolvedByImplicit = hit;
                    break;
                }
            }
            Assert.NotNull(resolvedByImplicit);
            Assert.Contains(nameof(RoomRole.Collaborator), resolvedByImplicit.ResolvedBy, StringComparison.Ordinal);
            Assert.DoesNotContain(nameof(RoomRole.Approver), resolvedByImplicit.ResolvedBy, StringComparison.Ordinal);

            // Immediate peer revocation closes active connection and blocks reconnect.
            var (_, removed) = store.RevokePeer(ownerId, space.SpaceId, collabIdentity.NodeId);
            Assert.True(removed);
            await Assert.ThrowsAnyAsync<Exception>(() => collab.ListSessionsAsync(Ct));
            await Assert.ThrowsAsync<IOException>(() =>
                host.ConnectScopedAsync("collab-reconnect", HostShareIdentity.SignHelloAuth(collabIdentity, space.SpaceId), Ct));
        }
        finally
        {
            TempTree.Delete(directory);
            TempTree.Delete(otherRoot);
        }
    }

    [Fact]
    public async Task RemoteHostServer_WithoutCollabRoomsPlugin_AllowsScopedPathOperations_AndRejectsOutOfScopePaths()
    {
        var allowedDir = TempTree.CreateDirectory("mesh-norooms-allowed");
        var blockedDir = TempTree.CreateDirectory("mesh-norooms-blocked");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(allowedDir, Ct, enableRooms: false);
            await using var host = await MeshServerFixture.StartAsync(harness, token: "host-master-token", Ct);
            await using var owner = await host.ConnectAsync("owner-app", token: "host-master-token", cancellationToken: Ct);

            var allowedSession = await owner.CreateSessionAsync(allowedDir, Ct);
            var blockedSession = await owner.CreateSessionAsync(blockedDir, Ct);

            var store = harness.ShareControl.Store;
            var space = store.CreateSpace(harness.ShareControl.Identity, "norooms-space");
            using var peerIdentity = CreatePeerIdentity(allowedDir, "norooms-peer");
            var (_, invite) = store.CreateInvitation(harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [allowedDir], TimeSpan.FromMinutes(10));

            await using var peer = await host.ConnectScopedAsync("peer-norooms", HostShareIdentity.SignHelloAuth(peerIdentity, space.SpaceId, invite), Ct);
            Assert.True(peer.Hello.ShareScoped);
            Assert.False(peer.Supports(MeshProtocol.CapabilityRooms));

            var listed = await peer.ListSessionsAsync(Ct);
            Assert.Equal([allowedSession.SessionId], listed.Select(s => s.Id));
            var registry = await peer.ListHostSessionsAsync(Ct);
            Assert.Equal([allowedSession.SessionId], registry.Select(s => s.Id));

            Assert.NotNull(await peer.GetSessionSnapshotAsync(allowedSession.SessionId, Ct));
            await peer.SendMessageAsync(allowedSession.SessionId, "scoped without collab", [], Ct);
            await peer.Agent.PromptAgentAsync(allowedSession.SessionId, "prompt without collab", Ct);
            await AssertNotAuthorizedAsync(() => peer.ResumeSessionAsync(allowedSession.SessionId, cancellationToken: Ct));

            var approvalTask = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-norooms", allowedSession.SessionId, "read", "a", "ok"), cancellationToken: Ct);
            Assert.True(await peer.RespondApprovalAsync("req-norooms", true, cancellationToken: Ct));
            Assert.True((await approvalTask)?.Allow);

            await AssertNotAuthorizedAsync(() => peer.GetSessionSnapshotAsync(blockedSession.SessionId, Ct));
            await AssertNotAuthorizedAsync(() => peer.SendMessageAsync(blockedSession.SessionId, "blocked", [], Ct));
            var blockedApproval = host.Backend.Pending.AskApprovalAsync(new RemoteApprovalRequest("req-norooms-blocked", blockedSession.SessionId, "bash", "ls", "nope"), cancellationToken: Ct);
            await AssertNotAuthorizedAsync(() => peer.RespondApprovalAsync("req-norooms-blocked", true, cancellationToken: Ct));
            Assert.True(await owner.RespondApprovalAsync("req-norooms-blocked", false, cancellationToken: Ct));
            Assert.False((await blockedApproval)?.Allow);
        }
        finally
        {
            TempTree.Delete(allowedDir);
            TempTree.Delete(blockedDir);
        }
    }

    [Fact]
    public async Task RemoteHostServer_WithoutCollabRoomsPlugin_ScopesMeshAgentsByPath_AndAuthorizesAgentSend()
    {
        var allowedDir = TempTree.CreateDirectory("mesh-norooms-agent-allowed");
        var blockedDir = TempTree.CreateDirectory("mesh-norooms-agent-blocked");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(allowedDir, Ct, enableRooms: false);
            await using var host = await MeshServerFixture.StartAsync(harness, token: "host-master-token", Ct);
            await using var owner = await host.ConnectAsync("owner-app", token: "host-master-token", cancellationToken: Ct);
            var ownerMesh = owner.GetCapability<IWorkspaceMesh>()!;

            var allowedSession = await owner.CreateSessionAsync(allowedDir, Ct);
            var otherAllowedSession = await owner.CreateSessionAsync(allowedDir, Ct);
            var blockedSession = await owner.CreateSessionAsync(blockedDir, Ct);

            var allowedByCwd = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("in-scope-cwd", Cwd: allowedDir), Ct);
            var allowedBySession = await ownerMesh.CreateAgentAsync(
                new AgentProfileRegistration("in-scope-session", InitialSessionId: SessionId.Create(allowedSession.SessionId)), Ct);
            var blockedByCwd = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("out-of-scope-cwd", Cwd: blockedDir), Ct);
            var blockedBySession = await ownerMesh.CreateAgentAsync(
                new AgentProfileRegistration("out-of-scope-session", InitialSessionId: SessionId.Create(blockedSession.SessionId)), Ct);
            var unscopedAgent = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("unscoped-no-cwd"), Ct);
            harness.RegisterSessionOwnership(allowedBySession.AgentId, SessionId.Create(allowedSession.SessionId));
            harness.RegisterSessionOwnership(blockedBySession.AgentId, SessionId.Create(blockedSession.SessionId));

            var store = harness.ShareControl.Store;
            var space = store.CreateSpace(harness.ShareControl.Identity, "norooms-agent-space");
            using var peerIdentity = CreatePeerIdentity(allowedDir, "norooms-agent-peer");
            using var filesOnlyIdentity = CreatePeerIdentity(allowedDir, "norooms-files-only");
            var (_, agentInvite) = store.CreateInvitation(harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [allowedDir], TimeSpan.FromMinutes(10));
            var (_, filesOnlyInvite) = store.CreateInvitation(harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.FilesRead, [allowedDir], TimeSpan.FromMinutes(10));

            await using var filesOnly = await host.ConnectScopedAsync("files-only", HostShareIdentity.SignHelloAuth(filesOnlyIdentity, space.SpaceId, filesOnlyInvite), Ct);
            Assert.False(filesOnly.Supports(MeshProtocol.CapabilityMesh));
            Assert.False(filesOnly.Supports(MeshProtocol.CapabilityRooms));
            await AssertNotAuthorizedAsync(() => filesOnly.Mesh.ListAgentsAsync(Ct));
            await AssertNotAuthorizedAsync(() => filesOnly.Mesh.SendToAgentAsync(new RemoteMeshSendRequest(allowedByCwd.AgentId.Value, "nope"), Ct));

            await using var peer = await host.ConnectScopedAsync("peer-norooms-mesh", HostShareIdentity.SignHelloAuth(peerIdentity, space.SpaceId, agentInvite), Ct);
            Assert.True(peer.Hello.ShareScoped);
            Assert.True(peer.Supports(MeshProtocol.CapabilityMesh));
            Assert.False(peer.Supports(MeshProtocol.CapabilityRooms));
            Assert.False(peer.Supports(MeshProtocol.CapabilityChannels));

            var peerMesh = peer.GetCapability<IWorkspaceMesh>()!;
            var listedAgents = await peerMesh.ListAgentsAsync(Ct);
            Assert.Equal(
                [allowedByCwd.AgentId, allowedBySession.AgentId],
                [.. listedAgents.Select(agent => agent.AgentId).OrderBy(id => id == allowedBySession.AgentId ? 1 : 0)]);

            await using var updates = peerMesh.MeshChangesAsync(Ct).GetAsyncEnumerator(Ct);
            Assert.True(await updates.MoveNextAsync());
            Assert.Equal(MeshChangeArea.Snapshot, updates.Current.Area);
            var snapshot = updates.Current.Snapshot;
            Assert.NotNull(snapshot);
            Assert.NotNull(snapshot.Agents);
            Assert.Equal(2, snapshot.Agents.Count);
            Assert.Empty(snapshot.Rooms ?? []);

            var sendByCwd = await peerMesh.SendToAgentAsync(new RemoteMeshSendRequest(allowedByCwd.AgentId.Value, "hello by cwd"), Ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, sendByCwd.Status);

            var sendBySession = await peerMesh.SendToAgentAsync(
                new RemoteMeshSendRequest(allowedBySession.AgentId.Value, "hello by session", TargetSessionId: allowedSession.SessionId), Ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, sendBySession.Status);

            await AssertUnauthorizedAsync(() => peerMesh.SendToAgentAsync(new RemoteMeshSendRequest(blockedByCwd.AgentId.Value, "blocked cwd"), Ct));
            await AssertUnauthorizedAsync(() => peerMesh.SendToAgentAsync(new RemoteMeshSendRequest(blockedBySession.AgentId.Value, "blocked session"), Ct));
            await AssertUnauthorizedAsync(() => peerMesh.SendToAgentAsync(new RemoteMeshSendRequest(unscopedAgent.AgentId.Value, "unscoped"), Ct));
            await AssertNotAuthorizedAsync(() => peerMesh.SendToAgentAsync(
                new RemoteMeshSendRequest(allowedByCwd.AgentId.Value, "cross session", TargetSessionId: blockedSession.SessionId), Ct));
            await AssertUnauthorizedAsync(() => peerMesh.SendToAgentAsync(
                new RemoteMeshSendRequest(allowedByCwd.AgentId.Value, "unowned session", TargetSessionId: otherAllowedSession.SessionId), Ct));
            await AssertUnauthorizedAsync(() => peerMesh.SendToAgentAsync(
                new RemoteMeshSendRequest(allowedByCwd.AgentId.Value, "control", AgentMessageIntent.Control), Ct));
        }
        finally
        {
            TempTree.Delete(allowedDir);
            TempTree.Delete(blockedDir);
        }
    }

    [Fact]
    public async Task HarnessRemoteMeshBackend_OwnerListRoomsReturnsEmpty_WhenHostRoomCatalogUnavailable()
    {
        var directory = TempTree.CreateDirectory("mesh-no-catalog");
        try
        {
            var ctx = new Context();
            var stubRooms = new RoomsWithoutCatalogStub();
            _ = ctx.Provide(ICollaborationRoomService.ServiceName, stubRooms);
            using var meshBackend = new HarnessRemoteMeshBackend(ctx);

            var ownerCaller = new HostMeshCaller("owner-conn-1", "owner-conn-1", "Owner", RoomRole.Owner);
            var visibleRooms = await meshBackend.ListRoomsAsync(ownerCaller, Ct);

            Assert.Empty(visibleRooms);
            Assert.Equal(0, stubRooms.ListRoomsForCalls);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task HarnessRemoteMeshBackend_OwnerListRooms_ResolvesDynamicallyEnabledCollabAtRuntime()
    {
        var directory = TempTree.CreateDirectory("mesh-lazy-collab");
        try
        {
            var ctx = new Context();
            var shareControl = new HostShareControl(Path.Combine(directory, "share"));
            await shareControl.StartAsync(new HostShareStartOptions(BindAllInterfaces: false, ListenScope: HostShareSettings.LoopbackScope), Ct);
            var home = new HarnessHome(directory);
            var shareBackend = new HarnessRemoteShareBackend(home, shareControl);
            ctx.SetOwn(HostShareControl.PropName, shareControl);
            ctx.Provide(IHostShareRoomSpaceAuthority.ServiceName, shareBackend);

            using var meshBackend = new HarnessRemoteMeshBackend(
                ctx,
                listAllRooms: () => (ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, strict: false) as CollaborationRoomService)?.ListAll());

            var ownerCaller = new HostMeshCaller("owner-conn-lazy", "owner-conn-lazy", "Owner", RoomRole.Owner);
            Assert.False(meshBackend.SupportsRooms);
            await Assert.ThrowsAsync<LocalRpcException>(() => meshBackend.ListRoomsAsync(ownerCaller, Ct));
            using (var initialSub = await meshBackend.SubscribeAsync(ownerCaller, Ct))
            {
                var initialSnapshot = await ReadMeshChangeAsync(initialSub, Ct);
                Assert.Equal(MeshChangeArea.Snapshot, initialSnapshot.Area);
                Assert.Empty(initialSnapshot.Snapshot?.Rooms ?? []);
            }

            using var dynamicRooms = new CollaborationRoomService(ctx, collabDirectory: Path.Combine(directory, "collab"));
            Assert.True(meshBackend.SupportsRooms);
            var space = shareControl.Store.CreateSpace(shareControl.Identity, "lazy-collab-space");
            var created = await meshBackend.CreateRoomAsync(new RemoteRoomCreateRequest("runtime-enabled-room", new RoomPolicy(), space.SpaceId), ownerCaller, Ct);

            var visible = await meshBackend.ListRoomsAsync(ownerCaller, Ct);
            var listed = Assert.Single(visible);
            Assert.Equal(created.Id, listed.Id);

            await shareControl.DisposeAsync();
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task AcpAgentSession_FormatsScopedAttribution_AndRecordsRemotePromptSourceInTranscript()
    {
        var directory = TempTree.CreateDirectory("mesh-acp-attribution");
        try
        {
            Assert.Equal("plain prompt", AcpAgentSession.FormatPromptText("plain prompt", attribution: null));

            var attribution = new MessageAttribution(
                new MessagePrincipal(PrincipalKind.RemoteUser, "peer-node-1", "Alice", ChannelId: "space-1"),
                MessageTrustLevel.DelegatedHuman,
                AgentMessageIntent.Task);
            var formatted = AcpAgentSession.FormatPromptText("check status", attribution);
            Assert.Contains("Alice (peer-node-1)", formatted, StringComparison.Ordinal);
            Assert.Contains(nameof(PrincipalKind.RemoteUser), formatted, StringComparison.Ordinal);
            Assert.Contains(nameof(MessageTrustLevel.DelegatedHuman), formatted, StringComparison.Ordinal);
            Assert.Contains(nameof(AgentMessageIntent.Task), formatted, StringComparison.Ordinal);
            Assert.EndsWith("\ncheck status", formatted, StringComparison.Ordinal);

            var agentMessageHeader = AgentEnvelopeFactory.FormatMessageEnvelopeText(
                "AGENT MESSAGE",
                attribution.Sender,
                attribution.TrustLevel,
                attribution.Intent,
                "sync done");
            Assert.StartsWith("[AGENT MESSAGE from Alice (", agentMessageHeader, StringComparison.Ordinal);
            Assert.DoesNotContain("Alice (peer-node-1)", agentMessageHeader, StringComparison.Ordinal);

            var ctx = new Context();
            var store = new SessionStore(ctx);
            using var persistence = new JsonlSessionPersistence(Path.Combine(directory, "sessions"));
            _ = ctx.Provide(ISessionPersistence.ServiceName, persistence);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var summary = new RemoteSessionSummary
            {
                Header = new SessionHeader
                {
                    Version = SessionHeader.SessionFormatVersion,
                    Id = SessionId.Create("acp-attr-1"),
                    CreatedAt = now,
                    Cwd = directory,
                    Title = "ACP",
                    IsSeeded = false,
                },
                Kind = HostSessionKinds.Acp,
                AgentKind = AgentKinds.Acp,
                Status = HostSessionStatuses.Idle,
                UpdatedAt = now,
                LastActivityAt = now,
            };

            await using var transcript = await AcpTranscript.OpenAsync(ctx, summary);
            transcript.BeginTurn(formatted, source: new PluginMessageSource("remote-room", "prompt"));

            var userEvent = Assert.Single(transcript.Session.SnapshotEvents(), e => e.Data is UserMessagePayload);
            var payload = Assert.IsType<UserMessagePayload>(userEvent.Data);
            var source = Assert.IsType<PluginMessageSource>(payload.Message.Source);
            Assert.Equal(("remote-room", "prompt"), (source.Plugin, source.Form));
            Assert.Equal(formatted, Assert.IsType<Dsh.Llm.TextBlock>(Assert.Single(payload.Message.Content)).Text);
            _ = store;
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task RemoteHostServer_ScopedConnectionCannotEscalateToOwnerViaSecondHelloWithoutToken()
    {
        var allowedDir = TempTree.CreateDirectory("mesh-second-hello-allowed");
        var blockedDir = TempTree.CreateDirectory("mesh-second-hello-blocked");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(allowedDir, Ct);
            await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            await using var owner = await host.ConnectAsync("owner-app", cancellationToken: Ct);
            _ = await owner.CreateSessionAsync(blockedDir, Ct);

            var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "hello-guard-space");
            using var peerIdentity = CreatePeerIdentity(allowedDir, "peer-escalate");
            var (_, invite) = harness.ShareControl.Store.CreateInvitation(harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [allowedDir], TimeSpan.FromMinutes(10));

            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            var serverTask = host.Server.ServeAsync(serverStream, Ct);
            await using (var link = await MultiplexedRpcLink.DialAsync(
                clientStream,
                HostRpcFormatter.CreateJson(),
                contracts: [],
                methods:
                [
                    (HostProtocol.NotificationPendingChanged, (Action<RemotePendingChange>)(_ => { })),
                    (HostProtocol.NotificationSessionsChanged, (Action<RemoteSessionChange>)(_ => { })),
                    (MeshProtocol.NotificationMeshChanged, (Action<RemoteMeshChange>)(_ => { })),
                ],
                cancellationToken: Ct))
            {
                var rpc = link.Channel.AttachGenerated<IHostRpc>();
                var scopedHello = await rpc.HelloAsync(new HostHelloRequest(null, HostProtocol.Version, "scoped-peer", HostShareIdentity.SignHelloAuth(peerIdentity, space.SpaceId, invite)), Ct);
                Assert.True(scopedHello.Ok);
                Assert.True(scopedHello.ShareScoped);

                // Sending a second plain hello without ShareAuth on a no-token host must fail and keep scope intact.
                var escalationHello = await rpc.HelloAsync(new HostHelloRequest(null, HostProtocol.Version, "owner-attacker"), Ct);
                Assert.False(escalationHello.Ok);
                Assert.Empty(escalationHello.Capabilities ?? []);

                await AssertNotAuthorizedAsync(() => rpc.CreateSessionAsync(new RemoteSessionCreateRequest(allowedDir), Ct));
                Assert.Empty(await rpc.ListSessionsAsync(Ct));
            }
            await clientStream.DisposeAsync();
            await serverTask;
        }
        finally
        {
            TempTree.Delete(allowedDir);
            TempTree.Delete(blockedDir);
        }
    }

    [Fact]
    public async Task HarnessRemoteMeshBackend_AvoidsHotPathStatAndWildcardBus_AndResolvesOwnershipInMemory()
    {
        var directory = TempTree.CreateDirectory("mesh-perf");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            var spyPersistence = new SpySessionPersistence();
            harness.Ctx.Provide(ISessionPersistence.ServiceName, spyPersistence);

            var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "perf-space");
            var agent = await harness.Agents.CreateAsync(new AgentProfileRegistration("cached-agent"), Ct);
            var sid = SessionId.Create("sess-indexed-1");
            await harness.Agents.AttachSessionAsync(agent.AgentId, sid, Ct);
            harness.RegisterSessionOwnership(agent.AgentId, sid);

            var room = await harness.Rooms.CreateRoomAsync("perf-room", new MessagePrincipal(PrincipalKind.Human, "owner", "Owner"), new RoomPolicy(), space.SpaceId, Ct);
            await harness.Rooms.AddAgentAsync(room.Id, new MessagePrincipal(PrincipalKind.Human, room.OwnerPrincipalId, "Owner"), agent.AgentId, "cached-agent", Ct);
            using var peerId = CreatePeerIdentity(directory, "perf-peer");
            var (_, inviteToken) = harness.ShareControl.Store.CreateInvitation(
                harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            harness.ShareControl.Store.RedeemInvitation(
                harness.ShareControl.Identity, space.SpaceId,
                HostShareInviteTokens.Decode(inviteToken).InviteId,
                HostShareInviteTokens.Decode(inviteToken).Secret,
                peerId.NodeId, "Peer");
            await harness.Rooms.SetParticipantRoleAsync(room.Id, new MessagePrincipal(PrincipalKind.Human, room.OwnerPrincipalId, "Owner"), new MessagePrincipal(PrincipalKind.RemoteUser, peerId.NodeId, "Peer"), RoomRole.Collaborator, Ct);

            using var meshBackend = new HarnessRemoteMeshBackend(harness.Ctx, listAllRooms: harness.Rooms.ListAll);

            // Bus subscription restricts mesh host pushes to Woken/Suspended rather than wildcard all events.
            var busSub = Assert.Single(harness.Bus.Subscriptions, s => s.SubscriptionId.StartsWith("mesh-host-", StringComparison.Ordinal));
            Assert.Equal([AgentRuntimeEventKind.AgentWoken, AgentRuntimeEventKind.AgentSuspended], busSub.Kinds);

            // Initial owner subscribe populates agent cache.
            var ownerCaller = new HostMeshCaller("c1", "owner", "Owner", RoomRole.Owner);
            using var sub = await meshBackend.SubscribeAsync(ownerCaller, Ct);
            Assert.Equal(1, harness.Agents.ListCallCount);

            // Channel bind / Room changes must reuse the cached agent list rather than rescanning all agents.
            await meshBackend.BindChannelAsync(new ChannelBinding("b1", "webhook", "k1", agent.AgentId, SecretRef: "sec-webhook"), ownerCaller, Ct);
            await meshBackend.PostRoomMessageAsync(new RemoteRoomPostRequest(room.Id.Value, "hi"), ownerCaller, Ct);
            Assert.Equal(1, harness.Agents.ListCallCount);

            // Scoped session resolution uses SessionOwnershipIndex with zero persistence Stat calls or Agents.List scans.
            var scopedCaller = new HostMeshCaller("c2", peerId.NodeId, "Peer", Role: null, space.SpaceId);
            Assert.Null(scopedCaller.Role);
            Assert.True(await meshBackend.CanAccessSessionAsync(scopedCaller, sid.Value, RoomActions.Read, Ct));
            Assert.Equal(RoomRole.Collaborator, await meshBackend.ResolveSessionRoleAsync(scopedCaller, sid.Value, RoomActions.PromptAgent, Ct));
            Assert.Equal(0, spyPersistence.StatCalls);
            Assert.Equal(1, harness.Agents.ListCallCount);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task RemoteHostServer_IgnoresRemoteInvocationException_WhenOldClientLacksMeshChangedPush()
    {
        var directory = TempTree.CreateDirectory("mesh-legacy");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            var (clientStream, serverStream) = FullDuplexStream.CreatePair();
            var serverTask = host.Server.ServeAsync(serverStream, Ct);

            await using var legacyLink = await MultiplexedRpcLink.DialAsync(
                clientStream,
                HostRpcFormatter.CreateJson(),
                contracts: [],
                methods:
                [
                    (HostProtocol.NotificationPendingChanged, (Action<RemotePendingChange>)(_ => { })),
                    (HostProtocol.NotificationSessionsChanged, (Action<RemoteSessionChange>)(_ => { })),
                ],
                cancellationToken: Ct);
            var rpc = legacyLink.Channel.AttachGenerated<IHostRpc>();
            var meshRpc = legacyLink.Channel.AttachGenerated<IMeshRpc>();
            var hello = await rpc.HelloAsync(new HostHelloRequest(null, HostProtocol.Version, "legacy"), Ct);
            Assert.True(hello.Ok);

            await meshRpc.CreateAgentAsync(new AgentProfileRegistration("after-legacy-push"), Ct);
            var agents = await meshRpc.ListAgentsAsync(Ct);
            Assert.Single(agents);

            await legacyLink.DisposeAsync();
            await clientStream.DisposeAsync();
            await serverTask;
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task BrowserProtocol_ExportsMeshProtocolAndCapabilities()
    {
        var root = TempTree.CreateSocketDirectory("wb-mesh");
        try
        {
            await using var bridge = WebBridgeServer.Start(new WebBridgeOptions(root, 0));
            using var http = new HttpClient();
            var script = await http.GetStringAsync($"http://127.0.0.1:{bridge.Port}/protocol.js", Ct);

            Assert.Contains("export const MeshProtocol", script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.CapabilityMesh, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.CapabilityRooms, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.CapabilityChannels, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.MethodAgentsList, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.MethodRoomsCreate, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.MethodRoomsAddAgent, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.MethodRoomsSetRole, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.MethodRoomsRemoveParticipant, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.MethodChannelsBind, script, StringComparison.Ordinal);
            Assert.Contains(MeshProtocol.NotificationMeshChanged, script, StringComparison.Ordinal);
            Assert.Contains("MeshChangeArea", script, StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task RemoteHostServer_RejectsCallsAndWithholdsPushesBeforeHello_EvenWithoutToken()
    {
        var directory = TempTree.CreateDirectory("mesh-prehello");
        using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            var allowedDir = Path.Combine(directory, "allowed");
            var blockedDir = Path.Combine(directory, "blocked");
            Directory.CreateDirectory(allowedDir);
            Directory.CreateDirectory(blockedDir);

            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "prehello-space");
            using var peerId = CreatePeerIdentity(directory, "prehello-peer");
            var (_, invite) = harness.ShareControl.Store.CreateInvitation(
                harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.FilesRead | HostShareCapabilities.Agent, [allowedDir], TimeSpan.FromMinutes(10));

            await using var fixture = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            var blockedSession = await fixture.Backend.CreateSessionAsync(blockedDir, null, null, Ct);
            var blockedApproval = fixture.Backend.Pending.AskApprovalAsync(
                new RemoteApprovalRequest("req-blocked-prehello", blockedSession.SessionId, "bash", "ls", "check"),
                cancellationToken: approvalCts.Token);

            var (clientSide, serverSide) = FullDuplexStream.CreatePair();
            using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var serveTask = fixture.Server.ServeAsync(serverSide, serverCts.Token);
            try
            {
                var pushTarget = new RecordingPushTarget();
                await using var link = await MultiplexedRpcLink.DialAsync(
                    clientSide,
                    HostRpcFormatter.CreateJson(EditorProtocolJsonContext.Default),
                    contracts: [new(RpcTargetMetadata.FromShape<IHostPush>(), pushTarget)],
                    methods: [],
                    Ct);
                var hostRpc = link.Channel.AttachGenerated<IHostRpc>();
                var shareRpc = link.Channel.AttachGenerated<IHostShareRpc>();
                var meshRpc = link.Channel.AttachGenerated<IMeshRpc>();

                // Tokenless servers must still withhold all notifications and RPC access until hello completes.
                await Task.Delay(80, Ct);
                Assert.Empty(pushTarget.Notifications);

                await AssertNotAuthenticatedAsync(() => hostRpc.PingAsync(Ct));
                await AssertNotAuthenticatedAsync(() => hostRpc.InfoAsync(Ct));
                await AssertNotAuthenticatedAsync(() => hostRpc.ListSessionsAsync(Ct));
                await AssertNotAuthenticatedAsync(() => shareRpc.ListSpacesAsync(Ct));
                await AssertNotAuthenticatedAsync(() => hostRpc.CreateSessionAsync(new RemoteSessionCreateRequest(allowedDir, null, null), Ct));
                await AssertNotAuthenticatedAsync(() => meshRpc.ListAgentsAsync(Ct));
                Assert.Empty(pushTarget.Notifications);

                var hello = await hostRpc.HelloAsync(
                    new HostHelloRequest(null, HostProtocol.Version, "prehello-peer", HostShareIdentity.SignHelloAuth(peerId, space.SpaceId, invite)),
                    Ct);
                Assert.True(hello.Ok);
                Assert.True(hello.ShareScoped);
                Assert.True(await hostRpc.PingAsync(Ct) > 0);
                var scopedInfo = await hostRpc.InfoAsync(Ct);
                Assert.Equal("", scopedInfo.HomeRoot);

                RemoteMeshSnapshot? snapshot = null;
                for (var i = 0; i < 40 && snapshot is null; i++)
                {
                    if (pushTarget.MeshChanges.FirstOrDefault(change => change.Area == MeshChangeArea.Snapshot) is { Snapshot: { } found })
                    {
                        snapshot = found;
                        break;
                    }
                    await Task.Delay(25, Ct);
                }

                Assert.NotNull(snapshot);
                Assert.Empty(snapshot.ChannelSecretRefs ?? []);
                Assert.DoesNotContain(pushTarget.SessionChanges, change =>
                    change.Session?.SessionId == blockedSession.SessionId
                    || (change.Snapshot?.Any(item => item.SessionId == blockedSession.SessionId) ?? false));
                Assert.DoesNotContain(pushTarget.PendingChanges, change =>
                    change.Pending.Approvals.Any(item => item.RequestId == "req-blocked-prehello"));

                Assert.Null(RemoteHostListener.ResolveExposedToken(new IPEndPoint(IPAddress.Loopback, 47321), null, requireToken: false));
                var exposedToken = RemoteHostListener.ResolveExposedToken(new IPEndPoint(IPAddress.Loopback, 47321), null, requireToken: true);
                Assert.False(string.IsNullOrWhiteSpace(exposedToken));
            }
            finally
            {
                await serverCts.CancelAsync();
                try { await serveTask; }
                catch (OperationCanceledException) { }
            }

            await approvalCts.CancelAsync();
            try { await blockedApproval; }
            catch (OperationCanceledException) { }
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task HarnessRemoteMeshBackend_RoomMutationsBroadcastExactlyOnce()
    {
        var directory = TempTree.CreateDirectory("mesh-single-bcast");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "single-bcast-space");
            using var collabPeer = CreatePeerIdentity(directory, "peer-col");
            var (_, collabInvite) = harness.ShareControl.Store.CreateInvitation(
                harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [directory], TimeSpan.FromMinutes(10));
            harness.ShareControl.Store.RedeemInvitation(
                harness.ShareControl.Identity, space.SpaceId,
                HostShareInviteTokens.Decode(collabInvite).InviteId,
                HostShareInviteTokens.Decode(collabInvite).Secret,
                collabPeer.NodeId, "Collab");
            using var meshBackend = new HarnessRemoteMeshBackend(harness.Ctx, listAllRooms: harness.Rooms.ListAll);
            var owner = new HostMeshCaller("c1", "owner", "Owner", RoomRole.Owner);
            var agent = await meshBackend.CreateAgentAsync(new AgentProfileRegistration("room-worker", Cwd: directory), owner, Ct);

            using var sub = await meshBackend.SubscribeAsync(owner, Ct);
            var initial = await ReadMeshChangeAsync(sub, Ct);
            Assert.Equal(MeshChangeArea.Snapshot, initial.Area);

            var room = await meshBackend.CreateRoomAsync(new RemoteRoomCreateRequest("dedup-room", new RoomPolicy(), space.SpaceId), owner, Ct);
            await AssertSingleRoomsBroadcastAsync(sub, Ct);

            await meshBackend.AddAgentToRoomAsync(new RemoteRoomAddAgentRequest(room.Id.Value, agent.AgentId.Value, "Worker"), owner, Ct);
            await AssertSingleRoomsBroadcastAsync(sub, Ct);

            await meshBackend.SetRoomParticipantRoleAsync(new RemoteRoomSetRoleRequest(room.Id.Value, collabPeer.NodeId, RoomRole.Collaborator, "Collab"), owner, Ct);
            await AssertSingleRoomsBroadcastAsync(sub, Ct);

            await meshBackend.PostRoomMessageAsync(new RemoteRoomPostRequest(room.Id.Value, "hello"), owner, Ct);
            await AssertSingleRoomsBroadcastAsync(sub, Ct);

            await meshBackend.RemoveRoomParticipantAsync(new RemoteRoomRemoveParticipantRequest(room.Id.Value, collabPeer.NodeId), owner, Ct);
            await AssertSingleRoomsBroadcastAsync(sub, Ct);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task ScopedHostShare_SafelyRejectsInvalidPaths_AndIsolatesFailingMeshSubscribers()
    {
        var directory = TempTree.CreateDirectory("mesh-badpath-iso");
        try
        {
            var allowedDir = Path.Combine(directory, "allowed");
            var blockedDir = Path.Combine(directory, "blocked");
            Directory.CreateDirectory(allowedDir);
            Directory.CreateDirectory(blockedDir);

            var harness = await MeshTestHarness.CreateAsync(directory, Ct, enableRooms: false);
            await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            await using var ownerClient = await host.ConnectAsync("owner-badpath", cancellationToken: Ct);
            var ownerMesh = ownerClient.GetCapability<IWorkspaceMesh>()!;

            var allowedAgent = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("in-scope", Cwd: allowedDir), Ct);
            _ = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("out-of-scope", Cwd: blockedDir), Ct);
            _ = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("nul-path", Cwd: "bad\0path"), Ct);
            _ = await ownerMesh.CreateAgentAsync(new AgentProfileRegistration("huge-path", Cwd: new string('x', 5000)), Ct);

            var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "badpath-space");
            using var peerId = CreatePeerIdentity(allowedDir, "badpath-peer");
            var (_, invite) = harness.ShareControl.Store.CreateInvitation(
                harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.FilesRead | HostShareCapabilities.Agent, [allowedDir], TimeSpan.FromMinutes(10));
            await using var peer = await host.ConnectScopedAsync("peer-badpath", HostShareIdentity.SignHelloAuth(peerId, space.SpaceId, invite), Ct);

            var visibleAgents = await peer.GetCapability<IWorkspaceMesh>()!.ListAgentsAsync(Ct);
            var listedAgent = Assert.Single(visibleAgents);
            Assert.Equal(allowedAgent.AgentId, listedAgent.AgentId);

            await AssertNotAuthorizedAsync(() => peer.Files.ListDirectoryAsync("bad\0path", Ct));
            await AssertNotAuthorizedAsync(() => peer.Files.ListDirectoryAsync(Path.Combine(blockedDir, new string('x', 5000)), Ct));
            await AssertNotAuthorizedAsync(() => peer.Files.ListDirectoryAsync(blockedDir, Ct));

            using var isolatedBackend = new HarnessRemoteMeshBackend(harness.Ctx);
            var throwOnFilter = false;
            var failingCaller = new HostMeshCaller("c-throw", "peer-throw", "Failing", RoomRole.Collaborator, space.SpaceId,
                _ => throwOnFilter ? throw new InvalidOperationException("boom") : true);
            var ownerCaller = new HostMeshCaller("c-owner", "owner", "Owner", RoomRole.Owner);
            using var failingSub = await isolatedBackend.SubscribeAsync(failingCaller, Ct);
            using var healthySub = await isolatedBackend.SubscribeAsync(ownerCaller, Ct);
            Assert.Equal(MeshChangeArea.Snapshot, (await ReadMeshChangeAsync(failingSub, Ct)).Area);
            Assert.Equal(MeshChangeArea.Snapshot, (await ReadMeshChangeAsync(healthySub, Ct)).Area);

            throwOnFilter = true;
            await isolatedBackend.CreateAgentAsync(new AgentProfileRegistration("healthy-after-fail", Cwd: allowedDir), ownerCaller, Ct);
            var healthyUpdate = await ReadMeshChangeAsync(healthySub, Ct);
            Assert.Equal(MeshChangeArea.Agents, healthyUpdate.Area);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    private static async Task<RemoteMeshChange> ReadMeshChangeAsync(HostSubscription subscription, CancellationToken cancellationToken)
    {
        var notification = await subscription.Reader.ReadAsync(cancellationToken);
        return notification.Params.Deserialize(MeshProtocolJsonContext.Default.RemoteMeshChange)!;
    }

    private static async Task AssertSingleRoomsBroadcastAsync(HostSubscription subscription, CancellationToken cancellationToken)
    {
        var change = await ReadMeshChangeAsync(subscription, cancellationToken);
        Assert.Equal(MeshChangeArea.Rooms, change.Area);
        await Task.Delay(50, cancellationToken);
        Assert.False(subscription.Reader.TryRead(out _));
    }

    private static HostShareIdentity CreatePeerIdentity(string root, string tag)
        => HostShareIdentity.LoadOrCreate(Path.Combine(root, "peers", tag));

    private static async Task AssertUnauthorizedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<RemoteRpcException>(action);
        Assert.Equal(RemoteHostServer.Unauthorized, (int?)error.ErrorCode);
    }

    private static async Task AssertNotAuthenticatedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<RemoteRpcException>(action);
        Assert.Equal(-32001, (int?)error.ErrorCode);
    }

    private static async Task AssertNotAuthorizedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsAnyAsync<RemoteRpcException>(action);
        Assert.Equal(-32050, (int?)error.ErrorCode);
    }
}

[Collection(GuiSerialCollection.CollectionName)]
public sealed class MeshGuiHeadlessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AgentMeshViewModelAndView_BindAllThreeSections_InHeadlessAvalonia() => await HeadlessGui.RunAsync(async () =>
    {
        var directory = TempTree.CreateDirectory("mesh-gui-head");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "ui-space");
            await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            await using var client = await host.ConnectAsync("mesh-gui-test", cancellationToken: Ct);
            var mesh = client.GetCapability<IWorkspaceMesh>()!;

            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local", client);
            var view = new AgentMeshView { DataContext = model };
            var window = new Window { Content = view, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                await model.RefreshCommand.ExecuteAsync(null);
                for (var i = 0; i < 20 && model.Channels.AdapterKinds.Count == 0; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(20, Ct);
                }

                Assert.True(model.IsConnected);
                Assert.Single(model.Channels.Triggers);
                Assert.Equal(["webhook", "github"], model.Channels.AdapterKinds);
                Assert.Single(model.Rooms.AvailableSpaceIds);

                // Create agent via Agents child ViewModel command.
                model.Agents.NewAgentName = "gui-agent";
                await model.Agents.CreateAgentCommand.ExecuteAsync(null);
                Assert.Single(model.Agents.Items);

                // Render each of the 4 tabs cleanly without stealing focus.
                var tabs = view.GetVisualDescendants().OfType<TabControl>().Single();
                for (var index = 0; index < 4; index++)
                {
                    tabs.SelectedIndex = index;
                    window.Measure(new Size(1200, 800));
                    window.Arrange(new Rect(0, 0, 1200, 800));
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.Equal(["Agents", "Rooms", "Channels & Triggers", "Cockpit & Discovery"],
                    tabs.Items.OfType<TabItem>().Select(item => Assert.IsType<string>(item.Header)));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            TempTree.Delete(directory);
        }
    });

    [Fact]
    public async Task WorkspacePages_AndGuiWorkbench_ExposeMeshPageAndWorkspaceClient() => await HeadlessGui.RunAsync(async () =>
    {
        var directory = TempTree.CreateDirectory("mesh-ws");
        try
        {
            var home = new HarnessHome(directory);
            var services = new Dsh.Fleet.FleetWorkspaceServices(
                new Dsh.Fleet.MachineStore(home),
                new Dsh.Fleet.FleetOptions { AutoReconnect = false, StartLocalHost = null },
                () => new Dsh.Fleet.FleetClient([], new Dsh.Fleet.FleetOptions { AutoReconnect = false }));
            await using var fleet = new Dsh.Gui.Services.FleetWorkspace(services);
            await using var workspace = new WorkspaceViewModel(fleet, (_, _, _) => { });
            var icon = Geometry.Parse("M0,0 L10,10");

            workspace.RegisterHostPages(icon, icon, icon);
            workspace.RegisterMeshPage(icon);

            Assert.Equal("mesh", WorkspacePages.Mesh);
            Assert.Equal([WorkspacePages.Files, WorkspacePages.Git, WorkspacePages.Machines, WorkspacePages.Mesh],
                workspace.Pages.Available.Select(page => page.Id));
            var meshEntry = Assert.Single(workspace.Pages.Available, page => page.Id == WorkspacePages.Mesh);
            Assert.Equal("智能体网络", meshEntry.Label);

            workspace.OpenPage(meshEntry);
            var meshModel = Assert.IsType<AgentMeshViewModel>(workspace.PageContent);

            var mainWindow = new MainWindow();
            try
            {
                var pageHost = mainWindow.FindControl<ContentControl>("WorkspacePageHost")!;
                Assert.Contains(pageHost.DataTemplates, template => template.Match(meshModel));
            }
            finally
            {
                mainWindow.Close();
                Dispatcher.UIThread.RunJobs();
            }

            using var workbench = new GuiWorkbench();
            Assert.Null(workbench.Workspace);
            Assert.Null(workbench.TryGetWorkspace());
        }
        finally
        {
            TempTree.Delete(directory);
        }
    });
}
