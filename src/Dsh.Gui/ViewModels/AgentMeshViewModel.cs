using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.RemoteHost;
using Dsh.Transport;
using Dsh.Workspace;
using StreamJsonRpc;

namespace Dsh.Gui.ViewModels;

/** Workbench coordinator view model for 0.5.0 persistent agents, rooms, and external channels. */
public sealed partial class AgentMeshViewModel : ObservableObject, IDisposable
{
    private readonly record struct RefreshPollResult(
        IReadOnlyList<AgentProfile>? Agents,
        IReadOnlyList<CollaborationRoom>? Rooms,
        IReadOnlyList<RoomMessage>? RoomMessages,
        IReadOnlyList<ChannelBinding>? Channels,
        IReadOnlyList<AutomationTriggerRule>? Triggers,
        IReadOnlyList<AgentDiscoveryEntry>? DiscoveredAgents,
        HostBoardSnapshot? Board,
        IReadOnlyList<LanPeerBeacon>? LanBeacons,
        IReadOnlyList<RemoteApprovalRequest>? PendingApprovals);

    private readonly IWorkspaceClient? _workspace;
    private readonly FleetWorkspace? _fleet;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _watchGate = new();
    private readonly Lock _lifecycleGate = new();
    private CancellationTokenSource? _lifetime = new();
    private int _activeOperations;
    private bool _resourcesDisposed;
    private long _machineGeneration;
    private IWorkspaceMesh? _activeMesh;
    private CancellationTokenSource? _refreshCts;
    private bool _suppressMachineSelectionRefresh;
    private IWorkspaceMesh? _directMesh;
    private IWorkspaceHost? _directHost;
    private IWorkspaceMesh? _watchedMesh;
    private long _watchedGeneration;
    private long _watchSnapshotVersion;
    private CancellationTokenSource? _watchCancellation;
    private volatile bool _disposed;

    public AgentMeshViewModel(FleetWorkspace fleet)
    {
        _fleet = fleet;
        Agents = new(this);
        Rooms = new(this);
        Channels = new(this);
        Cockpit = new(this);
        _fleet.Changed += OnWorkspaceChanged;
        RefreshMachineNames();
    }

    public AgentMeshViewModel(IWorkspaceClient? workspace = null)
    {
        _workspace = workspace;
        Agents = new(this);
        Rooms = new(this);
        Channels = new(this);
        Cockpit = new(this);
        if (_workspace is not null)
            _workspace.Changed += OnWorkspaceChanged;
        RefreshMachineNames();
    }

    public MeshAgentsViewModel Agents { get; }
    public MeshRoomsViewModel Rooms { get; }
    public MeshChannelsViewModel Channels { get; }
    public MeshCockpitViewModel Cockpit { get; }
    public ObservableCollection<string> MachineNames { get; } = [];

    [ObservableProperty] private string _selectedMachine = MachineSpec.LocalName;
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "选择机器并刷新智能体网络。";

    internal bool IsDisposed => _disposed;
    internal long MachineGeneration => Volatile.Read(ref _machineGeneration);
    internal bool IsActiveMesh(IWorkspaceMesh mesh) => ReferenceEquals(mesh, _activeMesh);
    internal void SetStatus(string status) => Status = status;
    private IWorkspaceClient? CurrentWorkspace => _fleet?.Client ?? _workspace;

    partial void OnIsBusyChanged(bool value)
    {
        Agents.IsBusy = value;
        Rooms.IsBusy = value;
        Channels.IsBusy = value;
        Cockpit.IsBusy = value;
    }

    partial void OnSelectedMachineChanged(string value)
    {
        if (_disposed || _directMesh is not null || _suppressMachineSelectionRefresh)
            return;
        ResetMachineScope();
        _ = RefreshAsync(CancellationToken.None);
    }

    /** Binds directly to a connected mesh capability (useful for tests and standalone hosts). */
    public void AttachMesh(IWorkspaceMesh? mesh, string machineName = MachineSpec.LocalName, IWorkspaceHost? host = null)
    {
        ResetMachineScope();
        _directMesh = mesh;
        _directHost = host;
        _activeMesh = mesh;
        if (!MachineNames.Contains(machineName))
            MachineNames.Add(machineName);
        _suppressMachineSelectionRefresh = true;
        try { SelectedMachine = machineName; }
        finally { _suppressMachineSelectionRefresh = false; }
        IsConnected = mesh is not null;
        if (mesh is not null)
            StartWatch(mesh, MachineGeneration);
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var scope = BeginRefreshScope(cancellationToken);
        if (scope is null)
            return;
        var (refreshLinked, linked, generation, machineName) = scope.Value;
        var gateAcquired = false;
        var busySet = false;
        try
        {
            await _refreshGate.WaitAsync(linked.Token);
            gateAcquired = true;
            if (!await TryEnterRefreshUiAsync(generation, machineName))
                return;
            busySet = true;
            await ExecuteRefreshBodyAsync(generation, machineName, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            await ReportErrorOnUiAsync(generation, machineName, linked.Token, $"刷新失败：{error.Message}");
        }
        finally
        {
            await FinishBusyAsync(busySet);
            if (gateAcquired)
                _refreshGate.Release();
            refreshLinked.Dispose();
            EndOperation(linked);
        }
    }

    private async Task ExecuteRefreshBodyAsync(long generation, string machineName, CancellationToken ct)
    {
        var (mesh, host) = await ResolveMeshAsync(machineName, ct);
        if (!IsMachineCurrent(generation, machineName))
            return;
        if (mesh is null)
        {
            await ApplyDisconnectedUiAsync(generation, machineName);
            return;
        }
        var (selectedRoomId, afterSeq, isSameLoadedRoom, watchVersion) = await PrepareConnectedRefreshAsync(mesh, generation, machineName);
        if (!IsMachineCurrent(generation, machineName))
            return;
        var poll = await FetchRefreshPollAsync(mesh, host, selectedRoomId, afterSeq, ct);
        await ApplyRefreshPollOnUiAsync(generation, machineName, watchVersion, selectedRoomId, isSameLoadedRoom, poll);
    }

    private async Task<RefreshPollResult> FetchRefreshPollAsync(
        IWorkspaceMesh mesh,
        IWorkspaceHost? host,
        string? selectedRoomId,
        long afterSeq,
        CancellationToken ct)
    {
        var agents = (host?.Supports(MeshProtocol.CapabilityMesh) ?? true)
            ? await TryCallAsync(() => mesh.ListAgentsAsync(ct), [])
            : null;
        var (rooms, messages) = (host?.Supports(MeshProtocol.CapabilityRooms) ?? true)
            ? await FetchRoomsAndTailAsync(mesh, selectedRoomId, afterSeq, ct)
            : (null, null);
        var (channels, triggers) = (host?.Supports(MeshProtocol.CapabilityChannels) ?? true)
            ? (await TryCallAsync(() => mesh.ListChannelsAsync(ct), []), await TryCallAsync(() => mesh.ListTriggersAsync(ct), []))
            : ((IReadOnlyList<ChannelBinding>?)null, (IReadOnlyList<AutomationTriggerRule>?)null);
        IReadOnlyList<AgentDiscoveryEntry>? discovered = null;
        HostBoardSnapshot? board = null;
        IReadOnlyList<LanPeerBeacon>? lanBeacons = null;
        IReadOnlyList<RemoteApprovalRequest>? pendingApprovals = null;
        if (host?.Supports(MeshProtocol.CapabilityDiscovery) ?? false)
        {
            discovered = await TryCallAsync(() => mesh.DiscoverAgentsAsync(Cockpit.BuildQuery(), ct), []).ConfigureAwait(false);
            board = await TryCallAsync(() => mesh.ReadBoardAsync(new HostBoardReadRequest(Cockpit.BoardId), ct), new HostBoardSnapshot(Cockpit.BoardId, [], [], 0, false)).ConfigureAwait(false);
            lanBeacons = await TryCallAsync(() => mesh.ListLanPeersAsync(ct), []).ConfigureAwait(false);
            if (host is not null)
            {
                var pending = await TryCallAsync(() => host.ListPendingAsync(ct), new RemotePendingList([], [])).ConfigureAwait(false);
                pendingApprovals = pending.Approvals;
            }
        }
        return new RefreshPollResult(agents, rooms, messages, channels, triggers, discovered, board, lanBeacons, pendingApprovals);
    }

    private static async Task<(IReadOnlyList<CollaborationRoom> Rooms, IReadOnlyList<RoomMessage>? Messages)> FetchRoomsAndTailAsync(
        IWorkspaceMesh mesh,
        string? selectedRoomId,
        long afterSeq,
        CancellationToken ct)
    {
        var rooms = await TryCallAsync(() => mesh.ListRoomsAsync(ct), []);
        List<RoomMessage>? messages = null;
        if (selectedRoomId is not null && rooms.Any(room => string.Equals(room.Id.Value, selectedRoomId, StringComparison.Ordinal)))
            messages = await TryCallAsync(() => MeshRoomsViewModel.FetchMessagesSinceAsync(mesh, selectedRoomId, afterSeq, ct), []);
        return (rooms, messages);
    }

    private Task ApplyRefreshPollOnUiAsync(
        long generation,
        string machineName,
        long watchVersion,
        string? selectedRoomId,
        bool isSameLoadedRoom,
        RefreshPollResult poll)
        => InvokeOnUiAsync(() =>
        {
            if (!IsMachineCurrent(generation, machineName))
                return;
            // Avoid overwriting newer live-pushed mesh state with stale pre-push RPC poll results.
            if (Volatile.Read(ref _watchSnapshotVersion) == watchVersion)
            {
                if (poll.Agents is not null)
                    Agents.Sync(poll.Agents);
                if (poll.Rooms is not null)
                {
                    Rooms.Sync(poll.Rooms);
                    if (selectedRoomId is not null && poll.RoomMessages is not null
                        && string.Equals(Rooms.SelectedRoom?.Id.Value, selectedRoomId, StringComparison.Ordinal))
                    {
                        Rooms.ApplyMessages(selectedRoomId, poll.RoomMessages, replace: !isSameLoadedRoom);
                    }
                }
                if (poll.Channels is not null)
                    SyncCollection(Channels.Items, poll.Channels);
                if (poll.Triggers is not null)
                    SyncCollection(Channels.Triggers, poll.Triggers);
                if (poll.DiscoveredAgents is not null)
                    Cockpit.SyncDiscovery(poll.DiscoveredAgents);
                if (poll.Board is not null)
                    Cockpit.SyncBoard(poll.Board);
                if (poll.LanBeacons is not null)
                    Cockpit.SyncLanBeacons(poll.LanBeacons);
                if (poll.PendingApprovals is not null)
                    Cockpit.SyncPendingApprovals(poll.PendingApprovals);
            }
            Status = $"已同步 {machineName}：Agents={Agents.Items.Count}, Rooms={Rooms.Items.Count}, Channels={Channels.Items.Count}";
        });

    internal async Task ExecuteMutationAsync(Func<IWorkspaceMesh, long, CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        var linked = TryBeginOperation(cancellationToken);
        if (linked is null)
            return;
        var busySet = false;
        long generation = 0;
        var machineName = "";
        try
        {
            var bound = await CaptureMutationTargetAsync();
            if (bound.Disposed || !IsMachineCurrent(bound.Generation, bound.MachineName))
                return;
            generation = bound.Generation;
            machineName = bound.MachineName;
            busySet = true;
            var mesh = bound.Mesh ?? await ResolveAndCacheMeshAsync(generation, machineName, linked.Token);
            if (mesh is not null)
                await action(mesh, generation, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            await ReportErrorOnUiAsync(generation, machineName, linked.Token, $"操作失败：{error.Message}");
        }
        finally
        {
            await FinishBusyAsync(busySet);
            EndOperation(linked);
        }
    }

    internal async Task RefreshAgentsAndRoomsAsync(IWorkspaceMesh mesh, long generation, CancellationToken ct, Action onApplied)
    {
        var agents = await TryCallAsync(() => mesh.ListAgentsAsync(ct), []).ConfigureAwait(false);
        var rooms = await TryCallAsync(() => mesh.ListRoomsAsync(ct), []).ConfigureAwait(false);
        await InvokeOnUiAsync(() =>
        {
            if (!IsMutationCurrent(generation, mesh))
                return;
            Agents.Sync(agents);
            Rooms.Sync(rooms);
            onApplied();
        });
    }

    internal async Task<(IWorkspaceMesh? Mesh, IWorkspaceHost? Host)> ResolveMeshAsync(string machineName, CancellationToken cancellationToken)
    {
        if (_directMesh is not null)
            return (_directMesh, _directHost);
        var machine = CurrentWorkspace?.Find(machineName);
        if (machine is null || machine.State != MachineConnectionState.Connected)
            return (null, null);
        var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
        return (lease.Client.GetCapability<IWorkspaceMesh>(), lease.Client);
    }

    internal static async Task<T> TryCallAsync<T>(Func<Task<T>> call, T fallback)
    {
        try { return await call().ConfigureAwait(false); }
        catch (Exception error) when (error is JsonRpcException or RemoteInvocationException or NotSupportedException) { return fallback; }
    }

    private void StartWatch(IWorkspaceMesh mesh, long generation)
    {
        CancellationTokenSource signal;
        lock (_watchGate)
        {
            if (_disposed || generation != MachineGeneration)
                return;
            if (ReferenceEquals(_watchedMesh, mesh) && _watchCancellation is not null && _watchedGeneration == generation)
                return;
            StopWatchLocked();
            _watchedMesh = mesh;
            _watchedGeneration = generation;
            signal = new CancellationTokenSource();
            _watchCancellation = signal;
        }
        _ = WatchMeshChangesAsync(mesh, generation, signal);
    }

    private void StopWatch()
    {
        lock (_watchGate)
            StopWatchLocked();
    }

    private void StopWatchLocked()
    {
        _watchedMesh = null;
        if (_watchCancellation is not { } signal)
            return;
        _watchCancellation = null;
        signal.Cancel();
    }

    private async Task WatchMeshChangesAsync(IWorkspaceMesh mesh, long generation, CancellationTokenSource signal)
    {
        try
        {
            await foreach (var change in mesh.MeshChangesAsync(signal.Token).ConfigureAwait(false))
            {
                if (!IsWatchCurrent(mesh, generation, signal))
                    break;
                var roomTail = await ApplyWatchChangeAsync(mesh, generation, signal, change).ConfigureAwait(false);
                if (roomTail is { } tail)
                    await TailRoomMessagesAfterWatchAsync(mesh, generation, signal, tail.RoomId, tail.AfterSeq).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or JsonRpcException or RemoteInvocationException)
        {
        }
        finally
        {
            ClearFinishedWatch(signal);
        }
    }

    private async Task<(string RoomId, long AfterSeq)?> ApplyWatchChangeAsync(
        IWorkspaceMesh mesh,
        long generation,
        CancellationTokenSource signal,
        RemoteMeshChange change)
    {
        (string RoomId, long AfterSeq)? result = null;
        await InvokeOnUiAsync(() =>
        {
            if (!IsWatchCurrent(mesh, generation, signal))
                return;
            if (change.Snapshot is { } snapshot)
            {
                Interlocked.Increment(ref _watchSnapshotVersion);
                ApplySnapshot(snapshot);
            }
            if (change.Area is MeshChangeArea.Rooms or MeshChangeArea.Snapshot && Rooms.SelectedRoom is { } room
                && (change.Area == MeshChangeArea.Snapshot || string.IsNullOrEmpty(change.EntityId) || string.Equals(change.EntityId, room.Id.Value, StringComparison.Ordinal)))
            {
                var tail = Rooms.CaptureTailState();
                if (tail.RoomId is not null)
                    result = (tail.RoomId, tail.AfterSeq);
            }
        }).ConfigureAwait(false);
        return result;
    }

    private async Task TailRoomMessagesAfterWatchAsync(IWorkspaceMesh mesh, long generation, CancellationTokenSource signal, string roomId, long afterSeq)
    {
        if (!IsWatchCurrent(mesh, generation, signal))
            return;
        var messages = await TryCallAsync(() => MeshRoomsViewModel.FetchMessagesSinceAsync(mesh, roomId, afterSeq, signal.Token), []).ConfigureAwait(false);
        if (messages.Count == 0 || !IsWatchCurrent(mesh, generation, signal))
            return;
        await InvokeOnUiAsync(() =>
        {
            if (IsWatchCurrent(mesh, generation, signal))
                Rooms.ApplyTailAfterWatch(roomId, messages);
        }).ConfigureAwait(false);
    }

    private void ClearFinishedWatch(CancellationTokenSource signal)
    {
        lock (_watchGate)
        {
            if (ReferenceEquals(_watchCancellation, signal))
            {
                _watchCancellation = null;
                _watchedMesh = null;
            }
        }
        signal.Dispose();
    }

    private void ApplySnapshot(RemoteMeshSnapshot snapshot)
    {
        if (_disposed)
            return;
        if (snapshot.Agents is { } agents)
            Agents.Sync(agents);
        if (snapshot.Rooms is { } rooms)
            Rooms.Sync(rooms);
        if (snapshot.ShareSpaceIds is { } shareSpaceIds)
            Rooms.SyncSpaces(shareSpaceIds);
        if (snapshot.Channels is not null || snapshot.Triggers is not null || snapshot.ChannelSecretRefs is not null || snapshot.ChannelAdapterKinds is not null)
            Channels.Sync(snapshot.Channels, snapshot.Triggers, snapshot.ChannelSecretRefs, snapshot.ChannelAdapterKinds);
    }

    private void ResetMachineScope()
    {
        CancellationTokenSource? refreshCts;
        lock (_lifecycleGate)
        {
            _machineGeneration++;
            refreshCts = _refreshCts;
            _refreshCts = null;
        }
        CancelAndDispose(refreshCts);
        StopWatch();
        _activeMesh = null;
        Agents.Reset();
        Rooms.Reset();
        Channels.Reset();
        Cockpit.Reset();
    }

    internal (bool Active, CancellationTokenSource? Previous, long MachineGen, long RoomGen, string MachineName, IWorkspaceMesh? BoundMesh, CancellationTokenSource? Linked)
        BeginRoomScope(CancellationToken external, Func<long> nextRoomGen, Func<CancellationTokenSource, CancellationTokenSource?> swapRoomCts)
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _lifetime is null)
                return default;
            var roomCts = new CancellationTokenSource();
            var previous = swapRoomCts(roomCts);
            var linked = CancellationTokenSource.CreateLinkedTokenSource(external, roomCts.Token);
            return (true, previous, _machineGeneration, nextRoomGen(), SelectedMachine, _activeMesh, linked);
        }
    }

    internal CancellationTokenSource? CancelRoomScope(Func<long> nextRoomGen, Func<CancellationTokenSource?> clearRoomCts)
    {
        lock (_lifecycleGate)
        {
            _ = nextRoomGen();
            return clearRoomCts();
        }
    }

    private (CancellationTokenSource RefreshLinked, CancellationTokenSource OperationLinked, long Generation, string MachineName)?
        BeginRefreshScope(CancellationToken external)
    {
        CancellationTokenSource refreshLinked;
        long generation;
        string machineName;
        lock (_lifecycleGate)
        {
            if (_disposed || _lifetime is null)
                return null;
            _refreshCts ??= new CancellationTokenSource();
            generation = _machineGeneration;
            machineName = SelectedMachine;
            refreshLinked = CancellationTokenSource.CreateLinkedTokenSource(external, _refreshCts.Token);
        }
        var linked = TryBeginOperation(refreshLinked.Token);
        if (linked is null)
        {
            refreshLinked.Dispose();
            return null;
        }
        return (refreshLinked, linked, generation, machineName);
    }

    private async Task<bool> TryEnterRefreshUiAsync(long generation, string machineName)
    {
        if (!IsMachineCurrent(generation, machineName))
            return false;
        var busySet = false;
        await InvokeOnUiAsync(() =>
        {
            if (!IsMachineCurrent(generation, machineName))
                return;
            IsBusy = true;
            busySet = true;
        });
        return busySet && IsMachineCurrent(generation, machineName);
    }

    private async Task<(string? RoomId, long AfterSeq, bool IsSame, long WatchVersion)> PrepareConnectedRefreshAsync(
        IWorkspaceMesh mesh, long generation, string machineName)
    {
        string? roomId = null;
        long afterSeq = 0;
        var isSame = false;
        long watchVersion = 0;
        await InvokeOnUiAsync(() =>
        {
            if (!IsMachineCurrent(generation, machineName))
                return;
            _activeMesh = mesh;
            IsConnected = true;
            StartWatch(mesh, generation);
            watchVersion = Volatile.Read(ref _watchSnapshotVersion);
            (roomId, afterSeq, isSame) = Rooms.CaptureTailState();
        });
        return (roomId, afterSeq, isSame, watchVersion);
    }

    private Task ApplyDisconnectedUiAsync(long generation, string machineName)
        => InvokeOnUiAsync(() =>
        {
            if (!IsMachineCurrent(generation, machineName))
                return;
            ResetMachineScope();
            IsConnected = false;
            Status = $"{machineName} 未连接或不支持 0.5.0 智能体网络能力。";
        });

    private async Task<(bool Disposed, long Generation, string MachineName, IWorkspaceMesh? Mesh)> CaptureMutationTargetAsync()
    {
        var disposed = true;
        long generation = 0;
        var machineName = "";
        IWorkspaceMesh? boundMesh = null;
        await InvokeOnUiAsync(() =>
        {
            if (_disposed)
                return;
            disposed = false;
            generation = MachineGeneration;
            machineName = SelectedMachine;
            boundMesh = _activeMesh;
            IsBusy = true;
        });
        return (disposed, generation, machineName, boundMesh);
    }

    private async Task<IWorkspaceMesh?> ResolveAndCacheMeshAsync(long generation, string machineName, CancellationToken ct)
    {
        var (resolved, _) = await ResolveMeshAsync(machineName, ct);
        if (!IsMachineCurrent(generation, machineName))
            return null;
        if (resolved is not null)
        {
            await InvokeOnUiAsync(() =>
            {
                if (IsMachineCurrent(generation, machineName) && _activeMesh is null)
                    _activeMesh = resolved;
            });
            return resolved;
        }
        await InvokeOnUiAsync(() =>
        {
            if (IsMachineCurrent(generation, machineName))
                Status = $"{machineName} 未连接或不支持智能体网络。";
        });
        return null;
    }

    private Task ReportErrorOnUiAsync(long generation, string machineName, CancellationToken ct, string message)
        => _disposed || ct.IsCancellationRequested
            ? Task.CompletedTask
            : InvokeOnUiAsync(() =>
            {
                if (IsMachineCurrent(generation, machineName))
                    Status = message;
            });

    private Task FinishBusyAsync(bool busySet)
        => !busySet || _disposed
            ? Task.CompletedTask
            : InvokeOnUiAsync(() =>
            {
                if (!_disposed)
                    IsBusy = false;
            });

    private bool IsMachineCurrent(long generation, string machineName)
        => !_disposed && generation == MachineGeneration && string.Equals(SelectedMachine, machineName, StringComparison.Ordinal);

    internal bool IsMutationCurrent(long generation, IWorkspaceMesh mesh)
        => !_disposed && generation == MachineGeneration && ReferenceEquals(mesh, _activeMesh);

    private bool IsWatchCurrent(IWorkspaceMesh mesh, long generation, CancellationTokenSource signal)
    {
        lock (_watchGate)
            return !_disposed && !signal.IsCancellationRequested && generation == MachineGeneration && ReferenceEquals(_watchedMesh, mesh);
    }

    internal static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    internal static void SyncCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        target.Clear();
        foreach (var item in source)
            target.Add(item);
    }

    private void OnWorkspaceChanged() => RunOnUi(() =>
    {
        if (_disposed)
            return;
        RefreshMachineNames();
        if (_directMesh is null)
            _ = SyncWatchWithWorkspaceAsync();
    });

    private async Task SyncWatchWithWorkspaceAsync()
    {
        if (_disposed || _directMesh is not null)
            return;
        var machine = CurrentWorkspace?.Find(SelectedMachine);
        if (machine is null || machine.State != MachineConnectionState.Connected)
        {
            await SetWatchDisconnectedUiAsync();
            return;
        }
        var mesh = await TryResolveWorkspaceMeshAsync(machine);
        if (mesh is null)
            return;
        bool needsRestart;
        lock (_watchGate)
            needsRestart = !ReferenceEquals(_watchedMesh, mesh) || _watchCancellation is null;
        if (needsRestart)
            await RefreshAsync(CancellationToken.None);
    }

    private async Task<IWorkspaceMesh?> TryResolveWorkspaceMeshAsync(IWorkspaceMachine machine)
    {
        CancellationToken lifetimeToken;
        lock (_lifecycleGate)
            lifetimeToken = _disposed || _lifetime is null ? new CancellationToken(true) : _lifetime.Token;
        if (lifetimeToken.IsCancellationRequested)
            return null;
        WorkspaceHostLease lease;
        try { lease = await machine.WaitConnectedAsync(lifetimeToken); }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { return null; }
        if (_disposed || _directMesh is not null)
            return null;
        var mesh = lease.Client.GetCapability<IWorkspaceMesh>();
        if (mesh is null)
            await SetWatchDisconnectedUiAsync();
        return mesh;
    }

    private Task SetWatchDisconnectedUiAsync() => InvokeOnUiAsync(() =>
    {
        if (_disposed)
            return;
        ResetMachineScope();
        IsConnected = false;
    });

    private void RefreshMachineNames()
    {
        if (CurrentWorkspace is not { } workspace)
            return;
        List<string> names = [.. workspace.Machines.Select(machine => machine.Machine.Name)];
        if (names.SequenceEqual(MachineNames))
            return;
        var current = SelectedMachine;
        SyncCollection(MachineNames, names);
        if (MachineNames.Contains(current))
            SelectedMachine = current;
        else if (MachineNames.Count > 0)
            SelectedMachine = MachineNames[0];
    }

    internal static Task InvokeOnUiAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static void RunOnUi(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    internal CancellationTokenSource? TryBeginOperation(CancellationToken external)
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _lifetime is null)
                return null;
            _activeOperations++;
            return CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, external);
        }
    }

    internal void EndOperation(CancellationTokenSource linked)
    {
        CancellationTokenSource? lifetimeToDispose = null;
        var disposeGate = false;
        lock (_lifecycleGate)
        {
            _activeOperations--;
            if (_disposed && _activeOperations == 0 && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                lifetimeToDispose = _lifetime;
                _lifetime = null;
                disposeGate = true;
            }
        }
        linked.Dispose();
        lifetimeToDispose?.Dispose();
        if (disposeGate)
            _refreshGate.Dispose();
    }

    public void Dispose()
    {
        CancellationTokenSource? lifetimeToDispose = null;
        CancellationTokenSource? refreshCts;
        var disposeGate = false;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_fleet is not null) _fleet.Changed -= OnWorkspaceChanged;
            if (_workspace is not null) _workspace.Changed -= OnWorkspaceChanged;
            refreshCts = _refreshCts;
            _refreshCts = null;
            StopWatch();
            _lifetime?.Cancel();
            if (_activeOperations == 0 && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                lifetimeToDispose = _lifetime;
                _lifetime = null;
                disposeGate = true;
            }
        }
        Rooms.Reset();
        CancelAndDispose(refreshCts);
        lifetimeToDispose?.Dispose();
        if (disposeGate)
            _refreshGate.Dispose();
    }
}
