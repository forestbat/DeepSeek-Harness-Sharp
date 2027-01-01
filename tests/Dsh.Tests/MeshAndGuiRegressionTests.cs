using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Avalonia.Media;
using Avalonia.Threading;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class MeshAndGuiRegressionTests
{
    private const int PaginatedInitialCount = 125;
    private const int PaginatedAppendEnd = 128;
    private const int SlidingWindowTotalCount = 230;
    private const int SlidingWindowMaxCount = 200;
    private const int RoomPageSize = 100;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WorkspaceViewModel_ReopeningMeshPageAfterNavigation_CreatesFreshActiveViewModelAndRefreshes()
        => await HeadlessGui.RunAsync(async () =>
        {
            var directory = TempTree.CreateDirectory("r1-f26");
            try
            {
                var harness = await MeshTestHarness.CreateAsync(directory, Ct);
                await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
                await using var client = await host.ConnectAsync("mesh-f26", cancellationToken: Ct);

                var workspaceClient = new StubWorkspaceClient([new StubWorkspaceMachine(MachineSpec.Local(directory), client)]);
                var services = new StubWorkspaceServices(new HarnessHome(directory), () => workspaceClient);
                await using var fleet = new FleetWorkspace(services);
                await using var workspace = new WorkspaceViewModel(fleet, (_, _, _) => { });
                var icon = Geometry.Parse("M0,0 L10,10");
                workspace.RegisterHostPages(icon, icon, icon);
                workspace.RegisterMeshPage(icon);

                var meshEntry = Assert.Single(workspace.Pages.Available, page => page.Id == WorkspacePages.Mesh);
                var machinesEntry = Assert.Single(workspace.Pages.Available, page => page.Id == WorkspacePages.Machines);

                workspace.OpenPage(meshEntry);
                var first = Assert.IsType<AgentMeshViewModel>(workspace.PageContent);
                await first.RefreshCommand.ExecuteAsync(null);
                Assert.True(first.IsConnected);
                first.Agents.NewAgentName = "agent-before-nav";
                await first.Agents.CreateAgentCommand.ExecuteAsync(null);
                Assert.Single(first.Agents.Items);

                workspace.ShowDashboard();
                Assert.Null(workspace.PageContent);

                workspace.OpenPage(meshEntry);
                var second = Assert.IsType<AgentMeshViewModel>(workspace.PageContent);
                Assert.NotSame(first, second);
                await second.RefreshCommand.ExecuteAsync(null);
                Assert.True(second.IsConnected);
                Assert.Single(second.Agents.Items);
                Assert.Equal("agent-before-nav", second.Agents.Items[0].Name);

                workspace.OpenPage(machinesEntry);
                Assert.IsType<MachinesViewModel>(workspace.PageContent);

                workspace.OpenPage(meshEntry);
                var third = Assert.IsType<AgentMeshViewModel>(workspace.PageContent);
                Assert.NotSame(second, third);
                await third.RefreshCommand.ExecuteAsync(null);
                third.Agents.NewAgentName = "agent-after-nav";
                await third.Agents.CreateAgentCommand.ExecuteAsync(null);
                Assert.Equal(2, third.Agents.Items.Count);
            }
            finally
            {
                TempTree.Delete(directory);
            }
        });

    [Fact]
    public async Task AgentMeshViewModel_FollowsFleetClientAcrossReload_AndResumesWatch()
        => await HeadlessGui.RunAsync(async () =>
        {
            var directory = TempTree.CreateDirectory("r1-f27");
            var dir1 = Path.Combine(directory, "h1");
            var dir2 = Path.Combine(directory, "h2");
            try
            {
                var harness1 = await MeshTestHarness.CreateAsync(dir1, Ct);
                await using var host1 = await MeshServerFixture.StartAsync(harness1, token: null, Ct);
                await using var client1 = await host1.ConnectAsync("mesh-f27-1", cancellationToken: Ct);
                await client1.GetCapability<IWorkspaceMesh>()!.CreateAgentAsync(new AgentProfileRegistration("alpha-agent"), Ct);

                var harness2 = await MeshTestHarness.CreateAsync(dir2, Ct);
                await using var host2 = await MeshServerFixture.StartAsync(harness2, token: null, Ct);
                await using var client2 = await host2.ConnectAsync("mesh-f27-2", cancellationToken: Ct);
                await using var observer2 = await host2.ConnectAsync("mesh-f27-2-observer", cancellationToken: Ct);
                await client2.GetCapability<IWorkspaceMesh>()!.CreateAgentAsync(new AgentProfileRegistration("beta-agent"), Ct);

                var generation = 0;
                var services = new StubWorkspaceServices(new HarnessHome(directory), () =>
                {
                    generation++;
                    if (generation == 1)
                        return new StubWorkspaceClient([new StubWorkspaceMachine(MachineSpec.Local(directory), client1)]);
                    var remoteSpec = new MachineSpec("remote-b", MachineKinds.Ssh, "127.0.0.1", User: "user");
                    return new StubWorkspaceClient(
                    [
                        new StubWorkspaceMachine(MachineSpec.Local(directory), client2),
                        new StubWorkspaceMachine(remoteSpec, null),
                    ]);
                });

                await using var fleet = new FleetWorkspace(services);
                using var model = new AgentMeshViewModel(fleet);
                await model.RefreshCommand.ExecuteAsync(null);
                Assert.True(model.IsConnected);
                Assert.Contains(model.Agents.Items, agent => agent.Name == "alpha-agent");
                Assert.DoesNotContain("remote-b", model.MachineNames);

                await fleet.ReloadAsync();
                await PumpUntilAsync(() =>
                    model.MachineNames.Contains("remote-b")
                    && model.Agents.Items.Any(agent => agent.Name == "beta-agent"));

                Assert.DoesNotContain(model.Agents.Items, agent => agent.Name == "alpha-agent");

                await observer2.GetCapability<IWorkspaceMesh>()!.CreateAgentAsync(new AgentProfileRegistration("gamma-pushed"), Ct);
                await PumpUntilAsync(() => model.Agents.Items.Any(agent => agent.Name == "gamma-pushed"));
            }
            finally
            {
                TempTree.Delete(directory);
            }
        });

    [Fact]
    public async Task RemoteMeshClient_BroadcastsToConcurrentReaders_AndBoundsIdleAndSlowBuffering()
    {
        var directory = TempTree.CreateDirectory("mesh-f28");
        try
        {
            var harness = await MeshTestHarness.CreateAsync(directory, Ct);
            await using var host = await MeshServerFixture.StartAsync(harness, token: null, Ct);
            await using var client = await host.ConnectAsync("mesh-f28-readers", cancellationToken: Ct);
            var mesh = client.GetCapability<IWorkspaceMesh>()!;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            await using var reader1 = mesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
            await using var reader2 = mesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

            Assert.True(await reader1.MoveNextAsync());
            Assert.Equal(MeshChangeArea.Snapshot, reader1.Current.Area);
            Assert.True(await reader2.MoveNextAsync());
            Assert.Equal(MeshChangeArea.Snapshot, reader2.Current.Area);

            await mesh.CreateAgentAsync(new AgentProfileRegistration("broadcast-agent"), Ct);

            Assert.True(await ReadUntilAgentAsync(reader1, "broadcast-agent"));
            Assert.True(await ReadUntilAgentAsync(reader2, "broadcast-agent"));

            // Idle client with no active reader retains only the latest snapshot (O(1)).
            await using var idleClient = await host.ConnectAsync("mesh-f28-idle", cancellationToken: Ct);
            var idleMesh = idleClient.GetCapability<IWorkspaceMesh>()!;
            var baseAgents = await mesh.ListAgentsAsync(Ct);
            for (var i = 0; i < 25; i++)
            {
                var snapshot = new RemoteMeshSnapshot(
                    [.. baseAgents, new AgentProfile(AgentId.Create($"idle-{i}"), $"idle-{i}", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, null, null, null, null, null, i, i)],
                    [], [], [], [], [], []);
                await idleClient.MeshChangedAsync(new RemoteMeshChange(MeshChangeArea.Agents, snapshot, $"idle-{i}"), Ct);
            }

            await using var idleReader = idleMesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await idleReader.MoveNextAsync());
            Assert.Equal("idle-24", idleReader.Current.EntityId);
            var idleAgents = idleReader.Current.Snapshot?.Agents;
            Assert.NotNull(idleAgents);
            Assert.Contains(idleAgents, agent => agent.Name == "idle-24");

            // Slow active reader uses a bounded 16-item DropOldest channel rather than unbounded buffering.
            await using var slowClient = await host.ConnectAsync("mesh-f28-slow", cancellationToken: Ct);
            var slowMesh = slowClient.GetCapability<IWorkspaceMesh>()!;
            await using var slowReader = slowMesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await slowReader.MoveNextAsync());

            for (var i = 0; i < 25; i++)
            {
                var snapshot = new RemoteMeshSnapshot(
                    [.. baseAgents, new AgentProfile(AgentId.Create($"slow-{i}"), $"slow-{i}", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, null, null, null, null, null, i, i)],
                    [], [], [], [], [], []);
                await slowClient.MeshChangedAsync(new RemoteMeshChange(MeshChangeArea.Agents, snapshot, $"slow-{i}"), Ct);
            }

            List<string?> receivedIds = [];
            while (await slowReader.MoveNextAsync())
            {
                receivedIds.Add(slowReader.Current.EntityId);
                if (slowReader.Current.EntityId == "slow-24")
                    break;
            }
            Assert.Equal(16, receivedIds.Count);
            Assert.Equal("slow-9", receivedIds[0]);
            Assert.Equal("slow-24", receivedIds[^1]);

            await mesh.CreateAgentAsync(new AgentProfileRegistration("server-pushed"), Ct);
            Assert.True(await ReadUntilAgentAsync(slowReader, "server-pushed"));
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task AgentMeshViewModel_MarshalsUpdatesOntoUiThread_WhenRpcResumesOnThreadPool()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh { YieldToThreadPool = true };
            mesh.Agents.Add(FakeWorkspaceEntities.Agent("agent-1", "alpha"));
            mesh.Rooms.Add(FakeWorkspaceEntities.Room("room-1", "design"));
            mesh.MessagesByRoom["room-1"] = [FakeWorkspaceEntities.Message("room-1", 1, "hello")];

            using var model = new AgentMeshViewModel();
            ConcurrentBag<bool> threadChecks = [];
            model.PropertyChanged += (_, _) => threadChecks.Add(Dispatcher.UIThread.CheckAccess());
            void TrackCollection(object? _, NotifyCollectionChangedEventArgs __)
                => threadChecks.Add(Dispatcher.UIThread.CheckAccess());

            model.Agents.Items.CollectionChanged += TrackCollection;
            model.Rooms.Items.CollectionChanged += TrackCollection;
            model.Rooms.Messages.CollectionChanged += TrackCollection;
            model.Channels.Items.CollectionChanged += TrackCollection;

            model.AttachMesh(mesh, "local");
            await Task.Run(() => model.RefreshCommand.ExecuteAsync(null), Ct);

            Assert.NotEmpty(threadChecks);
            Assert.All(threadChecks, onUiThread => Assert.True(onUiThread));
            Assert.Single(model.Agents.Items);

            model.Agents.NewAgentName = "beta";
            await Task.Run(() => model.Agents.CreateAgentCommand.ExecuteAsync(null), Ct);

            Assert.All(threadChecks, onUiThread => Assert.True(onUiThread));
            Assert.Equal(2, model.Agents.Items.Count);
        });

    [Fact]
    public async Task AgentMeshViewModel_DisposingMidRefresh_CancelsInFlightRpcAndDoesNotFault()
        => await HeadlessGui.RunAsync(async () =>
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var mesh = new StubWorkspaceMesh
            {
                OnListAgentsAsync = async ct =>
                {
                    entered.TrySetResult();
                    using var reg = ct.Register(() => cancelled.TrySetResult());
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return [];
                },
            };

            var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");

            var refreshTask = model.RefreshCommand.ExecuteAsync(null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            model.Dispose();

            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await refreshTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            await model.RefreshCommand.ExecuteAsync(null);
            await model.Agents.CreateAgentCommand.ExecuteAsync(null);
        });

    [Fact]
    public async Task AgentMeshViewModel_MachineSwitch_CancelsOldRefresh_ResetsState_AndIgnoresLateUpdates()
        => await HeadlessGui.RunAsync(async () =>
        {
            var lateRefreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateRefreshCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callNumber = 0;

            var meshA = new StubWorkspaceMesh();
            meshA.Agents.Add(FakeWorkspaceEntities.Agent("agent-a", "AgentA"));
            meshA.Rooms.Add(FakeWorkspaceEntities.Room("room-a", "RoomA"));
            meshA.MessagesByRoom["room-a"] = [FakeWorkspaceEntities.Message("room-a", 1, "msg-a")];
            meshA.BoundChannels.Add(new ChannelBinding("b-a", "github", "org/a", AgentId.Create("agent-a"), SecretRef: "sec-a"));
            meshA.OnListAgentsAsync = async ct =>
            {
                var attempt = Interlocked.Increment(ref callNumber);
                if (attempt == 1)
                    return [.. meshA.Agents];
                lateRefreshStarted.TrySetResult();
                using var reg = ct.Register(() => lateRefreshCancelled.TrySetResult());
                await lateRefreshGate.Task;
                return [FakeWorkspaceEntities.Agent("agent-a-late", "AgentALate")];
            };

            var meshB = new StubWorkspaceMesh();
            meshB.Agents.Add(FakeWorkspaceEntities.Agent("agent-b", "AgentB"));

            var workspace = new StubWorkspaceClient(
            [
                new StubWorkspaceMachine(new MachineSpec("machine-a", MachineKinds.Local, "127.0.0.1"), new StubWorkspaceHost(meshA)),
                new StubWorkspaceMachine(new MachineSpec("machine-b", MachineKinds.Ssh, "127.0.0.2"), new StubWorkspaceHost(meshB)),
            ]);

            using var model = new AgentMeshViewModel(workspace);
            model.SelectedMachine = "machine-a";
            await PumpUntilAsync(() => model.Agents.Items.Any(a => a.Name == "AgentA"));
            model.Agents.SelectedAgent = model.Agents.Items[0];
            model.Rooms.SelectedRoom = model.Rooms.Items[0];
            await PumpUntilAsync(() => model.Rooms.Messages.Count == 1);

            var secondRefreshA = model.RefreshCommand.ExecuteAsync(null);
            await lateRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            model.SelectedMachine = "machine-b";

            await lateRefreshCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Empty(model.Agents.Items);
            Assert.Empty(model.Rooms.Items);
            Assert.Empty(model.Rooms.Messages);
            Assert.Empty(model.Channels.Items);
            Assert.Null(model.Agents.SelectedAgent);
            Assert.Null(model.Rooms.SelectedRoom);

            lateRefreshGate.TrySetResult();
            await secondRefreshA.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            await PumpUntilAsync(() => model.Agents.Items.Any(a => a.Name == "AgentB"));

            await meshA.PushChangeAsync(new RemoteMeshChange(
                MeshChangeArea.Snapshot,
                new RemoteMeshSnapshot([FakeWorkspaceEntities.Agent("agent-a-watch", "AgentAWatch")], [], [], [], [], [], [])));

            await Task.Delay(50, Ct);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(model.Agents.Items);
            Assert.Equal("AgentB", model.Agents.Items[0].Name);
            Assert.Empty(model.Rooms.Items);
            Assert.Empty(model.Rooms.Messages);
        });

    [Fact]
    public async Task AgentMeshViewModel_RoomSwitch_CancelsAndIgnoresLateRoomTranscriptRead()
        => await HeadlessGui.RunAsync(async () =>
        {
            var room1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var room1Cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var room1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var mesh = new StubWorkspaceMesh();
            var room1 = FakeWorkspaceEntities.Room("room-1", "First");
            var room2 = FakeWorkspaceEntities.Room("room-2", "Second");
            mesh.Rooms.Add(room1);
            mesh.Rooms.Add(room2);
            mesh.MessagesByRoom["room-2"] = [FakeWorkspaceEntities.Message("room-2", 1, "fresh-room-2")];
            mesh.OnReadRoomMessagesAsync = async (roomId, _, _, ct) =>
            {
                if (roomId == "room-1")
                {
                    room1Entered.TrySetResult();
                    using var reg = ct.Register(() => room1Cancelled.TrySetResult());
                    await room1Gate.Task;
                    return [FakeWorkspaceEntities.Message("room-1", 1, "stale-room-1")];
                }
                return mesh.ReadPaged(roomId, 0, RoomPageSize);
            };

            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            model.Rooms.SelectedRoom = room1;
            await room1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            model.Rooms.SelectedRoom = room2;
            await room1Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await PumpUntilAsync(() => model.Rooms.Messages.Any(m => m.Body == "fresh-room-2"));

            room1Gate.TrySetResult();
            await Task.Delay(50, Ct);
            Dispatcher.UIThread.RunJobs();

            var message = Assert.Single(model.Rooms.Messages);
            Assert.Equal("fresh-room-2", message.Body);
        });

    [Fact]
    public async Task AgentMeshViewModel_StaleRowCommands_AreIgnoredAfterMachineSwitch()
        => await HeadlessGui.RunAsync(async () =>
        {
            var meshA = new StubWorkspaceMesh();
            meshA.Agents.Add(FakeWorkspaceEntities.Agent("agent-a", "AgentA"));
            var roomA = new CollaborationRoom(
                RoomId.Create("room-a"), "RoomA", "owner", new RoomPolicy(),
                [new RoomParticipant("peer-a", PrincipalKind.RemoteUser, "PeerA", RoomRole.Collaborator, 0)],
                0, 0);
            meshA.Rooms.Add(roomA);

            var meshB = new StubWorkspaceMesh();
            meshB.Agents.Add(FakeWorkspaceEntities.Agent("agent-b", "AgentB"));

            using var model = new AgentMeshViewModel();
            model.AttachMesh(meshA, "machine-a");
            await model.RefreshCommand.ExecuteAsync(null);

            var staleAgent = Assert.Single(model.Agents.Items);
            model.Rooms.SelectedRoom = Assert.Single(model.Rooms.Items);
            var staleMember = roomA.Participants[0];

            model.AttachMesh(meshB, "machine-b");
            await model.RefreshCommand.ExecuteAsync(null);

            await model.Agents.WakeAgentCommand.ExecuteAsync(staleAgent);
            await model.Agents.SuspendAgentCommand.ExecuteAsync(staleAgent);
            await model.Rooms.RemoveParticipantCommand.ExecuteAsync(staleMember);

            Assert.Empty(meshB.WokenAgentIds);
            Assert.Empty(meshB.SuspendedAgentIds);
            Assert.Empty(meshB.RemovedParticipantIds);
        });

    [Fact]
    public async Task AgentMeshViewModel_RoomTranscript_PaginatesOver100Messages_TailsIncrementally_AndCapsWindow()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh();
            var room = FakeWorkspaceEntities.Room("room-big", "BigRoom");
            mesh.Rooms.Add(room);
            mesh.MessagesByRoom[room.Id.Value] = [.. Enumerable.Range(1, PaginatedInitialCount).Select(seq => FakeWorkspaceEntities.Message(room.Id.Value, seq, $"msg-{seq}"))];

            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            model.Rooms.SelectedRoom = model.Rooms.Items[0];
            await PumpUntilAsync(() => model.Rooms.Messages.Count == PaginatedInitialCount);

            Assert.Equal(1, model.Rooms.Messages[0].Seq);
            Assert.Equal(PaginatedInitialCount, model.Rooms.Messages[^1].Seq);
            Assert.Contains(mesh.ReadRequests, r => r.RoomId == room.Id.Value && r.AfterSeq == 0 && r.Limit == RoomPageSize);
            Assert.Contains(mesh.ReadRequests, r => r.RoomId == room.Id.Value && r.AfterSeq == RoomPageSize && r.Limit == RoomPageSize);

            mesh.ReadRequests.Clear();
            for (var seq = PaginatedInitialCount + 1; seq <= PaginatedAppendEnd; seq++)
                mesh.MessagesByRoom[room.Id.Value].Add(FakeWorkspaceEntities.Message(room.Id.Value, seq, $"msg-{seq}"));

            await model.RefreshCommand.ExecuteAsync(null);

            Assert.Equal(PaginatedAppendEnd, model.Rooms.Messages.Count);
            Assert.Equal(PaginatedAppendEnd, model.Rooms.Messages[^1].Seq);
            Assert.All(mesh.ReadRequests, req => Assert.Equal(PaginatedInitialCount, req.AfterSeq));

            mesh.ReadRequests.Clear();
            for (var seq = PaginatedAppendEnd + 1; seq <= SlidingWindowTotalCount; seq++)
                mesh.MessagesByRoom[room.Id.Value].Add(FakeWorkspaceEntities.Message(room.Id.Value, seq, $"msg-{seq}"));

            await mesh.PushChangeAsync(new RemoteMeshChange(MeshChangeArea.Rooms, EntityId: room.Id.Value));
            await PumpUntilAsync(() => model.Rooms.Messages.LastOrDefault()?.Seq == SlidingWindowTotalCount);

            Assert.Equal(SlidingWindowMaxCount, model.Rooms.Messages.Count);
            Assert.Equal(SlidingWindowTotalCount - SlidingWindowMaxCount + 1, model.Rooms.Messages[0].Seq);
            Assert.Equal(SlidingWindowTotalCount, model.Rooms.Messages[^1].Seq);
        });

    [Fact]
    public async Task MeshChannelsViewModel_PopulatesAdapterKindsDynamically_AndEnforcesSecretRefPolicy()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh();
            using var model = new AgentMeshViewModel();
            Assert.Empty(model.Channels.AdapterKinds);

            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            // Reject arbitrary SecretRef before server secrets are advertised, and reject non-HTTP OutboundUrl.
            model.Channels.AdapterKind = "custom-github";
            model.Channels.ChannelKey = "org/repo";
            model.Channels.TargetAgentId = "agent-1";
            model.Channels.SecretRef = "unadvertised-secret";
            await model.Channels.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);

            model.Channels.SecretRef = "";
            model.Channels.OutboundUrl = "ftp://invalid.example";
            await model.Channels.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);
            model.Channels.OutboundUrl = "";

            await mesh.PushChangeAsync(new RemoteMeshChange(
                MeshChangeArea.Snapshot,
                new RemoteMeshSnapshot(
                    [], [], [], [],
                    ChannelSecretRefs: ["github-webhook-prod", "slack-signing-sec"],
                    ChannelAdapterKinds: ["custom-github", "custom-slack"])));
            await PumpUntilAsync(() => model.Channels.HasConfiguredSecrets && model.Channels.AdapterKinds.Count == 2);

            Assert.Equal(["github-webhook-prod", "slack-signing-sec"], model.Channels.SecretRefs);
            Assert.Equal(["custom-github", "custom-slack"], model.Channels.AdapterKinds);
            Assert.Equal("custom-github", model.Channels.AdapterKind);

            model.Channels.ChannelKey = "org/repo";
            model.Channels.TargetAgentId = "agent-1";

            model.Channels.SecretRef = "";
            await model.Channels.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);
            Assert.Contains("SecretRef", model.Status, StringComparison.Ordinal);

            model.Channels.SecretRef = "inline:raw-secret";
            await model.Channels.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);
            Assert.Contains("inline:", model.Status, StringComparison.Ordinal);

            model.Channels.SecretRef = "unknown-secret-ref";
            await model.Channels.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);

            model.Channels.SecretRef = "github-webhook-prod";
            await model.Channels.BindChannelCommand.ExecuteAsync(null);

            var bound = Assert.Single(mesh.BoundChannels);
            Assert.Equal("custom-github", bound.AdapterKind);
            Assert.Equal("org/repo", bound.ChannelKey);
            Assert.Equal("github-webhook-prod", bound.SecretRef);
            Assert.Single(model.Channels.Items);
        });

    [Fact]
    public async Task MeshRoomsViewModel_ForwardsPolicyToggles_AndSurfacesRemovalNotice()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh();
            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            model.Rooms.NewRoomName = "policy-ui-room";
            model.Rooms.AllowCollaboratorPrompts = false;
            model.Rooms.AllowCollaboratorApprovals = true;
            model.Rooms.AllowObserverRead = false;
            model.Rooms.RequireExplicitAgentMention = false;
            await model.Rooms.CreateRoomCommand.ExecuteAsync(null);

            var created = Assert.Single(mesh.Rooms);
            Assert.False(created.Policy.AllowCollaboratorPrompts);
            Assert.True(created.Policy.AllowCollaboratorApprovals);
            Assert.False(created.Policy.AllowObserverRead);
            Assert.False(created.Policy.RequireExplicitAgentMention);

            // Creating a room resets the four policy toggles back to RoomPolicy defaults.
            Assert.True(model.Rooms.AllowCollaboratorPrompts);
            Assert.False(model.Rooms.AllowCollaboratorApprovals);
            Assert.True(model.Rooms.AllowObserverRead);
            Assert.True(model.Rooms.RequireExplicitAgentMention);

            var target = new RoomParticipant("peer-1", PrincipalKind.RemoteUser, "Peer", RoomRole.Approver, 1);
            var roomWithPeer = created with { Participants = [target] };
            mesh.Rooms[0] = roomWithPeer;
            model.Rooms.Sync(mesh.Rooms);
            model.Rooms.SelectedRoom = model.Rooms.Items[0];
            mesh.NextRemovalNotice = "Peer keeps space access as Collaborator.";

            await model.Rooms.RemoveParticipantCommand.ExecuteAsync(target);
            Assert.Equal("Peer keeps space access as Collaborator.", model.Status);
            Assert.Equal(["peer-1"], mesh.RemovedParticipantIds);

            // Switching machines (ResetMachineScope) also resets room policy toggles back to RoomPolicy defaults.
            model.Rooms.AllowCollaboratorPrompts = false;
            model.Rooms.AllowCollaboratorApprovals = true;
            model.Rooms.AllowObserverRead = false;
            model.Rooms.RequireExplicitAgentMention = false;
            model.AttachMesh(new StubWorkspaceMesh(), "other-machine");
            Assert.True(model.Rooms.AllowCollaboratorPrompts);
            Assert.False(model.Rooms.AllowCollaboratorApprovals);
            Assert.True(model.Rooms.AllowObserverRead);
            Assert.True(model.Rooms.RequireExplicitAgentMention);
        });

    private static async Task<bool> ReadUntilAgentAsync(IAsyncEnumerator<RemoteMeshChange> reader, string agentName)
    {
        while (await reader.MoveNextAsync())
        {
            if (reader.Current.Snapshot?.Agents?.Any(agent => agent.Name == agentName) == true)
                return true;
        }
        return false;
    }

    private static async Task PumpUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                Assert.Fail("Timed out waiting for Mesh view model condition.");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(20, Ct);
        }
    }
}
