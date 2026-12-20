using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;
using Dsh.Workspace;

namespace Dsh.Gui.ViewModels;

/** Manages collaboration rooms, HostShare space membership, participants, and room transcripts. */
public sealed partial class MeshRoomsViewModel : ObservableObject
{
    private const int RoomMessagePageSize = 100;
    private const int MaxDisplayedRoomMessages = 200;

    private readonly AgentMeshViewModel _host;
    private readonly Lock _roomLoadGate = new();
    private long _roomLoadGeneration;
    private CancellationTokenSource? _roomLoadCts;
    private bool _suppressSelectionLoad;
    private string? _loadedRoomId;
    private long _roomLastSeq;

    internal MeshRoomsViewModel(AgentMeshViewModel host)
    {
        _host = host;
    }

    public ObservableCollection<CollaborationRoom> Items { get; } = [];
    public ObservableCollection<RoomMessage> Messages { get; } = [];
    public ObservableCollection<string> AvailableSpaceIds { get; } = [];

    public IReadOnlyList<RoomRole> AssignableRoles { get; } =
        [RoomRole.Observer, RoomRole.Collaborator, RoomRole.Approver];

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private CollaborationRoom? _selectedRoom;
    [ObservableProperty] private string _newRoomName = "";
    [ObservableProperty] private string? _selectedSpaceId;
    [ObservableProperty] private bool _allowCollaboratorPrompts = true;
    [ObservableProperty] private bool _allowCollaboratorApprovals;
    [ObservableProperty] private bool _allowObserverRead = true;
    [ObservableProperty] private bool _requireExplicitAgentMention = true;
    [ObservableProperty] private string _addAgentIdText = "";
    [ObservableProperty] private string _addAgentDisplayName = "";
    [ObservableProperty] private string _memberPrincipalId = "";
    [ObservableProperty] private RoomRole _memberRole = RoomRole.Collaborator;
    [ObservableProperty] private string _memberDisplayName = "";
    [ObservableProperty] private string _roomMessageText = "";
    [ObservableProperty] private string _roomTargetAgentId = "";

    partial void OnSelectedRoomChanged(CollaborationRoom? value)
    {
        if (_host.IsDisposed || _suppressSelectionLoad)
            return;
        CancelRoomLoad();
        Messages.Clear();
        _loadedRoomId = null;
        _roomLastSeq = 0;
        if (value is null)
            return;
        _ = LoadRoomMessagesAsync(value.Id.Value, CancellationToken.None);
    }

    internal (string? RoomId, long AfterSeq, bool IsSameLoadedRoom) CaptureTailState()
    {
        if (SelectedRoom is not { } room)
            return (null, 0, false);
        var roomId = room.Id.Value;
        var same = string.Equals(_loadedRoomId, roomId, StringComparison.Ordinal);
        return (roomId, same ? _roomLastSeq : 0, same);
    }

    internal void Sync(IReadOnlyList<CollaborationRoom> rooms)
    {
        var previousId = SelectedRoom?.Id;
        _suppressSelectionLoad = true;
        try
        {
            AgentMeshViewModel.SyncCollection(Items, rooms);
            SelectedRoom = previousId is { } id ? Items.FirstOrDefault(room => room.Id == id) : null;
        }
        finally
        {
            _suppressSelectionLoad = false;
        }
        var currentId = SelectedRoom?.Id;
        if (currentId != previousId)
        {
            CancelRoomLoad();
            Messages.Clear();
            _loadedRoomId = null;
            _roomLastSeq = 0;
            if (currentId is { } nextId)
                _ = LoadRoomMessagesAsync(nextId.Value, CancellationToken.None);
        }
    }

    internal void SyncSpaces(IReadOnlyList<string>? spaceIds)
    {
        if (spaceIds is null)
            return;
        var previous = SelectedSpaceId;
        AgentMeshViewModel.SyncCollection(AvailableSpaceIds, spaceIds);
        SelectedSpaceId = previous is not null && AvailableSpaceIds.Contains(previous, StringComparer.Ordinal)
            ? previous
            : null;
    }

    internal void ApplyTailAfterWatch(string roomId, IReadOnlyList<RoomMessage> messages)
    {
        if (!string.Equals(SelectedRoom?.Id.Value, roomId, StringComparison.Ordinal))
            return;
        var replace = !string.Equals(_loadedRoomId, roomId, StringComparison.Ordinal);
        ApplyMessages(roomId, messages, replace);
    }

    internal void ApplyMessages(string roomId, IReadOnlyList<RoomMessage> messages, bool replace)
    {
        if (replace)
        {
            Messages.Clear();
            _loadedRoomId = roomId;
            _roomLastSeq = 0;
        }
        var seen = Messages.Select(item => item.Seq).ToHashSet();
        foreach (var message in messages)
        {
            if (seen.Add(message.Seq))
                Messages.Add(message);
            if (message.Seq > _roomLastSeq)
                _roomLastSeq = message.Seq;
        }
        while (Messages.Count > MaxDisplayedRoomMessages)
            Messages.RemoveAt(0);
        _loadedRoomId = roomId;
    }

    internal void Reset()
    {
        CancelRoomLoad();
        _suppressSelectionLoad = true;
        try
        {
            Items.Clear();
            Messages.Clear();
            AvailableSpaceIds.Clear();
            SelectedRoom = null;
            SelectedSpaceId = null;
            _loadedRoomId = null;
            _roomLastSeq = 0;
            ResetPolicyDefaults();
        }
        finally
        {
            _suppressSelectionLoad = false;
        }
    }

    private void ResetPolicyDefaults()
    {
        var defaults = new RoomPolicy();
        AllowCollaboratorPrompts = defaults.AllowCollaboratorPrompts;
        AllowCollaboratorApprovals = defaults.AllowCollaboratorApprovals;
        AllowObserverRead = defaults.AllowObserverRead;
        RequireExplicitAgentMention = defaults.RequireExplicitAgentMention;
    }

    internal static async Task<List<RoomMessage>> FetchMessagesSinceAsync(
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
            AppendUnreadMessages(window, page, cursor);
            var lastSeq = page[^1].Seq;
            if (page.Count != RoomMessagePageSize || lastSeq <= cursor)
                break;
            cursor = lastSeq;
        }
        return window;
    }

    private static void AppendUnreadMessages(List<RoomMessage> window, IReadOnlyList<RoomMessage> page, long cursor)
    {
        foreach (var message in page)
        {
            if (message.Seq > cursor)
                window.Add(message);
        }
        if (window.Count > MaxDisplayedRoomMessages)
            window.RemoveRange(0, window.Count - MaxDisplayedRoomMessages);
    }

    [RelayCommand]
    private Task CreateRoomAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(NewRoomName))
        {
            _host.SetStatus("请输入协作房间名称。");
            return Task.CompletedTask;
        }
        var roomName = NewRoomName.Trim();
        var spaceId = string.IsNullOrWhiteSpace(SelectedSpaceId) ? null : SelectedSpaceId.Trim();
        var policy = new RoomPolicy(
            AllowCollaboratorPrompts,
            AllowCollaboratorApprovals,
            AllowObserverRead,
            RequireExplicitAgentMention);
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var created = await mesh.CreateRoomAsync(roomName, policy, spaceId, ct);
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
            {
                NewRoomName = "";
                ResetPolicyDefaults();
                SelectedRoom = Items.FirstOrDefault(room => room.Id == created.Id) ?? created;
                _host.SetStatus($"已创建房间 {created.Name} ({created.Id.Value})。");
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task AddAgentAsync(CancellationToken cancellationToken)
    {
        if (SelectedRoom is not { } room)
        {
            _host.SetStatus("请先选择一个协作房间。");
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(AddAgentIdText))
        {
            _host.SetStatus("请输入要加入房间的 AgentId。");
            return Task.CompletedTask;
        }
        var agentId = AddAgentIdText.Trim();
        var displayName = string.IsNullOrWhiteSpace(AddAgentDisplayName) ? null : AddAgentDisplayName.Trim();
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var updated = await mesh.AddAgentToRoomAsync(room.Id.Value, agentId, displayName, ct);
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
            {
                AddAgentIdText = "";
                AddAgentDisplayName = "";
                SelectedRoom = Items.FirstOrDefault(item => item.Id == updated.Id) ?? updated;
                _host.SetStatus($"已将智能体 {agentId} 加入房间 {updated.Name}。");
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task SetMemberRoleAsync(CancellationToken cancellationToken)
    {
        if (SelectedRoom is not { } room)
        {
            _host.SetStatus("请先选择一个协作房间。");
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(MemberPrincipalId))
        {
            _host.SetStatus("请输入成员节点标识 (PrincipalId / NodeId)。");
            return Task.CompletedTask;
        }
        var principalId = MemberPrincipalId.Trim();
        var role = MemberRole;
        var displayName = string.IsNullOrWhiteSpace(MemberDisplayName) ? null : MemberDisplayName.Trim();
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var updated = await mesh.SetRoomParticipantRoleAsync(room.Id.Value, principalId, role, displayName, ct);
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
            {
                SelectedRoom = Items.FirstOrDefault(item => item.Id == updated.Id) ?? updated;
                _host.SetStatus($"已更新成员 {principalId} 角色为 {role}。");
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task RemoveParticipantAsync(RoomParticipant? target, CancellationToken cancellationToken)
    {
        if (SelectedRoom is not { } room)
        {
            _host.SetStatus("请先选择一个协作房间。");
            return Task.CompletedTask;
        }
        var principalId = target?.PrincipalId ?? MemberPrincipalId.Trim();
        if (string.IsNullOrWhiteSpace(principalId) || !room.Participants.Any(p => string.Equals(p.PrincipalId, principalId, StringComparison.Ordinal)))
        {
            _host.SetStatus("所选成员不在当前房间中。");
            return Task.CompletedTask;
        }
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var result = await mesh.RemoveRoomParticipantAsync(room.Id.Value, principalId, ct);
            var updated = result.Room;
            var status = result.Removal.Notice ?? $"已将成员 {principalId} 移出房间 {updated.Name}。";
            await _host.RefreshAgentsAndRoomsAsync(mesh, generation, ct, () =>
            {
                SelectedRoom = Items.FirstOrDefault(item => item.Id == updated.Id) ?? updated;
                _host.SetStatus(status);
            });
        }, cancellationToken);
    }

    [RelayCommand]
    private Task PostRoomMessageAsync(CancellationToken cancellationToken)
    {
        if (SelectedRoom is not { } room)
        {
            _host.SetStatus("请先选择一个协作房间。");
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(RoomMessageText))
        {
            _host.SetStatus("请输入房间消息内容。");
            return Task.CompletedTask;
        }
        var body = RoomMessageText.Trim();
        var target = string.IsNullOrWhiteSpace(RoomTargetAgentId) ? null : RoomTargetAgentId.Trim();
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            await mesh.PostRoomMessageAsync(room.Id.Value, body, target, cancellationToken: ct);
            await TailAfterPostAsync(mesh, generation, room, ct);
        }, cancellationToken);
    }

    private async Task TailAfterPostAsync(IWorkspaceMesh mesh, long generation, CollaborationRoom room, CancellationToken ct)
    {
        long afterSeq = 0;
        await AgentMeshViewModel.InvokeOnUiAsync(() =>
        {
            if (!_host.IsMutationCurrent(generation, mesh))
                return;
            RoomMessageText = "";
            if (string.Equals(_loadedRoomId, room.Id.Value, StringComparison.Ordinal))
                afterSeq = _roomLastSeq;
        });
        if (!_host.IsMutationCurrent(generation, mesh) || !string.Equals(SelectedRoom?.Id.Value, room.Id.Value, StringComparison.Ordinal))
            return;
        var messages = await FetchMessagesSinceAsync(mesh, room.Id.Value, afterSeq, ct);
        await AgentMeshViewModel.InvokeOnUiAsync(() =>
        {
            if (!_host.IsMutationCurrent(generation, mesh) || !string.Equals(SelectedRoom?.Id.Value, room.Id.Value, StringComparison.Ordinal))
                return;
            var replace = !string.Equals(_loadedRoomId, room.Id.Value, StringComparison.Ordinal);
            ApplyMessages(room.Id.Value, messages, replace);
            _host.SetStatus($"已在房间 {room.Name} 发送消息。");
        });
    }

    private async Task LoadRoomMessagesAsync(string roomId, CancellationToken cancellationToken)
    {
        if (BeginRoomLoadScope(cancellationToken) is not { } scope)
            return;
        var linked = _host.TryBeginOperation(scope.Linked.Token);
        if (linked is null)
        {
            scope.Linked.Dispose();
            return;
        }
        try
        {
            var context = scope.Context;
            var mesh = context.Mesh ?? (await _host.ResolveMeshAsync(context.MachineName, linked.Token)).Mesh;
            if (mesh is null || !IsRoomLoadCurrent(context.MachineGeneration, scope.RoomGen, roomId, mesh))
                return;
            var messages = await FetchMessagesSinceAsync(mesh, roomId, 0, linked.Token);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (IsRoomLoadCurrent(context.MachineGeneration, scope.RoomGen, roomId, mesh))
                    ApplyMessages(roomId, messages, replace: true);
            });
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_host.IsDisposed && !linked.IsCancellationRequested)
                await AgentMeshViewModel.InvokeOnUiAsync(() =>
                {
                    if (!_host.IsDisposed && scope.Context.MachineGeneration == _host.MachineGeneration && scope.RoomGen == CurrentRoomLoadGeneration())
                        _host.SetStatus($"加载房间消息失败：{error.Message}");
                });
        }
        finally
        {
            scope.Linked.Dispose();
            _host.EndOperation(linked);
        }
    }

    private (AgentMeshViewModel.RoomLoadContext Context, long RoomGen, CancellationTokenSource Linked)?
        BeginRoomLoadScope(CancellationToken external)
    {
        if (_host.CurrentRoomLoadContext() is not { } context)
            return null;
        var roomCts = new CancellationTokenSource();
        CancellationTokenSource? previous;
        long roomGen;
        lock (_roomLoadGate)
        {
            roomGen = ++_roomLoadGeneration;
            previous = _roomLoadCts;
            _roomLoadCts = roomCts;
        }
        AgentMeshViewModel.CancelAndDispose(previous);
        try
        {
            var linked = CancellationTokenSource.CreateLinkedTokenSource(external, roomCts.Token, context.LifetimeToken);
            return (context, roomGen, linked);
        }
        catch (ObjectDisposedException)
        {
            CancelRoomLoad();
            return null;
        }
    }

    private void CancelRoomLoad()
    {
        CancellationTokenSource? previous;
        lock (_roomLoadGate)
        {
            _roomLoadGeneration++;
            previous = _roomLoadCts;
            _roomLoadCts = null;
        }
        AgentMeshViewModel.CancelAndDispose(previous);
    }

    private long CurrentRoomLoadGeneration()
    {
        lock (_roomLoadGate)
            return _roomLoadGeneration;
    }

    private bool IsRoomLoadCurrent(long machineGen, long roomGen, string roomId, IWorkspaceMesh mesh)
        => !_host.IsDisposed
            && machineGen == _host.MachineGeneration
            && roomGen == CurrentRoomLoadGeneration()
            && string.Equals(SelectedRoom?.Id.Value, roomId, StringComparison.Ordinal)
            && _host.IsActiveMesh(mesh);
}
