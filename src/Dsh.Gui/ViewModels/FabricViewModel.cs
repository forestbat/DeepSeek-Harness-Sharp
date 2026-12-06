using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Boot;
using Dsh.Fabric;
using Dsh.Fabric.Runtime;

namespace Dsh.Gui.ViewModels;

/** The operator console attaches to a Host-embedded Fabric node; disposing the page only detaches its local client. */
public sealed partial class FabricViewModel : ObservableObject, IDisposable
{
    private readonly FabricHostControl? _hostControl;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _snapshotAttachment = new();
    private CancellationTokenSource? _observation;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private JsonObject? _pendingCommand;
    private string? _pendingDirectory;
    private (ulong Revision, string? Boot)? _stamp;
    private bool _observeConnection;
    private bool _observationActive = true;
    private bool _disposed;
    private const int RefreshIntervalSeconds = 5;

    public FabricViewModel(string? defaultStateDirectory = null, FabricHostControl? hostControl = null)
    {
        _hostControl = hostControl;
        _stateDirectory = string.IsNullOrWhiteSpace(defaultStateDirectory)
            ? (hostControl?.StateDirectory ?? DefaultStateDirectory())
            : defaultStateDirectory;
        _selectedGroup = Groups[0];
        SelectGroup();
        Remote = new FabricRemoteViewModel(() => CreateClient());
        if (_hostControl is not null)
        {
            _hostControl.StateChanged += OnHostStateChanged;
            SyncFromHostControl();
        }
    }

    public IReadOnlyList<string> Groups { get; } = FabricCommandCatalog.Commands.Select(command => command.Group).Distinct().ToArray();
    public ObservableCollection<FabricCommandDefinition> Commands { get; } = [];
    public ObservableCollection<FabricFieldViewModel> Fields { get; } = [];
    public ObservableCollection<FabricResultNode> Snapshot { get; } = [];
    public ObservableCollection<FabricResultNode> Result { get; } = [];
    public FabricRemoteViewModel Remote { get; }

    [ObservableProperty] private string _stateDirectory;
    [ObservableProperty] private string _selectedGroup;
    [ObservableProperty] private FabricCommandDefinition? _selectedCommand;
    [ObservableProperty] private string _status = "连接到当前 Host 的 Fabric 节点（生命周期随 Host 管理）。";
    [ObservableProperty] private string _endpoint = "未连接";
    [ObservableProperty] private string _transportStatus = "未连接";
    [ObservableProperty] private string _lifecycleStatus = "Stopped";
    [ObservableProperty] private bool _connected;
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _hasPending;
    [ObservableProperty] private string _requestId = "";

    public bool CanControlHostLifecycle => MatchesHostControl();
    public bool CanStartHost => MatchesHostControl() && !string.Equals(_hostControl!.State, "Running", StringComparison.Ordinal);
    public bool CanStopHost => (MatchesHostControl() && string.Equals(_hostControl!.State, "Running", StringComparison.Ordinal)) || Connected;
    public bool CanRestartHost => MatchesHostControl();

    partial void OnStateDirectoryChanged(string value)
    {
        StopObservation();
        _observeConnection = false;
        ResetSnapshotAttachment();
        _stamp = null;
        Connected = false;
        Snapshot.Clear();
        SyncFromHostControl();
    }

    partial void OnConnectedChanged(bool value) => NotifyLifecycleCanExecuteChanged();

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
        Snapshot.Clear();
        Endpoint = "未连接";
        SyncFromHostControl();
        Status = "已解除附着；Runtime、持久进程和 Agent 保持运行。";
    }

    [RelayCommand(CanExecute = nameof(CanStartHost))]
    private async Task StartHostAsync(CancellationToken cancellationToken)
    {
        if (!MatchesHostControl())
            return;

        try
        {
            var diagnostics = await _hostControl!.StartAsync(cancellationToken);
            SyncFromHostControl();
            if (diagnostics.Succeeded)
                await ConnectAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status = error.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStopHost))]
    private async Task StopHostAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (MatchesHostControl())
            {
                await _hostControl!.StopAsync(cancellationToken);
                Disconnect();
                SyncFromHostControl();
                Status = "已停止当前 Host 的 Fabric 节点。";
                return;
            }

            if (Connected)
            {
                var request = new JsonObject
                {
                    ["operation"] = "graceful_shutdown",
                    ["request_id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                };
                _ = await CreateClient().CallAsync(request, cancellationToken);
                Disconnect();
                LifecycleStatus = "Stopped";
                TransportStatus = "未连接";
                Status = "已向目标 Fabric 节点发送停止指令。";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status = error.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRestartHost))]
    private async Task RestartHostAsync(CancellationToken cancellationToken)
    {
        if (!MatchesHostControl())
            return;

        try
        {
            var diagnostics = await _hostControl!.RestartAsync(cancellationToken);
            SyncFromHostControl();
            if (diagnostics.Succeeded)
                await ConnectAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status = error.Message;
        }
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
        TransportStatus = ReadTransportStatus(payload);
        LifecycleStatus = MatchesHostControl() ? _hostControl!.State : "Running";
        UpdateSnapshot(FabricResultNode.ChildrenOf(payload));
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
            ReplaceNodes(Result, response.GetProperty("result"));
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
        Connected = false;
        Snapshot.Clear();
        Endpoint = "状态不可用";
        SyncFromHostControl();
        Status = error.Message;
    }

    private bool MatchesHostControl()
    {
        if (_hostControl is null || string.IsNullOrWhiteSpace(StateDirectory) || !Path.IsPathFullyQualified(StateDirectory))
            return false;
        return string.Equals(Path.GetFullPath(StateDirectory), _hostControl.StateDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private void OnHostStateChanged()
    {
        if (_disposed)
            return;
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
            SyncFromHostControl();
        else
            Dispatcher.UIThread.Post(SyncFromHostControl);
    }

    private void SyncFromHostControl()
    {
        if (MatchesHostControl())
        {
            LifecycleStatus = _hostControl!.State;
            TransportStatus = FormatTransportDiagnostic(_hostControl.Diagnostic);
            if (string.Equals(_hostControl.State, "Stopped", StringComparison.Ordinal) && Connected)
            {
                StopObservation();
                _observeConnection = false;
                ResetSnapshotAttachment();
                Remote.Cancel();
                Connected = false;
                _stamp = null;
                Snapshot.Clear();
                Endpoint = "未连接";
            }
            else if (string.Equals(_hostControl.State, "Failed", StringComparison.Ordinal) && _hostControl.Diagnostic is { Error: not null } failure)
            {
                Status = failure.Remediation is null ? failure.Error : $"{failure.Error}（{failure.Remediation}）";
            }
        }
        else
        {
            LifecycleStatus = Connected ? "Running" : "Stopped";
            if (!Connected)
                TransportStatus = "未连接";
        }
        NotifyLifecycleCanExecuteChanged();
    }

    private void NotifyLifecycleCanExecuteChanged()
    {
        OnPropertyChanged(nameof(CanControlHostLifecycle));
        OnPropertyChanged(nameof(CanStartHost));
        OnPropertyChanged(nameof(CanStopHost));
        OnPropertyChanged(nameof(CanRestartHost));
        StartHostCommand.NotifyCanExecuteChanged();
        StopHostCommand.NotifyCanExecuteChanged();
        RestartHostCommand.NotifyCanExecuteChanged();
    }

    private static string FormatTransportDiagnostic(FabricStartupDiagnostics? diagnostic)
    {
        if (diagnostic is null)
            return "未启动";
        var mode = diagnostic.IrohAvailable ? $"{diagnostic.Mode} (direct+iroh)" : diagnostic.Mode;
        return diagnostic.ListenAddresses.Count > 0 ? $"{mode} ({diagnostic.ListenAddresses[0]})" : mode;
    }

    private static string ReadTransportStatus(JsonElement payload)
    {
        if (!payload.TryGetProperty("transport", out var transport) || transport.ValueKind != JsonValueKind.Object)
            return "已连接";
        var mode = transport.TryGetProperty("mode", out var modeProp) ? modeProp.GetString() ?? "unknown" : "unknown";
        var irohAvailable = transport.TryGetProperty("iroh_available", out var irohProp) && irohProp.GetBoolean();
        var label = irohAvailable ? $"{mode} (direct+iroh)" : mode;
        if (transport.TryGetProperty("listen_addresses", out var addrs)
            && addrs.ValueKind == JsonValueKind.Array
            && addrs.GetArrayLength() > 0)
        {
            var first = addrs[0].GetString();
            if (!string.IsNullOrWhiteSpace(first))
                return $"{label} ({first})";
        }
        return label;
    }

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
        if (_hostControl is not null)
            _hostControl.StateChanged -= OnHostStateChanged;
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
