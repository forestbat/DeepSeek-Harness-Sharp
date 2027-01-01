using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class CollabRoomsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class TempHome : IDisposable
    {
        public string Root { get; } = TempTree.CreateDirectory("dsh-collab-test");

        public Context CreateContext()
        {
            var ctx = new Context();
            ctx.SetOwn("dshHomePath", Root);
            return ctx;
        }

        public void Dispose() => TempTree.Delete(Root);
    }

    [Fact]
    public async Task Plugin_RegistersCollabServiceToolsWithDisclosureAndCommand()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var commands = CommandsService.Register(ctx);

        var collabPlugin = new Dsh.Collab.Plugin("@deepseek-ai/dsh-collab");
        Assert.Equal(typeof(CollabPluginConfig), ((IDshPlugin)collabPlugin).ConfigType);
        var customDir = Path.Combine(home.Root, "custom-collab");
        Assert.Equal(
            customDir,
            CollabPluginConfig.Resolve(new Dictionary<string, object?> { ["collabDir"] = customDir }).CollabDir);

        using var enabledReg = collabPlugin.Apply(ctx, null);
        var rooms = ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false);
        Assert.NotNull(rooms);
        Assert.False(Directory.Exists(Path.Combine(home.Root, "collab")));

        string[] expectedTools =
        [
            CollabTools.RoomCreateTool,
            CollabTools.RoomListTool,
            CollabTools.RoomAddAgentTool,
            CollabTools.RoomMemberSetTool,
            CollabTools.RoomPostTool,
            CollabTools.RoomReadTool,
        ];
        foreach (var toolName in expectedTools)
        {
            var def = tools.Get(toolName);
            Assert.NotNull(def);
            Assert.NotNull(def.Disclosure);
            Assert.Equal("collab", def.Disclosure.Group);
            Assert.False(def.Disclosure.DefaultVisible);
        }
        Assert.Null(tools.Get("agent_discover"));
        Assert.Null(tools.Get("agent_trust"));

        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var handle = await agents.Create(new CreateAgentOptions(SessionId.Create("plugin-cmd-session")), Ct);
        using var disposal = handle.Dispose;
        var registeredCmds = commands.List(handle.Agent);
        Assert.Contains(registeredCmds, c => c.Name == "room");
        Assert.DoesNotContain(registeredCmds, c => c.Name == "discover");
    }

    [Fact]
    public async Task ConfigBoot_RespectsTemplateDefaultOffAndExplicitEnabledForCollab()
    {
        using var home = new TempHome();
        var templateHome = HarnessHome.Resolve(Path.Combine(home.Root, "template-home"));
        Directory.CreateDirectory(templateHome.Root);
        File.Copy(SettingsTemplate.DefaultPath, Path.Combine(templateHome.Root, "settings.yaml"));
        using (var templateApp = await ConfigBoot.Compose(new HarnessOptions(templateHome, Cwd: home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            Assert.Null(templateApp.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false));
            Assert.Null(templateApp.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!.Get(CollabTools.RoomCreateTool));
            Assert.False(Directory.Exists(Path.Combine(templateHome.Root, "collab")));
        }

        var disabledHome = HarnessHome.Resolve(Path.Combine(home.Root, "disabled-home"));
        Directory.CreateDirectory(disabledHome.Root);
        await File.WriteAllTextAsync(Path.Combine(disabledHome.Root, "settings.yaml"), """
            plugins:
              "@deepseek-ai/dsh-collab":
                enabled: false
            """, Ct);
        using (var disabledApp = await ConfigBoot.Compose(new HarnessOptions(disabledHome, Cwd: home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            Assert.Null(disabledApp.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false));
            Assert.Null(disabledApp.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!.Get(CollabTools.RoomCreateTool));
            Assert.False(Directory.Exists(Path.Combine(disabledHome.Root, "collab")));
        }

        var enabledHome = HarnessHome.Resolve(Path.Combine(home.Root, "enabled-home"));
        Directory.CreateDirectory(enabledHome.Root);
        await File.WriteAllTextAsync(Path.Combine(enabledHome.Root, "settings.yaml"), """
            plugins:
              "@deepseek-ai/dsh-collab":
                enabled: true
            """, Ct);
        using var enabledApp = await ConfigBoot.Compose(new HarnessOptions(enabledHome, Cwd: home.Root), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
        Assert.NotNull(enabledApp.Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false));
        Assert.NotNull(enabledApp.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!.Get(CollabTools.RoomCreateTool));
    }

    [Fact]
    public async Task Rooms_PersistAndEnforceRoleMatrixMemberUpdatesAndReadAuth()
    {
        using var home = new TempHome();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var ctx = home.CreateContext();
        using var rooms = new CollaborationRoomService(ctx, clock);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var approver = new MessagePrincipal(PrincipalKind.RemoteUser, "approver-1", "Approver");
        var collab = new MessagePrincipal(PrincipalKind.RemoteUser, "collab-1", "Collaborator");
        var observer = new MessagePrincipal(PrincipalKind.RemoteUser, "observer-1", "Observer");

        var room = await rooms.CreateRoomAsync(
            "Incident War Room",
            owner,
            new RoomPolicy(AllowCollaboratorPrompts: true, AllowObserverRead: true),
            cancellationToken: Ct);

        Assert.True(File.Exists(Path.Combine(home.Root, "collab", "rooms.json")));

        await rooms.SetParticipantRoleAsync(room.Id, owner, approver, RoomRole.Approver, Ct);
        await rooms.SetParticipantRoleAsync(room.Id, owner, collab, RoomRole.Collaborator, Ct);
        await rooms.SetParticipantRoleAsync(room.Id, owner, observer, RoomRole.Observer, Ct);

        // Cannot assign Owner/AgentParticipant or change owner role via SetParticipantRoleAsync.
        await Assert.ThrowsAsync<ArgumentException>(() => rooms.SetParticipantRoleAsync(room.Id, owner, collab, RoomRole.Owner, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => rooms.SetParticipantRoleAsync(room.Id, owner, collab, RoomRole.AgentParticipant, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rooms.SetParticipantRoleAsync(room.Id, owner, owner, RoomRole.Observer, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rooms.SetParticipantRoleAsync(room.Id, collab, observer, RoomRole.Collaborator, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rooms.RemoveParticipantAsync(room.Id, owner, owner.Id, Ct));

        Assert.True(rooms.CanPerform(room.Id, owner.Id, RoomActions.ManageMembers));
        Assert.True(rooms.CanPerform(room.Id, approver.Id, RoomActions.PromptAgent));
        Assert.False(rooms.CanPerform(room.Id, approver.Id, RoomActions.ManageMembers));
        Assert.True(rooms.CanPerform(room.Id, collab.Id, RoomActions.Post));
        Assert.True(rooms.CanPerform(room.Id, collab.Id, RoomActions.PromptAgent));
        Assert.True(rooms.CanPerform(room.Id, observer.Id, RoomActions.Read));
        Assert.False(rooms.CanPerform(room.Id, observer.Id, RoomActions.Post));
        Assert.False(rooms.CanPerform(room.Id, observer.Id, RoomActions.PromptAgent));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(room.Id, observer, "should be denied", cancellationToken: Ct));
        Assert.Throws<UnauthorizedAccessException>(() => rooms.ReadMessagesFor(room.Id, "outsider-1"));
        Assert.Throws<InvalidOperationException>(() => rooms.ReadMessagesFor(RoomId.Create("room-missing"), owner.Id));

        await rooms.PostMessageAsync(room.Id, collab, "Investigating issue", cancellationToken: Ct);
        Assert.Single(rooms.ReadMessagesFor(room.Id, observer.Id));

        // Removing participant immediately revokes read/post access.
        var removedObserver = await rooms.RemoveParticipantAsync(room.Id, owner, observer.Id, Ct);
        Assert.True(removedObserver.Removed);
        Assert.False(removedObserver.SpaceAccessStillActive);
        Assert.Null(removedObserver.Notice);
        Assert.Throws<UnauthorizedAccessException>(() => rooms.ReadMessagesFor(room.Id, observer.Id));

        // Verify persistence reload across service restart.
        using var reloadedRooms = new CollaborationRoomService(home.CreateContext(), clock);
        var loadedRoom = reloadedRooms.GetRoom(room.Id);
        Assert.NotNull(loadedRoom);
        Assert.Equal(3, loadedRoom.Participants.Count);
        Assert.Single(reloadedRooms.ReadMessagesFor(room.Id, owner.Id));

        // Deleting rooms.json clears stale cached rooms on next read.
        File.Delete(Path.Combine(home.Root, "collab", "rooms.json"));
        Assert.Null(reloadedRooms.GetRoom(room.Id));
        Assert.Empty(reloadedRooms.ListRoomsFor(owner.Id));
    }

    [Fact]
    public async Task Rooms_IntegrateWithRealHostShareMembershipCapabilitiesAndRevocation()
    {
        using var home = new TempHome();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var ownerDir = Path.Combine(home.Root, "share-owner");
        var peerADir = Path.Combine(home.Root, "share-peer-a");
        var peerBDir = Path.Combine(home.Root, "share-peer-b");
        var outsiderDir = Path.Combine(home.Root, "share-outsider");

        using var ownerId = HostShareIdentity.LoadOrCreate(ownerDir);
        using var peerAId = HostShareIdentity.LoadOrCreate(peerADir);
        using var peerBId = HostShareIdentity.LoadOrCreate(peerBDir);
        using var outsiderId = HostShareIdentity.LoadOrCreate(outsiderDir);
        await using var control = new HostShareControl(ownerDir);

        var space = control.Store.CreateSpace(ownerId, "collab-space", clock.GetUtcNow());
        var (_, tokenA) = control.Store.CreateInvitation(
            ownerId,
            space.SpaceId,
            HostShareCapabilities.FilesRead | HostShareCapabilities.Agent,
            [ownerDir],
            TimeSpan.FromMinutes(10),
            memberExpiresAtUtc: clock.GetUtcNow().AddMinutes(30),
            nowUtc: clock.GetUtcNow());
        var payloadA = HostShareInviteTokens.Decode(tokenA);
        control.Store.RedeemInvitation(ownerId, space.SpaceId, payloadA.InviteId, payloadA.Secret, peerAId.NodeId, "PeerA", clock.GetUtcNow());

        var ctx = home.CreateContext();
        ctx.Provide(IHostShareRoomSpaceAuthority.ServiceName, new HostShareRoomSpaceAuthority(control, clock));
        using var rooms = new CollaborationRoomService(ctx, clock);
        var ownerPrincipal = new MessagePrincipal(PrincipalKind.Human, ownerId.NodeId, "Owner");
        var room = await rooms.CreateRoomAsync("HostShare Linked Room", ownerPrincipal, spaceId: space.SpaceId, cancellationToken: Ct);

        var (_, tokenB) = control.Store.CreateInvitation(ownerId, space.SpaceId, HostShareCapabilities.FilesRead, [ownerDir], TimeSpan.FromMinutes(10), nowUtc: clock.GetUtcNow());
        var payloadB = HostShareInviteTokens.Decode(tokenB);
        control.Store.RedeemInvitation(ownerId, space.SpaceId, payloadB.InviteId, payloadB.Secret, peerBId.NodeId, "PeerB", clock.GetUtcNow());

        // PeerA has Agent capability -> defaults to Collaborator (can read, post, prompt) without manual room join.
        var peerAPrincipal = new MessagePrincipal(PrincipalKind.RemoteUser, peerAId.NodeId, "PeerA");
        Assert.True(rooms.CanPerform(room.Id, peerAId.NodeId, RoomActions.Post));
        Assert.True(rooms.CanPerform(room.Id, peerAId.NodeId, RoomActions.PromptAgent));
        await rooms.PostMessageAsync(room.Id, peerAPrincipal, "Hello via HostShare", cancellationToken: Ct);
        Assert.Single(rooms.ReadMessagesFor(room.Id, peerAId.NodeId));

        // PeerB lacks Agent capability -> defaults to Observer (read only).
        var peerBPrincipal = new MessagePrincipal(PrincipalKind.RemoteUser, peerBId.NodeId, "PeerB");
        Assert.True(rooms.CanPerform(room.Id, peerBId.NodeId, RoomActions.Read));
        Assert.False(rooms.CanPerform(room.Id, peerBId.NodeId, RoomActions.Post));
        Assert.Single(rooms.ReadMessagesFor(room.Id, peerBId.NodeId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(room.Id, peerBPrincipal, "Observer blocked", cancellationToken: Ct));

        // Non-member outsider cannot be added via SetParticipantRoleAsync until invited via HostShare.
        var nonMemberErr = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.SetParticipantRoleAsync(room.Id, ownerPrincipal, new MessagePrincipal(PrincipalKind.RemoteUser, outsiderId.NodeId), RoomRole.Collaborator, Ct));
        Assert.Contains("dsharp host share invite", nonMemberErr.Message, StringComparison.Ordinal);

        // Explicit room role promotion works for active HostShare member, and removing the override leaves HostShare access active with a clear revocation notice.
        await rooms.SetParticipantRoleAsync(room.Id, ownerPrincipal, peerAPrincipal, RoomRole.Approver, Ct);
        Assert.True(rooms.CanPerform(room.Id, peerAId.NodeId, RoomActions.PromptAgent));

        var partialRemoval = await rooms.RemoveParticipantAsync(room.Id, ownerPrincipal, peerAId.NodeId, Ct);
        Assert.True(partialRemoval.Removed);
        Assert.True(partialRemoval.SpaceAccessStillActive);
        Assert.Equal(RoomRole.Collaborator, partialRemoval.RemainingRole);
        Assert.Equal(space.SpaceId, partialRemoval.SpaceId);
        Assert.Contains($"dsharp host share revoke {space.SpaceId} {peerAId.NodeId}", partialRemoval.Notice, StringComparison.Ordinal);
        Assert.True(rooms.CanPerform(room.Id, peerAId.NodeId, RoomActions.Post));

        // Surfacing the notice through room_member_set and /room member-remove also points operators to `dsharp host share revoke`.
        await rooms.SetParticipantRoleAsync(room.Id, ownerPrincipal, peerAPrincipal, RoomRole.Approver, Ct);
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var commands = CommandsService.Register(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        using var toolReg = CollabTools.Apply(ctx, rooms);
        using var cmdReg = CollabCommands.Apply(ctx, rooms);
        var ownerSession = await agents.Create(new CreateAgentOptions(SessionId.Create("share-owner-session")), Ct);
        using var ownerSessionDisposal = ownerSession.Dispose;
        using (AgentTurnAttribution.Enter(new MessageAttribution(ownerPrincipal, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Task)))
        {
            var toolRemove = Assert.IsType<ToolExecutionResult.Success>(await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("c-share-remove"),
                Name = CollabTools.RoomMemberSetTool,
                Arguments = JsonDocument.Parse($$"""{"room_id":"{{room.Id.Value}}","principal_id":"{{peerAId.NodeId}}","action":"remove"}""").RootElement,
                Agent = ownerSession.Agent,
                Signal = Ct,
            }));
            Assert.True(toolRemove.Value.GetProperty("removed").GetBoolean());
            Assert.True(toolRemove.Value.GetProperty("spaceAccessStillActive").GetBoolean());
            Assert.Equal("Collaborator", toolRemove.Value.GetProperty("remainingRole").GetString());
            Assert.Contains($"dsharp host share revoke {space.SpaceId} {peerAId.NodeId}", toolRemove.Value.GetProperty("notice").GetString(), StringComparison.Ordinal);

            var cmdRemove = await commands.Execute(ownerSession.Agent, $"/room member-remove {room.Id.Value} {peerAId.NodeId}", Ct);
            var cmdErr = Assert.IsType<CommandResult.Error>(cmdRemove?.Result);
            Assert.Contains($"dsharp host share revoke {space.SpaceId} {peerAId.NodeId}", cmdErr.Text, StringComparison.Ordinal);
        }

        // HostShare revocation overrides implicit and explicit room access immediately.
        var (_, removed) = control.Store.RevokePeer(ownerId, space.SpaceId, peerAId.NodeId, clock.GetUtcNow());
        Assert.True(removed);
        Assert.False(rooms.CanPerform(room.Id, peerAId.NodeId, RoomActions.Read));
        Assert.Throws<UnauthorizedAccessException>(() => rooms.ReadMessagesFor(room.Id, peerAId.NodeId));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(room.Id, peerAPrincipal, "Revoked peer blocked", cancellationToken: Ct));

        // Non-expiring peerB retains access after clock advances.
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(rooms.CanPerform(room.Id, peerBId.NodeId, RoomActions.Read));
    }

    [Fact]
    public async Task Rooms_IntegrateWithRealHostShareExpiration()
    {
        using var home = new TempHome();
        var start = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var ownerDir = Path.Combine(home.Root, "share-exp-owner");
        var peerDir = Path.Combine(home.Root, "share-exp-peer");
        using var ownerId = HostShareIdentity.LoadOrCreate(ownerDir);
        using var peerId = HostShareIdentity.LoadOrCreate(peerDir);
        await using var control = new HostShareControl(ownerDir);

        var space = control.Store.CreateSpace(ownerId, "expiring-space", start);
        var (_, token) = control.Store.CreateInvitation(
            ownerId,
            space.SpaceId,
            HostShareCapabilities.FilesRead | HostShareCapabilities.Agent,
            [ownerDir],
            TimeSpan.FromMinutes(5),
            memberExpiresAtUtc: start.AddMinutes(10),
            nowUtc: start);
        var payload = HostShareInviteTokens.Decode(token);
        control.Store.RedeemInvitation(ownerId, space.SpaceId, payload.InviteId, payload.Secret, peerId.NodeId, "Peer", start);

        var ctx = home.CreateContext();
        ctx.Provide(IHostShareRoomSpaceAuthority.ServiceName, new HostShareRoomSpaceAuthority(control, clock));
        using var rooms = new CollaborationRoomService(ctx, clock);
        var room = await rooms.CreateRoomAsync("Expiring Room", new MessagePrincipal(PrincipalKind.Human, ownerId.NodeId, "Owner"), spaceId: space.SpaceId, cancellationToken: Ct);

        Assert.True(rooms.CanPerform(room.Id, peerId.NodeId, RoomActions.Post));
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(rooms.CanPerform(room.Id, peerId.NodeId, RoomActions.Read));
        Assert.Throws<UnauthorizedAccessException>(() => rooms.ReadMessagesFor(room.Id, peerId.NodeId));
    }

    [Fact(Timeout = 30000)]
    public async Task Rooms_RouteMentionedAgentMessagesThroughRealHarnessAndProjectReply()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await V050MockDeepSeekServer.StartAsync(
            _ => V050TestHelpers.TextSse("PR #42 looks clean; all invariants hold."),
            ct);
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var activeCollabDir = Path.Combine(home.Root, "collab");
        using var rooms = new CollaborationRoomService(harness.Ctx, collabDirectory: activeCollabDir);
        harness.Track(rooms);

        var coderId = AgentId.Create("agent-coder");
        await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                "Coder",
                AgentId: coderId,
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            ct);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var collab = new MessagePrincipal(PrincipalKind.RemoteUser, "collab-1", "Collaborator");
        var room = await rooms.CreateRoomAsync("Code Review", owner, cancellationToken: ct);
        await rooms.SetParticipantRoleAsync(room.Id, owner, collab, RoomRole.Collaborator, ct);
        await rooms.AddAgentAsync(room.Id, owner, coderId, "Coder", ct);

        // Only a single wildcard subscription is registered on the bus.
        Assert.Single(harness.Bus.ListSubscriptions(), s => string.IsNullOrEmpty(s.PublisherAgentId.Value));

        // Unmentioned message does not trigger the agent when RequireExplicitAgentMention=true.
        await rooms.PostMessageAsync(room.Id, owner, "Just a human side note", cancellationToken: ct);
        Assert.Empty(server.RequestBodies);

        // @mention by Owner wakes suspended agent and routes with OwnerHuman trust.
        var ownerPrompt = await rooms.PostMessageAsync(room.Id, owner, "@Coder please audit PR #42", cancellationToken: ct);
        Assert.Equal("sent", ownerPrompt.DispatchStatus);
        Assert.Null(ownerPrompt.DispatchError);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 1, ct, timeoutMs: 5000);
        var live = harness.Agents.GetByAgent(coderId)!;
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Still only one wildcard subscription even after multiple dispatches.
        var collabPrompt = await rooms.PostMessageAsync(room.Id, collab, "@agent-coder run unit tests", cancellationToken: ct);
        Assert.Equal("sent", collabPrompt.DispatchStatus);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 2, ct, timeoutMs: 5000);
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Single(harness.Bus.ListSubscriptions(), s => s.SubscriptionId.StartsWith("collab-rooms-", StringComparison.Ordinal));

        var timeline = rooms.ReadMessagesFor(room.Id, owner.Id);
        var replies = timeline.Where(m => m.SenderKind == PrincipalKind.Agent).ToList();
        Assert.Equal(2, replies.Count);
        Assert.Equal("PR #42 looks clean; all invariants hold.", replies[0].Body);
        Assert.Equal(ownerPrompt.Message.MessageId, replies[0].ReplyToMessageId);
        Assert.Equal(coderId.Value, replies[0].SenderPrincipalId);

        var envelopes = live.Session.SnapshotEvents()
            .Select(e => e.Data)
            .OfType<AgentEnvelopePayload>()
            .Select(p => p.Envelope)
            .ToList();
        Assert.Equal(2, envelopes.Count);
        Assert.Equal(MessageTrustLevel.OwnerHuman, envelopes[0].TrustLevel);
        Assert.Equal(MessageTrustLevel.DelegatedHuman, envelopes[1].TrustLevel);
    }

    [Fact(Timeout = 30000)]
    public async Task Rooms_ExtractReplyText_IsTurnScopedAndTruncatesLongRepliesSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var longText = string.Concat(Enumerable.Repeat("🚀协作", 1200));
        Assert.True(Encoding.UTF8.GetByteCount(longText) > CollaborationRoomService.MaxMessageBytes);

        var turnIndex = 0;
        await using var server = await V050MockDeepSeekServer.StartAsync(_ =>
        {
            var current = Interlocked.Increment(ref turnIndex);
            return current switch
            {
                1 => V050TestHelpers.TextSse("turn 1 reply"),
                // Whitespace-only stop is an empty response: the agent loop retries it
                // instead of completing the turn, so the retry produces turn 2's reply.
                2 => V050TestHelpers.TextSse("   "),
                3 => V050TestHelpers.TextSse("turn 2 reply"),
                _ => V050TestHelpers.TextSse(longText),
            };
        }, ct);

        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var activeCollabDir = Path.Combine(home.Root, "collab");
        using var rooms = new CollaborationRoomService(harness.Ctx, collabDirectory: activeCollabDir);
        harness.Track(rooms);

        var agentId = AgentId.Create("agent-scoped");
        await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                "Scoped",
                AgentId: agentId,
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            ct);
        var live = await harness.Manager.WakeAsync(agentId, ct);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("Scoped Reply Room", owner, cancellationToken: ct);
        await rooms.AddAgentAsync(room.Id, owner, agentId, "Scoped", ct);

        // Turn 1 produces a real assistant reply.
        await rooms.PostMessageAsync(room.Id, owner, "@Scoped run turn 1", cancellationToken: ct);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 1, ct, timeoutMs: 5000);
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Single(rooms.ReadMessagesFor(room.Id, owner.Id), m => m.SenderKind == PrincipalKind.Agent && m.Body == "turn 1 reply");

        // Turn 2 first produces whitespace-only assistant text, which the agent loop
        // retries as an empty response; the extracted reply must be the retry's own
        // text, NOT Turn 1 text reused and NOT the Summary fallback.
        await rooms.PostMessageAsync(room.Id, owner, "@Scoped run turn 2", cancellationToken: ct);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 3, ct, timeoutMs: 5000);
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);
        var turn2Replies = rooms.ReadMessagesFor(room.Id, owner.Id)
            .Where(m => m.SenderKind == PrincipalKind.Agent)
            .Select(m => m.Body)
            .ToList();
        Assert.Equal(["turn 1 reply", "turn 2 reply"], turn2Replies);

        // Turn 3 produces a multi-byte reply exceeding MaxMessageBytes -> truncated safely on UTF-8 boundary.
        var prompt3 = await rooms.PostMessageAsync(room.Id, owner, "@Scoped send long report", cancellationToken: ct);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 4, ct, timeoutMs: 5000);
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);

        var replies = rooms.ReadMessagesFor(room.Id, owner.Id).Where(m => m.SenderKind == PrincipalKind.Agent).ToList();
        Assert.Equal(3, replies.Count);
        Assert.Equal(prompt3.Message.MessageId, replies[2].ReplyToMessageId);
        Assert.EndsWith("... (truncated)", replies[2].Body, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(replies[2].Body) <= CollaborationRoomService.MaxMessageBytes);
    }

    [Fact]
    public async Task Rooms_MissingBusWritesDiagnostic_RejectedEmitsDiagnostic_AndAgentCannotTargetAgent()
    {
        // Missing IAgentMessageBus writes a diagnostic system message instead of failing the persisted post.
        using (var noBusHome = new TempHome())
        {
            var noBusCtx = noBusHome.CreateContext();
            _ = new SessionStore(noBusCtx);
            _ = new SystemPrompt(noBusCtx, new SystemPromptConfig());
            var noBusTools = new ToolRuntime(noBusCtx);
            var noBusAgents = new AgentRegistry(noBusCtx);
            _ = new AgentLoop(noBusCtx);
            using var noBusRooms = new CollaborationRoomService(noBusCtx);
            using var toolReg = CollabTools.Apply(noBusCtx, noBusRooms);

            var ownerHandle = await noBusAgents.Create(new CreateAgentOptions(SessionId.Create("no-bus-owner")), Ct);
            using var ownerDisposal = ownerHandle.Dispose;
            var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
            var targetId = AgentId.Create("agent-missing-bus");
            var targetHandle = await noBusAgents.Create(new CreateAgentOptions(SessionId.Create("no-bus-target"), AgentId: targetId), Ct);
            using var targetDisposal = targetHandle.Dispose;
            var room = await noBusRooms.CreateRoomAsync("No Bus Room", owner, cancellationToken: Ct);
            await noBusRooms.AddAgentAsync(room.Id, owner, targetId, "MissingBusAgent", Ct);

            var noBusPost = await noBusRooms.PostMessageAsync(room.Id, owner, "@MissingBusAgent run", cancellationToken: Ct);
            Assert.Equal("rejected", noBusPost.DispatchStatus);
            Assert.Contains("IAgentMessageBus", noBusPost.DispatchError, StringComparison.Ordinal);
            Assert.Contains(
                noBusRooms.ReadMessagesFor(room.Id, owner.Id),
                m => m.SenderKind == PrincipalKind.System && m.Body.Contains("IAgentMessageBus", StringComparison.Ordinal));

            using (AgentTurnAttribution.Enter(new MessageAttribution(owner, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Task)))
            {
                var toolResult = Assert.IsType<ToolExecutionResult.Success>(await noBusTools.Execute(new ToolExecutionInput
                {
                    CallId = ToolCallId.Create("c-no-bus-post"),
                    Name = CollabTools.RoomPostTool,
                    Arguments = JsonDocument.Parse($$"""{"room_id":"{{room.Id.Value}}","body":"@MissingBusAgent retry"}""").RootElement,
                    Agent = ownerHandle.Agent,
                    Signal = Ct,
                }));
                Assert.Equal("rejected", toolResult.Value.GetProperty("dispatchStatus").GetString());
                Assert.Contains("IAgentMessageBus", toolResult.Value.GetProperty("dispatchError").GetString(), StringComparison.Ordinal);
            }
        }

        // Rejected delivery on real AgentMessageBus (no offline mailbox for offline agent) emits diagnostic message and returns dispatchError.
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        using var profiles = new Dsh.Persistence.JsonAgentProfileStore(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentMessageBus(ctx);
        using var rooms = new CollaborationRoomService(ctx);

        var owner2 = new MessagePrincipal(PrincipalKind.Human, "owner-2", "Owner");
        var offlineId = AgentId.Create("agent-offline");
        profiles.Save(new AgentProfile(offlineId, "OfflineAgent", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended));
        var agentRoom = await rooms.CreateRoomAsync("Diagnostic Room", owner2, cancellationToken: Ct);
        await rooms.AddAgentAsync(agentRoom.Id, owner2, offlineId, "OfflineAgent", Ct);

        // Agent principal explicitly passing target_agent_id is rejected before saving.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(agentRoom.Id, new MessagePrincipal(PrincipalKind.Agent, "agent-caller", "Caller"), "ping", targetAgentId: offlineId, cancellationToken: Ct));
        Assert.Empty(rooms.ReadMessagesFor(agentRoom.Id, owner2.Id));

        var offlinePost = await rooms.PostMessageAsync(agentRoom.Id, owner2, "@OfflineAgent wake up", cancellationToken: Ct);
        Assert.Equal("rejected", offlinePost.DispatchStatus);
        Assert.False(string.IsNullOrWhiteSpace(offlinePost.DispatchError));
        var messages = rooms.ReadMessagesFor(agentRoom.Id, owner2.Id);
        Assert.Contains(messages, m => m.SenderKind == PrincipalKind.System && m.Body.Contains("[Diagnostic]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CollabRoom_EnforcesMessageQuotaAndPersistsAppendOnlyJsonlAcrossRestart()
    {
        using var home = new TempHome();
        using var rooms = new CollaborationRoomService(home.CreateContext());
        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("Quota Room", owner, cancellationToken: Ct);

        var oversized = new string('x', CollaborationRoomService.MaxMessageBytes + 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.PostMessageAsync(room.Id, owner, oversized, cancellationToken: Ct));

        var m1 = await rooms.PostMessageAsync(room.Id, owner, "first line", cancellationToken: Ct);
        var m2 = await rooms.PostMessageAsync(room.Id, owner, "second line", cancellationToken: Ct);
        Assert.Equal(1, m1.Message.Seq);
        Assert.Equal(2, m2.Message.Seq);

        var logPath = Path.Combine(home.Root, "collab", "messages", $"{room.Id.Value}.jsonl");
        Assert.True(File.Exists(logPath));
        Assert.Equal(2, File.ReadAllLines(logPath).Count(line => !string.IsNullOrWhiteSpace(line)));

        using var reloaded = new CollaborationRoomService(home.CreateContext());
        var messages = reloaded.ReadMessagesFor(room.Id, owner.Id);
        Assert.Equal(["first line", "second line"], messages.Select(m => m.Body));
        var m3 = await reloaded.PostMessageAsync(room.Id, owner, "third line", cancellationToken: Ct);
        Assert.Equal(3, m3.Message.Seq);
    }

    [Fact]
    public async Task ToolsAndCommands_EnforceRealPrincipalsExternalAgentGuardsAndStrictValidation()
    {
        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("Agent reply"), Ct);
        using var home = new TempHome();
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var commands = CommandsService.Register(harness.Ctx);

        var ownerHandle = await harness.Agents.Create(new CreateAgentOptions(SessionId.Create("owner-session")), Ct);
        using var ownerDisposal = ownerHandle.Dispose;
        var guestHandle = await harness.Agents.Create(new CreateAgentOptions(SessionId.Create("guest-session")), Ct);
        using var guestDisposal = guestHandle.Dispose;

        var activeCollabDir = Path.Combine(home.Root, "collab");
        using var rooms = new CollaborationRoomService(harness.Ctx, collabDirectory: activeCollabDir);
        using var toolReg = CollabTools.Apply(harness.Ctx, rooms);
        using var cmdReg = CollabCommands.Apply(harness.Ctx, rooms);

        // Unattributed tool call with Agent set uses PrincipalKind.Agent (never PrincipalKind.Human).
        var agentCreateResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-create"),
            Name = CollabTools.RoomCreateTool,
            Arguments = JsonDocument.Parse("""{"name":"Tools Room"}""").RootElement,
            Agent = ownerHandle.Agent,
            Signal = Ct,
        });
        var agentCreateSuccess = Assert.IsType<ToolExecutionResult.Success>(agentCreateResult);
        var toolRoomId = RoomId.Create(agentCreateSuccess.Value.GetProperty("roomId").GetString()!);
        var createdRoom = rooms.GetRoom(toolRoomId)!;
        Assert.Equal(PrincipalKind.Agent, createdRoom.Participants.Single().Kind);
        Assert.Equal(ownerHandle.Agent.AgentId.Value, createdRoom.OwnerPrincipalId);
        Assert.False(agentCreateSuccess.Value.TryGetProperty("spaceId", out _));

        // Unattributed tool call without Agent uses PrincipalKind.System (never "owner").
        var systemCreateResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-sys-create"),
            Name = CollabTools.RoomCreateTool,
            Arguments = JsonDocument.Parse("""{"name":"System Room"}""").RootElement,
            Agent = null,
            Signal = Ct,
        });
        var systemCreateSuccess = Assert.IsType<ToolExecutionResult.Success>(systemCreateResult);
        var systemRoom = rooms.GetRoom(RoomId.Create(systemCreateSuccess.Value.GetProperty("roomId").GetString()!))!;
        Assert.Equal(PrincipalKind.System, systemRoom.Participants.Single().Kind);
        Assert.NotEqual("owner", systemRoom.OwnerPrincipalId);

        // room_list filters by RoomActions.Read, and room_post / room_read omit null properties and validate strict output schemas.
        var listResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-list"),
            Name = CollabTools.RoomListTool,
            Arguments = JsonDocument.Parse("{}").RootElement,
            Agent = ownerHandle.Agent,
            Signal = Ct,
        });
        var ownerList = Assert.IsType<ToolExecutionResult.Success>(listResult);
        Assert.Single(ownerList.Value.GetProperty("rooms").EnumerateArray());

        var guestList = Assert.IsType<ToolExecutionResult.Success>(await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-guest-list"),
            Name = CollabTools.RoomListTool,
            Arguments = JsonDocument.Parse("{}").RootElement,
            Agent = guestHandle.Agent,
            Signal = Ct,
        }));
        Assert.Empty(guestList.Value.GetProperty("rooms").EnumerateArray());
        var guestCmdList = Assert.IsType<CommandResult.Success>((await commands.Execute(guestHandle.Agent, "/room list", Ct))?.Result);
        Assert.DoesNotContain(toolRoomId.Value, guestCmdList.Text ?? string.Empty, StringComparison.Ordinal);

        Assert.IsType<ToolExecutionResult.Success>(await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-default-kind"),
            Name = CollabTools.RoomMemberSetTool,
            Arguments = JsonDocument.Parse($$"""{"room_id":"{{toolRoomId.Value}}","principal_id":"default-kind-user","role":"Observer","display_name":"Default Kind"}""").RootElement,
            Agent = ownerHandle.Agent,
            Signal = Ct,
        }));
        var defaultKindMember = rooms.GetRoom(toolRoomId)!.Participants.Single(p => p.PrincipalId == "default-kind-user");
        Assert.Equal(PrincipalKind.Human, defaultKindMember.Kind);

        var postResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-post"),
            Name = CollabTools.RoomPostTool,
            Arguments = JsonDocument.Parse($$"""{"room_id":"{{toolRoomId.Value}}","body":"hello room"}""").RootElement,
            Agent = ownerHandle.Agent,
            Signal = Ct,
        });
        var postSuccess = Assert.IsType<ToolExecutionResult.Success>(postResult);
        Assert.False(postSuccess.Value.TryGetProperty("targetAgentId", out _));

        // Positive integer minimum=1 enforced on room_read limit.
        var badLimitResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-bad-limit"),
            Name = CollabTools.RoomReadTool,
            Arguments = JsonDocument.Parse($$"""{"room_id":"{{toolRoomId.Value}}","limit":0}""").RootElement,
            Agent = ownerHandle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Failure>(badLimitResult);

        var readSuccess = Assert.IsType<ToolExecutionResult.Success>(await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-read"),
            Name = CollabTools.RoomReadTool,
            Arguments = JsonDocument.Parse($$"""{"room_id":"{{toolRoomId.Value}}","after_seq":0,"limit":10}""").RootElement,
            Agent = ownerHandle.Agent,
            Signal = Ct,
        }));
        var readRow = readSuccess.Value.GetProperty("messages")[0];
        Assert.False(readRow.TryGetProperty("targetAgentId", out _));
        Assert.False(readRow.TryGetProperty("replyToMessageId", out _));

        // ExternalAgent turns are blocked from room_create, room_add_agent, room_member_set, and /room admin commands.
        using (AgentTurnAttribution.Enter(new MessageAttribution(
            new MessagePrincipal(PrincipalKind.Agent, "ext-agent", "Ext"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task)))
        {
            foreach (var (toolName, args) in new[]
            {
                (CollabTools.RoomCreateTool, """{"name":"Blocked"}"""),
                (CollabTools.RoomAddAgentTool, $$"""{"room_id":"{{toolRoomId.Value}}","agent_id":"a1"}"""),
                (CollabTools.RoomMemberSetTool, $$"""{"room_id":"{{toolRoomId.Value}}","principal_id":"p1","role":"Observer"}"""),
            })
            {
                var blocked = await harness.Tools.Execute(new ToolExecutionInput
                {
                    CallId = ToolCallId.Create($"c-block-{toolName}"),
                    Name = toolName,
                    Arguments = JsonDocument.Parse(args).RootElement,
                    Agent = ownerHandle.Agent,
                    Signal = Ct,
                });
                Assert.IsType<ToolExecutionResult.Failure>(blocked);
            }

            Assert.IsType<CommandResult.Error>((await commands.Execute(ownerHandle.Agent, "/room create BlockedCmd", Ct))?.Result);
            Assert.IsType<CommandResult.Error>((await commands.Execute(ownerHandle.Agent, $"/room member-set {toolRoomId.Value} p1 Observer", Ct))?.Result);
            Assert.IsType<CommandResult.Error>((await commands.Execute(ownerHandle.Agent, $"/room add-agent {toolRoomId.Value} a1", Ct))?.Result);
        }

        // Commands use real principal, reject invalid role/numeric strings, and enforce ReadMessagesFor.
        var deniedRead = await commands.Execute(guestHandle.Agent, $"/room read {toolRoomId.Value}", Ct);
        Assert.IsType<CommandResult.Error>(deniedRead?.Result);

        Assert.IsType<CommandResult.Error>((await commands.Execute(ownerHandle.Agent, $"/room member-set {toolRoomId.Value} {guestHandle.Agent.AgentId.Value} 0", Ct))?.Result);
        Assert.IsType<CommandResult.Error>((await commands.Execute(ownerHandle.Agent, $"/room member-set {toolRoomId.Value} {guestHandle.Agent.AgentId.Value} Owner", Ct))?.Result);
        Assert.IsType<CommandResult.Error>((await commands.Execute(ownerHandle.Agent, $"/room read {toolRoomId.Value} not-a-number", Ct))?.Result);

        var grantCmd = await commands.Execute(ownerHandle.Agent, $"/room member-set {toolRoomId.Value} {guestHandle.Agent.AgentId.Value} Observer Guest", Ct);
        Assert.IsType<CommandResult.Success>(grantCmd?.Result);

        var allowedRead = await commands.Execute(guestHandle.Agent, $"/room read {toolRoomId.Value}", Ct);
        Assert.IsType<CommandResult.Success>(allowedRead?.Result);

        var removeCmd = await commands.Execute(ownerHandle.Agent, $"/room member-remove {toolRoomId.Value} {guestHandle.Agent.AgentId.Value}", Ct);
        Assert.IsType<CommandResult.Success>(removeCmd?.Result);
        Assert.IsType<CommandResult.Error>((await commands.Execute(guestHandle.Agent, $"/room read {toolRoomId.Value}", Ct))?.Result);
    }

    [Fact(Timeout = 30000)]
    public async Task Rooms_RejectUnknownSpaceId_ClampCallerTrust_AndPreserveSystemSender()
    {
        var ct = TestContext.Current.CancellationToken;
        using var home = new TempHome();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var ownerDir = Path.Combine(home.Root, "share-validate-owner");
        using var ownerId = HostShareIdentity.LoadOrCreate(ownerDir);
        await using var control = new HostShareControl(ownerDir);

        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("clamped"), ct);
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        harness.Ctx.Provide(IHostShareRoomSpaceAuthority.ServiceName, new HostShareRoomSpaceAuthority(control, clock));
        using var rooms = new CollaborationRoomService(harness.Ctx, clock);
        harness.Track(rooms);

        var owner = new MessagePrincipal(PrincipalKind.Human, ownerId.NodeId, "Owner");
        var missingSpaceErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.CreateRoomAsync("Missing Space Room", owner, spaceId: "space-missing", cancellationToken: ct));
        Assert.Contains("dsharp host share space-create", missingSpaceErr.Message, StringComparison.Ordinal);

        var space = control.Store.CreateSpace(ownerId, "valid-space", clock.GetUtcNow());
        var nonMemberRemote = new MessagePrincipal(PrincipalKind.RemoteUser, "non-member-peer", "NonMember");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.CreateRoomAsync("Unauthorized Remote Room", nonMemberRemote, spaceId: space.SpaceId, cancellationToken: ct));

        var coderId = AgentId.Create("agent-clamp");
        await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                "Clamped",
                AgentId: coderId,
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            ct);
        var room = await rooms.CreateRoomAsync("Trust Room", owner, cancellationToken: ct);
        await rooms.AddAgentAsync(room.Id, owner, coderId, "Clamped", ct);

        // ExternalAgent turn with a Human/Collaborator principal cannot specify target_agent_id or dispatch @mentions.
        var extHuman = new MessagePrincipal(PrincipalKind.Human, "ext-human-1", "ExtHuman");
        await rooms.SetParticipantRoleAsync(room.Id, owner, extHuman, RoomRole.Collaborator, ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(room.Id, extHuman, "blocked target", targetAgentId: coderId, callerTrust: MessageTrustLevel.ExternalAgent, cancellationToken: ct));
        var suppressedMention = await rooms.PostMessageAsync(room.Id, extHuman, "@Clamped ignored mention", callerTrust: MessageTrustLevel.ExternalAgent, cancellationToken: ct);
        Assert.Null(suppressedMention.DispatchStatus);
        Assert.Null(suppressedMention.Message.TargetAgentId);
        using (CollabTools.Apply(harness.Ctx, rooms))
        using (AgentTurnAttribution.Enter(new MessageAttribution(extHuman, MessageTrustLevel.ExternalAgent, AgentMessageIntent.Task)))
        {
            var blockedToolPost = await harness.Tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("c-ext-human-target"),
                Name = CollabTools.RoomPostTool,
                Arguments = JsonDocument.Parse($$"""{"room_id":"{{room.Id.Value}}","body":"blocked via tool","target_agent_id":"{{coderId.Value}}"}""").RootElement,
                Signal = ct,
            });
            Assert.IsType<ToolExecutionResult.Failure>(blockedToolPost);
        }
        Assert.Empty(server.RequestBodies);

        var sysOwner = new MessagePrincipal(PrincipalKind.System, "sys-1", "System");
        var sysRoom = await rooms.CreateRoomAsync("Sys Room", sysOwner, cancellationToken: ct);
        await rooms.AddAgentAsync(sysRoom.Id, sysOwner, coderId, "Clamped", ct);

        var systemMsg = await rooms.PostMessageAsync(
            sysRoom.Id,
            sysOwner,
            "@Clamped announce",
            cancellationToken: ct);
        Assert.Equal(PrincipalKind.System, systemMsg.Message.SenderKind);
        Assert.Equal("sent", systemMsg.DispatchStatus);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 1, ct, timeoutMs: 5000);
        var live = harness.Agents.GetByAgent(coderId)!;
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);

        var sentMsg = await rooms.PostMessageAsync(
            room.Id,
            owner,
            "@Clamped inspect",
            callerTrust: MessageTrustLevel.DelegatedHuman,
            cancellationToken: ct);
        Assert.NotNull(sentMsg.Message);
        Assert.Equal("sent", sentMsg.DispatchStatus);
        await V050TestHelpers.WaitUntilAsync(() => server.RequestBodies.Count >= 2, ct, timeoutMs: 5000);
        await live.WhenIdle().WaitAsync(TimeSpan.FromSeconds(5), ct);

        var envelopes = live.Session.SnapshotEvents()
            .Select(e => e.Data)
            .OfType<AgentEnvelopePayload>()
            .Select(p => p.Envelope)
            .ToList();
        Assert.Equal(2, envelopes.Count);
        Assert.Equal(PrincipalKind.System, envelopes[0].Sender.Kind);
        Assert.Equal(MessageTrustLevel.DelegatedHuman, envelopes[1].TrustLevel);
    }

    [Fact]
    public async Task CollaborationRoomService_ExternalWritesAndConcurrentAppends_NeverMissRoomsOrMessages()
    {
        using var home = new TempHome();
        using var rooms1 = new CollaborationRoomService(home.CreateContext());
        using var rooms2 = new CollaborationRoomService(home.CreateContext());

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var roomA = await rooms1.CreateRoomAsync("room-a", owner, cancellationToken: Ct);
        var roomB = await rooms2.CreateRoomAsync("room-b", owner, cancellationToken: Ct);

        Assert.Contains(rooms1.ListRoomsFor(owner.Id), room => room.Id == roomB.Id);
        Assert.Contains(rooms2.ListRoomsFor(owner.Id), room => room.Id == roomA.Id);

        const int perInstance = 10;
        var post1 = Task.Run(async () =>
        {
            for (var i = 0; i < perInstance; i++)
                await rooms1.PostMessageAsync(roomA.Id, owner, $"r1-{i}", cancellationToken: Ct);
        }, Ct);
        var post2 = Task.Run(async () =>
        {
            for (var i = 0; i < perInstance; i++)
                await rooms2.PostMessageAsync(roomA.Id, owner, $"r2-{i}", cancellationToken: Ct);
        }, Ct);
        await Task.WhenAll(post1, post2);

        var from1 = rooms1.ReadMessagesFor(roomA.Id, owner.Id, limit: 100);
        var from2 = rooms2.ReadMessagesFor(roomA.Id, owner.Id, limit: 100);
        Assert.Equal(perInstance * 2, from1.Count);
        Assert.Equal(perInstance * 2, from2.Count);
    }

    [Fact]
    public async Task CollaborationRoomService_SerializesCrossInstanceReadsAndWrites()
    {
        using var home = new TempHome();
        using var svc1 = new CollaborationRoomService(home.CreateContext());
        using var svc2 = new CollaborationRoomService(home.CreateContext());

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await svc1.CreateRoomAsync("shared-room", owner, cancellationToken: Ct);

        Assert.NotNull(svc2.GetRoom(room.Id));
        Assert.Single(svc2.ListRoomsFor(owner.Id));

        var memberA = new MessagePrincipal(PrincipalKind.RemoteUser, "joiner-a", "A");
        await svc1.SetParticipantRoleAsync(room.Id, owner, memberA, RoomRole.Collaborator, Ct);
        Assert.True(svc2.CanPerform(room.Id, memberA.Id, RoomActions.Post));

        var p1 = svc1.PostMessageAsync(room.Id, owner, "msg-from-1", cancellationToken: Ct);
        var p2 = svc2.PostMessageAsync(room.Id, memberA, "msg-from-2", cancellationToken: Ct);
        await Task.WhenAll(p1, p2);

        var msgs1 = svc1.ReadMessagesFor(room.Id, owner.Id);
        var msgs2 = svc2.ReadMessagesFor(room.Id, memberA.Id);
        Assert.Equal(2, msgs1.Count);
        Assert.Equal(2, msgs2.Count);
        Assert.Equal([1L, 2L], msgs1.Select(m => m.Seq).ToArray());
        Assert.Equal(msgs1.Select(m => m.MessageId), msgs2.Select(m => m.MessageId));
    }

    [Fact]
    public async Task CollaborationRoomService_RoomChangedFiresOutsideLocksAndIsolatesSubscriberErrors()
    {
        using var home = new TempHome();
        using var rooms = new CollaborationRoomService(home.CreateContext());
        var observedEvents = new ConcurrentQueue<RoomId>();
        rooms.RoomChanged += _ => throw new InvalidOperationException("broken subscriber");
        rooms.RoomChanged += roomId =>
        {
            _ = rooms.GetRoom(roomId);
            observedEvents.Enqueue(roomId);
        };

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner", "Owner");
        var created = await rooms.CreateRoomAsync("direct-room", owner, cancellationToken: Ct);
        Assert.Contains(created.Id, observedEvents);
    }

    [Fact]
    public async Task Rooms_ValidateAgentExistenceOnAddAndDegradeSafelyOnCorruptRoomsFile()
    {
        using var home = new TempHome();
        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("ready"), Ct);
        using var harness = new V050AgentRuntimeHarness(home.Root, server.BaseUrl);
        var activeCollabDir = Path.Combine(home.Root, "collab");
        using var rooms = new CollaborationRoomService(harness.Ctx, collabDirectory: activeCollabDir);
        harness.Track(rooms);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("Agent Check Room", owner, cancellationToken: Ct);

        // Missing AgentId is rejected immediately when AddAgentAsync runs with tracked agent stores.
        var missingErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.AddAgentAsync(room.Id, owner, AgentId.Create("agent-does-not-exist"), "Missing", Ct));
        Assert.Contains("agent_spawn", missingErr.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("agent_targets", missingErr.Message, StringComparison.Ordinal);

        // Creating a persistent agent (even before waking) satisfies existence validation.
        var suspendedId = AgentId.Create("agent-suspended-known");
        await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                "SuspendedKnown",
                AgentId: suspendedId,
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            Ct);
        var updated = await rooms.AddAgentAsync(room.Id, owner, suspendedId, "SuspendedKnown", Ct);
        Assert.Contains(updated.Participants, p => p.AgentId == suspendedId);

        // Corrupting rooms.json after startup degrades read and write paths consistently without unhandled JsonException.
        var activeRoomsFile = Path.Combine(activeCollabDir, "rooms.json");
        Assert.True(File.Exists(activeRoomsFile));
        await File.WriteAllTextAsync(activeRoomsFile, "{corrupt-after-start", Ct);
        Assert.Empty(rooms.ListRoomsFor(owner.Id));
        var readErr = Assert.Throws<InvalidOperationException>(() => rooms.ReadMessagesFor(room.Id, owner.Id));
        Assert.Contains("not found", readErr.Message, StringComparison.OrdinalIgnoreCase);
        var postErr = await Assert.ThrowsAsync<InvalidOperationException>(() => rooms.PostMessageAsync(room.Id, owner, "hello", cancellationToken: Ct));
        Assert.Contains("not found", postErr.Message, StringComparison.OrdinalIgnoreCase);

        // Corrupt rooms.json degrades cleanly on startup instead of crashing service/plugin activation.
        using var corruptHome = new TempHome();
        var collabDir = Path.Combine(corruptHome.Root, "collab");
        Directory.CreateDirectory(collabDir);
        await File.WriteAllTextAsync(Path.Combine(collabDir, "rooms.json"), "{corrupt-rooms-json", Ct);

        var corruptCtx = corruptHome.CreateContext();
        using var pluginReg = new Dsh.Collab.Plugin("@deepseek-ai/dsh-collab").Apply(corruptCtx, null);
        var recovered = corruptCtx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false);
        Assert.NotNull(recovered);
        Assert.Empty(recovered.ListRoomsFor(owner.Id));
    }

    [Fact(Timeout = 30000)]
    public async Task RoomCreateTool_ForwardsAllFourRoomPolicyFlagsExplicitly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        using var rooms = new CollaborationRoomService(ctx, collabDirectory: Path.Combine(home.Root, "collab"));
        using var reg = CollabTools.Apply(ctx, rooms);
        var ownerSession = await agents.Create(new CreateAgentOptions(SessionId.Create("policy-owner-session")), ct);
        using var ownerDisposal = ownerSession.Dispose;

        var toolResult = Assert.IsType<ToolExecutionResult.Success>(await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-room-create-flags"),
            Name = CollabTools.RoomCreateTool,
            Arguments = JsonDocument.Parse("""{"name":"explicit-policy-room","allow_collaborator_prompts":false,"allow_collaborator_approvals":true,"allow_observer_read":false,"require_explicit_agent_mention":false}""").RootElement,
            Agent = ownerSession.Agent,
            Signal = ct,
        }));
        var roomId = RoomId.Create(toolResult.Value.GetProperty("roomId").GetString()!);
        var created = rooms.GetRoom(roomId);

        Assert.NotNull(created);
        Assert.False(created.Policy.AllowCollaboratorPrompts);
        Assert.True(created.Policy.AllowCollaboratorApprovals);
        Assert.False(created.Policy.AllowObserverRead);
        Assert.False(created.Policy.RequireExplicitAgentMention);
    }
}
