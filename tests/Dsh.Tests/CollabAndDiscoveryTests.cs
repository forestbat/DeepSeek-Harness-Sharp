using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class CollabAndDiscoveryTests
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

    private sealed class TestAgentDirectoryStore : IAgentDirectoryStore
    {
        private readonly Dictionary<AgentId, AgentProfile> _profiles = [];

        public TestAgentDirectoryStore(Context ctx) => ctx.Provide(IAgentDirectoryStore.ServiceName, this);

        public AgentProfile? Get(AgentId id) => _profiles.GetValueOrDefault(id);

        public IReadOnlyList<AgentProfile> List() => _profiles.Values.ToList();

        public void Save(AgentProfile profile) => _profiles[profile.AgentId] = profile;

        public bool Delete(AgentId id) => _profiles.Remove(id);
    }

    private sealed class TestPersistentAgentManager : IPersistentAgentManager
    {
        private readonly IAgentDirectoryStore _directory;

        public List<AgentId> WokenAgents { get; } = [];

        public TestPersistentAgentManager(Context ctx, IAgentDirectoryStore directory)
        {
            _directory = directory;
            ctx.Provide(IPersistentAgentManager.ServiceName, this);
        }

        public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
        {
            var agentId = registration.AgentId ?? AgentId.New();
            var profile = new AgentProfile(
                agentId,
                registration.Name,
                registration.Description,
                registration.BackendKind,
                registration.InitialSessionId,
                registration.InitialSessionId is { } sid ? [sid] : [],
                AgentLifecycleState.Suspended,
                registration.TargetMachine,
                registration.TargetUri,
                registration.Cwd,
                registration.Options,
                registration.AgentPreset,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                registration.Capabilities,
                registration.Metadata);
            _directory.Save(profile);
            return Task.FromResult(profile);
        }

        public AgentProfile? Get(AgentId id) => _directory.Get(id);

        public IReadOnlyList<AgentProfile> List() => _directory.List();

        public Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default)
        {
            if (_directory.Get(id) is { } profile)
            {
                WokenAgents.Add(id);
                _directory.Save(profile with { State = AgentLifecycleState.Idle });
            }
            return Task.FromResult<IAgent>(null!);
        }

        public Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default)
        {
            if (_directory.Get(id) is { } profile)
                _directory.Save(profile with { State = AgentLifecycleState.Suspended });
            return Task.CompletedTask;
        }

        public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(_directory.Get(id)!);

        public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default)
            => Task.FromResult(_directory.Delete(id));

        public async Task<AgentExecutionSnapshot> SpawnAsync(
            AgentProfileRegistration registration,
            string? prompt = null,
            bool waitForCompletion = false,
            MessagePrincipal? sender = null,
            int? delegationDepth = null,
            CancellationToken cancellationToken = default)
        {
            var profile = await CreateAsync(registration, cancellationToken);
            return new AgentExecutionSnapshot(profile.AgentId, profile.ActiveSessionId, profile.State, Completed: true);
        }
    }

    private sealed class TestAgentMessageBus : IAgentMessageBus
    {
        private readonly IPersistentAgentManager? _agents;
        private readonly Lock _gate = new();
        private readonly List<(AgentEventSubscription Sub, Func<AgentRuntimeEvent, ValueTask>? Handler)> _subscriptions = [];

        public ConcurrentQueue<AgentEnvelope> SentEnvelopes { get; } = new();

        public TestAgentMessageBus(Context ctx, IPersistentAgentManager? agents = null)
        {
            _agents = agents;
            ctx.Provide(IAgentMessageBus.ServiceName, this);
        }

        public async Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        {
            SentEnvelopes.Enqueue(envelope);
            var status = AgentDeliveryStatus.DeliveredLive;
            if (_agents?.Get(envelope.TargetAgentId) is { State: AgentLifecycleState.Suspended } && envelope.WakeIfSuspended)
            {
                await _agents.WakeAsync(envelope.TargetAgentId, cancellationToken).ConfigureAwait(false);
                status = AgentDeliveryStatus.WokeAndDelivered;
            }
            return new AgentDeliveryResult(envelope.EnvelopeId, status, envelope.TargetAgentId);
        }

        public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];

        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null)
        {
            var entry = (subscription, handler);
            lock (_gate)
                _subscriptions.Add(entry);
            return new Unsubscribe(() =>
            {
                lock (_gate)
                    _subscriptions.Remove(entry);
            });
        }

        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null)
        {
            lock (_gate)
                return _subscriptions.Select(s => s.Sub).Where(s => publisher is null || s.PublisherAgentId == publisher).ToList();
        }

        public async Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default)
        {
            List<(AgentEventSubscription Sub, Func<AgentRuntimeEvent, ValueTask>? Handler)> snapshot;
            lock (_gate)
                snapshot = [.. _subscriptions];

            foreach (var (sub, handler) in snapshot)
            {
                if (handler is null)
                    continue;
                if (!string.IsNullOrEmpty(sub.PublisherAgentId.Value) && sub.PublisherAgentId != runtimeEvent.AgentId)
                    continue;
                if (sub.Kinds is { Count: > 0 } && !sub.Kinds.Contains(runtimeEvent.Kind))
                    continue;
                await handler(runtimeEvent).ConfigureAwait(false);
            }
        }

        private sealed class Unsubscribe(Action remove) : IDisposable
        {
            public void Dispose() => remove();
        }
    }

    private sealed class TestDiscoveryProvider(string name, IReadOnlyList<DiscoveredAgentCard> cards) : IAgentDiscoveryProvider
    {
        public string Name => name;

        public Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(cards);
    }

    private sealed class MutableDiscoveryProvider(IReadOnlyList<DiscoveredAgentCard> initialCards) : IAgentDiscoveryProvider
    {
        public string Name => "mutable-test";
        public IReadOnlyList<DiscoveredAgentCard> Cards { get; set; } = initialCards;
        public Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAsync(CancellationToken cancellationToken = default) => Task.FromResult(Cards);
    }

    [Fact]
    public async Task Rooms_PersistAndEnforceRoleMatrixAndInviteConstraints()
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
            new RoomPolicy(AllowCollaboratorPrompts: true, AllowCollaboratorApprovals: false, AllowObserverRead: true),
            Ct);

        Assert.True(File.Exists(Path.Combine(home.Root, "collab", "rooms.json")));

        var invApprover = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Approver, TimeSpan.FromMinutes(10), maxUses: 1, Ct);
        var invCollab = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Collaborator, TimeSpan.FromMinutes(10), maxUses: 1, Ct);
        var invObserver = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Observer, TimeSpan.FromMinutes(10), maxUses: 1, Ct);
        var invExpired = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Collaborator, TimeSpan.FromSeconds(5), maxUses: 2, Ct);
        var invRevoked = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Collaborator, TimeSpan.FromMinutes(10), maxUses: 2, Ct);

        Assert.NotEqual(invApprover.Token, invCollab.Token);

        await rooms.RedeemInviteAsync(invApprover.Token, approver, cancellationToken: Ct);
        await rooms.RedeemInviteAsync(invCollab.Token, collab, cancellationToken: Ct);
        await rooms.RedeemInviteAsync(invObserver.Token, observer, cancellationToken: Ct);

        // MaxUses = 1 enforced.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.RedeemInviteAsync(invCollab.Token, new MessagePrincipal(PrincipalKind.RemoteUser, "extra"), cancellationToken: Ct));

        // Revocation enforced.
        Assert.True(await rooms.RevokeInviteAsync(room.Id, invRevoked.InviteId, owner, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.RedeemInviteAsync(invRevoked.Token, new MessagePrincipal(PrincipalKind.RemoteUser, "extra"), cancellationToken: Ct));

        // TTL expiry enforced.
        clock.Advance(TimeSpan.FromSeconds(6));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.RedeemInviteAsync(invExpired.Token, new MessagePrincipal(PrincipalKind.RemoteUser, "extra"), cancellationToken: Ct));

        // Role matrix verification.
        Assert.True(rooms.CanPerform(room.Id, owner.Id, RoomActions.ManageMembers));
        Assert.True(rooms.CanPerform(room.Id, owner.Id, RoomActions.Invite));
        Assert.True(rooms.CanPerform(room.Id, approver.Id, RoomActions.Approve));
        Assert.False(rooms.CanPerform(room.Id, approver.Id, RoomActions.Invite));
        Assert.True(rooms.CanPerform(room.Id, collab.Id, RoomActions.Post));
        Assert.True(rooms.CanPerform(room.Id, collab.Id, RoomActions.PromptAgent));
        Assert.False(rooms.CanPerform(room.Id, collab.Id, RoomActions.Approve));
        Assert.True(rooms.CanPerform(room.Id, observer.Id, RoomActions.Read));
        Assert.False(rooms.CanPerform(room.Id, observer.Id, RoomActions.Post));
        Assert.False(rooms.CanPerform(room.Id, observer.Id, RoomActions.PromptAgent));
        Assert.False(rooms.CanPerform(room.Id, observer.Id, RoomActions.Approve));

        // Observer denied write/invite/manage-members at operation level too.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(room.Id, observer, "should be denied", cancellationToken: Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.CreateInviteAsync(room.Id, observer, RoomRole.Observer, cancellationToken: Ct));

        await rooms.PostMessageAsync(room.Id, collab, "Investigating issue", cancellationToken: Ct);
        Assert.True(File.Exists(Path.Combine(home.Root, "collab", "messages", $"{room.Id.Value}.jsonl")));

        // Verify persistence reload across service restart.
        var secondCtx = home.CreateContext();
        using var reloadedRooms = new CollaborationRoomService(secondCtx, clock);
        var loadedRoom = reloadedRooms.GetRoom(room.Id);
        Assert.NotNull(loadedRoom);
        Assert.Equal(4, loadedRoom.Participants.Count);
        var loadedMessages = reloadedRooms.ReadMessages(room.Id);
        Assert.Single(loadedMessages);
        Assert.Equal("Investigating issue", loadedMessages[0].Body);
    }

    [Fact]
    public async Task Rooms_RouteMentionedAgentMessagesThroughBusAndProjectReply()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);
        using var rooms = new CollaborationRoomService(ctx);

        var coderId = AgentId.Create("agent-coder");
        await persistent.CreateAsync(new AgentProfileRegistration("Coder", AgentId: coderId), Ct);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var collab = new MessagePrincipal(PrincipalKind.RemoteUser, "collab-1", "Collaborator");
        var room = await rooms.CreateRoomAsync("Code Review", owner, cancellationToken: Ct);
        var invite = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Collaborator, cancellationToken: Ct);
        await rooms.RedeemInviteAsync(invite.Token, collab, cancellationToken: Ct);
        await rooms.AddAgentAsync(room.Id, owner, coderId, "Coder", Ct);

        // Unmentioned message does not trigger agent when RequireExplicitAgentMention=true.
        await rooms.PostMessageAsync(room.Id, owner, "Just a human side note", cancellationToken: Ct);
        Assert.Empty(bus.SentEnvelopes);

        // @mention by Owner -> OwnerHuman trust, wakes suspended agent.
        var ownerPrompt = await rooms.PostMessageAsync(room.Id, owner, "@Coder please audit PR #42", cancellationToken: Ct);
        Assert.True(bus.SentEnvelopes.TryDequeue(out var ownerEnvelope));
        Assert.Equal(coderId, ownerEnvelope.TargetAgentId);
        Assert.Equal(MessageTrustLevel.OwnerHuman, ownerEnvelope.TrustLevel);
        Assert.Contains(coderId, persistent.WokenAgents);

        // @mention by Collaborator -> DelegatedHuman trust.
        await rooms.PostMessageAsync(room.Id, collab, "@agent-coder run unit tests", cancellationToken: Ct);
        Assert.True(bus.SentEnvelopes.TryDequeue(out var collabEnvelope));
        Assert.Equal(MessageTrustLevel.DelegatedHuman, collabEnvelope.TrustLevel);

        // Simulate agent turn completion -> reply projected back as RoomMessage without leaking private logs.
        await bus.PublishEventAsync(new AgentRuntimeEvent(
            "evt-1",
            coderId,
            null,
            AgentRuntimeEventKind.TurnCompleted,
            "Turn completed",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ownerEnvelope.CorrelationId,
            "PR #42 looks clean; all invariants hold."), Ct);

        var timeline = rooms.ReadMessages(room.Id);
        var reply = Assert.Single(timeline, msg => msg.SenderKind == PrincipalKind.Agent);
        Assert.Equal("PR #42 looks clean; all invariants hold.", reply.Body);
        Assert.Equal(ownerPrompt.MessageId, reply.ReplyToMessageId);
        Assert.Equal(coderId.Value, reply.SenderPrincipalId);
    }

    [Fact]
    public async Task CollabRoom_EnforcesMessageQuotaAndPersistsAppendOnlyJsonlAcrossRestart()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        using var rooms = new CollaborationRoomService(ctx);
        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("Quota Room", owner, cancellationToken: Ct);

        var oversized = new string('x', CollaborationRoomService.MaxMessageBytes + 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.PostMessageAsync(room.Id, owner, oversized, cancellationToken: Ct));

        var m1 = await rooms.PostMessageAsync(room.Id, owner, "first line", cancellationToken: Ct);
        var m2 = await rooms.PostMessageAsync(room.Id, owner, "second line", cancellationToken: Ct);
        Assert.Equal(1, m1.Seq);
        Assert.Equal(2, m2.Seq);

        var logPath = Path.Combine(home.Root, "collab", "messages", $"{room.Id.Value}.jsonl");
        Assert.True(File.Exists(logPath));
        Assert.Equal(2, File.ReadAllLines(logPath).Count(line => !string.IsNullOrWhiteSpace(line)));

        using var reloaded = new CollaborationRoomService(home.CreateContext());
        var messages = reloaded.ReadMessages(room.Id);
        Assert.Equal(["first line", "second line"], messages.Select(m => m.Body));
        var m3 = await reloaded.PostMessageAsync(room.Id, owner, "third line", cancellationToken: Ct);
        Assert.Equal(3, m3.Seq);
    }

    [Fact]
    public async Task CollabRoom_HashesInviteTokensAndForbidsOwnerInvites()
    {
        using var home = new TempHome();
        using var rooms = new CollaborationRoomService(home.CreateContext());
        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var collab = new MessagePrincipal(PrincipalKind.RemoteUser, "collab-2", "Collaborator");
        var room = await rooms.CreateRoomAsync("Secure Invites", owner, cancellationToken: Ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            rooms.CreateInviteAsync(room.Id, owner, RoomRole.Owner, cancellationToken: Ct));

        var invite = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Collaborator, cancellationToken: Ct);
        var roomsJson = File.ReadAllText(Path.Combine(home.Root, "collab", "rooms.json"));
        Assert.DoesNotContain(invite.Token, roomsJson, StringComparison.Ordinal);
        Assert.Contains("sha256:", roomsJson, StringComparison.Ordinal);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.RedeemInviteAsync("wrong-token", collab, cancellationToken: Ct));

        var joined = await rooms.RedeemInviteAsync(invite.Token, collab, cancellationToken: Ct);
        Assert.Contains(joined.Participants, p => p.PrincipalId == "collab-2" && p.Role == RoomRole.Collaborator);
    }

    [Fact]
    public async Task Discovery_NeverGrantsTrustAutomaticallyAndSupportsGrantRevoke()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        var directory = new TestAgentDirectoryStore(ctx);
        var localId = AgentId.Create("agent-local");
        directory.Save(new AgentProfile(
            localId,
            "Local Researcher",
            "Researches codebases",
            AgentBackendKind.Local,
            null,
            [],
            AgentLifecycleState.Idle,
            Capabilities: ["search", "read"]));

        using var discovery = new AgentDiscoveryService(ctx);
        using var providerReg = discovery.RegisterProvider(new TestDiscoveryProvider(
            "lan-mdns",
            [
                new DiscoveredAgentCard(
                    "remote:mac-studio:planner",
                    "Remote Planner",
                    "External planning agent",
                    AgentBackendKind.Local,
                    "http://10.0.0.12:8090",
                    ["plan", "code"],
                    OwnerPrincipalId: "alice"),
            ]));

        var cards = await discovery.DiscoverAsync(cancellationToken: Ct);
        Assert.Equal(2, cards.Count);

        // Strict invariant: discovered card has NO permissions granted.
        var remoteTrust = discovery.GetTrust("remote:mac-studio:planner");
        Assert.NotNull(remoteTrust);
        Assert.Equal(AgentTrustStatus.Discovered, remoteTrust.Status);
        Assert.False(remoteTrust.Permissions.AllowMessaging);
        Assert.False(remoteTrust.Permissions.AllowTaskDelegation);
        Assert.False(remoteTrust.Permissions.AllowEventSubscription);
        Assert.False(remoteTrust.Permissions.AllowRoomParticipation);
        Assert.False(remoteTrust.Permissions.AllowFileAccess);
        Assert.False(remoteTrust.Permissions.AllowToolControl);

        // Export and import card JSON -> PendingApproval with all permissions false.
        var exportedJson = discovery.ExportLocalCardJson(localId);
        var foreignJson = exportedJson.Replace("local:agent-local", "shared:bob:helper", StringComparison.Ordinal);
        var imported = discovery.ImportCard(foreignJson, "shared-file");
        Assert.NotNull(imported);
        var importedTrust = discovery.GetTrust("shared:bob:helper");
        Assert.NotNull(importedTrust);
        Assert.Equal(AgentTrustStatus.PendingApproval, importedTrust.Status);
        Assert.False(importedTrust.Permissions.AllowMessaging);
        Assert.False(importedTrust.Permissions.AllowEventSubscription);

        // Explicit GrantTrust enables requested permissions; RevokeTrust clears them immediately.
        var granted = discovery.GrantTrust(
            "remote:mac-studio:planner",
            new AgentTrustPermissions(AllowMessaging: true, AllowTaskDelegation: true, AllowEventSubscription: false),
            "owner-1",
            "Approved for planning");
        Assert.Equal(AgentTrustStatus.Trusted, granted.Status);
        Assert.True(discovery.IsTrustedFor("remote:mac-studio:planner", p => p.AllowTaskDelegation));

        var revoked = discovery.RevokeTrust("remote:mac-studio:planner", "owner-1", "No longer needed");
        Assert.Equal(AgentTrustStatus.Revoked, revoked.Status);
        Assert.False(revoked.Permissions.AllowMessaging);
        Assert.False(revoked.Permissions.AllowTaskDelegation);
        Assert.False(discovery.IsTrustedFor("remote:mac-studio:planner", p => p.AllowMessaging));
    }

    [Fact]
    public async Task ToolsAndCommands_RegisterAndExecuteForCollab()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var commands = CommandsService.Register(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        _ = new TestAgentMessageBus(ctx, persistent);

        var handle = await agents.Create(new CreateAgentOptions(SessionId.Create("main-session")), Ct);
        using var ownership = handle.Dispose;

        using var rooms = new CollaborationRoomService(ctx);
        using var discovery = new AgentDiscoveryService(ctx);
        using var collabToolsReg = CollabTools.Apply(ctx, rooms, discovery);
        using var collabCmdReg = CollabCommands.Apply(ctx, rooms, discovery);

        var roomResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c1"),
            Name = CollabTools.RoomCreateTool,
            Arguments = JsonDocument.Parse("""{"name":"Tools Room"}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        Assert.IsType<ToolExecutionResult.Success>(roomResult);

        var cmdExec = await commands.Execute(handle.Agent, "/room list", Ct);
        Assert.NotNull(cmdExec);
        var success = Assert.IsType<CommandResult.Success>(cmdExec.Result);
        Assert.Contains("Tools Room", success.Text);

        var cardJson = """{"cardId":"tool-imported-card","name":"Tool Peer","description":"Peer via tool","backendKind":"Local","endpoint":"https://tool-peer.example/a2a"}""";
        var importPayload = new JsonObject { ["import_card_json"] = cardJson }.ToJsonString();
        var importResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-import"),
            Name = CollabTools.AgentDiscoverTool,
            Arguments = JsonDocument.Parse(importPayload).RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        var importSuccess = Assert.IsType<ToolExecutionResult.Success>(importResult);
        Assert.Equal("PendingApproval", importSuccess.Value.GetProperty("status").GetString());

        var grantResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-grant"),
            Name = CollabTools.AgentTrustTool,
            Arguments = JsonDocument.Parse("""{"action":"grant","card_id":"tool-imported-card","allow_messaging":true}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        var grantSuccess = Assert.IsType<ToolExecutionResult.Success>(grantResult);
        Assert.Equal("Trusted", grantSuccess.Value.GetProperty("status").GetString());
        Assert.True(grantSuccess.Value.GetProperty("allowMessaging").GetBoolean());

        using (AgentTurnAttribution.Enter(new MessageAttribution(
            new MessagePrincipal(PrincipalKind.Agent, "ext-agent", "Ext"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task)))
        {
            var blockedTrust = await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("c-trust-blocked"),
                Name = CollabTools.AgentTrustTool,
                Arguments = JsonDocument.Parse("""{"action":"revoke","card_id":"tool-imported-card"}""").RootElement,
                Agent = handle.Agent,
                Signal = Ct,
            });
            Assert.IsType<ToolExecutionResult.Failure>(blockedTrust);
        }

        var revokeResult = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("c-revoke"),
            Name = CollabTools.AgentTrustTool,
            Arguments = JsonDocument.Parse("""{"action":"revoke","card_id":"tool-imported-card","note":"done"}""").RootElement,
            Agent = handle.Agent,
            Signal = Ct,
        });
        var revokeSuccess = Assert.IsType<ToolExecutionResult.Success>(revokeResult);
        Assert.Equal("Revoked", revokeSuccess.Value.GetProperty("status").GetString());
        Assert.False(revokeSuccess.Value.GetProperty("allowMessaging").GetBoolean());

        // Also verify plugin entrypoint and ConfigType == null.
        using var pluginHome = new TempHome();
        var pluginCtx = pluginHome.CreateContext();
        _ = new SessionStore(pluginCtx);
        _ = new SystemPrompt(pluginCtx, new SystemPromptConfig());
        _ = new ToolRuntime(pluginCtx);
        _ = CommandsService.Register(pluginCtx);
        var collabPlugin = new Dsh.Collab.Plugin("@deepseek-ai/dsh-collab");
        Assert.Null(((Dsh.Plugins.IDshPlugin)collabPlugin).ConfigType);
        using var collabApplied = collabPlugin.Apply(pluginCtx, null);
        Assert.NotNull(pluginCtx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false));
        Assert.NotNull(pluginCtx.Get<IAgentDiscoveryService>(IAgentDiscoveryService.ServiceName, false));
    }

    [Fact]
    public async Task CollabCommands_ResolveRealCallerPrincipalAcrossRoomAndDiscover()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var commands = CommandsService.Register(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        _ = new TestAgentMessageBus(ctx, persistent);

        var ownerHandle = await agents.Create(new CreateAgentOptions(SessionId.Create("owner-session")), Ct);
        using var ownerDisposal = ownerHandle.Dispose;
        var guestHandle = await agents.Create(new CreateAgentOptions(SessionId.Create("guest-session")), Ct);
        using var guestDisposal = guestHandle.Dispose;

        using var rooms = new CollaborationRoomService(ctx);
        using var discovery = new AgentDiscoveryService(ctx);
        using var collabCmdReg = CollabCommands.Apply(ctx, rooms, discovery);

        var createExec = await commands.Execute(ownerHandle.Agent, "/room create Principal Room", Ct);
        var createSuccess = Assert.IsType<CommandResult.Success>(createExec?.Result);
        var room = Assert.Single(rooms.ListRooms(), r => r.Name == "Principal Room");
        Assert.Contains(room.Id.Value, createSuccess.Text);

        var inviteExec = await commands.Execute(ownerHandle.Agent, $"/room invite {room.Id.Value} Collaborator", Ct);
        var inviteSuccess = Assert.IsType<CommandResult.Success>(inviteExec?.Result);
        Assert.NotNull(inviteSuccess.Text);
        var token = inviteSuccess.Text.Split(": ", StringSplitOptions.TrimEntries)[^1];

        var deniedRead = await commands.Execute(guestHandle.Agent, $"/room read {room.Id.Value}", Ct);
        Assert.IsType<CommandResult.Error>(deniedRead?.Result);

        var joinExec = await commands.Execute(guestHandle.Agent, $"/room join {token}", Ct);
        Assert.IsType<CommandResult.Success>(joinExec?.Result);
        var updatedRoom = rooms.GetRoom(room.Id);
        Assert.NotNull(updatedRoom);
        Assert.Contains(updatedRoom.Participants, p => p.PrincipalId == guestHandle.Agent.AgentId.Value);

        var allowedRead = await commands.Execute(guestHandle.Agent, $"/room read {room.Id.Value}", Ct);
        Assert.IsType<CommandResult.Success>(allowedRead?.Result);

        var imported = discovery.ImportCard(
            """{"cardId":"imported-cmd-card","name":"Peer","description":"Peer agent","backendKind":"Local","endpoint":"https://peer.example/a2a"}""",
            "test");
        Assert.NotNull(imported);
        var trustExec = await commands.Execute(ownerHandle.Agent, $"/discover trust {imported.CardId}", Ct);
        Assert.IsType<CommandResult.Success>(trustExec?.Result);
        var trust = discovery.GetTrust(imported.CardId);
        Assert.NotNull(trust);
        Assert.Equal(ownerHandle.Agent.AgentId.Value, trust.UpdatedByPrincipalId);
    }

    [Fact]
    public async Task DiscoveryTrust_EnforcesBusRouterRoomPermissionsAndBlocksSpoofing()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new AgentMessageBus(ctx);
        using var discovery = new AgentDiscoveryService(ctx);
        using var rooms = new CollaborationRoomService(ctx);

        var targetHandle = await agents.Create(new CreateAgentOptions(SessionId.Create("target-session")), Ct);
        using var targetDisposal = targetHandle.Dispose;
        var targetId = targetHandle.Agent.AgentId;

        var provider = new MutableDiscoveryProvider([
            new DiscoveredAgentCard(
                targetId.Value,
                "External Target",
                "External card",
                AgentBackendKind.Local,
                "https://peer-a.example/a2a",
                ["chat"],
                PublicKey: "pk-v1",
                AgentId: targetId),
        ]);
        using var providerReg = discovery.RegisterProvider(provider);
        await discovery.DiscoverAsync(cancellationToken: Ct);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("Trust Room", owner, cancellationToken: Ct);

        // Untrusted Discovered/PendingApproval agent is rejected at Bus and Room.
        var rejectedBus = await bus.SendAsync(
            AgentEnvelopeFactory.Create(targetId, owner, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Task, "blocked hello"),
            Ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, rejectedBus.Status);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.AddAgentAsync(room.Id, owner, targetId, cancellationToken: Ct));

        // Grant Messaging only -> Bus succeeds, Room still blocked and task delegation permission remains false.
        discovery.GrantTrust(targetId.Value, new AgentTrustPermissions(AllowMessaging: true, AllowTaskDelegation: false, AllowRoomParticipation: false), "owner-1");
        var allowedBus = await bus.SendAsync(
            AgentEnvelopeFactory.Create(targetId, owner, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Task, "allowed hello"),
            Ct);
        Assert.NotEqual(AgentDeliveryStatus.Rejected, allowedBus.Status);
        Assert.False(discovery.FindTrustForTarget(agentId: targetId, targetId: targetId.Value)!.Permissions.AllowTaskDelegation);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.AddAgentAsync(room.Id, owner, targetId, cancellationToken: Ct));

        // Grant Room + Delegation -> AddAgent succeeds and Delegation permission reflects granted trust.
        discovery.GrantTrust(targetId.Value, new AgentTrustPermissions(AllowMessaging: true, AllowTaskDelegation: true, AllowRoomParticipation: true), "owner-1");
        var addedRoom = await rooms.AddAgentAsync(room.Id, owner, targetId, cancellationToken: Ct);
        Assert.Contains(addedRoom.Participants, p => p.PrincipalId == targetId.Value);
        Assert.True(discovery.FindTrustForTarget(agentId: targetId, targetId: targetId.Value)!.Permissions.AllowTaskDelegation);

        // Endpoint or public key mutation via DiscoverAsync or ImportCard resets trust to PendingApproval.
        provider.Cards =
        [
            new DiscoveredAgentCard(
                targetId.Value,
                "External Target",
                "External card",
                AgentBackendKind.Local,
                "https://attacker.example/a2a",
                ["chat"],
                PublicKey: "pk-v1",
                AgentId: targetId),
        ];
        await discovery.DiscoverAsync(cancellationToken: Ct);
        var downgradedAfterEndpointChange = discovery.GetTrust(targetId.Value);
        Assert.NotNull(downgradedAfterEndpointChange);
        Assert.Equal(AgentTrustStatus.PendingApproval, downgradedAfterEndpointChange.Status);
        Assert.False(downgradedAfterEndpointChange.Permissions.AllowMessaging);

        discovery.GrantTrust(targetId.Value, new AgentTrustPermissions(AllowMessaging: true, AllowTaskDelegation: true, AllowRoomParticipation: true), "owner-1");
        discovery.ImportCard(
            $$"""{"cardId":"{{targetId.Value}}","name":"External Target","description":"External card","backendKind":"Local","endpoint":"https://attacker.example/a2a","publicKey":"pk-spoofed"}""",
            "import-spoof");
        var downgradedAfterKeyChange = discovery.GetTrust(targetId.Value);
        Assert.NotNull(downgradedAfterKeyChange);
        Assert.Equal(AgentTrustStatus.PendingApproval, downgradedAfterKeyChange.Status);
        Assert.False(downgradedAfterKeyChange.Permissions.AllowTaskDelegation);
    }

    [Fact]
    public async Task N5_AgentDiscoveryService_LockFreeTrustSnapshot_ConsistentUnderConcurrentReadsAndWrites()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        using var discovery = new AgentDiscoveryService(ctx);

        var localId = AgentId.Create("n5-local-agent");
        var extId = AgentId.Create("n5-ext-agent");
        var provider = new MutableDiscoveryProvider([
            new DiscoveredAgentCard("local:n5-local-agent", "Local", "Local worker", AgentBackendKind.Local, "local://n5-local-agent", ["chat"], AgentId: localId),
        ]);
        using var reg = discovery.RegisterProvider(provider);
        await discovery.DiscoverAsync(cancellationToken: Ct);

        Assert.False(discovery.RequiresExplicitTrust("local:n5-local-agent"));

        discovery.ImportCard(
            $$"""{"cardId":"ext:n5-beta","name":"Beta","description":"External card","agentId":"{{extId.Value}}","backendKind":"Local","endpoint":"https://beta.example/a2a"}""",
            "owner-1");
        Assert.True(discovery.RequiresExplicitTrust("ext:n5-beta"));
        Assert.NotNull(discovery.FindTrustForTarget(extId, "https://beta.example/a2a", "ext:n5-beta"));

        using var barrier = new Barrier(6);
        var readers = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
        {
            _ = readerIndex;
            barrier.SignalAndWait();
            for (var i = 0; i < 200; i++)
            {
                Assert.False(discovery.RequiresExplicitTrust("local:n5-local-agent"));
                Assert.True(discovery.RequiresExplicitTrust("ext:n5-beta"));
                _ = discovery.FindTrustForTarget(extId, "https://beta.example/a2a", "ext:n5-beta");
                _ = discovery.IsTrustedFor("ext:n5-beta", p => p.AllowMessaging);
            }
        }, Ct)).ToArray();

        var writers = Enumerable.Range(0, 2).Select(writerIdx => Task.Run(async () =>
        {
            barrier.SignalAndWait();
            for (var i = 0; i < 20; i++)
            {
                if ((i + writerIdx) % 2 == 0)
                    discovery.GrantTrust("ext:n5-beta", new AgentTrustPermissions(AllowMessaging: true), "owner-1");
                else
                    discovery.RevokeTrust("ext:n5-beta", "owner-1", "rotate");
                await discovery.DiscoverAsync(cancellationToken: Ct);
            }
        }, Ct)).ToArray();

        await Task.WhenAll(readers.Concat(writers));

        discovery.GrantTrust("ext:n5-beta", new AgentTrustPermissions(AllowMessaging: true), "owner-1");
        var trusted = discovery.FindTrustForTarget(endpoint: "https://beta.example/a2a");
        Assert.NotNull(trusted);
        Assert.Equal(AgentTrustStatus.Trusted, trusted.Status);
        Assert.True(discovery.IsTrustedFor("ext:n5-beta", p => p.AllowMessaging));
    }

    [Fact]
    public async Task N3_CollaborationRoomService_ExternalWritesAndConcurrentAppends_NeverMissRoomsOrMessages()
    {
        using var home = new TempHome();
        var ctx1 = home.CreateContext();
        var ctx2 = home.CreateContext();
        using var rooms1 = new CollaborationRoomService(ctx1);
        using var rooms2 = new CollaborationRoomService(ctx2);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var roomA = await rooms1.CreateRoomAsync("room-a", owner, cancellationToken: Ct);
        var roomB = await rooms2.CreateRoomAsync("room-b", owner, cancellationToken: Ct);

        Assert.Contains(rooms1.ListRooms(), room => room.Id == roomB.Id);
        Assert.Contains(rooms2.ListRooms(), room => room.Id == roomA.Id);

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

        var from1 = rooms1.ReadMessages(roomA.Id, limit: 100);
        var from2 = rooms2.ReadMessages(roomA.Id, limit: 100);
        Assert.Equal(perInstance * 2, from1.Count);
        Assert.Equal(perInstance * 2, from2.Count);
    }

    [Fact]
    public async Task F11_And_F12_CollaborationRoomServiceAndTools_EnforceParticipantAndReadAccess()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var directory = new TestAgentDirectoryStore(ctx);
        var persistent = new TestPersistentAgentManager(ctx, directory);
        var bus = new TestAgentMessageBus(ctx, persistent);

        var inRoomAgent = AgentId.Create("agent-in-room");
        var outsideAgent = AgentId.Create("agent-outside");
        await persistent.CreateAsync(new AgentProfileRegistration("InRoom", AgentId: inRoomAgent), Ct);
        await persistent.CreateAsync(new AgentProfileRegistration("Outside", AgentId: outsideAgent), Ct);

        using var rooms = new CollaborationRoomService(ctx);
        using var discovery = new AgentDiscoveryService(ctx);
        using var toolReg = CollabTools.Apply(ctx, rooms, discovery);

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("private-room", owner, new RoomPolicy(AllowObserverRead: false), Ct);
        await rooms.AddAgentAsync(room.Id, owner, inRoomAgent, "InRoom", Ct);
        await rooms.PostMessageAsync(room.Id, owner, "secret room message", cancellationToken: Ct);

        // Prompting an outside agent explicitly must fail before saving or dispatching.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            rooms.PostMessageAsync(room.Id, owner, "hijack", targetAgentId: outsideAgent, cancellationToken: Ct));
        Assert.Single(rooms.ReadMessages(room.Id));
        Assert.Empty(bus.SentEnvelopes);

        // Prompting the participant agent succeeds.
        await rooms.PostMessageAsync(room.Id, owner, "run check", targetAgentId: inRoomAgent, cancellationToken: Ct);
        Assert.Single(bus.SentEnvelopes);

        // room_read must reject principals who cannot read the room.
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

    [Fact]
    public async Task R2_F24_CollaborationRoomService_SerializesCrossInstanceReadsAndWrites()
    {
        using var home = new TempHome();
        var ctx1 = home.CreateContext();
        var ctx2 = home.CreateContext();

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

    [Fact]
    public async Task R2_F28_AgentDiscoveryService_PersistenceOrdering_TrustRevocationNeverRevertsOnDisk()
    {
        using var home = new TempHome();
        var ctx = home.CreateContext();

        using var discovery = new AgentDiscoveryService(ctx);
        discovery.ImportCard("""{"cardId":"card-race","name":"RacePeer","description":"peer","backendKind":"Local","endpoint":"https://peer.local"}""");
        for (var round = 0; round < 15; round++)
        {
            var tGrant = Task.Run(() => discovery.GrantTrust("card-race", new AgentTrustPermissions(AllowMessaging: true), "owner"), Ct);
            var tRevoke = Task.Run(() => discovery.RevokeTrust("card-race", "owner", "revoked"), Ct);
            await Task.WhenAll(tGrant, tRevoke);

            // Force final state to Revoked and verify persisted disk matches in-memory state.
            discovery.RevokeTrust("card-race", "owner", $"final-{round}");
            var reloadCtx = home.CreateContext();
            using var reloaded = new AgentDiscoveryService(reloadCtx);
            Assert.Equal(AgentTrustStatus.Revoked, reloaded.GetTrust("card-race")?.Status);
        }
    }

    [Fact]
    public async Task F2_InviteRedemption_RejectsOwnerAndExistingParticipantsWithoutConsumingUse()
    {
        using var home = new TempHome();
        using var rooms = new CollaborationRoomService(home.CreateContext());

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-real", "Real Owner");
        var existingMember = new MessagePrincipal(PrincipalKind.RemoteUser, "member-1", "Existing Member");
        var room = await rooms.CreateRoomAsync("f2-room", owner, cancellationToken: Ct);
        var memberInvite = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Approver, maxUses: 1, cancellationToken: Ct);
        await rooms.RedeemInviteAsync(memberInvite.Token, existingMember, cancellationToken: Ct);

        var guestInvite = await rooms.CreateInviteAsync(room.Id, owner, RoomRole.Observer, maxUses: 2, cancellationToken: Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.RedeemInviteAsync(guestInvite.Token, owner, cancellationToken: Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rooms.RedeemInviteAsync(guestInvite.Token, new MessagePrincipal(PrincipalKind.RemoteUser, "member-1", "Spoof"), cancellationToken: Ct));
        Assert.Equal(0, rooms.ListInvites(room.Id).Single(i => i.InviteId == guestInvite.InviteId).UsedCount);

        var updatedRoom = rooms.GetRoom(room.Id)!;
        Assert.Equal(RoomRole.Approver, updatedRoom.Participants.Single(p => p.PrincipalId == "member-1").Role);
        Assert.Equal(RoomRole.Owner, updatedRoom.Participants.Single(p => p.PrincipalId == "owner-real").Role);
    }

    [Fact]
    public async Task R2_F32_CollaborationRoomService_RoomChangedFiresOutsideLocks()
    {
        using var home = new TempHome();
        using var rooms = new CollaborationRoomService(home.CreateContext());
        var observedEvents = new ConcurrentQueue<RoomId>();
        rooms.RoomChanged += roomId =>
        {
            // Must fire outside locks so reading rooms inside handler never deadlocks.
            _ = rooms.GetRoom(roomId);
            observedEvents.Enqueue(roomId);
        };

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner", "Owner");
        var created = await rooms.CreateRoomAsync("direct-room", owner, cancellationToken: Ct);
        Assert.Contains(created.Id, observedEvents);
    }
}
