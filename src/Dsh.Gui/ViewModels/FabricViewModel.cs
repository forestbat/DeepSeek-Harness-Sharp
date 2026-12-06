using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Boot;
using Dsh.Fabric;

namespace Dsh.Gui.ViewModels;

/** The operator console attaches to a Host-embedded Fabric node; disposing the page only detaches its local client. */
public sealed partial class FabricViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _snapshotAttachment = new();
    private CancellationTokenSource? _observation;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly Dictionary<string, JsonElement> _spaceDetailsById = new(StringComparer.Ordinal);
    private JsonElement? _lastPayload;
    private JsonObject? _pendingCommand;
    private string? _pendingDirectory;
    private (ulong Revision, string? Boot)? _stamp;
    private bool _observeConnection;
    private bool _observationActive = true;
    private bool _disposed;
    private const int RefreshIntervalSeconds = 5;

    public FabricViewModel(string? defaultStateDirectory = null)
    {
        _stateDirectory = string.IsNullOrWhiteSpace(defaultStateDirectory) ? DefaultStateDirectory() : defaultStateDirectory;
        _selectedGroup = Groups[0];
        SelectGroup();
        Remote = new FabricRemoteViewModel(() => CreateClient());
        Remote.TelemetryChanged += OnRemoteTelemetryChanged;
        _selectedDetail = FabricSnapshotProjector.BuildDetail(_topology, _selectedTopologyNodeId);
    }

    public IReadOnlyList<string> Groups { get; } = FabricCommandCatalog.Commands.Select(command => command.Group).Distinct().ToArray();
    public ObservableCollection<FabricCommandDefinition> Commands { get; } = [];
    public ObservableCollection<FabricFieldViewModel> Fields { get; } = [];
    public ObservableCollection<FabricResultNode> Snapshot { get; } = [];
    public ObservableCollection<FabricResultNode> Result { get; } = [];
    public ObservableCollection<string> PeerEndpoints { get; } = [];
    public FabricRemoteViewModel Remote { get; }

    [ObservableProperty] private string _stateDirectory;
    [ObservableProperty] private string _selectedGroup;
    [ObservableProperty] private FabricCommandDefinition? _selectedCommand;
    [ObservableProperty] private string _status = "连接到当前 Host 的 Fabric 节点（生命周期随 Host 管理）。";
    [ObservableProperty] private string _endpoint = "未连接";
    [ObservableProperty] private bool _connected;
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _hasPending;
    [ObservableProperty] private string _requestId = "";
    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private FabricTopologySnapshot _topology = FabricSnapshotProjector.Empty;
    [ObservableProperty] private string? _selectedTopologyNodeId = "hub";
    [ObservableProperty] private FabricSelectedDetail _selectedDetail;
    [ObservableProperty] private int _spaceCount;
    [ObservableProperty] private int _onlinePeerCount;
    [ObservableProperty] private int _totalPeerCount;
    [ObservableProperty] private int _activeForwardCount;
    [ObservableProperty] private bool _mdnsActive;
    [ObservableProperty] private bool _publicRelayConnected;
    [ObservableProperty] private string _publicRelayLabel = "直连模式";
    [ObservableProperty] private string _reachabilityLabel = "离线";
    [ObservableProperty] private bool _isInviteDrawerOpen;
    [ObservableProperty] private string _quickInviteSpaceId = "";
    [ObservableProperty] private decimal? _quickInviteTtlSeconds = 300m;
    [ObservableProperty] private string _quickInviteOutputPath = "";
    [ObservableProperty] private string _issuedInvitationCode = "";
    [ObservableProperty] private string _redeemInvitationCode = "";
    [ObservableProperty] private string _copyFeedback = "";

    partial void OnStateDirectoryChanged(string value)
    {
        StopObservation();
        _observeConnection = false;
        ResetSnapshotAttachment();
        _stamp = null;
        _lastPayload = null;
        _spaceDetailsById.Clear();
        Connected = false;
        Snapshot.Clear();
        ResetTopologyProjection();
    }

    partial void OnSelectedTopologyNodeIdChanged(string? value)
    {
        SelectedDetail = FabricSnapshotProjector.BuildDetail(Topology, value);
        if (!string.IsNullOrWhiteSpace(SelectedDetail.SpaceId))
            QuickInviteSpaceId = SelectedDetail.SpaceId;
    }

    public bool RequiresConfirmation => SelectedCommand?.RequiresConfirmation ?? false;
    public bool CanExecuteSelected => !HasPending || SelectedCommand?.IsMutation != true;
    public string OperationHint => SelectedCommand?.Operation switch
    {
        "space_grant" => "权限替换该成员的八项授权。授权与本机资源暴露分别管理。",
        "service_expose" or "service_unexpose" => "仅填写所选 kind 对应的字段；其余可选字段保持空值。",
        "space_invite" => "邀请写入 Host 所在机器的 output path；邀请内容不会出现在普通状态列表中。",
        "process_delete" => "仅能归档已结束的进程，并删除其输出。",
        "agent_define" => "program 必须实现 Fabric Agent stdio 协议；普通命令行程序不能直接作为 Agent。",
        _ => "参数由 Fabric 原生协议定义。空值、授权和服务生命周期以 Host 的响应为准。",
    };

    partial void OnSelectedGroupChanged(string value) => SelectGroup();
    partial void OnSelectedCommandChanged(FabricCommandDefinition? value)
    {
        Fields.Clear();
        foreach (var field in value?.CreateFields() ?? []) Fields.Add(field);
        Confirmed = false;
        OnPropertyChanged(nameof(RequiresConfirmation));
        OnPropertyChanged(nameof(CanExecuteSelected));
        OnPropertyChanged(nameof(OperationHint));
    }

    partial void OnHasPendingChanged(bool value) => OnPropertyChanged(nameof(CanExecuteSelected));

    private void SelectGroup()
    {
        Commands.Clear();
        foreach (var command in FabricCommandCatalog.Commands.Where(command => command.Group == SelectedGroup)) Commands.Add(command);
        SelectedCommand = Commands.FirstOrDefault();
    }

    public FabricClient CreateClient()
    {
        if (!Path.IsPathFullyQualified(StateDirectory)) throw new InvalidOperationException("状态目录必须为绝对路径。");
        return new FabricClient(StateDirectory);
    }

    [RelayCommand]
    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return;
        StopObservation();
        _observeConnection = false;
        ResetSnapshotAttachment();
        var attachment = _snapshotAttachment;
        await RefreshAsync(cancellationToken);
        if (attachment != _snapshotAttachment || !Connected || _disposed) return;
        _observeConnection = true;
        StartObservation();
    }

    [RelayCommand]
    private void Disconnect()
    {
        StopObservation();
        _observeConnection = false;
        ResetSnapshotAttachment();
        Remote.Cancel();
        Connected = false;
        _stamp = null;
        _lastPayload = null;
        _spaceDetailsById.Clear();
        Snapshot.Clear();
        ResetTopologyProjection();
        Endpoint = "未连接";
        Status = "已解除附着；Runtime、持久进程和 Agent 保持运行。";
    }

    [RelayCommand]
    private Task RefreshAsync(CancellationToken cancellationToken)
        => RefreshSnapshotAsync(includeTelemetry: true, cancellationToken);

    private async Task RefreshSnapshotAsync(bool includeTelemetry, CancellationToken cancellationToken)
    {
        if (_disposed) return;
        var attachment = _snapshotAttachment;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, attachment.Token);
        try
        {
            if (includeTelemetry) await _refreshGate.WaitAsync(linked.Token);
            else if (!await _refreshGate.WaitAsync(0, linked.Token)) return;
            try
            {
                if (attachment == _snapshotAttachment)
                    await ReadSnapshotAsync(attachment, includeTelemetry, linked.Token);
            }
            finally { _refreshGate.Release(); }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (attachment == _snapshotAttachment && !_disposed) Invalidate(error);
        }
    }

    private async Task ReadSnapshotAsync(CancellationTokenSource attachment, bool includeTelemetry, CancellationToken cancellationToken)
    {
        var client = CreateClient();
        if (!includeTelemetry && Connected)
        {
            var response = await client.CallAsync(new JsonObject { ["operation"] = "snapshot_stamp" }, cancellationToken);
            var stamp = ReadStamp(response.GetProperty("result").GetProperty("payload"));
            if (_stamp == stamp || attachment != _snapshotAttachment || _disposed) return;
        }
        var snapshot = await client.GetSnapshotAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (attachment != _snapshotAttachment || _disposed) return;
        var payload = snapshot.GetProperty("result").GetProperty("payload");
        Endpoint = payload.GetProperty("endpoint").GetProperty("endpoint_id").GetString()!;
        UpdateSnapshot(FabricResultNode.ChildrenOf(payload));
        ProjectTopology(payload);
        _stamp = ReadStamp(snapshot);
        Connected = true;
        Status = "已连接。连接观测与同步记录可手动刷新。";
    }

    private async Task ObserveAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(RefreshIntervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                await RefreshSnapshotAsync(includeTelemetry: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    [RelayCommand]
    private async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (SelectedCommand is not { } command) return;
        if (HasPending && command.IsMutation) { Status = "上次操作的结果尚未确认，请先读取状态或重试同一请求。"; return; }
        if (command.RequiresConfirmation && !Confirmed) { Status = "请先确认所选操作及其参数。"; return; }
        try
        {
            var request = new JsonObject { ["operation"] = command.Operation };
            foreach (var field in Fields) request[field.Name] = field.BuildValue();
            if (command.IsMutation) RequestId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            else if (!HasPending) RequestId = "";
            if (command.IsMutation) request["request_id"] = RequestId;
            await SendAsync(request, StateDirectory, command.IsMutation, cancellationToken);
        }
        catch (Exception error) { Status = error.Message; }
    }

    [RelayCommand]
    private async Task RetryAsync(CancellationToken cancellationToken)
    {
        if (_pendingCommand is null || _pendingDirectory is null) return;
        await SendAsync(_pendingCommand, _pendingDirectory, true, cancellationToken);
    }

    private async Task SendAsync(JsonObject request, string directory, bool mutation, CancellationToken cancellationToken)
    {
        if (!await _commandGate.WaitAsync(0, cancellationToken)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            var response = await new FabricClient(directory).CallAsync(request, linked.Token);
            var resultElement = response.GetProperty("result");
            ReplaceNodes(Result, resultElement);
            CaptureSpaceDetailsIfApplicable(request, resultElement);
            if (mutation) ClearPending();
            Status = "操作已完成。";
            if (Connected && mutation) await RefreshAsync(linked.Token);
        }
        catch (Exception error)
        {
            if (mutation) { _pendingCommand = (JsonObject)request.DeepClone(); _pendingDirectory = directory; HasPending = true; }
            Status = mutation ? $"结果尚未确认；保留相同 RequestId，读取状态后再决定。{error.Message}" : error.Message;
        }
        finally { _commandGate.Release(); }
    }

    [RelayCommand]
    private void AcknowledgePending()
    {
        if (!Confirmed) { Status = "核实 Runtime 状态后，勾选操作确认以解除未知结果提示。"; return; }
        ClearPending();
        Status = "已确认上次结果；下一次执行是独立的新请求。";
    }

    private void ClearPending()
    {
        _pendingCommand = null;
        _pendingDirectory = null;
        HasPending = false;
    }

    private void Invalidate(Exception error)
    {
        _stamp = null;
        _lastPayload = null;
        _spaceDetailsById.Clear();
        Connected = false;
        Snapshot.Clear();
        ResetTopologyProjection();
        Endpoint = "状态不可用";
        Status = error.Message;
    }

    /** Hydrates the topology canvas and detail drawer from a JSON snapshot payload (used by live sync and preview tests). */
    public void LoadTopologyPayload(JsonElement payload, IReadOnlyDictionary<string, JsonElement>? spaceDetails = null)
    {
        _spaceDetailsById.Clear();
        if (spaceDetails is not null)
        {
            foreach (var entry in spaceDetails)
                _spaceDetailsById[entry.Key] = entry.Value.Clone();
        }
        if (payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("endpoint", out var ep)
            && ep.TryGetProperty("endpoint_id", out var idProp)
            && idProp.GetString() is { } endpointId)
        {
            Endpoint = endpointId;
            Connected = !ep.TryGetProperty("online", out var onlineProp) || onlineProp.ValueKind != JsonValueKind.False;
        }
        UpdateSnapshot(FabricResultNode.ChildrenOf(payload));
        ProjectTopology(payload);
    }

    [RelayCommand]
    private void SelectTopologyNode(string? nodeId)
        => SelectedTopologyNodeId = string.IsNullOrWhiteSpace(nodeId) ? "hub" : nodeId;

    [RelayCommand]
    private void OpenRemoteTerminal() => LaunchRemoteFamily("shell", "shell");

    [RelayCommand]
    private void BrowseRemoteFiles() => LaunchRemoteFamily("files", "list");

    [RelayCommand]
    private void OpenPortForward() => LaunchRemoteFamily("proxy", "forward");

    [RelayCommand]
    private void OpenServiceFamily(string? family)
    {
        if (!string.IsNullOrWhiteSpace(family))
            LaunchRemoteFamily(family, null);
    }

    [RelayCommand]
    private void ToggleInviteDrawer()
    {
        if (string.IsNullOrWhiteSpace(QuickInviteSpaceId))
            QuickInviteSpaceId = !string.IsNullOrWhiteSpace(SelectedDetail.SpaceId)
                ? SelectedDetail.SpaceId
                : Topology.Spaces.FirstOrDefault()?.SpaceId ?? "";
        IsInviteDrawerOpen = !IsInviteDrawerOpen;
    }

    [RelayCommand]
    private async Task IssueQuickInviteAsync(CancellationToken cancellationToken)
    {
        var spaceId = QuickInviteSpaceId.Trim();
        if (spaceId.Length != 64)
        {
            Status = "请选择或输入 64 位十六进制 Space ID 后再签发邀请。";
            return;
        }
        var outputPath = string.IsNullOrWhiteSpace(QuickInviteOutputPath)
            ? Path.Combine(StateDirectory, $"invite-{spaceId[..8]}.txt")
            : QuickInviteOutputPath.Trim();
        QuickInviteOutputPath = outputPath;
        var ttlMs = Math.Clamp((long)(QuickInviteTtlSeconds ?? 300m) * 1000L, 1_000L, 300_000L);
        var requestId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var request = new JsonObject
        {
            ["operation"] = "space_invite",
            ["request_id"] = requestId,
            ["space_id"] = spaceId,
            ["ttl_ms"] = ttlMs,
            ["output_path"] = outputPath,
        };
        await SendAsync(request, StateDirectory, mutation: true, cancellationToken);
        if (!HasPending && File.Exists(outputPath))
            IssuedInvitationCode = (await File.ReadAllTextAsync(outputPath, cancellationToken)).Trim();
    }

    [RelayCommand]
    private async Task RedeemQuickInviteAsync(CancellationToken cancellationToken)
    {
        var invitation = RedeemInvitationCode.Trim();
        if (string.IsNullOrWhiteSpace(invitation))
        {
            Status = "请输入 fabric-inv1. 邀请码。";
            return;
        }
        var requestId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var request = new JsonObject
        {
            ["operation"] = "space_redeem",
            ["request_id"] = requestId,
            ["invitation"] = invitation,
        };
        await SendAsync(request, StateDirectory, mutation: true, cancellationToken);
        if (!HasPending)
            RedeemInvitationCode = "";
    }

    private void LaunchRemoteFamily(string family, string? operationName)
    {
        var targetEndpoint = SelectedDetail.Kind == "peer"
            ? SelectedDetail.EndpointId
            : Topology.Peers.FirstOrDefault(p => p.Connected)?.EndpointId
              ?? Topology.Peers.FirstOrDefault()?.EndpointId
              ?? Remote.TargetEndpoint;
        Remote.ConfigureQuickAction(targetEndpoint, family, operationName);
        SelectedTabIndex = 2;
    }

    private void ProjectTopology(JsonElement payload)
    {
        _lastPayload = payload.Clone();
        var projected = FabricSnapshotProjector.Project(_lastPayload.Value, _spaceDetailsById, Remote.IsForwarding);
        Topology = projected;
        SpaceCount = projected.Spaces.Count;
        TotalPeerCount = projected.Peers.Count;
        OnlinePeerCount = projected.Peers.Count(p => p.Connected);
        ActiveForwardCount = Remote.IsForwarding ? 1 : 0;
        MdnsActive = projected.MdnsActive;
        PublicRelayConnected = projected.PublicRelayConnected;
        PublicRelayLabel = projected.PublicRelayConnected
            ? (projected.PublicRelayUrl ?? "公网中继已接入")
            : "仅直连 / 无中继";
        ReachabilityLabel = $"{projected.ReachabilityState} · {(projected.DirectReachable ? "P2P 直连" : "受限")}";

        PeerEndpoints.Clear();
        foreach (var peer in projected.Peers)
            PeerEndpoints.Add(peer.EndpointId);

        if (string.IsNullOrWhiteSpace(QuickInviteSpaceId))
            QuickInviteSpaceId = projected.Spaces.FirstOrDefault()?.SpaceId ?? "";
        if (string.IsNullOrWhiteSpace(Remote.TargetEndpoint) && projected.Peers.FirstOrDefault() is { } firstPeer)
            Remote.TargetEndpoint = firstPeer.EndpointId;

        SelectedDetail = FabricSnapshotProjector.BuildDetail(projected, SelectedTopologyNodeId);
    }

    private void ResetTopologyProjection()
    {
        Topology = FabricSnapshotProjector.Empty;
        SpaceCount = 0;
        OnlinePeerCount = 0;
        TotalPeerCount = 0;
        ActiveForwardCount = Remote.IsForwarding ? 1 : 0;
        MdnsActive = false;
        PublicRelayConnected = false;
        PublicRelayLabel = "直连模式";
        ReachabilityLabel = "离线";
        PeerEndpoints.Clear();
        SelectedTopologyNodeId = "hub";
        SelectedDetail = FabricSnapshotProjector.BuildDetail(Topology, "hub");
    }

    private void CaptureSpaceDetailsIfApplicable(JsonObject request, JsonElement resultElement)
    {
        if (request["operation"]?.GetValue<string>() != "space_details_fetch")
            return;
        if (!resultElement.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            return;
        if (!payload.TryGetProperty("space_id", out var idProp) || idProp.GetString() is not { } spaceId)
            return;
        _spaceDetailsById[spaceId] = payload.Clone();
        if (_lastPayload is { } last)
            ProjectTopology(last);
    }

    private void OnRemoteTelemetryChanged()
        => ActiveForwardCount = Remote.IsForwarding ? 1 : 0;

    private static (ulong Revision, string? Boot) ReadStamp(JsonElement stamp)
        => (stamp.GetProperty("revision").GetUInt64(), stamp.GetProperty("runtime_boot_id").GetString());

    private void UpdateSnapshot(IReadOnlyList<FabricResultNode> nodes)
    {
        while (Snapshot.Count > nodes.Count) Snapshot.RemoveAt(Snapshot.Count - 1);
        for (var index = 0; index < nodes.Count; index++)
        {
            if (index == Snapshot.Count) Snapshot.Add(nodes[index]);
            else if (!Snapshot[index].HasSameContent(nodes[index])) Snapshot[index] = nodes[index];
        }
    }

    private static void ReplaceNodes(ObservableCollection<FabricResultNode> target, JsonElement value)
    {
        target.Clear();
        foreach (var item in FabricResultNode.ChildrenOf(value)) target.Add(item);
    }

    private static string DefaultStateDirectory() => HarnessHome.Resolve().FabricPath;

    internal void SetObservationActive(bool active)
    {
        _observationActive = active;
        if (active) StartObservation();
        else StopObservation();
    }

    private void StartObservation()
    {
        if (!_observationActive || !_observeConnection || _observation is not null || _disposed) return;
        _observation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = ObserveAsync(_observation.Token);
    }

    private void StopObservation()
    {
        _observation?.Cancel();
        _observation?.Dispose();
        _observation = null;
    }

    private void ResetSnapshotAttachment()
    {
        if (_disposed) return;
        var previous = _snapshotAttachment;
        _snapshotAttachment = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Remote.TelemetryChanged -= OnRemoteTelemetryChanged;
        StopObservation();
        _lifetime.Cancel();
        _snapshotAttachment.Cancel();
        _snapshotAttachment.Dispose();
        Remote.Dispose();
        Connected = false;
        _lifetime.Dispose();
    }
}

public sealed record FabricResultNode(string Label, IReadOnlyList<FabricResultNode> Children)
{
    internal bool HasSameContent(FabricResultNode other)
    {
        if (Label != other.Label || Children.Count != other.Children.Count) return false;
        for (var index = 0; index < Children.Count; index++)
            if (!Children[index].HasSameContent(other.Children[index])) return false;
        return true;
    }

    public static IReadOnlyList<FabricResultNode> ChildrenOf(JsonElement value) => ProjectRoot(new(value, null));

    internal static IReadOnlyList<FabricResultNode> ChildrenOf(JsonNode? value) => ProjectRoot(new(default, value));

    private static FabricResultNode[] ProjectRoot(ResultValue value) => value.ProjectChildren() ?? [Create("value", value)];

    private static FabricResultNode Create(string name, ResultValue value)
    {
        var label = name.Replace('_', ' ');
        return value.ProjectChildren() is { } children ? new(label, children) : new($"{label}: {value.Text}", []);
    }

    private static FabricResultNode[] Project<T>(
        int count, IEnumerable<T> children, Func<T, (string? Name, ResultValue Value)> read)
    {
        if (count == 0) return [];
        var result = new FabricResultNode[count];
        var index = 0;
        foreach (var child in children)
        {
            var (name, value) = read(child);
            result[index] = Create(name ?? $"[{index}]", value);
            index++;
        }
        return result;
    }

    private readonly record struct ResultValue(JsonElement Element, JsonNode? Node)
    {
        public FabricResultNode[]? ProjectChildren() => Node switch
        {
            JsonObject obj => Project(obj.Count, obj, static item => (item.Key, new(default, item.Value))),
            JsonArray array => Project(array.Count, array, static item => (null, new(default, item))),
            _ => Element.ValueKind switch
            {
                JsonValueKind.Object => Project(Element.GetPropertyCount(), Element.EnumerateObject(),
                    static item => (item.Name, new(item.Value, null))),
                JsonValueKind.Array => Project(Element.GetArrayLength(), Element.EnumerateArray(),
                    static item => (null, new(item, null))),
                _ => null,
            },
        };

        public string Text => Node is JsonValue scalar && scalar.TryGetValue<bool>(out var boolean)
            ? boolean.ToString() : Node?.ToString() ?? Element.ToString();
    }
}
