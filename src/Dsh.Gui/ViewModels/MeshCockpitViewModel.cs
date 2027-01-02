using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Gui.ViewModels;

/** Multi-agent cockpit view model surfacing unified discovery, worktree dispatch, live output, SwarmBoard locks, and pending approvals. */
public sealed partial class MeshCockpitViewModel : ObservableObject
{
    private readonly AgentMeshViewModel _host;

    internal MeshCockpitViewModel(AgentMeshViewModel host)
    {
        _host = host;
    }

    public ObservableCollection<AgentDiscoveryEntry> DiscoveredAgents { get; } = [];
    public ObservableCollection<string> OutputLines { get; } = [];
    public ObservableCollection<HostBoardMessageInfo> BoardMessages { get; } = [];
    public ObservableCollection<HostBoardClaimInfo> BoardClaims { get; } = [];
    public ObservableCollection<LanPeerBeacon> LanBeacons { get; } = [];
    public ObservableCollection<RemoteApprovalRequest> PendingApprovals { get; } = [];

    public IReadOnlyList<AgentDiscoveryScope> ScopeOptions { get; } = Enum.GetValues<AgentDiscoveryScope>();
    public IReadOnlyList<AgentMessageIntent> SteerIntents { get; } = [AgentMessageIntent.Task, AgentMessageIntent.Notify, AgentMessageIntent.Steer];
    public IReadOnlyList<string> DispatchKinds { get; } = [HostAgentKinds.Dsharp, AgentKinds.ClaudeCode, AgentKinds.Codex, AgentKinds.OpenCode, AgentKinds.KiloCode, AgentKinds.Gemini, AgentKinds.Acp, AgentKinds.Terminal];
    public IReadOnlyList<string> DispatchModes { get; } = [RemoteAgentModes.Acp, RemoteAgentModes.Terminal];
    public IReadOnlyList<string> BoardPostKinds { get; } = ["INFO", "ASK", "RESULT", "HOLD", "VETO"];

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private AgentDiscoveryEntry? _selectedDiscoveredAgent;
    [ObservableProperty] private string _discoveryQuery = "";
    [ObservableProperty] private AgentDiscoveryScope _discoveryScope = AgentDiscoveryScope.All;
    [ObservableProperty] private string _discoveryKind = "";
    [ObservableProperty] private bool _includeExited;
    [ObservableProperty] private string _dispatchKind = HostAgentKinds.Dsharp;
    [ObservableProperty] private string _dispatchMode = RemoteAgentModes.Acp;
    [ObservableProperty] private string _dispatchCwd = "";
    [ObservableProperty] private string _dispatchWorktreeBranch = "";
    [ObservableProperty] private string _dispatchName = "";
    [ObservableProperty] private string _dispatchPrompt = "";
    [ObservableProperty] private string _steerText = "";
    [ObservableProperty] private AgentMessageIntent _steerIntent = AgentMessageIntent.Task;
    [ObservableProperty] private string _boardId = "host";
    [ObservableProperty] private string _boardPostTo = "ALL";
    [ObservableProperty] private string _boardPostKind = "INFO";
    [ObservableProperty] private string _boardPostBody = "";

    internal void SyncDiscovery(IReadOnlyList<AgentDiscoveryEntry> entries)
    {
        var previousId = SelectedDiscoveredAgent?.EntryId;
        AgentMeshViewModel.SyncCollection(DiscoveredAgents, entries);
        if (previousId is not null)
            SelectedDiscoveredAgent = DiscoveredAgents.FirstOrDefault(item => string.Equals(item.EntryId, previousId, StringComparison.Ordinal));
    }

    internal void SyncBoard(HostBoardSnapshot snapshot)
    {
        AgentMeshViewModel.SyncCollection(BoardMessages, snapshot.Messages);
        AgentMeshViewModel.SyncCollection(BoardClaims, snapshot.Claims);
    }

    internal void SyncLanBeacons(IReadOnlyList<LanPeerBeacon> beacons)
        => AgentMeshViewModel.SyncCollection(LanBeacons, beacons);

    internal void SyncPendingApprovals(IReadOnlyList<RemoteApprovalRequest> approvals)
        => AgentMeshViewModel.SyncCollection(PendingApprovals, approvals);

    internal void Reset()
    {
        DiscoveredAgents.Clear();
        SelectedDiscoveredAgent = null;
        OutputLines.Clear();
        BoardMessages.Clear();
        BoardClaims.Clear();
        LanBeacons.Clear();
        PendingApprovals.Clear();
    }

    internal AgentDiscoveryQuery BuildQuery() => new(
        Query: string.IsNullOrWhiteSpace(DiscoveryQuery) ? null : DiscoveryQuery.Trim(),
        Kind: string.IsNullOrWhiteSpace(DiscoveryKind) ? null : DiscoveryKind.Trim(),
        Scope: DiscoveryScope,
        IncludeExited: IncludeExited);

    [RelayCommand]
    private Task DiscoverAsync(CancellationToken cancellationToken)
    {
        var query = BuildQuery();
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var found = await mesh.DiscoverAgentsAsync(query, ct).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                SyncDiscovery(found);
                _host.SetStatus($"已发现 {found.Count} 个智能体/会话。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task DispatchAsync(CancellationToken cancellationToken)
    {
        var kind = string.IsNullOrWhiteSpace(DispatchKind) ? HostAgentKinds.Dsharp : DispatchKind.Trim();
        var mode = string.IsNullOrWhiteSpace(DispatchMode) ? null : DispatchMode.Trim();
        var cwd = string.IsNullOrWhiteSpace(DispatchCwd) ? null : DispatchCwd.Trim();
        var branch = string.IsNullOrWhiteSpace(DispatchWorktreeBranch) ? null : DispatchWorktreeBranch.Trim();
        var name = string.IsNullOrWhiteSpace(DispatchName) ? null : DispatchName.Trim();
        var prompt = string.IsNullOrWhiteSpace(DispatchPrompt) ? null : DispatchPrompt.Trim();
        var query = BuildQuery();

        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var snapshot = await mesh.DispatchAgentAsync(new RemoteMeshDispatchRequest(
                kind, mode, cwd, prompt, name, WorktreeBranch: branch), ct).ConfigureAwait(false);
            var found = await AgentMeshViewModel.TryCallAsync(() => mesh.DiscoverAgentsAsync(query, ct), []).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                if (found.Count > 0)
                    SyncDiscovery(found);
                DispatchPrompt = "";
                DispatchWorktreeBranch = "";
                _host.SetStatus($"已派发 {kind} ({snapshot.State})。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task ReadOutputAsync(CancellationToken cancellationToken)
    {
        var target = SelectedDiscoveredAgent?.TargetId ?? SelectedDiscoveredAgent?.SessionId ?? SelectedDiscoveredAgent?.AgentId?.Value;
        if (string.IsNullOrWhiteSpace(target))
        {
            _host.SetStatus("请先在发现列表中选择一个智能体。");
            return Task.CompletedTask;
        }
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var snap = await mesh.ReadAgentOutputAsync(new RemoteMeshReadRequest(target, 0, 120), ct).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                AgentMeshViewModel.SyncCollection(OutputLines, snap.Lines);
                _host.SetStatus($"已读取 {target} 输出（{snap.Lines.Count} 行）。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task SteerSelectedAsync(CancellationToken cancellationToken)
    {
        var target = SelectedDiscoveredAgent?.TargetId ?? SelectedDiscoveredAgent?.SessionId ?? SelectedDiscoveredAgent?.AgentId?.Value;
        if (string.IsNullOrWhiteSpace(target))
        {
            _host.SetStatus("请先在发现列表中选择一个目标智能体。");
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(SteerText))
        {
            _host.SetStatus("请输入要发送的任务或指导内容。");
            return Task.CompletedTask;
        }
        var text = SteerText.Trim();
        var intent = SteerIntent;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var delivery = await mesh.SendToAgentAsync(new RemoteMeshSendRequest(target, text, intent), ct).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                SteerText = "";
                _host.SetStatus($"已向 {target} 投递消息（{delivery.Status}）。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task CancelSelectedAsync(CancellationToken cancellationToken)
    {
        var target = SelectedDiscoveredAgent?.TargetId ?? SelectedDiscoveredAgent?.SessionId ?? SelectedDiscoveredAgent?.AgentId?.Value;
        if (string.IsNullOrWhiteSpace(target))
            return Task.CompletedTask;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var cancelled = await mesh.CancelAgentAsync(target, ct).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (_host.IsMutationCurrent(generation, mesh))
                    _host.SetStatus(cancelled ? $"已取消 {target}。" : $"未能取消 {target}。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task RefreshBoardAsync(CancellationToken cancellationToken)
    {
        var id = string.IsNullOrWhiteSpace(BoardId) ? "host" : BoardId.Trim();
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var snapshot = await mesh.ReadBoardAsync(new HostBoardReadRequest(id), ct).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                SyncBoard(snapshot);
                _host.SetStatus($"看板 {id}：消息 {snapshot.Messages.Count}，软锁 {snapshot.Claims.Count}。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task PostBoardAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(BoardPostBody))
            return Task.CompletedTask;
        var id = string.IsNullOrWhiteSpace(BoardId) ? "host" : BoardId.Trim();
        var to = string.IsNullOrWhiteSpace(BoardPostTo) ? "ALL" : BoardPostTo.Trim();
        var kind = string.IsNullOrWhiteSpace(BoardPostKind) ? "INFO" : BoardPostKind.Trim();
        var body = BoardPostBody.Trim();
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            _ = await mesh.PostBoardAsync(new HostBoardPostRequest(to, kind, body, id), ct).ConfigureAwait(false);
            var snapshot = await mesh.ReadBoardAsync(new HostBoardReadRequest(id), ct).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                BoardPostBody = "";
                SyncBoard(snapshot);
                _host.SetStatus($"已发布看板消息到 {id}。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }

    [RelayCommand]
    private Task ApproveRequestAsync(RemoteApprovalRequest? request, CancellationToken cancellationToken)
        => RespondApprovalAsync(request, allow: true, cancellationToken);

    [RelayCommand]
    private Task RejectRequestAsync(RemoteApprovalRequest? request, CancellationToken cancellationToken)
        => RespondApprovalAsync(request, allow: false, cancellationToken);

    private Task RespondApprovalAsync(RemoteApprovalRequest? request, bool allow, CancellationToken cancellationToken)
    {
        if (request is null)
            return Task.CompletedTask;
        var machineName = _host.SelectedMachine;
        return _host.ExecuteMutationAsync(async (mesh, generation, ct) =>
        {
            var (_, workspaceHost) = await _host.ResolveMeshAsync(machineName, ct).ConfigureAwait(false);
            if (workspaceHost is null)
                return;
            _ = await workspaceHost.RespondApprovalAsync(request.RequestId, allow, cancellationToken: ct).ConfigureAwait(false);
            var pending = await AgentMeshViewModel.TryCallAsync(() => workspaceHost.ListPendingAsync(ct), new RemotePendingList([], [])).ConfigureAwait(false);
            await AgentMeshViewModel.InvokeOnUiAsync(() =>
            {
                if (!_host.IsMutationCurrent(generation, mesh))
                    return;
                SyncPendingApprovals(pending.Approvals);
                _host.SetStatus(allow ? $"已批准请求 {request.Tool}。" : $"已拒绝请求 {request.Tool}。");
            }).ConfigureAwait(false);
        }, cancellationToken);
    }
}
