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
                var harness = MeshHostAndGuiTests.MeshTestHarness.Create();
                await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness.Ctx, token: null, Ct);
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
                first.NewAgentName = "agent-before-nav";
                await first.CreateAgentCommand.ExecuteAsync(null);
                Assert.Single(first.Agents);

                workspace.ShowDashboard();
                Assert.Null(workspace.PageContent);

                workspace.OpenPage(meshEntry);
                var second = Assert.IsType<AgentMeshViewModel>(workspace.PageContent);
                Assert.NotSame(first, second);
                await second.RefreshCommand.ExecuteAsync(null);
                Assert.True(second.IsConnected);
                Assert.Single(second.Agents);
                Assert.Equal("agent-before-nav", second.Agents[0].Name);

                workspace.OpenPage(machinesEntry);
                Assert.IsType<MachinesViewModel>(workspace.PageContent);

                workspace.OpenPage(meshEntry);
                var third = Assert.IsType<AgentMeshViewModel>(workspace.PageContent);
                Assert.NotSame(second, third);
                await third.RefreshCommand.ExecuteAsync(null);
                third.NewAgentName = "agent-after-nav";
                await third.CreateAgentCommand.ExecuteAsync(null);
                Assert.Equal(2, third.Agents.Count);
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
            try
            {
                var harness1 = MeshHostAndGuiTests.MeshTestHarness.Create();
                await using var host1 = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness1.Ctx, token: null, Ct);
                await using var client1 = await host1.ConnectAsync("mesh-f27-1", cancellationToken: Ct);
                await client1.GetCapability<IWorkspaceMesh>()!.CreateAgentAsync(new AgentProfileRegistration("alpha-agent"), Ct);

                var harness2 = MeshHostAndGuiTests.MeshTestHarness.Create();
                await using var host2 = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness2.Ctx, token: null, Ct);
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
                Assert.Contains(model.Agents, agent => agent.Name == "alpha-agent");
                Assert.DoesNotContain("remote-b", model.MachineNames);

                await fleet.ReloadAsync();
                await PumpUntilAsync(() =>
                    model.MachineNames.Contains("remote-b")
                    && model.Agents.Any(agent => agent.Name == "beta-agent"));

                Assert.DoesNotContain(model.Agents, agent => agent.Name == "alpha-agent");

                await observer2.GetCapability<IWorkspaceMesh>()!.CreateAgentAsync(new AgentProfileRegistration("gamma-pushed"), Ct);
                await PumpUntilAsync(() => model.Agents.Any(agent => agent.Name == "gamma-pushed"));
            }
            finally
            {
                TempTree.Delete(directory);
            }
        });

    [Fact]
    public async Task RemoteMeshClient_BroadcastsToConcurrentReaders_AndBoundsIdleAndSlowBuffering()
    {
        var harness = MeshHostAndGuiTests.MeshTestHarness.Create();
        await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness.Ctx, token: null, Ct);
        await using var client = await host.ConnectAsync("mesh-f28-readers", cancellationToken: Ct);
        var mesh = client.GetCapability<IWorkspaceMesh>()!;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var reader1 = mesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        await using var reader2 = mesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await reader1.MoveNextAsync());
        Assert.Equal("snapshot", reader1.Current.Area);
        Assert.True(await reader2.MoveNextAsync());
        Assert.Equal("snapshot", reader2.Current.Area);

        await mesh.CreateAgentAsync(new AgentProfileRegistration("broadcast-agent"), Ct);

        var seen1 = await ReadUntilAgentAsync(reader1, "broadcast-agent");
        var seen2 = await ReadUntilAgentAsync(reader2, "broadcast-agent");
        Assert.True(seen1);
        Assert.True(seen2);

        // Idle client with no active reader retains only the latest snapshot (O(1)).
        await using var idleClient = await host.ConnectAsync("mesh-f28-idle", cancellationToken: Ct);
        var idleMesh = idleClient.GetCapability<IWorkspaceMesh>()!;
        var baseAgents = await mesh.ListAgentsAsync(Ct);
        for (var i = 0; i < 25; i++)
        {
            var snapshot = new RemoteMeshSnapshot(
                [.. baseAgents, new AgentProfile(AgentId.Create($"idle-{i}"), $"idle-{i}", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, null, null, null, null, null, i, i)],
                [], [], [], [], [], []);
            await idleClient.MeshChangedAsync(new RemoteMeshChange("agents", snapshot, $"idle-{i}"), Ct);
        }

        await using var idleReader = idleMesh.MeshChangesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await idleReader.MoveNextAsync());
        Assert.Equal("idle-24", idleReader.Current.EntityId);

        var nextSnapshot = new RemoteMeshSnapshot(
            [.. baseAgents, new AgentProfile(AgentId.Create("idle-next"), "idle-next", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, null, null, null, null, null, 26, 26)],
            [], [], [], [], [], []);
        await idleClient.MeshChangedAsync(new RemoteMeshChange("agents", nextSnapshot, "idle-next"), Ct);
        Assert.True(await idleReader.MoveNextAsync());
        Assert.Equal("idle-next", idleReader.Current.EntityId);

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
            await slowClient.MeshChangedAsync(new RemoteMeshChange("agents", snapshot, $"slow-{i}"), Ct);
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

    [Fact]
    public async Task AgentMeshViewModel_MarshalsUpdatesOntoUiThread_WhenRpcResumesOnThreadPool()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh
            {
                YieldToThreadPool = true,
            };
            mesh.Agents.Add(MakeAgent("agent-1", "alpha"));
            mesh.Rooms.Add(MakeRoom("room-1", "design"));
            mesh.MessagesByRoom["room-1"] = [MakeMessage("room-1", 1, "hello")];

            using var model = new AgentMeshViewModel();
            ConcurrentBag<bool> threadChecks = [];
            model.PropertyChanged += (_, _) => threadChecks.Add(Dispatcher.UIThread.CheckAccess());
            void TrackCollection(object? _, NotifyCollectionChangedEventArgs __)
                => threadChecks.Add(Dispatcher.UIThread.CheckAccess());

            model.Agents.CollectionChanged += TrackCollection;
            model.Rooms.CollectionChanged += TrackCollection;
            model.RoomMessages.CollectionChanged += TrackCollection;
            model.Targets.CollectionChanged += TrackCollection;
            model.Channels.CollectionChanged += TrackCollection;

            model.AttachMesh(mesh, "local");
            await Task.Run(() => model.RefreshCommand.ExecuteAsync(null), Ct);

            Assert.NotEmpty(threadChecks);
            Assert.All(threadChecks, onUiThread => Assert.True(onUiThread));
            Assert.Single(model.Agents);

            model.NewAgentName = "beta";
            await Task.Run(() => model.CreateAgentCommand.ExecuteAsync(null), Ct);

            Assert.All(threadChecks, onUiThread => Assert.True(onUiThread));
            Assert.Equal(2, model.Agents.Count);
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

            // Post-disposal invocations return cleanly without throwing ObjectDisposedException.
            await model.RefreshCommand.ExecuteAsync(null);
            await model.CreateAgentCommand.ExecuteAsync(null);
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
            meshA.Agents.Add(MakeAgent("agent-a", "AgentA"));
            meshA.Rooms.Add(MakeRoom("room-a", "RoomA"));
            meshA.MessagesByRoom["room-a"] = [MakeMessage("room-a", 1, "msg-a")];
            meshA.Discovered.Add(MakeCard("card-a", "CardA"));
            meshA.BoundChannels.Add(new ChannelBinding("b-a", "github", "org/a", AgentId.Create("agent-a"), SecretRef: "sec-a"));
            meshA.OnListAgentsAsync = async ct =>
            {
                var attempt = Interlocked.Increment(ref callNumber);
                if (attempt == 1)
                    return [.. meshA.Agents];
                lateRefreshStarted.TrySetResult();
                using var reg = ct.Register(() => lateRefreshCancelled.TrySetResult());
                await lateRefreshGate.Task;
                return [MakeAgent("agent-a-late", "AgentALate")];
            };

            var meshB = new StubWorkspaceMesh();
            meshB.Agents.Add(MakeAgent("agent-b", "AgentB"));

            var workspace = new StubWorkspaceClient(
            [
                new StubWorkspaceMachine(new MachineSpec("machine-a", MachineKinds.Local, "127.0.0.1"), new StubWorkspaceHost(meshA)),
                new StubWorkspaceMachine(new MachineSpec("machine-b", MachineKinds.Ssh, "127.0.0.2"), new StubWorkspaceHost(meshB)),
            ]);

            using var model = new AgentMeshViewModel(workspace);
            model.SelectedMachine = "machine-a";
            await PumpUntilAsync(() => model.Agents.Any(a => a.Name == "AgentA"));
            model.SelectedAgent = model.Agents[0];
            model.SelectedRoom = model.Rooms[0];
            await PumpUntilAsync(() => model.RoomMessages.Count == 1);

            var secondRefreshA = model.RefreshCommand.ExecuteAsync(null);
            await lateRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            // Switch to machine-b while machine-a refresh is still pending.
            model.SelectedMachine = "machine-b";

            await lateRefreshCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.Empty(model.Agents);
            Assert.Empty(model.Rooms);
            Assert.Empty(model.RoomMessages);
            Assert.Empty(model.Channels);
            Assert.Empty(model.DiscoveredAgents);
            Assert.Null(model.SelectedAgent);
            Assert.Null(model.SelectedRoom);

            // Release late machine-a RPC response even after its CancellationToken fired; stale payload must be ignored.
            lateRefreshGate.TrySetResult();
            await secondRefreshA.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            await PumpUntilAsync(() => model.Agents.Any(a => a.Name == "AgentB"));

            // Also push a stale watcher snapshot from meshA.
            await meshA.PushChangeAsync(new RemoteMeshChange(
                "snapshot",
                new RemoteMeshSnapshot([MakeAgent("agent-a-watch", "AgentAWatch")], [], [], [], [], [], [])));

            await Task.Delay(50, Ct);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(model.Agents);
            Assert.Equal("AgentB", model.Agents[0].Name);
            Assert.Empty(model.Rooms);
            Assert.Empty(model.RoomMessages);
        });

    [Fact]
    public async Task AgentMeshViewModel_RoomSwitch_CancelsAndIgnoresLateRoomTranscriptRead()
        => await HeadlessGui.RunAsync(async () =>
        {
            var room1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var room1Cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var room1Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var mesh = new StubWorkspaceMesh();
            var room1 = MakeRoom("room-1", "First");
            var room2 = MakeRoom("room-2", "Second");
            mesh.Rooms.Add(room1);
            mesh.Rooms.Add(room2);
            mesh.MessagesByRoom["room-2"] = [MakeMessage("room-2", 1, "fresh-room-2")];
            mesh.OnReadRoomMessagesAsync = async (roomId, _, _, ct) =>
            {
                if (roomId == "room-1")
                {
                    room1Entered.TrySetResult();
                    using var reg = ct.Register(() => room1Cancelled.TrySetResult());
                    await room1Gate.Task;
                    return [MakeMessage("room-1", 1, "stale-room-1")];
                }
                return mesh.ReadPaged(roomId, 0, RoomPageSize);
            };

            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            model.SelectedRoom = room1;
            await room1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            model.SelectedRoom = room2;
            await room1Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            await PumpUntilAsync(() => model.RoomMessages.Any(m => m.Body == "fresh-room-2"));

            room1Gate.TrySetResult();
            await Task.Delay(50, Ct);
            Dispatcher.UIThread.RunJobs();

            var message = Assert.Single(model.RoomMessages);
            Assert.Equal("fresh-room-2", message.Body);
        });

    [Fact]
    public async Task AgentMeshViewModel_StaleRowCommands_AreIgnoredAfterMachineSwitch()
        => await HeadlessGui.RunAsync(async () =>
        {
            var meshA = new StubWorkspaceMesh();
            meshA.Agents.Add(MakeAgent("agent-a", "AgentA"));
            meshA.Discovered.Add(MakeCard("card-a", "CardA"));

            var meshB = new StubWorkspaceMesh();
            meshB.Agents.Add(MakeAgent("agent-b", "AgentB"));
            meshB.Discovered.Add(MakeCard("card-b", "CardB"));

            using var model = new AgentMeshViewModel();
            model.AttachMesh(meshA, "machine-a");
            await model.RefreshCommand.ExecuteAsync(null);

            var staleAgent = Assert.Single(model.Agents);
            var staleCard = Assert.Single(model.DiscoveredAgents);

            model.AttachMesh(meshB, "machine-b");
            await model.RefreshCommand.ExecuteAsync(null);

            await model.WakeAgentCommand.ExecuteAsync(staleAgent);
            await model.SuspendAgentCommand.ExecuteAsync(staleAgent);
            await model.GrantTrustCommand.ExecuteAsync(staleCard);
            await model.RevokeTrustCommand.ExecuteAsync(staleCard);

            Assert.Empty(meshB.WokenAgentIds);
            Assert.Empty(meshB.SuspendedAgentIds);
            Assert.Empty(meshB.GrantedCardIds);
            Assert.Empty(meshB.RevokedCardIds);
        });

    [Fact]
    public async Task AgentMeshViewModel_RoomTranscript_PaginatesOver100Messages_TailsIncrementally_AndCapsWindow()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh();
            var room = MakeRoom("room-big", "BigRoom");
            mesh.Rooms.Add(room);
            mesh.MessagesByRoom[room.Id.Value] = [.. Enumerable.Range(1, PaginatedInitialCount).Select(seq => MakeMessage(room.Id.Value, seq, $"msg-{seq}"))];

            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            model.SelectedRoom = model.Rooms[0];
            await PumpUntilAsync(() => model.RoomMessages.Count == PaginatedInitialCount);

            Assert.Equal(1, model.RoomMessages[0].Seq);
            Assert.Equal(PaginatedInitialCount, model.RoomMessages[^1].Seq);
            Assert.Contains(mesh.ReadRequests, r => r.RoomId == room.Id.Value && r.AfterSeq == 0 && r.Limit == RoomPageSize);
            Assert.Contains(mesh.ReadRequests, r => r.RoomId == room.Id.Value && r.AfterSeq == RoomPageSize && r.Limit == RoomPageSize);

            mesh.ReadRequests.Clear();
            for (var seq = PaginatedInitialCount + 1; seq <= PaginatedAppendEnd; seq++)
                mesh.MessagesByRoom[room.Id.Value].Add(MakeMessage(room.Id.Value, seq, $"msg-{seq}"));

            await model.RefreshCommand.ExecuteAsync(null);

            Assert.Equal(PaginatedAppendEnd, model.RoomMessages.Count);
            Assert.Equal(PaginatedAppendEnd, model.RoomMessages[^1].Seq);
            Assert.All(mesh.ReadRequests, req => Assert.Equal(PaginatedInitialCount, req.AfterSeq));

            mesh.ReadRequests.Clear();
            for (var seq = PaginatedAppendEnd + 1; seq <= SlidingWindowTotalCount; seq++)
                mesh.MessagesByRoom[room.Id.Value].Add(MakeMessage(room.Id.Value, seq, $"msg-{seq}"));

            await mesh.PushChangeAsync(new RemoteMeshChange("rooms", EntityId: room.Id.Value));
            await PumpUntilAsync(() => model.RoomMessages.LastOrDefault()?.Seq == SlidingWindowTotalCount);

            Assert.Equal(SlidingWindowMaxCount, model.RoomMessages.Count);
            Assert.Equal(SlidingWindowTotalCount - SlidingWindowMaxCount + 1, model.RoomMessages[0].Seq);
            Assert.Equal(SlidingWindowTotalCount, model.RoomMessages[^1].Seq);
        });

    [Fact]
    public async Task AgentMeshViewModel_BindChannel_RejectsMissingInlineOrUnconfiguredSecretRef_AndForwardsValidSecretRef()
        => await HeadlessGui.RunAsync(async () =>
        {
            var mesh = new StubWorkspaceMesh();
            using var model = new AgentMeshViewModel();
            model.AttachMesh(mesh, "local");
            await model.RefreshCommand.ExecuteAsync(null);

            await mesh.PushChangeAsync(new RemoteMeshChange(
                "snapshot",
                new RemoteMeshSnapshot([], [], [], [], [], [], [], ["github-webhook-prod", "slack-signing-sec"])));
            await PumpUntilAsync(() => model.HasConfiguredChannelSecrets);

            Assert.Equal(["github-webhook-prod", "slack-signing-sec"], model.ChannelSecretRefs);

            model.ChannelAdapterKind = "github";
            model.ChannelKey = "org/repo";
            model.ChannelTargetAgentId = "agent-1";

            // Empty SecretRef rejected.
            model.ChannelSecretRef = "";
            await model.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);
            Assert.Contains("SecretRef", model.Status, StringComparison.Ordinal);

            // Inline SecretRef rejected in UI.
            model.ChannelSecretRef = "inline:raw-secret";
            await model.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);
            Assert.Contains("inline:", model.Status, StringComparison.Ordinal);

            // Unconfigured SecretRef rejected when server reports configured secret refs.
            model.ChannelSecretRef = "unknown-secret-ref";
            await model.BindChannelCommand.ExecuteAsync(null);
            Assert.Empty(mesh.BoundChannels);

            // Configured SecretRef succeeds and forwards SecretRef to BindChannelAsync.
            model.ChannelSecretRef = "github-webhook-prod";
            await model.BindChannelCommand.ExecuteAsync(null);

            var bound = Assert.Single(mesh.BoundChannels);
            Assert.Equal("github", bound.AdapterKind);
            Assert.Equal("org/repo", bound.ChannelKey);
            Assert.Equal("github-webhook-prod", bound.SecretRef);
            Assert.Single(model.Channels);
        });


    private static async Task<bool> ReadUntilAgentAsync(IAsyncEnumerator<RemoteMeshChange> reader, string agentName)
    {
        while (await reader.MoveNextAsync())
        {
            if (reader.Current.Snapshot?.Agents.Any(agent => agent.Name == agentName) == true)
                return true;
        }
        return false;
    }

    private sealed class StubWorkspaceServices : IWorkspaceServices
    {
        private readonly Func<IWorkspaceClient> _factory;
        private readonly FleetWorkspaceServices _inner;

        public StubWorkspaceServices(HarnessHome home, Func<IWorkspaceClient> factory)
        {
            _factory = factory;
            var store = new MachineStore(home);
            _inner = new FleetWorkspaceServices(store, new FleetOptions { LocalHome = home, AutoReconnect = false, StartLocalHost = null });
        }

        public HarnessHome? LocalHome => _inner.LocalHome;
        public IMachineCatalog Store => _inner.Store;
        public IMachineAdministration Administration => _inner.Administration;
        public IWorkspaceClient CreateClient() => _factory();
        public IWorkspaceProxyProbe CreateProxyProbe() => _inner.CreateProxyProbe();
        public Task SelectBorrowedOutboundAsync(string? machine, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ProxyProbeResult> ProbeBorrowedOutboundAsync(string machine, Guid operationId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class StubWorkspaceClient(IReadOnlyList<IWorkspaceMachine> machines) : IWorkspaceClient
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WhenDisposed => _disposed.Task;
        public event Action? Changed { add { } remove { } }
        public IReadOnlyList<IWorkspaceMachine> Machines => machines;
        public IWorkspaceMachine? Find(string name) => machines.FirstOrDefault(m => string.Equals(m.Machine.Name, name, StringComparison.Ordinal));
        public void Start() { }
        public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IReadOnlyList<FleetMachineStatus> Statuses() => [];
        public IReadOnlyList<FleetSession> Sessions() => [];
        public IReadOnlyList<FleetMachineGroup> Groups() => [];
        public IReadOnlyList<FleetPendingItem> Pending() => [];

        public async ValueTask DisposeAsync()
        {
            foreach (var machine in machines)
                await machine.DisposeAsync();
            _disposed.TrySetResult();
        }
    }

    private sealed class StubWorkspaceMachine : IWorkspaceMachine
    {
        private readonly CancellationTokenSource _lifetime = new();
        private readonly RemoteHostClient? _remoteClient;
        private readonly IWorkspaceHost? _host;

        public StubWorkspaceMachine(MachineSpec machine, RemoteHostClient? client)
        {
            Machine = machine;
            _remoteClient = client;
        }

        public StubWorkspaceMachine(MachineSpec machine, IWorkspaceHost host)
        {
            Machine = machine;
            _host = host;
        }

        public MachineSpec Machine { get; }
        public MachineConnectionState State => _host is not null || _remoteClient is not null ? MachineConnectionState.Connected : MachineConnectionState.Offline;
        public string? Detail => null;
        public HostInfo? Info => null;
        public HostHelloResponse? Hello => _host?.Hello ?? _remoteClient?.Hello;
        public IReadOnlyList<RemoteSessionSummary> Sessions => [];
        public RemotePendingList Pending => new([], []);
        public RemoteNotifyPage? Notifications => null;
        public int UnreadNotifications => 0;
        public IWorkspaceMachineNetwork Network => throw new NotSupportedException();

        public event Action<IWorkspaceMachine>? StateChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? SessionsChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? SubagentsChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? PendingChanged { add { } remove { } }
        public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged { add { } remove { } }

        public void Start() { }
        public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
        {
            if (_host is not null)
                return Task.FromResult(new WorkspaceHostLease(_host, _lifetime.Token, Task.CompletedTask));
            if (_remoteClient is null)
                throw new InvalidOperationException("offline");
            return Task.FromResult(new WorkspaceHostLease(_remoteClient, _lifetime.Token, _remoteClient.WhenClosed));
        }
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
            Func<IWorkspaceHost, CancellationToken, Task>? prepare = null)
            => throw new NotSupportedException();

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();
            _lifetime.Dispose();
            if (_remoteClient is not null)
                await _remoteClient.DisposeAsync();
        }
    }

    private static AgentProfile MakeAgent(string id, string name)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new AgentProfile(
            AgentId.Create(id),
            name,
            null,
            AgentBackendKind.Local,
            null,
            [],
            AgentLifecycleState.Suspended,
            null,
            null,
            null,
            null,
            null,
            now,
            now);
    }

    private static CollaborationRoom MakeRoom(string id, string name)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new CollaborationRoom(RoomId.Create(id), name, "owner", new RoomPolicy(), [], now, now);
    }

    private static RoomMessage MakeMessage(string roomId, long seq, string body)
        => new($"msg-{roomId}-{seq}", RoomId.Create(roomId), seq, "user", PrincipalKind.Human, "Owner", body, seq);

    private static DiscoveredAgentCard MakeCard(string cardId, string name)
        => new(cardId, name, "Peer", AgentBackendKind.A2a, $"https://peer.local/{cardId}", ["review"]);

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

    private sealed class StubWorkspaceMesh : IWorkspaceMesh
    {
        private readonly Channel<RemoteMeshChange> _changes = Channel.CreateUnbounded<RemoteMeshChange>();

        public List<AgentProfile> Agents { get; } = [];
        public List<RemoteExecutionTarget> Targets { get; } = [];
        public List<CollaborationRoom> Rooms { get; } = [];
        public Dictionary<string, List<RoomMessage>> MessagesByRoom { get; } = new(StringComparer.Ordinal);
        public List<DiscoveredAgentCard> Discovered { get; } = [];
        public List<AgentTrustRecord> TrustRecords { get; } = [];
        public List<ChannelBinding> BoundChannels { get; } = [];
        public List<AutomationTriggerRule> Triggers { get; } = [];
        public List<(string RoomId, long AfterSeq, int Limit)> ReadRequests { get; } = [];
        public List<string> WokenAgentIds { get; } = [];
        public List<string> SuspendedAgentIds { get; } = [];
        public List<string> GrantedCardIds { get; } = [];
        public List<string> RevokedCardIds { get; } = [];

        public bool YieldToThreadPool { get; set; }
        public Func<CancellationToken, Task<IReadOnlyList<AgentProfile>>>? OnListAgentsAsync { get; set; }
        public Func<string, long, int, CancellationToken, Task<IReadOnlyList<RoomMessage>>>? OnReadRoomMessagesAsync { get; set; }

        public ValueTask PushChangeAsync(RemoteMeshChange change)
            => _changes.Writer.WriteAsync(change, Ct);

        public IReadOnlyList<RoomMessage> ReadPaged(string roomId, long afterSeq, int limit)
        {
            if (!MessagesByRoom.TryGetValue(roomId, out var list))
                return [];
            return [.. list.Where(m => m.Seq > afterSeq).OrderBy(m => m.Seq).Take(limit)];
        }

        private async Task<T> MaybeYieldAsync<T>(Func<T> valueFactory, CancellationToken ct)
        {
            if (YieldToThreadPool)
                return await Task.Run(valueFactory, ct).ConfigureAwait(false);
            return valueFactory();
        }

        public async Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(CancellationToken cancellationToken = default)
        {
            if (OnListAgentsAsync is not null)
                return await OnListAgentsAsync(cancellationToken).ConfigureAwait(false);
            return await MaybeYieldAsync<IReadOnlyList<AgentProfile>>(() => [.. Agents], cancellationToken).ConfigureAwait(false);
        }

        public Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, CancellationToken cancellationToken = default)
            => MaybeYieldAsync(() =>
            {
                var created = MakeAgent($"agent-{Agents.Count + 1}", request.Name);
                Agents.Add(created);
                return created;
            }, cancellationToken);

        public Task<AgentProfile> WakeAgentAsync(string agentId, CancellationToken cancellationToken = default)
        {
            WokenAgentIds.Add(agentId);
            var existing = Agents.First(a => a.AgentId.Value == agentId) with { State = AgentLifecycleState.Idle };
            return Task.FromResult(existing);
        }

        public Task<bool> SuspendAgentAsync(string agentId, CancellationToken cancellationToken = default)
        {
            SuspendedAgentIds.Add(agentId);
            return Task.FromResult(true);
        }

        public Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentDeliveryResult("env-1", AgentDeliveryStatus.DeliveredLive, AgentId.Create(request.AgentId)));

        public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
            => MaybeYieldAsync<IReadOnlyList<RemoteExecutionTarget>>(() => [.. Targets], cancellationToken);

        public Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(CancellationToken cancellationToken = default)
            => MaybeYieldAsync<IReadOnlyList<CollaborationRoom>>(() => [.. Rooms], cancellationToken);

        public Task<CollaborationRoom> CreateRoomAsync(string name, RoomPolicy? policy = null, CancellationToken cancellationToken = default)
        {
            var room = MakeRoom($"room-{Rooms.Count + 1}", name);
            Rooms.Add(room);
            return Task.FromResult(room);
        }

        public Task<RoomInvite> CreateInviteAsync(string roomId, RoomRole role, int? ttlSeconds = null, int maxUses = 1, CancellationToken cancellationToken = default)
            => Task.FromResult(new RoomInvite("inv-1", RoomId.Create(roomId), "tok-1", role, "owner", 0, 0));

        public Task<CollaborationRoom> JoinRoomAsync(string token, string? agentId = null, CancellationToken cancellationToken = default)
            => Task.FromResult(Rooms[0]);

        public Task<RoomMessage> PostRoomMessageAsync(string roomId, string body, string? targetAgentId = null, string? replyToMessageId = null, CancellationToken cancellationToken = default)
        {
            if (!MessagesByRoom.TryGetValue(roomId, out var list))
            {
                list = [];
                MessagesByRoom[roomId] = list;
            }
            var nextSeq = list.Count == 0 ? 1 : list[^1].Seq + 1;
            var msg = MakeMessage(roomId, nextSeq, body);
            list.Add(msg);
            return Task.FromResult(msg);
        }

        public async Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(string roomId, long afterSeq = 0, int limit = 100, CancellationToken cancellationToken = default)
        {
            ReadRequests.Add((roomId, afterSeq, limit));
            if (OnReadRoomMessagesAsync is not null)
                return await OnReadRoomMessagesAsync(roomId, afterSeq, limit, cancellationToken).ConfigureAwait(false);
            return await MaybeYieldAsync(() => ReadPaged(roomId, afterSeq, limit), cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAgentsAsync(string? query = null, CancellationToken cancellationToken = default)
            => MaybeYieldAsync<IReadOnlyList<DiscoveredAgentCard>>(() => [.. Discovered], cancellationToken);

        public Task<AgentTrustRecord> GrantTrustAsync(string cardId, AgentTrustPermissions permissions, string? note = null, CancellationToken cancellationToken = default)
        {
            GrantedCardIds.Add(cardId);
            return Task.FromResult(new AgentTrustRecord(cardId, cardId, "https://peer.local", AgentTrustStatus.Trusted, permissions, "owner", 0, note));
        }

        public Task<AgentTrustRecord> RevokeTrustAsync(string cardId, string? reason = null, CancellationToken cancellationToken = default)
        {
            RevokedCardIds.Add(cardId);
            return Task.FromResult(new AgentTrustRecord(cardId, cardId, "https://peer.local", AgentTrustStatus.Revoked, new AgentTrustPermissions(), "owner", 0, reason));
        }

        public Task<IReadOnlyList<AgentTrustRecord>> ListTrustAsync(CancellationToken cancellationToken = default)
            => MaybeYieldAsync<IReadOnlyList<AgentTrustRecord>>(() => [.. TrustRecords], cancellationToken);

        public Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken = default)
            => MaybeYieldAsync<IReadOnlyList<ChannelBinding>>(() => [.. BoundChannels], cancellationToken);

        public Task<ChannelBinding> BindChannelAsync(ChannelBinding binding, CancellationToken cancellationToken = default)
        {
            BoundChannels.Add(binding);
            return Task.FromResult(binding);
        }

        public Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken = default)
            => MaybeYieldAsync<IReadOnlyList<AutomationTriggerRule>>(() => [.. Triggers], cancellationToken);

        public async IAsyncEnumerable<RemoteMeshChange> MeshChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var change in _changes.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return change;
        }
    }

    private sealed class StubWorkspaceHost(IWorkspaceMesh mesh) : IWorkspaceHost
    {
        public HostHelloResponse Hello { get; } = new(
            true,
            1,
            "test",
            null,
            [
                MeshProtocol.CapabilityMesh,
                MeshProtocol.CapabilityRooms,
                MeshProtocol.CapabilityDiscovery,
                MeshProtocol.CapabilityChannels,
            ]);

        public bool Supports(string capability) => Hello.Capabilities?.Contains(capability, StringComparer.Ordinal) == true;
        public T? GetCapability<T>() where T : class => mesh as T;
        public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public IWorkspaceAgents Agent => throw new NotSupportedException();
        public IWorkspaceFiles Files => throw new NotSupportedException();
        public IWorkspaceGit Git => throw new NotSupportedException();
        public IWorkspaceNotifications Notifications => throw new NotSupportedException();
        public IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
        public IWorkspacePlugins Plugins => throw new NotSupportedException();
        public IWorkspaceNetwork Network => throw new NotSupportedException();
        public IWorkspaceTerminals Pty => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => throw new NotSupportedException();
        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => throw new NotSupportedException();
        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
