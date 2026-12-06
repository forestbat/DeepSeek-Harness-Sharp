using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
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

public sealed record DiscoveredAgentRowViewModel(
    DiscoveredAgentCard Card,
    AgentTrustRecord? TrustRecord)
{
    public string CardId => Card.CardId;
    public string Name => Card.Name;
    public string Description => Card.Description;
    public string Endpoint => Card.Endpoint;
    public AgentBackendKind BackendKind => Card.BackendKind;
    public AgentTrustStatus TrustStatus => TrustRecord?.Status ?? AgentTrustStatus.Discovered;
    public bool IsTrusted => TrustStatus == AgentTrustStatus.Trusted;
    public string TrustBadge => IsTrusted ? "已信任 (Trusted)" : $"未信任 ({TrustStatus})";
    public string CapabilitiesText => Card.Capabilities.Count > 0 ? string.Join(", ", Card.Capabilities) : "无";
    public int GrantedPermissionCount => MeshSnapshotProjector.CountGrantedPermissions(TrustRecord?.Permissions);
    public string TrustProgressText => $"{GrantedPermissionCount}/6 项权限";
}

/** Workbench view model for 0.5.0 persistent agents, rooms, discovery/trust and external channels. */
public sealed partial class AgentMeshViewModel : ObservableObject, IDisposable
{
    private const int RoomMessagePageSize = 100;
    private const int MaxDisplayedRoomMessages = 200;
    private const string InlineSecretPrefix = "inline:";
    private static readonly HashSet<string> InboundSecretRequiredAdapters = new(StringComparer.OrdinalIgnoreCase)
    {
        "github",
        "webhook",
        "slack",
        "discord",
    };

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
    private long _roomLoadGeneration;
    private CancellationTokenSource? _roomLoadCts;
    private bool _suppressRoomSelectionLoad;
    private bool _suppressMachineSelectionRefresh;
    private string? _loadedRoomId;
    private long _roomLastSeq;
    private IWorkspaceMesh? _directMesh;
    private IWorkspaceHost? _directHost;
    private IWorkspaceMesh? _watchedMesh;
    private long _watchedGeneration;
    private CancellationTokenSource? _watchCancellation;
    private volatile bool _disposed;
    private bool _syncingTopologySelection;

    public AgentMeshViewModel(FleetWorkspace fleet)
    {
        _fleet = fleet;
        _fleet.Changed += OnWorkspaceChanged;
        _selectedDetail = MeshSnapshotProjector.BuildDetail(_topology, _selectedTopologyNodeId, Agents, Targets, Rooms, DiscoveredAgents, Channels, Triggers);
        RefreshMachineNames();
        RefreshTopology();
    }

    public AgentMeshViewModel(IWorkspaceClient? workspace = null)
    {
        _workspace = workspace;
        if (_workspace is not null)
            _workspace.Changed += OnWorkspaceChanged;
        _selectedDetail = MeshSnapshotProjector.BuildDetail(_topology, _selectedTopologyNodeId, Agents, Targets, Rooms, DiscoveredAgents, Channels, Triggers);
        RefreshMachineNames();
        RefreshTopology();
    }

    private IWorkspaceClient? CurrentWorkspace => _fleet?.Client ?? _workspace;

    public ObservableCollection<string> MachineNames { get; } = [];
    public ObservableCollection<AgentProfile> Agents { get; } = [];
    public ObservableCollection<RemoteExecutionTarget> Targets { get; } = [];
    public ObservableCollection<CollaborationRoom> Rooms { get; } = [];
    public ObservableCollection<RoomMessage> RoomMessages { get; } = [];
    public ObservableCollection<DiscoveredAgentRowViewModel> DiscoveredAgents { get; } = [];
    public ObservableCollection<AgentTrustRecord> TrustRecords { get; } = [];
    public ObservableCollection<ChannelBinding> Channels { get; } = [];
    public ObservableCollection<AutomationTriggerRule> Triggers { get; } = [];
    public ObservableCollection<string> ChannelSecretRefs { get; } = [];

    public IReadOnlyList<AgentBackendKind> BackendKinds { get; } = Enum.GetValues<AgentBackendKind>();
    public IReadOnlyList<AgentMessageIntent> MessageIntents { get; } = Enum.GetValues<AgentMessageIntent>();
    public IReadOnlyList<RoomRole> InviteRoles { get; } = [RoomRole.Observer, RoomRole.Collaborator, RoomRole.Approver, RoomRole.Owner];
    public IReadOnlyList<string> ChannelAdapterKinds { get; } = ["github", "slack", "discord", "webhook"];

    public bool HasConfiguredChannelSecrets => ChannelSecretRefs.Count > 0;
    private bool _hasServerSecretRefs;

    [ObservableProperty] private string _selectedMachine = MachineSpec.LocalName;
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _status = "选择机器并刷新智能体网络。";

    [ObservableProperty] private AgentProfile? _selectedAgent;
    [ObservableProperty] private string _newAgentName = "";
    [ObservableProperty] private string _newAgentDescription = "";
    [ObservableProperty] private AgentBackendKind _newAgentBackendKind = AgentBackendKind.Local;
    [ObservableProperty] private string _agentMessageText = "";
    [ObservableProperty] private AgentMessageIntent _agentMessageIntent = AgentMessageIntent.Task;
    [ObservableProperty] private string _lastDeliverySummary = "";

    [ObservableProperty] private CollaborationRoom? _selectedRoom;
    [ObservableProperty] private string _newRoomName = "";
    [ObservableProperty] private RoomRole _inviteRole = RoomRole.Collaborator;
    [ObservableProperty] private string _latestInviteToken = "";
    [ObservableProperty] private string _joinToken = "";
    [ObservableProperty] private string _roomMessageText = "";
    [ObservableProperty] private string _roomTargetAgentId = "";

    [ObservableProperty] private DiscoveredAgentRowViewModel? _selectedDiscoveredAgent;
    [ObservableProperty] private string _discoveryQuery = "";
    [ObservableProperty] private bool _allowMessaging = true;
    [ObservableProperty] private bool _allowTaskDelegation;
    [ObservableProperty] private bool _allowEventSubscription = true;
    [ObservableProperty] private bool _allowRoomParticipation;
    [ObservableProperty] private bool _allowFileAccess;
    [ObservableProperty] private bool _allowToolControl;

    [ObservableProperty] private string _channelAdapterKind = "github";
    [ObservableProperty] private string _channelKey = "";
    [ObservableProperty] private string _channelSecretRef = "";
    [ObservableProperty] private string _channelTargetAgentId = "";
    [ObservableProperty] private string _channelOutboundUrl = "";

    [ObservableProperty] private MeshTopologySnapshot _topology = MeshSnapshotProjector.Empty;
    [ObservableProperty] private string? _selectedTopologyNodeId;
    [ObservableProperty] private MeshSelectedDetail _selectedDetail;
    [ObservableProperty] private MeshNodeCategory _categoryFilter = MeshNodeCategory.All;
    [ObservableProperty] private MeshWorkspaceLayout _layoutMode = MeshWorkspaceLayout.Split;
    [ObservableProperty] private string _drawerMessageText = "";
    [ObservableProperty] private int _activeAgentCount;
    [ObservableProperty] private int _suspendedAgentCount;
    [ObservableProperty] private int _trustedAgentCount;
    [ObservableProperty] private int _pendingTrustCount;
    [ObservableProperty] private int _backendSectorCount;
    [ObservableProperty] private int _externalGateCount;

    public bool IsAllCategory => CategoryFilter == MeshNodeCategory.All;
    public bool IsAgentsCategory => CategoryFilter == MeshNodeCategory.Agents;
    public bool IsBackendsCategory => CategoryFilter == MeshNodeCategory.Backends;
    public bool IsRoomsCategory => CategoryFilter == MeshNodeCategory.Rooms;
    public bool IsDiscoveredCategory => CategoryFilter == MeshNodeCategory.Discovered;
    public bool IsChannelsCategory => CategoryFilter == MeshNodeCategory.Channels;

    public bool IsStarMapVisible => LayoutMode != MeshWorkspaceLayout.ConsoleFocus;
    public bool IsConsoleVisible => LayoutMode != MeshWorkspaceLayout.StarMapFocus;
    public bool IsSplitLayout => LayoutMode == MeshWorkspaceLayout.Split;
    public bool IsStarMapFocus => LayoutMode == MeshWorkspaceLayout.StarMapFocus;
    public bool IsConsoleFocus => LayoutMode == MeshWorkspaceLayout.ConsoleFocus;

    partial void OnCategoryFilterChanged(MeshNodeCategory value)
    {
        OnPropertyChanged(nameof(IsAllCategory));
        OnPropertyChanged(nameof(IsAgentsCategory));
        OnPropertyChanged(nameof(IsBackendsCategory));
        OnPropertyChanged(nameof(IsRoomsCategory));
        OnPropertyChanged(nameof(IsDiscoveredCategory));
        OnPropertyChanged(nameof(IsChannelsCategory));
    }

    partial void OnLayoutModeChanged(MeshWorkspaceLayout value)
    {
        OnPropertyChanged(nameof(IsStarMapVisible));
        OnPropertyChanged(nameof(IsConsoleVisible));
        OnPropertyChanged(nameof(IsSplitLayout));
        OnPropertyChanged(nameof(IsStarMapFocus));
        OnPropertyChanged(nameof(IsConsoleFocus));
    }

    partial void OnSelectedTopologyNodeIdChanged(string? value)
    {
        SelectedDetail = MeshSnapshotProjector.BuildDetail(Topology, value, Agents, Targets, Rooms, DiscoveredAgents, Channels, Triggers);
        if (_syncingTopologySelection || string.IsNullOrWhiteSpace(value))
            return;
        _syncingTopologySelection = true;
        try
        {
            if (SelectedDetail.Agent is { } agent)
                SelectedAgent = agent;
            else if (SelectedDetail.Room is { } room)
                SelectedRoom = room;
            else if (SelectedDetail.Discovered is { } discovered)
                SelectedDiscoveredAgent = discovered;
        }
        finally
        {
            _syncingTopologySelection = false;
        }
    }

    partial void OnSelectedAgentChanged(AgentProfile? value)
    {
        if (_syncingTopologySelection || value is null)
            return;
        _syncingTopologySelection = true;
        try { SelectedTopologyNodeId = $"agent:{value.AgentId.Value}"; }
        finally { _syncingTopologySelection = false; }
    }

    partial void OnSelectedDiscoveredAgentChanged(DiscoveredAgentRowViewModel? value)
    {
        if (_syncingTopologySelection || value is null)
            return;
        _syncingTopologySelection = true;
        try { SelectedTopologyNodeId = $"discovered:{value.CardId}"; }
        finally { _syncingTopologySelection = false; }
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
        try
        {
            SelectedMachine = machineName;
        }
        finally
        {
            _suppressMachineSelectionRefresh = false;
        }
        IsConnected = mesh is not null;
        if (mesh is not null)
            StartWatch(mesh, Volatile.Read(ref _machineGeneration));
        RefreshTopology();
    }

    partial void OnSelectedMachineChanged(string value)
    {
        if (_disposed || _directMesh is not null || _suppressMachineSelectionRefresh)
            return;
        ResetMachineScope();
        _ = RefreshAsync(CancellationToken.None);
    }

    partial void OnSelectedRoomChanged(CollaborationRoom? value)
    {
        if (!_disposed && !_suppressRoomSelectionLoad && !_syncingTopologySelection && value is not null)
        {
            _syncingTopologySelection = true;
            try { SelectedTopologyNodeId = $"room:{value.Id.Value}"; }
            finally { _syncingTopologySelection = false; }
        }
        if (_disposed || _suppressRoomSelectionLoad)
            return;
        CancelRoomLoad();
        RoomMessages.Clear();
        _loadedRoomId = null;
        _roomLastSeq = 0;
        if (value is null)
            return;
        _ = LoadRoomMessagesAsync(value.Id.Value, CancellationToken.None);
    }

    [RelayCommand]
    private void SelectTopologyNode(string? nodeId)
        => SelectedTopologyNodeId = nodeId;

    [RelayCommand]
    private void SetCategoryFilter(string? categoryName)
    {
        if (Enum.TryParse<MeshNodeCategory>(categoryName, ignoreCase: true, out var parsed))
            CategoryFilter = parsed;
    }

    [RelayCommand]
    private void FilterAndOpenTab(string? target)
    {
        switch (target)
        {
            case "Agents":
                CategoryFilter = MeshNodeCategory.Agents;
                SelectedTabIndex = 0;
                break;
            case "Backends":
                CategoryFilter = MeshNodeCategory.Backends;
                SelectedTabIndex = 0;
                break;
            case "Rooms":
                CategoryFilter = MeshNodeCategory.Rooms;
                SelectedTabIndex = 1;
                break;
            case "Discovered":
                CategoryFilter = MeshNodeCategory.Discovered;
                SelectedTabIndex = 2;
                break;
            case "Channels":
                CategoryFilter = MeshNodeCategory.Channels;
                SelectedTabIndex = 3;
                break;
            default:
                CategoryFilter = MeshNodeCategory.All;
                break;
        }
    }

    [RelayCommand]
    private void SetLayoutMode(string? modeName)
    {
        if (Enum.TryParse<MeshWorkspaceLayout>(modeName, ignoreCase: true, out var parsed))
            LayoutMode = parsed;
    }

    [RelayCommand]
    private Task SendDrawerEnvelopeAsync(CancellationToken cancellationToken)
    {
        if (SelectedDetail.Agent is { } agent)
            SelectedAgent = agent;
        if (!string.IsNullOrWhiteSpace(DrawerMessageText))
        {
            AgentMessageText = DrawerMessageText;
            DrawerMessageText = "";
        }
        return SendToAgentAsync(cancellationToken);
    }

    [RelayCommand]
    private void OpenSelectedInTab()
    {
        if (SelectedDetail.IsAgentSelected || SelectedDetail.IsBackendSelected)
            SelectedTabIndex = 0;
        else if (SelectedDetail.IsRoomSelected)
            SelectedTabIndex = 1;
        else if (SelectedDetail.IsDiscoveredSelected)
            SelectedTabIndex = 2;
        else if (SelectedDetail.IsChannelOrTriggerSelected)
            SelectedTabIndex = 3;
        if (LayoutMode == MeshWorkspaceLayout.StarMapFocus)
            LayoutMode = MeshWorkspaceLayout.Split;
    }

    /** Hydrates collections, room messages, and star-map topology directly from a snapshot (used for offline previews). */
    public void LoadPreviewSnapshot(RemoteMeshSnapshot snapshot, IReadOnlyList<RoomMessage>? roomMessages = null, string machineName = MachineSpec.LocalName)
    {
        _suppressMachineSelectionRefresh = true;
        try
        {
            if (!MachineNames.Contains(machineName))
                MachineNames.Add(machineName);
            SelectedMachine = machineName;
        }
        finally
        {
            _suppressMachineSelectionRefresh = false;
        }
        IsConnected = true;
        ApplySnapshot(snapshot);
        if (Rooms.FirstOrDefault() is { } firstRoom)
        {
            _suppressRoomSelectionLoad = true;
            try { SelectedRoom = firstRoom; }
            finally { _suppressRoomSelectionLoad = false; }
            if (roomMessages is not null)
                ApplyRoomMessages(firstRoom.Id.Value, roomMessages, replace: true);
        }
        if (Agents.FirstOrDefault() is { } firstAgent)
        {
            SelectedAgent = firstAgent;
            SelectedTopologyNodeId = $"agent:{firstAgent.AgentId.Value}";
        }
        Status = $"已同步 {machineName}：Agents={Agents.Count}, Rooms={Rooms.Count}, Discovered={DiscoveredAgents.Count}, Channels={Channels.Count}";
        RefreshTopology();
    }

    public void RefreshTopology()
    {
        Topology = MeshSnapshotProjector.Project(SelectedMachine, IsConnected, Agents, Targets, Rooms, DiscoveredAgents, Channels, Triggers);
        ActiveAgentCount = Agents.Count(a => a.State is AgentLifecycleState.Active or AgentLifecycleState.Idle);
        SuspendedAgentCount = Agents.Count(a => a.State == AgentLifecycleState.Suspended);
        TrustedAgentCount = DiscoveredAgents.Count(d => d.IsTrusted);
        PendingTrustCount = DiscoveredAgents.Count(d => !d.IsTrusted);
        BackendSectorCount = Targets.Select(t => t.Kind).Distinct().Count();
        ExternalGateCount = Channels.Count + Triggers.Count;
        SelectedDetail = MeshSnapshotProjector.BuildDetail(Topology, SelectedTopologyNodeId, Agents, Targets, Rooms, DiscoveredAgents, Channels, Triggers);
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource refreshLinked;
        long generation;
        string machineName;
        lock (_lifecycleGate)
        {
            if (_disposed || _lifetime is null)
                return;
            _refreshCts ??= new CancellationTokenSource();
            generation = _machineGeneration;
            machineName = SelectedMachine;
            refreshLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _refreshCts.Token);
        }
        if (!TryBeginOperation(refreshLinked.Token, out var linked))
        {
            refreshLinked.Dispose();
            return;
        }
        var gateAcquired = false;
        var busySet = false;
        try
        {
            await _refreshGate.WaitAsync(linked.Token);
            gateAcquired = true;
            if (!IsMachineCurrent(generation, machineName))
                return;
            await InvokeOnUiAsync(() =>
            {
                if (!IsMachineCurrent(generation, machineName))
                    return;
                IsBusy = true;
                busySet = true;
            });
            if (!busySet || !IsMachineCurrent(generation, machineName))
                return;

            var (mesh, host) = await ResolveMeshAsync(machineName, linked.Token);
            if (!IsMachineCurrent(generation, machineName))
                return;
            if (mesh is null)
            {
                await InvokeOnUiAsync(() =>
                {
                    if (!IsMachineCurrent(generation, machineName))
                        return;
                    ResetMachineScope();
                    IsConnected = false;
                    Status = $"{machineName} 未连接或不支持 0.5.0 智能体网络能力。";
                });
                return;
            }

            string? discoveryQuery = null;
            string? selectedRoomId = null;
            long afterSeq = 0;
            var isSameLoadedRoom = false;
            await InvokeOnUiAsync(() =>
            {
                if (!IsMachineCurrent(generation, machineName))
                    return;
                _activeMesh = mesh;
                IsConnected = true;
                StartWatch(mesh, generation);
                discoveryQuery = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
                if (SelectedRoom is { } room)
                {
                    selectedRoomId = room.Id.Value;
                    isSameLoadedRoom = string.Equals(_loadedRoomId, selectedRoomId, StringComparison.Ordinal);
                    afterSeq = isSameLoadedRoom ? _roomLastSeq : 0;
                }
            });
            if (!IsMachineCurrent(generation, machineName))
                return;

            var supportsMesh = host?.Supports(MeshProtocol.CapabilityMesh) ?? true;
            var supportsRooms = host?.Supports(MeshProtocol.CapabilityRooms) ?? true;
            var supportsDiscovery = host?.Supports(MeshProtocol.CapabilityDiscovery) ?? true;
            var supportsChannels = host?.Supports(MeshProtocol.CapabilityChannels) ?? true;

            IReadOnlyList<AgentProfile>? agents = null;
            IReadOnlyList<RemoteExecutionTarget>? targets = null;
            if (supportsMesh)
            {
                agents = await TryCallAsync(() => mesh.ListAgentsAsync(linked.Token), []);
                targets = await TryCallAsync(() => mesh.ListTargetsAsync(linked.Token), []);
            }

            IReadOnlyList<CollaborationRoom>? rooms = null;
            List<RoomMessage>? roomMessages = null;
            if (supportsRooms)
            {
                rooms = await TryCallAsync(() => mesh.ListRoomsAsync(linked.Token), []);
                if (selectedRoomId is not null
                    && rooms.Any(room => string.Equals(room.Id.Value, selectedRoomId, StringComparison.Ordinal)))
                {
                    roomMessages = await TryCallAsync(
                        () => FetchRoomMessagesSinceAsync(mesh, selectedRoomId, afterSeq, linked.Token),
                        []);
                }
            }

            IReadOnlyList<DiscoveredAgentCard>? cards = null;
            IReadOnlyList<AgentTrustRecord>? trust = null;
            if (supportsDiscovery)
            {
                cards = await TryCallAsync(() => mesh.DiscoverAgentsAsync(discoveryQuery, linked.Token), []);
                trust = await TryCallAsync(() => mesh.ListTrustAsync(linked.Token), []);
            }

            IReadOnlyList<ChannelBinding>? channels = null;
            IReadOnlyList<AutomationTriggerRule>? triggers = null;
            if (supportsChannels)
            {
                channels = await TryCallAsync(() => mesh.ListChannelsAsync(linked.Token), []);
                triggers = await TryCallAsync(() => mesh.ListTriggersAsync(linked.Token), []);
            }

            await InvokeOnUiAsync(() =>
            {
                if (!IsMachineCurrent(generation, machineName))
                    return;
                if (agents is not null)
                    SyncAgents(agents);
                if (targets is not null)
                    SyncCollection(Targets, targets);
                if (rooms is not null)
                {
                    SyncRooms(rooms);
                    if (selectedRoomId is not null
                        && roomMessages is not null
                        && string.Equals(SelectedRoom?.Id.Value, selectedRoomId, StringComparison.Ordinal))
                    {
                        ApplyRoomMessages(selectedRoomId, roomMessages, replace: !isSameLoadedRoom);
                    }
                }
                if (cards is not null && trust is not null)
                    SyncDiscovery(cards, trust);
                if (channels is not null)
                    SyncCollection(Channels, channels);
                if (triggers is not null)
                    SyncCollection(Triggers, triggers);
                RefreshTopology();
                Status = $"已同步 {machineName}：Agents={Agents.Count}, Rooms={Rooms.Count}, Discovered={DiscoveredAgents.Count}, Channels={Channels.Count}";
            });
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_disposed && !linked.IsCancellationRequested)
                await InvokeOnUiAsync(() =>
                {
                    if (IsMachineCurrent(generation, machineName))
                        Status = $"刷新失败：{error.Message}";
                });
        }
        finally
        {
            try
            {
                if (busySet && !_disposed)
                    await InvokeOnUiAsync(() =>
                    {
                        if (!_disposed)
                            IsBusy = false;
                    });
            }
            finally
            {
                if (gateAcquired)
                    _refreshGate.Release();
                refreshLinked.Dispose();
                EndOperation(linked);
            }
        }
    }

    [RelayCommand]
    private async Task CreateAgentAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(NewAgentName))
        {
            Status = "请输入智能体名称。";
            return;
        }
        var name = NewAgentName.Trim();
        var description = string.IsNullOrWhiteSpace(NewAgentDescription) ? null : NewAgentDescription.Trim();
        var backendKind = NewAgentBackendKind;
        await ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var created = await mesh.CreateAgentAsync(new AgentProfileRegistration(name, description, backendKind), ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                NewAgentName = "";
                NewAgentDescription = "";
                SyncAgents(agents);
                SyncRooms(rooms);
                RefreshTopology();
                SelectedAgent = Agents.FirstOrDefault(agent => agent.AgentId == created.AgentId) ?? created;
                Status = $"已创建智能体 {created.Name} ({created.AgentId.Value})。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task WakeAgentAsync(AgentProfile? target, CancellationToken cancellationToken)
    {
        var agent = target ?? SelectedAgent;
        if (agent is null)
        {
            Status = "请先选择一个智能体。";
            return Task.CompletedTask;
        }
        if (!Agents.Any(item => item.AgentId == agent.AgentId))
        {
            Status = "所选智能体已不在当前列表中。";
            return Task.CompletedTask;
        }
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var woken = await mesh.WakeAgentAsync(agent.AgentId.Value, ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                SyncAgents(agents);
                SyncRooms(rooms);
                RefreshTopology();
                SelectedAgent = Agents.FirstOrDefault(item => item.AgentId == woken.AgentId) ?? woken;
                Status = $"已唤醒 {woken.Name} ({woken.State})。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task SuspendAgentAsync(AgentProfile? target, CancellationToken cancellationToken)
    {
        var agent = target ?? SelectedAgent;
        if (agent is null)
        {
            Status = "请先选择一个智能体。";
            return Task.CompletedTask;
        }
        if (!Agents.Any(item => item.AgentId == agent.AgentId))
        {
            Status = "所选智能体已不在当前列表中。";
            return Task.CompletedTask;
        }
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            await mesh.SuspendAgentAsync(agent.AgentId.Value, ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                SyncAgents(agents);
                SyncRooms(rooms);
                RefreshTopology();
                Status = $"已休眠 {agent.Name}。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task SendToAgentAsync(CancellationToken cancellationToken)
    {
        var agent = SelectedAgent;
        if (agent is null)
        {
            Status = "请先选择一个目标智能体。";
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(AgentMessageText))
        {
            Status = "请输入要发送的消息内容。";
            return Task.CompletedTask;
        }
        var text = AgentMessageText.Trim();
        var intent = AgentMessageIntent;
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var result = await mesh.SendToAgentAsync(new RemoteMeshSendRequest(
                agent.AgentId.Value,
                text,
                intent,
                agent.ActiveSessionId?.Value), ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                AgentMessageText = "";
                LastDeliverySummary = $"{result.Status} ({result.EnvelopeId})";
                Status = $"消息投递结果：{result.Status}。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task CreateRoomAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(NewRoomName))
        {
            Status = "请输入协作房间名称。";
            return Task.CompletedTask;
        }
        var roomName = NewRoomName.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var created = await mesh.CreateRoomAsync(roomName, new RoomPolicy(), ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                NewRoomName = "";
                SyncAgents(agents);
                SyncRooms(rooms);
                RefreshTopology();
                SelectedRoom = Rooms.FirstOrDefault(room => room.Id == created.Id) ?? created;
                Status = $"已创建房间 {created.Name} ({created.Id.Value})。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task CreateInviteAsync(CancellationToken cancellationToken)
    {
        if (SelectedRoom is not { } room)
        {
            Status = "请先选择一个协作房间。";
            return Task.CompletedTask;
        }
        var role = InviteRole;
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var invite = await mesh.CreateInviteAsync(room.Id.Value, role, cancellationToken: ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                LatestInviteToken = invite.Token;
                Status = $"已生成 {role} 邀请令牌。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task JoinRoomAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(JoinToken))
        {
            Status = "请输入房间邀请令牌。";
            return Task.CompletedTask;
        }
        var token = JoinToken.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var joined = await mesh.JoinRoomAsync(token, cancellationToken: ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                JoinToken = "";
                SyncAgents(agents);
                SyncRooms(rooms);
                RefreshTopology();
                SelectedRoom = Rooms.FirstOrDefault(room => room.Id == joined.Id) ?? joined;
                Status = $"已加入房间 {joined.Name}。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task PostRoomMessageAsync(CancellationToken cancellationToken)
    {
        if (SelectedRoom is not { } room)
        {
            Status = "请先选择一个协作房间。";
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(RoomMessageText))
        {
            Status = "请输入房间消息内容。";
            return Task.CompletedTask;
        }
        var body = RoomMessageText.Trim();
        var target = string.IsNullOrWhiteSpace(RoomTargetAgentId) ? null : RoomTargetAgentId.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            await mesh.PostRoomMessageAsync(room.Id.Value, body, target, cancellationToken: ct);
            long afterSeq = 0;
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                RoomMessageText = "";
                if (string.Equals(_loadedRoomId, room.Id.Value, StringComparison.Ordinal))
                    afterSeq = _roomLastSeq;
            });
            if (!IsMutationCurrent(generation, mesh) || !string.Equals(SelectedRoom?.Id.Value, room.Id.Value, StringComparison.Ordinal))
                return;
            var messages = await FetchRoomMessagesSinceAsync(mesh, room.Id.Value, afterSeq, ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                if (!string.Equals(SelectedRoom?.Id.Value, room.Id.Value, StringComparison.Ordinal))
                    return;
                var replace = !string.Equals(_loadedRoomId, room.Id.Value, StringComparison.Ordinal);
                ApplyRoomMessages(room.Id.Value, messages, replace);
                Status = $"已在房间 {room.Name} 发送消息。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task DiscoverAsync(CancellationToken cancellationToken)
    {
        var query = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var cards = await mesh.DiscoverAgentsAsync(query, ct);
            var trust = await mesh.ListTrustAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                SyncDiscovery(cards, trust);
                RefreshTopology();
                Status = $"已发现 {DiscoveredAgents.Count} 个智能体名片。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task GrantTrustAsync(DiscoveredAgentRowViewModel? target, CancellationToken cancellationToken)
    {
        var row = target ?? SelectedDiscoveredAgent;
        if (row is null)
        {
            Status = "请先选择一个已发现的智能体。";
            return Task.CompletedTask;
        }
        if (!DiscoveredAgents.Any(item => string.Equals(item.CardId, row.CardId, StringComparison.Ordinal)))
        {
            Status = "所选已发现智能体已不在当前列表中。";
            return Task.CompletedTask;
        }
        var permissions = new AgentTrustPermissions(
            AllowMessaging,
            AllowTaskDelegation,
            AllowEventSubscription,
            AllowRoomParticipation,
            AllowFileAccess,
            AllowToolControl);
        var query = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var record = await mesh.GrantTrustAsync(row.CardId, permissions, cancellationToken: ct);
            var cards = await mesh.DiscoverAgentsAsync(query, ct);
            var trust = await mesh.ListTrustAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                SyncDiscovery(cards, trust);
                RefreshTopology();
                Status = $"已授予 {record.Name} 信任权限 ({record.Status})。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task RevokeTrustAsync(DiscoveredAgentRowViewModel? target, CancellationToken cancellationToken)
    {
        var row = target ?? SelectedDiscoveredAgent;
        if (row is null)
        {
            Status = "请先选择一个已发现的智能体。";
            return Task.CompletedTask;
        }
        if (!DiscoveredAgents.Any(item => string.Equals(item.CardId, row.CardId, StringComparison.Ordinal)))
        {
            Status = "所选已发现智能体已不在当前列表中。";
            return Task.CompletedTask;
        }
        var query = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var record = await mesh.RevokeTrustAsync(row.CardId, cancellationToken: ct);
            var cards = await mesh.DiscoverAgentsAsync(query, ct);
            var trust = await mesh.ListTrustAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                SyncDiscovery(cards, trust);
                RefreshTopology();
                Status = $"已撤销 {record.Name} 的信任 ({record.Status})。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task BindChannelAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ChannelAdapterKind) || string.IsNullOrWhiteSpace(ChannelKey) || string.IsNullOrWhiteSpace(ChannelTargetAgentId))
        {
            Status = "请填写通道类型、通道键和目标智能体 ID。";
            return Task.CompletedTask;
        }
        var adapterKind = ChannelAdapterKind.Trim();
        var rawSecretRef = ChannelSecretRef?.Trim() ?? "";
        if (rawSecretRef.StartsWith(InlineSecretPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Status = "安全策略禁止在界面中使用 inline: 明文密钥，请填写服务端已配置的 SecretRef。";
            return Task.CompletedTask;
        }
        string? secretRef = string.IsNullOrWhiteSpace(rawSecretRef) ? null : rawSecretRef;
        if (InboundSecretRequiredAdapters.Contains(adapterKind))
        {
            if (secretRef is null)
            {
                Status = $"入站通道 {adapterKind} 必须填写已配置的签名密钥引用 (SecretRef)。";
                return Task.CompletedTask;
            }
            if (_hasServerSecretRefs && !ChannelSecretRefs.Contains(secretRef, StringComparer.Ordinal))
            {
                Status = $"服务端未配置签名密钥引用 {secretRef}，请选择已配置的 SecretRef。";
                return Task.CompletedTask;
            }
        }
        var channelKey = ChannelKey.Trim();
        var targetAgentId = AgentId.Create(ChannelTargetAgentId.Trim());
        var targetRoomId = SelectedRoom?.Id;
        var outboundUrl = string.IsNullOrWhiteSpace(ChannelOutboundUrl) ? null : ChannelOutboundUrl.Trim();
        return ExecuteMeshMutationAsync(async (mesh, generation, ct) =>
        {
            var binding = new ChannelBinding(
                $"bind-{Guid.NewGuid():N}",
                adapterKind,
                channelKey,
                targetAgentId,
                targetRoomId,
                SecretRef: secretRef,
                OutboundUrl: outboundUrl,
                CreatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var saved = await mesh.BindChannelAsync(binding, ct);
            var channels = await mesh.ListChannelsAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (!IsMutationCurrent(generation, mesh))
                    return;
                ChannelKey = "";
                SyncCollection(Channels, channels);
                RefreshTopology();
                Status = $"已绑定外部通道 {saved.AdapterKind}:{saved.ChannelKey} -> {saved.TargetAgentId.Value}。";
            });
        }, cancellationToken);
    }

    private async Task LoadRoomMessagesAsync(string roomId, CancellationToken cancellationToken)
    {
        var (machineGen, roomGen, machineName, boundMesh, roomLoadLinked) = BeginRoomLoadScope(cancellationToken);
        if (roomLoadLinked is null)
            return;
        if (!TryBeginOperation(roomLoadLinked.Token, out var linked))
        {
            roomLoadLinked.Dispose();
            return;
        }
        try
        {
            var mesh = boundMesh ?? (await ResolveMeshAsync(machineName, linked.Token)).Mesh;
            if (mesh is null || !IsRoomLoadCurrent(machineGen, roomGen, roomId, mesh))
                return;
            var messages = await FetchRoomMessagesSinceAsync(mesh, roomId, 0, linked.Token);
            await InvokeOnUiAsync(() =>
            {
                if (!IsRoomLoadCurrent(machineGen, roomGen, roomId, mesh))
                    return;
                ApplyRoomMessages(roomId, messages, replace: true);
            });
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_disposed && !linked.IsCancellationRequested)
                await InvokeOnUiAsync(() =>
                {
                    if (!_disposed && machineGen == Volatile.Read(ref _machineGeneration) && roomGen == Volatile.Read(ref _roomLoadGeneration))
                        Status = $"加载房间消息失败：{error.Message}";
                });
        }
        finally
        {
            roomLoadLinked.Dispose();
            EndOperation(linked);
        }
    }

    private async Task ExecuteMeshMutationAsync(Func<IWorkspaceMesh, long, CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        if (!TryBeginOperation(cancellationToken, out var linked))
            return;
        var busySet = false;
        long generation = 0;
        var machineName = "";
        try
        {
            IWorkspaceMesh? boundMesh = null;
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                generation = Volatile.Read(ref _machineGeneration);
                machineName = SelectedMachine;
                boundMesh = _activeMesh;
                IsBusy = true;
                busySet = true;
            });
            if (!busySet || !IsMachineCurrent(generation, machineName))
                return;
            if (boundMesh is null)
            {
                var (resolved, _) = await ResolveMeshAsync(machineName, linked.Token);
                if (!IsMachineCurrent(generation, machineName))
                    return;
                boundMesh = resolved;
                if (boundMesh is not null)
                {
                    await InvokeOnUiAsync(() =>
                    {
                        if (IsMachineCurrent(generation, machineName) && _activeMesh is null)
                            _activeMesh = boundMesh;
                    });
                }
            }
            if (boundMesh is null)
            {
                await InvokeOnUiAsync(() =>
                {
                    if (IsMachineCurrent(generation, machineName))
                        Status = $"{machineName} 未连接或不支持智能体网络。";
                });
                return;
            }
            await action(boundMesh, generation, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_disposed && !linked.IsCancellationRequested)
                await InvokeOnUiAsync(() =>
                {
                    if (IsMachineCurrent(generation, machineName))
                        Status = $"操作失败：{error.Message}";
                });
        }
        finally
        {
            try
            {
                if (busySet && !_disposed)
                    await InvokeOnUiAsync(() =>
                    {
                        if (!_disposed)
                            IsBusy = false;
                    });
            }
            finally
            {
                EndOperation(linked);
            }
        }
    }

    private static async Task<List<RoomMessage>> FetchRoomMessagesSinceAsync(
        IWorkspaceMesh mesh,
        string roomId,
        long afterSeq,
        CancellationToken ct)
    {
        List<RoomMessage> window = [];
        var cursor = afterSeq;
        while (true)
        {
            var page = await mesh.ReadRoomMessagesAsync(roomId, cursor, RoomMessagePageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
                break;
            foreach (var message in page)
            {
                if (message.Seq > cursor)
                    window.Add(message);
            }
            if (window.Count > MaxDisplayedRoomMessages)
                window.RemoveRange(0, window.Count - MaxDisplayedRoomMessages);
            var lastSeq = page[^1].Seq;
            if (page.Count != RoomMessagePageSize || lastSeq <= cursor)
                break;
            cursor = lastSeq;
        }
        return window;
    }

    private static async Task<(IReadOnlyList<AgentProfile> Agents, IReadOnlyList<CollaborationRoom> Rooms)> FetchAgentsAndRoomsAsync(
        IWorkspaceMesh mesh,
        CancellationToken cancellationToken)
    {
        var agents = await TryCallAsync(() => mesh.ListAgentsAsync(cancellationToken), []).ConfigureAwait(false);
        var rooms = await TryCallAsync(() => mesh.ListRoomsAsync(cancellationToken), []).ConfigureAwait(false);
        return (agents, rooms);
    }

    private async Task<(IWorkspaceMesh? Mesh, IWorkspaceHost? Host)> ResolveMeshAsync(string machineName, CancellationToken cancellationToken)
    {
        if (_directMesh is not null)
            return (_directMesh, _directHost);
        var machine = CurrentWorkspace?.Find(machineName);
        if (machine is null || machine.State != MachineConnectionState.Connected)
            return (null, null);
        var lease = await machine.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);
        return (lease.Client.GetCapability<IWorkspaceMesh>(), lease.Client);
    }

    private static async Task<T> TryCallAsync<T>(Func<Task<T>> call, T fallback)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception error) when (error is RemoteInvocationException or NotSupportedException)
        {
            return fallback;
        }
    }

    private void StartWatch(IWorkspaceMesh mesh, long generation)
    {
        CancellationTokenSource signal;
        lock (_watchGate)
        {
            if (_disposed || generation != Volatile.Read(ref _machineGeneration))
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
                string? roomIdToTail = null;
                long afterSeq = 0;
                await InvokeOnUiAsync(() =>
                {
                    if (!IsWatchCurrent(mesh, generation, signal))
                        return;
                    if (change.Snapshot is { } snapshot)
                        ApplySnapshot(snapshot);
                    if (change.Area is "rooms" or "snapshot"
                        && SelectedRoom is { } room
                        && (change.Area == "snapshot"
                            || string.IsNullOrEmpty(change.EntityId)
                            || string.Equals(change.EntityId, room.Id.Value, StringComparison.Ordinal)))
                    {
                        roomIdToTail = room.Id.Value;
                        afterSeq = string.Equals(_loadedRoomId, room.Id.Value, StringComparison.Ordinal) ? _roomLastSeq : 0;
                    }
                }).ConfigureAwait(false);

                if (roomIdToTail is not null && IsWatchCurrent(mesh, generation, signal))
                {
                    var messages = await TryCallAsync(
                        () => FetchRoomMessagesSinceAsync(mesh, roomIdToTail, afterSeq, signal.Token),
                        []).ConfigureAwait(false);
                    if (messages.Count > 0 && IsWatchCurrent(mesh, generation, signal))
                    {
                        await InvokeOnUiAsync(() =>
                        {
                            if (!IsWatchCurrent(mesh, generation, signal))
                                return;
                            if (!string.Equals(SelectedRoom?.Id.Value, roomIdToTail, StringComparison.Ordinal))
                                return;
                            var replace = !string.Equals(_loadedRoomId, roomIdToTail, StringComparison.Ordinal);
                            ApplyRoomMessages(roomIdToTail, messages, replace);
                        }).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or JsonRpcException or RemoteInvocationException)
        {
        }
        finally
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
    }

    private void ApplySnapshot(RemoteMeshSnapshot snapshot)
    {
        if (_disposed)
            return;
        SyncAgents(snapshot.Agents);
        SyncCollection(Targets, snapshot.Targets);
        SyncRooms(snapshot.Rooms);
        if (snapshot.Discovered.Count > 0 || DiscoveredAgents.Count == 0)
            SyncDiscovery(snapshot.Discovered, snapshot.TrustRecords);
        else
            SyncCollection(TrustRecords, snapshot.TrustRecords);
        SyncCollection(Channels, snapshot.Channels);
        SyncCollection(Triggers, snapshot.Triggers);
        SyncChannelSecretRefs(snapshot.ChannelSecretRefs);
        RefreshTopology();
    }

    private void SyncChannelSecretRefs(IReadOnlyList<string>? secretRefs)
    {
        if (secretRefs is null)
        {
            _hasServerSecretRefs = false;
            if (ChannelSecretRefs.Count > 0)
            {
                ChannelSecretRefs.Clear();
                OnPropertyChanged(nameof(HasConfiguredChannelSecrets));
            }
            return;
        }
        _hasServerSecretRefs = true;
        var previous = ChannelSecretRef;
        SyncCollection(ChannelSecretRefs, secretRefs);
        OnPropertyChanged(nameof(HasConfiguredChannelSecrets));
        if (!string.IsNullOrWhiteSpace(previous) && ChannelSecretRefs.Contains(previous, StringComparer.Ordinal))
            ChannelSecretRef = previous;
    }

    private void SyncAgents(IReadOnlyList<AgentProfile> agents)
    {
        var selectedId = SelectedAgent?.AgentId;
        SyncCollection(Agents, agents);
        if (selectedId is { } id)
            SelectedAgent = Agents.FirstOrDefault(agent => agent.AgentId == id);
    }

    private void SyncRooms(IReadOnlyList<CollaborationRoom> rooms)
    {
        var previousId = SelectedRoom?.Id;
        _suppressRoomSelectionLoad = true;
        try
        {
            SyncCollection(Rooms, rooms);
            if (previousId is { } id)
                SelectedRoom = Rooms.FirstOrDefault(room => room.Id == id);
            else
                SelectedRoom = null;
        }
        finally
        {
            _suppressRoomSelectionLoad = false;
        }
        var currentId = SelectedRoom?.Id;
        if (currentId != previousId)
        {
            CancelRoomLoad();
            RoomMessages.Clear();
            _loadedRoomId = null;
            _roomLastSeq = 0;
            if (currentId is { } nextId)
                _ = LoadRoomMessagesAsync(nextId.Value, CancellationToken.None);
        }
    }

    private void ApplyRoomMessages(string roomId, IReadOnlyList<RoomMessage> messages, bool replace)
    {
        if (replace)
        {
            RoomMessages.Clear();
            _loadedRoomId = roomId;
            _roomLastSeq = 0;
        }
        var seen = RoomMessages.Select(item => item.Seq).ToHashSet();
        foreach (var message in messages)
        {
            if (seen.Add(message.Seq))
                RoomMessages.Add(message);
            if (message.Seq > _roomLastSeq)
                _roomLastSeq = message.Seq;
        }
        while (RoomMessages.Count > MaxDisplayedRoomMessages)
            RoomMessages.RemoveAt(0);
        _loadedRoomId = roomId;
    }

    private void ResetMachineScope()
    {
        CancellationTokenSource? refreshCts;
        CancellationTokenSource? roomLoadCts;
        lock (_lifecycleGate)
        {
            _machineGeneration++;
            _roomLoadGeneration++;
            refreshCts = _refreshCts;
            _refreshCts = null;
            roomLoadCts = _roomLoadCts;
            _roomLoadCts = null;
        }
        CancelAndDispose(refreshCts);
        CancelAndDispose(roomLoadCts);
        StopWatch();
        _activeMesh = null;
        _suppressRoomSelectionLoad = true;
        try
        {
            Agents.Clear();
            Targets.Clear();
            Rooms.Clear();
            RoomMessages.Clear();
            DiscoveredAgents.Clear();
            TrustRecords.Clear();
            Channels.Clear();
            Triggers.Clear();
            _hasServerSecretRefs = false;
            if (ChannelSecretRefs.Count > 0)
            {
                ChannelSecretRefs.Clear();
                OnPropertyChanged(nameof(HasConfiguredChannelSecrets));
            }
            SelectedAgent = null;
            SelectedRoom = null;
            SelectedDiscoveredAgent = null;
            LatestInviteToken = "";
            LastDeliverySummary = "";
            ChannelSecretRef = "";
            _loadedRoomId = null;
            _roomLastSeq = 0;
        }
        finally
        {
            _suppressRoomSelectionLoad = false;
        }
        RefreshTopology();
    }

    private (long MachineGen, long RoomGen, string MachineName, IWorkspaceMesh? BoundMesh, CancellationTokenSource? RoomLoadLinked)
        BeginRoomLoadScope(CancellationToken external)
    {
        CancellationTokenSource? previous = null;
        CancellationTokenSource? linked = null;
        long machineGen = 0;
        long roomGen = 0;
        var machineName = "";
        IWorkspaceMesh? boundMesh = null;
        lock (_lifecycleGate)
        {
            if (!_disposed && _lifetime is not null)
            {
                _roomLoadGeneration++;
                machineGen = _machineGeneration;
                roomGen = _roomLoadGeneration;
                machineName = SelectedMachine;
                boundMesh = _activeMesh;
                previous = _roomLoadCts;
                _roomLoadCts = new CancellationTokenSource();
                linked = CancellationTokenSource.CreateLinkedTokenSource(external, _roomLoadCts.Token);
            }
        }
        CancelAndDispose(previous);
        return (machineGen, roomGen, machineName, boundMesh, linked);
    }

    private void CancelRoomLoad()
    {
        CancellationTokenSource? previous;
        lock (_lifecycleGate)
        {
            _roomLoadGeneration++;
            previous = _roomLoadCts;
            _roomLoadCts = null;
        }
        CancelAndDispose(previous);
    }

    private bool IsMachineCurrent(long generation, string machineName)
        => !_disposed
            && generation == Volatile.Read(ref _machineGeneration)
            && string.Equals(SelectedMachine, machineName, StringComparison.Ordinal);

    private bool IsMutationCurrent(long generation, IWorkspaceMesh mesh)
        => !_disposed
            && generation == Volatile.Read(ref _machineGeneration)
            && ReferenceEquals(mesh, _activeMesh);

    private bool IsRoomLoadCurrent(long machineGen, long roomGen, string roomId, IWorkspaceMesh mesh)
        => !_disposed
            && machineGen == Volatile.Read(ref _machineGeneration)
            && roomGen == Volatile.Read(ref _roomLoadGeneration)
            && string.Equals(SelectedRoom?.Id.Value, roomId, StringComparison.Ordinal)
            && ReferenceEquals(mesh, _activeMesh);

    private bool IsWatchCurrent(IWorkspaceMesh mesh, long generation, CancellationTokenSource signal)
    {
        lock (_watchGate)
        {
            return !_disposed
                && !signal.IsCancellationRequested
                && generation == Volatile.Read(ref _machineGeneration)
                && ReferenceEquals(_watchedMesh, mesh);
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        cts.Dispose();
    }

    private void SyncDiscovery(IReadOnlyList<DiscoveredAgentCard> cards, IReadOnlyList<AgentTrustRecord> trustRecords)
    {
        SyncCollection(TrustRecords, trustRecords);
        var byCard = trustRecords.ToDictionary(record => record.CardId, StringComparer.Ordinal);
        var rows = cards.Select(card => new DiscoveredAgentRowViewModel(card, byCard.GetValueOrDefault(card.CardId))).ToList();
        var selectedId = SelectedDiscoveredAgent?.CardId;
        SyncCollection(DiscoveredAgents, rows);
        if (selectedId is not null)
            SelectedDiscoveredAgent = DiscoveredAgents.FirstOrDefault(item => string.Equals(item.CardId, selectedId, StringComparison.Ordinal));
    }

    private static void SyncCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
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
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                ResetMachineScope();
                IsConnected = false;
            });
            return;
        }
        var lifetimeToken = GetLifetimeToken();
        if (lifetimeToken.IsCancellationRequested)
            return;
        WorkspaceHostLease lease;
        try
        {
            lease = await machine.WaitConnectedAsync(lifetimeToken);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException)
        {
            return;
        }
        if (_disposed || _directMesh is not null)
            return;
        var mesh = lease.Client.GetCapability<IWorkspaceMesh>();
        if (mesh is null)
        {
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                ResetMachineScope();
                IsConnected = false;
            });
            return;
        }
        bool needsRestart;
        lock (_watchGate)
            needsRestart = !ReferenceEquals(_watchedMesh, mesh) || _watchCancellation is null;
        if (needsRestart)
            await RefreshAsync(CancellationToken.None);
    }

    private void RefreshMachineNames()
    {
        if (CurrentWorkspace is not { } workspace)
            return;
        List<string> names = [.. workspace.Machines.Select(machine => machine.Machine.Name)];
        if (names.SequenceEqual(MachineNames))
            return;
        var current = SelectedMachine;
        MachineNames.Clear();
        foreach (var name in names)
            MachineNames.Add(name);
        if (MachineNames.Contains(current))
            SelectedMachine = current;
        else if (MachineNames.Count > 0)
            SelectedMachine = MachineNames[0];
    }

    private static Task InvokeOnUiAsync(Action action)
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

    private CancellationToken GetLifetimeToken()
    {
        lock (_lifecycleGate)
            return _disposed || _lifetime is null ? new CancellationToken(true) : _lifetime.Token;
    }

    private bool TryBeginOperation(CancellationToken external, [NotNullWhen(true)] out CancellationTokenSource? linked)
    {
        lock (_lifecycleGate)
        {
            if (_disposed || _lifetime is null)
            {
                linked = null;
                return false;
            }
            linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, external);
            _activeOperations++;
            return true;
        }
    }

    private void EndOperation(CancellationTokenSource linked)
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
        CancellationTokenSource? roomLoadCts;
        var disposeGate = false;
        lock (_lifecycleGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_fleet is not null)
                _fleet.Changed -= OnWorkspaceChanged;
            if (_workspace is not null)
                _workspace.Changed -= OnWorkspaceChanged;
            refreshCts = _refreshCts;
            _refreshCts = null;
            roomLoadCts = _roomLoadCts;
            _roomLoadCts = null;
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
        CancelAndDispose(refreshCts);
        CancelAndDispose(roomLoadCts);
        lifetimeToDispose?.Dispose();
        if (disposeGate)
            _refreshGate.Dispose();
    }
}
