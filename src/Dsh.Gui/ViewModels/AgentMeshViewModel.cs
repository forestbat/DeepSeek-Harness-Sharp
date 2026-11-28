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
}

/** Workbench view model for 0.5.0 persistent agents, rooms, discovery/trust and external channels. */
public sealed partial class AgentMeshViewModel : ObservableObject, IDisposable
{
    private readonly IWorkspaceClient? _workspace;
    private readonly FleetWorkspace? _fleet;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly Lock _watchGate = new();
    private readonly Lock _lifecycleGate = new();
    private CancellationTokenSource? _lifetime = new();
    private int _activeOperations;
    private bool _resourcesDisposed;
    private IWorkspaceMesh? _directMesh;
    private IWorkspaceHost? _directHost;
    private IWorkspaceMesh? _watchedMesh;
    private CancellationTokenSource? _watchCancellation;
    private volatile bool _disposed;

    public AgentMeshViewModel(FleetWorkspace fleet)
    {
        _fleet = fleet;
        _fleet.Changed += OnWorkspaceChanged;
        RefreshMachineNames();
    }

    public AgentMeshViewModel(IWorkspaceClient? workspace = null)
    {
        _workspace = workspace;
        if (_workspace is not null)
            _workspace.Changed += OnWorkspaceChanged;
        RefreshMachineNames();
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

    public IReadOnlyList<AgentBackendKind> BackendKinds { get; } = Enum.GetValues<AgentBackendKind>();
    public IReadOnlyList<AgentMessageIntent> MessageIntents { get; } = Enum.GetValues<AgentMessageIntent>();
    public IReadOnlyList<RoomRole> InviteRoles { get; } = [RoomRole.Observer, RoomRole.Collaborator, RoomRole.Approver, RoomRole.Owner];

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

    [ObservableProperty] private string _channelAdapterKind = "webhook";
    [ObservableProperty] private string _channelKey = "";
    [ObservableProperty] private string _channelTargetAgentId = "";
    [ObservableProperty] private string _channelOutboundUrl = "";

    /** Binds directly to a connected mesh capability (useful for tests and standalone hosts). */
    public void AttachMesh(IWorkspaceMesh? mesh, string machineName = MachineSpec.LocalName, IWorkspaceHost? host = null)
    {
        StopWatch();
        _directMesh = mesh;
        _directHost = host;
        if (!MachineNames.Contains(machineName))
            MachineNames.Add(machineName);
        SelectedMachine = machineName;
        IsConnected = mesh is not null;
        if (mesh is not null)
            StartWatch(mesh);
    }

    partial void OnSelectedMachineChanged(string value)
    {
        if (_disposed || _directMesh is not null)
            return;
        StopWatch();
        _ = RefreshAsync(CancellationToken.None);
    }

    partial void OnSelectedRoomChanged(CollaborationRoom? value)
    {
        if (_disposed || value is null)
        {
            RoomMessages.Clear();
            return;
        }
        _ = LoadRoomMessagesAsync(value.Id.Value, CancellationToken.None);
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (!TryBeginOperation(cancellationToken, out var linked))
            return;
        var gateAcquired = false;
        var busySet = false;
        try
        {
            await _refreshGate.WaitAsync(linked.Token);
            gateAcquired = true;
            if (_disposed)
                return;
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                IsBusy = true;
                busySet = true;
            });
            if (!busySet || _disposed)
                return;

            var machineName = SelectedMachine;
            var (mesh, host) = await ResolveMeshAsync(linked.Token);
            if (_disposed)
                return;
            if (mesh is null)
            {
                await InvokeOnUiAsync(() =>
                {
                    if (_disposed)
                        return;
                    StopWatch();
                    IsConnected = false;
                    Status = $"{machineName} 未连接或不支持 0.5.0 智能体网络能力。";
                });
                return;
            }
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                IsConnected = true;
                StartWatch(mesh);
            });

            var supportsMesh = host?.Supports(MeshProtocol.CapabilityMesh) ?? true;
            var supportsRooms = host?.Supports(MeshProtocol.CapabilityRooms) ?? true;
            var supportsDiscovery = host?.Supports(MeshProtocol.CapabilityDiscovery) ?? true;
            var supportsChannels = host?.Supports(MeshProtocol.CapabilityChannels) ?? true;

            if (supportsMesh)
            {
                var agents = await TryCallAsync(() => mesh.ListAgentsAsync(linked.Token), []);
                var targets = await TryCallAsync(() => mesh.ListTargetsAsync(linked.Token), []);
                await InvokeOnUiAsync(() =>
                {
                    if (_disposed)
                        return;
                    SyncAgents(agents);
                    SyncCollection(Targets, targets);
                });
            }
            if (supportsRooms)
            {
                var rooms = await TryCallAsync(() => mesh.ListRoomsAsync(linked.Token), []);
                CollaborationRoom? selectedRoom = null;
                await InvokeOnUiAsync(() =>
                {
                    if (_disposed)
                        return;
                    SyncRooms(rooms);
                    selectedRoom = SelectedRoom;
                });
                if (selectedRoom is { } room && !_disposed)
                {
                    var messages = await TryCallAsync(() => mesh.ReadRoomMessagesAsync(room.Id.Value, cancellationToken: linked.Token), []);
                    await InvokeOnUiAsync(() =>
                    {
                        if (_disposed)
                            return;
                        SyncCollection(RoomMessages, messages);
                    });
                }
            }
            if (supportsDiscovery)
            {
                var rawQuery = "";
                await InvokeOnUiAsync(() => rawQuery = DiscoveryQuery);
                var query = string.IsNullOrWhiteSpace(rawQuery) ? null : rawQuery.Trim();
                var cards = await TryCallAsync(() => mesh.DiscoverAgentsAsync(query, linked.Token), []);
                var trust = await TryCallAsync(() => mesh.ListTrustAsync(linked.Token), []);
                await InvokeOnUiAsync(() =>
                {
                    if (_disposed)
                        return;
                    SyncDiscovery(cards, trust);
                });
            }
            if (supportsChannels)
            {
                var channels = await TryCallAsync(() => mesh.ListChannelsAsync(linked.Token), []);
                var triggers = await TryCallAsync(() => mesh.ListTriggersAsync(linked.Token), []);
                await InvokeOnUiAsync(() =>
                {
                    if (_disposed)
                        return;
                    SyncCollection(Channels, channels);
                    SyncCollection(Triggers, triggers);
                });
            }
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                Status = $"已同步 {SelectedMachine}：Agents={Agents.Count}, Rooms={Rooms.Count}, Discovered={DiscoveredAgents.Count}, Channels={Channels.Count}";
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
                    if (!_disposed)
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
        await ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var created = await mesh.CreateAgentAsync(new AgentProfileRegistration(name, description, backendKind), ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                NewAgentName = "";
                NewAgentDescription = "";
                SyncAgents(agents);
                SyncRooms(rooms);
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var woken = await mesh.WakeAgentAsync(agent.AgentId.Value, ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                SyncAgents(agents);
                SyncRooms(rooms);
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            await mesh.SuspendAgentAsync(agent.AgentId.Value, ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                SyncAgents(agents);
                SyncRooms(rooms);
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var result = await mesh.SendToAgentAsync(new RemoteMeshSendRequest(
                agent.AgentId.Value,
                text,
                intent,
                agent.ActiveSessionId?.Value), ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var created = await mesh.CreateRoomAsync(roomName, new RoomPolicy(), ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                NewRoomName = "";
                SyncAgents(agents);
                SyncRooms(rooms);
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var invite = await mesh.CreateInviteAsync(room.Id.Value, role, cancellationToken: ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var joined = await mesh.JoinRoomAsync(token, cancellationToken: ct);
            var (agents, rooms) = await FetchAgentsAndRoomsAsync(mesh, ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                JoinToken = "";
                SyncAgents(agents);
                SyncRooms(rooms);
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
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            await mesh.PostRoomMessageAsync(room.Id.Value, body, target, cancellationToken: ct);
            var messages = await mesh.ReadRoomMessagesAsync(room.Id.Value, cancellationToken: ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                RoomMessageText = "";
                SyncCollection(RoomMessages, messages);
                Status = $"已在房间 {room.Name} 发送消息。";
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task DiscoverAsync(CancellationToken cancellationToken)
    {
        var query = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var cards = await mesh.DiscoverAgentsAsync(query, ct);
            var trust = await mesh.ListTrustAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                SyncDiscovery(cards, trust);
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
        var permissions = new AgentTrustPermissions(
            AllowMessaging,
            AllowTaskDelegation,
            AllowEventSubscription,
            AllowRoomParticipation,
            AllowFileAccess,
            AllowToolControl);
        var query = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var record = await mesh.GrantTrustAsync(row.CardId, permissions, cancellationToken: ct);
            var cards = await mesh.DiscoverAgentsAsync(query, ct);
            var trust = await mesh.ListTrustAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                SyncDiscovery(cards, trust);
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
        var query = string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim();
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var record = await mesh.RevokeTrustAsync(row.CardId, cancellationToken: ct);
            var cards = await mesh.DiscoverAgentsAsync(query, ct);
            var trust = await mesh.ListTrustAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                SyncDiscovery(cards, trust);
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
        var channelKey = ChannelKey.Trim();
        var targetAgentId = AgentId.Create(ChannelTargetAgentId.Trim());
        var targetRoomId = SelectedRoom?.Id;
        var outboundUrl = string.IsNullOrWhiteSpace(ChannelOutboundUrl) ? null : ChannelOutboundUrl.Trim();
        return ExecuteMeshMutationAsync(async (mesh, ct) =>
        {
            var binding = new ChannelBinding(
                $"bind-{Guid.NewGuid():N}",
                adapterKind,
                channelKey,
                targetAgentId,
                targetRoomId,
                OutboundUrl: outboundUrl,
                CreatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var saved = await mesh.BindChannelAsync(binding, ct);
            var channels = await mesh.ListChannelsAsync(ct);
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                ChannelKey = "";
                SyncCollection(Channels, channels);
                Status = $"已绑定外部通道 {saved.AdapterKind}:{saved.ChannelKey} -> {saved.TargetAgentId.Value}。";
            });
        }, cancellationToken);
    }

    private async Task LoadRoomMessagesAsync(string roomId, CancellationToken cancellationToken)
    {
        if (!TryBeginOperation(cancellationToken, out var linked))
            return;
        try
        {
            var (mesh, _) = await ResolveMeshAsync(linked.Token);
            if (mesh is null || _disposed)
                return;
            var messages = await mesh.ReadRoomMessagesAsync(roomId, cancellationToken: linked.Token);
            await InvokeOnUiAsync(() =>
            {
                if (!_disposed)
                    SyncCollection(RoomMessages, messages);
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
                    if (!_disposed)
                        Status = $"加载房间消息失败：{error.Message}";
                });
        }
        finally
        {
            EndOperation(linked);
        }
    }

    private async Task ExecuteMeshMutationAsync(Func<IWorkspaceMesh, CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        if (!TryBeginOperation(cancellationToken, out var linked))
            return;
        var busySet = false;
        try
        {
            await InvokeOnUiAsync(() =>
            {
                if (_disposed)
                    return;
                IsBusy = true;
                busySet = true;
            });
            if (!busySet || _disposed)
                return;
            var (mesh, _) = await ResolveMeshAsync(linked.Token);
            if (_disposed)
                return;
            if (mesh is null)
            {
                await InvokeOnUiAsync(() =>
                {
                    if (!_disposed)
                        Status = $"{SelectedMachine} 未连接或不支持智能体网络。";
                });
                return;
            }
            await action(mesh, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_disposed && !linked.IsCancellationRequested)
                await InvokeOnUiAsync(() =>
                {
                    if (!_disposed)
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

    private static async Task<(IReadOnlyList<AgentProfile> Agents, IReadOnlyList<CollaborationRoom> Rooms)> FetchAgentsAndRoomsAsync(
        IWorkspaceMesh mesh,
        CancellationToken cancellationToken)
    {
        var agents = await TryCallAsync(() => mesh.ListAgentsAsync(cancellationToken), []).ConfigureAwait(false);
        var rooms = await TryCallAsync(() => mesh.ListRoomsAsync(cancellationToken), []).ConfigureAwait(false);
        return (agents, rooms);
    }

    private async Task<(IWorkspaceMesh? Mesh, IWorkspaceHost? Host)> ResolveMeshAsync(CancellationToken cancellationToken)
    {
        if (_directMesh is not null)
            return (_directMesh, _directHost);
        var machine = CurrentWorkspace?.Find(SelectedMachine);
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

    private void StartWatch(IWorkspaceMesh mesh)
    {
        CancellationTokenSource signal;
        lock (_watchGate)
        {
            if (_disposed)
                return;
            if (ReferenceEquals(_watchedMesh, mesh) && _watchCancellation is not null)
                return;
            StopWatchLocked();
            _watchedMesh = mesh;
            signal = new CancellationTokenSource();
            _watchCancellation = signal;
        }
        _ = WatchMeshChangesAsync(mesh, signal);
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

    private async Task WatchMeshChangesAsync(IWorkspaceMesh mesh, CancellationTokenSource signal)
    {
        try
        {
            await foreach (var change in mesh.MeshChangesAsync(signal.Token).ConfigureAwait(false))
            {
                if (change.Snapshot is { } snapshot)
                    RunOnUi(() => ApplySnapshot(snapshot));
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
        var selectedId = SelectedRoom?.Id;
        SyncCollection(Rooms, rooms);
        if (selectedId is { } id)
            SelectedRoom = Rooms.FirstOrDefault(room => room.Id == id);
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
                StopWatch();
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
                StopWatch();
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
        lifetimeToDispose?.Dispose();
        if (disposeGate)
            _refreshGate.Dispose();
    }
}
