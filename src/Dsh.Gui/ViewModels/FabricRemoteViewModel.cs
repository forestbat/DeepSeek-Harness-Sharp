using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Gui.Services;
using Dsh.Gui.Terminal;
using Dsh.Fabric;
using Dsh.Fabric.Services;
using Dsh.Pty;
using static Dsh.Fabric.Services.FabricServiceOperations;

namespace Dsh.Gui.ViewModels;

public sealed partial class FabricRemoteViewModel : ObservableObject, IDisposable
{
    private readonly Func<FabricClient> _client;
    private CancellationTokenSource? _operation;
    private FabricTerminalConnection? _terminalConnection;
    private FabricProxyForward? _forward;
    private FabricServiceSession? _activeSession;
    private Action? _terminalExitHandler;
    private FabricFieldViewModel? _watchedPathField;
    private long _generation;
    private PreparedForm _pendingForm;
    private FabricRemoteOperation? _pendingOperation;
    private FabricClient? _pendingClient;
    private string? _pendingTarget;
    private UncertainRequest? _uncertain;
    private sealed record UncertainRequest(FabricClient Client, string Target, FabricRemoteOperation Operation,
        PreparedForm Form, string RequestId, string OutputPath);
    private const int MaximumResultEntries = 128;

    public FabricRemoteViewModel(Func<FabricClient> client)
    {
        _client = client;
        SyncFilteredOperations();
        SelectedOperation = FilteredOperations.FirstOrDefault();
    }

    public IReadOnlyList<FabricRemoteOperation> Operations { get; } = FabricRemoteOperation.Create();
    public IReadOnlyList<string> Families { get; } = ["all", "files", "transfer", "exec", "shell", "proxy", "process", "agent", "service"];
    public ObservableCollection<FabricRemoteOperation> FilteredOperations { get; } = [];
    public ObservableCollection<string> FileBreadcrumbs { get; } = [];
    public ObservableCollection<FabricResultNode> Results { get; } = [];
    public IReadOnlyList<FabricFieldViewModel> Fields => SelectedOperation?.Fields ?? [];

    public event Action? TelemetryChanged;

    [ObservableProperty] private string _selectedFamily = "all";
    [ObservableProperty] private FabricRemoteOperation? _selectedOperation;
    [ObservableProperty] private string _targetEndpoint = "";
    [ObservableProperty] private string _status = "选择远端 Endpoint 和操作。文件路径使用 ROOT:/relative/path。";
    [ObservableProperty] private string _requestId = "";
    [ObservableProperty] private string _rawOutputPath = "";
    [ObservableProperty] private bool _confirmed;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _hasPending;
    [ObservableProperty] private TerminalSession? _terminal;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _transferring;
    [ObservableProperty] private string _inputHex = "";
    [ObservableProperty] private string _controlHex = "";
    [ObservableProperty] private string _pendingRequestId = "";
    [ObservableProperty] private bool _hasFileBreadcrumbs;
    [ObservableProperty] private string _remotePathRoot = "";
    [ObservableProperty] private string _remotePathTypeBadge = "PATH";
    [ObservableProperty] private bool _isForwarding;
    [ObservableProperty] private bool _showProxyPreview;
    [ObservableProperty] private int _forwardLocalPort;
    [ObservableProperty] private string _forwardTargetEndpoint = "127.0.0.1:0";
    [ObservableProperty] private string _forwardStatusBadge = "待配置端口转发";

    public bool HasTerminalAttached => Terminal is not null;

    partial void OnSelectedFamilyChanged(string value)
    {
        SyncFilteredOperations();
        if (SelectedOperation is null || !FilteredOperations.Contains(SelectedOperation))
            SelectedOperation = FilteredOperations.FirstOrDefault();
    }

    partial void OnSelectedOperationChanged(FabricRemoteOperation? value)
    {
        Confirmed = false;
        WatchPathField(value);
        UpdateProxyPreview();
        OnPropertyChanged(nameof(Fields));
    }

    partial void OnTerminalChanged(TerminalSession? value)
        => OnPropertyChanged(nameof(HasTerminalAttached));

    [RelayCommand]
    private void SelectFamily(string? family)
    {
        if (!string.IsNullOrWhiteSpace(family))
            SelectedFamily = family;
    }

    public void ConfigureQuickAction(string? endpointId, string family, string? operationName = null)
    {
        if (!string.IsNullOrWhiteSpace(endpointId))
            TargetEndpoint = endpointId;
        SelectedFamily = "all";
        var targetOp = Operations.FirstOrDefault(op =>
            string.Equals(op.Family, family, StringComparison.Ordinal)
            && (operationName is null || string.Equals(op.Name, operationName, StringComparison.Ordinal)));
        if (targetOp is not null)
            SelectedOperation = targetOp;
    }

    [RelayCommand]
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Busy || SelectedOperation is not { } operation) return;
        if (HasPending && operation.IsMutation) { Status = "上次结果尚未确认；可执行只读检查，或重试原始请求。"; return; }
        if (operation.IsMutation && !Confirmed) { Status = "请确认目标、操作和参数。"; return; }
        try
        {
            var form = operation.Prepare();
            _pendingClient = _client();
            _pendingOperation = operation;
            _pendingForm = form;
            _pendingTarget = TargetEndpoint;
            FabricServiceSession.DecodeIdentifier(TargetEndpoint, 32);
            RequestId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            await RunPreparedAsync(cancellationToken);
        }
        catch (Exception error) { Status = error.Message; }
    }

    [RelayCommand]
    private async Task RetryAsync(CancellationToken cancellationToken)
    {
        if (Busy || _uncertain is not { } request) return;
        _pendingClient = request.Client;
        _pendingTarget = request.Target;
        _pendingOperation = request.Operation;
        _pendingForm = request.Form;
        RequestId = request.RequestId;
        RawOutputPath = request.OutputPath;
        await RunPreparedAsync(cancellationToken);
    }

    private async Task RunPreparedAsync(CancellationToken cancellationToken)
    {
        _operation?.Dispose();
        _operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _generation++;
        Busy = true;
        Results.Clear();
        try
        {
            await CloseAttachmentsAsync();
            if (_pendingForm.Intent is TransferIntent transfer)
            {
                await TransferAsync(transfer, _operation.Token);
                return;
            }
            await OpenOperationAsync(_operation.Token);
            if (_pendingOperation!.IsMutation && _pendingForm.Intent is not TerminalIntent) ClearUncertain();
        }
        catch (FabricServiceException error)
        {
            if (!error.Rejected && _pendingOperation!.IsMutation) PreserveUncertain();
            Status = $"Fabric status {error.Status}: {error.Message}";
        }
        catch (Exception error)
        {
            if (_pendingOperation!.IsMutation) PreserveUncertain();
            Status = HasPending ? $"结果尚未确认；保留 RequestId。{error.Message}" : error.Message;
        }
        finally { if (Terminal is null && _forward is null) Busy = false; Transferring = false; }
    }

    private async Task TransferAsync(TransferIntent transfer, CancellationToken cancellationToken)
    {
        Transferring = true;
        var progress = new Progress<FabricTransferProgress>(value =>
        {
            Progress = value.Total == 0 ? 0 : (double)value.Completed / value.Total * 100;
            Status = $"传输 {value.Completed} / {value.Total} 字节";
        });
        var result = await transfer.ExecuteAsync(_pendingClient!, _pendingTarget!, RequestId, progress, cancellationToken);
        AddResult("verified transfer", new JsonObject
        {
            [nameof(result.Bytes)] = result.Bytes,
            [nameof(result.Size)] = result.Size,
            [nameof(result.Blake3)] = result.Blake3,
        });
        Status = $"传输完成，已验证 BLAKE3：{result.Blake3}";
        if (_pendingOperation!.IsMutation) ClearUncertain();
    }

    private async Task OpenOperationAsync(CancellationToken cancellationToken)
    {
        var operation = _pendingOperation!;
        if (_pendingForm.Intent is ProxyIntent proxy)
        {
            _forward = new FabricProxyForward(_pendingClient!, _pendingTarget!, _pendingForm.Body!, proxy.LocalPort, Report, cancellationToken);
            IsForwarding = true;
            ForwardLocalPort = _forward.LocalPort;
            UpdateProxyPreview();
            TelemetryChanged?.Invoke();
            Status = $"转发监听 127.0.0.1:{_forward.LocalPort}；每个连接单独接受 Fabric 授权。";
            return;
        }
        var session = await FabricServiceSession.OpenAsync(_pendingClient!, _pendingTarget!, operation.Family, RequestId, _pendingForm.Body!, cancellationToken);
        if (_pendingForm.Intent is TerminalIntent terminal)
        {
            var generation = _generation;
            _terminalConnection = new FabricTerminalConnection(session, terminal.SupportsResize, terminal.AllowsInput, node => Dispatcher.UIThread.Post(() =>
            {
                if (generation == _generation) AddResult("terminal", node);
            }), error => OnTerminalFailure(error, generation), cancellationToken);
            Terminal = new TerminalSession(_terminalConnection, new TerminalSize(80, 24));
            _terminalExitHandler = () => OnTerminalExited(generation);
            Terminal.Exited += _terminalExitHandler;
            Terminal.Start();
            Status = "终端已附着。取消会断开此流；持久 Process 继续运行。";
            return;
        }
        _activeSession = session;
        try { await using (session) await ReadOperationAsync(session, _pendingForm.Intent as StreamIntent, cancellationToken); }
        finally { _activeSession = null; }
    }

    private async Task ReadOperationAsync(FabricServiceSession session, StreamIntent? intent, CancellationToken cancellationToken)
    {
        await using var output = string.IsNullOrWhiteSpace(RawOutputPath) ? null
            : new FileStream(RawOutputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65_536, FileOptions.Asynchronous);
        using var exchanging = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sending = Task.CompletedTask;
        Task<FabricServiceFrame>? reading = null;
        try
        {
            while (true)
            {
                reading = session.ReadAsync(exchanging.Token);
                if (!sending.IsCompletedSuccessfully && !IsInterruptedSend(sending))
                {
                    await Task.WhenAny(reading, sending);
                    if (!reading.IsCompleted && !session.IsTerminal && sending.IsFaulted && !IsInterruptedSend(sending))
                        await sending;
                }
                var frame = await reading;
                reading = null;
                if (frame.Kind == FabricFrameKind.Data) await ReceiveDataAsync(frame, output, intent?.DecodeAgentEvents == true, exchanging.Token);
                else if (frame.Kind == FabricFrameKind.Control && intent?.UsesServiceControlFrames == true) AddResult("Control bytes", FabricCbor.Bytes(frame.Payload.Span));
                else if (frame.Kind is FabricFrameKind.Accept or FabricFrameKind.Control or FabricFrameKind.Outcome) AddResult(frame.Kind.ToString(), frame.DecodeCbor());
                if (frame.Kind == FabricFrameKind.Accept && intent?.SendInputAsync is { } sendInput)
                    sending = sendInput(session, exchanging.Token);
                if (frame.Kind != FabricFrameKind.Outcome) continue;
                Status = "远端操作已完成。";
                return;
            }
        }
        finally
        {
            await exchanging.CancelAsync();
            try { await sending; }
            catch (Exception) when (exchanging.IsCancellationRequested) { }
            try { if (reading is not null) await reading; }
            catch (Exception) when (exchanging.IsCancellationRequested) { }
        }
    }

    private static bool IsInterruptedSend(Task sending)
        => sending.IsFaulted
            && sending.Exception?.GetBaseException() is System.Net.Sockets.SocketException
                or ObjectDisposedException
                or (IOException and not FileNotFoundException and not DirectoryNotFoundException);

    private async Task ReceiveDataAsync(FabricServiceFrame frame, Stream? output, bool decodeAgentEvents, CancellationToken cancellationToken)
    {
        if (output is not null) await output.WriteAsync(frame.Data, cancellationToken);
        if (decodeAgentEvents)
        {
            AddResult("Agent event", FabricCbor.Decode(frame.Data));
            return;
        }
        AddResult($"channel {frame.Channel}: {frame.Data.Length} bytes", new JsonObject
        {
            ["hex_preview"] = Convert.ToHexStringLower(frame.Data.Span[..Math.Min(frame.Data.Length, 128)]),
            ["saved"] = output is not null,
        });
    }

    [RelayCommand]
    private async Task SendBytesAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_activeSession is not null) await _activeSession.SendDataAsync(0, Convert.FromHexString(InputHex), cancellationToken);
        }
        catch (Exception error) { Status = error.Message; }
    }

    [RelayCommand]
    private async Task SendControlAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_pendingForm.Intent is StreamIntent { UsesServiceControlFrames: true } && _activeSession is not null)
                await _activeSession.ControlBytesAsync(Convert.FromHexString(ControlHex), cancellationToken);
        }
        catch (Exception error) { Status = error.Message; }
    }

    private void AddResult(string label, JsonNode? value)
    {
        if (Results.Count >= MaximumResultEntries) Results.RemoveAt(0);
        Results.Add(new FabricResultNode(label, FabricResultNode.ChildrenOf(value)));
    }

    private void Report(string message) => Dispatcher.UIThread.Post(() => Status = message);

    private void OnTerminalExited(long generation) => Dispatcher.UIThread.Post(() =>
    {
        if (generation != _generation) return;
        Status = "终端操作已结束；终态详情见结果。";
        if (_uncertain?.RequestId == RequestId) ClearUncertain();
        Busy = false;
    });

    private void OnTerminalFailure(Exception error, long generation) => Dispatcher.UIThread.Post(() =>
    {
        if (generation != _generation) return;
        if (error is not FabricServiceException { Rejected: true }) PreserveUncertain();
        Busy = false;
        Status = $"终端流已结束：{error.Message}";
    });

    [RelayCommand]
    private async Task EndInputAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_terminalConnection is not null) await _terminalConnection.EndInputAsync(cancellationToken);
            else if (_activeSession is not null) await _activeSession.EndAsync(cancellationToken: cancellationToken);
        }
        catch (Exception error) { Status = error.Message; }
    }

    [RelayCommand]
    public void Cancel() => _operation?.Cancel();

    [RelayCommand]
    private async Task DetachAsync()
    {
        if (Busy && _pendingOperation?.IsMutation == true) PreserveUncertain();
        Cancel();
        await CloseAttachmentsAsync();
        Busy = false;
        Status = "已解除流附着；持久进程和 Agent 任务保持独立生命周期。";
    }

    [RelayCommand]
    private void AcknowledgePending()
    {
        if (!Confirmed) { Status = "请核实目标状态并勾选确认。"; return; }
        ClearUncertain();
        Status = "已确认上次结果；下次执行将创建新请求。";
    }

    private async Task CloseAttachmentsAsync()
    {
        if (Terminal is { } terminal) { terminal.Exited -= _terminalExitHandler; _terminalExitHandler = null; await terminal.DisposeAsync(); Terminal = null; }
        if (_terminalConnection is { } connection) { _terminalConnection = null; await connection.DisposeAsync(); }
        if (_forward is { } forward)
        {
            _forward = null;
            IsForwarding = false;
            await forward.DisposeAsync();
            UpdateProxyPreview();
            TelemetryChanged?.Invoke();
        }
    }

    private void SyncFilteredOperations()
    {
        FilteredOperations.Clear();
        foreach (var op in Operations)
        {
            if (SelectedFamily == "all" || string.Equals(op.Family, SelectedFamily, StringComparison.Ordinal))
                FilteredOperations.Add(op);
        }
    }

    private void WatchPathField(FabricRemoteOperation? operation)
    {
        if (_watchedPathField is not null)
            _watchedPathField.PropertyChanged -= OnWatchedFieldPropertyChanged;
        _watchedPathField = operation?.Fields.FirstOrDefault(f => f.Name is "path" or "from" or "host" or "port" or "local_port");
        if (operation is not null)
        {
            foreach (var field in operation.Fields)
            {
                if (field.Name is "path" or "from")
                {
                    _watchedPathField = field;
                    break;
                }
            }
        }
        if (_watchedPathField is not null)
            _watchedPathField.PropertyChanged += OnWatchedFieldPropertyChanged;
        UpdateFileBreadcrumbs();
    }

    private void OnWatchedFieldPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        UpdateFileBreadcrumbs();
        UpdateProxyPreview();
    }

    private void UpdateFileBreadcrumbs()
    {
        FileBreadcrumbs.Clear();
        var pathField = SelectedOperation?.Fields.FirstOrDefault(f => f.Name is "path" or "from");
        var text = pathField?.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            HasFileBreadcrumbs = false;
            RemotePathRoot = "";
            RemotePathTypeBadge = SelectedOperation?.Family is "files" or "transfer" ? "ROOT:/path" : "REMOTE";
            return;
        }

        var colonSlash = text.IndexOf(":/", StringComparison.Ordinal);
        if (colonSlash > 0)
        {
            RemotePathRoot = text[..colonSlash];
            var rest = text[(colonSlash + 2)..];
            foreach (var part in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
                FileBreadcrumbs.Add(part);
            RemotePathTypeBadge = rest.EndsWith('/') || FileBreadcrumbs.Count == 0 ? "DIR" : (SelectedOperation?.Family == "transfer" ? "BLAKE3" : "FILE");
        }
        else
        {
            RemotePathRoot = "PATH";
            foreach (var part in text.Split('/', StringSplitOptions.RemoveEmptyEntries))
                FileBreadcrumbs.Add(part);
            RemotePathTypeBadge = "PATH";
        }
        HasFileBreadcrumbs = true;
    }

    private void UpdateProxyPreview()
    {
        var isProxyOp = string.Equals(SelectedOperation?.Family, "proxy", StringComparison.Ordinal);
        ShowProxyPreview = IsForwarding || isProxyOp;
        if (!ShowProxyPreview)
            return;

        if (!IsForwarding && SelectedOperation is { Family: "proxy" } op)
        {
            var host = op.Fields.FirstOrDefault(f => f.Name == "host")?.Text;
            var port = op.Fields.FirstOrDefault(f => f.Name == "port")?.Number ?? 0;
            var localPort = op.Fields.FirstOrDefault(f => f.Name == "local_port")?.Number ?? 0;
            ForwardLocalPort = (int)localPort;
            ForwardTargetEndpoint = $"{(string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host)}:{port}";
            ForwardStatusBadge = "QUIC 隧道就绪（执行后监听）";
        }
        else if (IsForwarding)
        {
            ForwardStatusBadge = $"正在转发 127.0.0.1:{ForwardLocalPort}";
        }
    }

    private void PreserveUncertain()
    {
        if (_pendingOperation?.IsMutation != true) return;
        _uncertain = new(_pendingClient!, _pendingTarget!, _pendingOperation, _pendingForm, RequestId, RawOutputPath);
        PendingRequestId = RequestId;
        HasPending = true;
    }

    private void ClearUncertain()
    {
        _uncertain = null;
        PendingRequestId = "";
        HasPending = false;
    }

    public void Dispose()
    {
        if (_watchedPathField is not null)
        {
            _watchedPathField.PropertyChanged -= OnWatchedFieldPropertyChanged;
            _watchedPathField = null;
        }
        Cancel();
        _ = CloseAttachmentsAsync();
    }
}
