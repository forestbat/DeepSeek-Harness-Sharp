using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Workspace;
using Dsh.RemoteHost;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Sdk;

namespace Dsh.Gui.ViewModels;

/** 时间轴上的一条用户消息: 序号定位, 预览文字给人看; 它可能还没进转录。 */
public sealed record TimelineEntryViewModel(long Seq, long Time, string Preview);

/** 子代理树条目: descriptor 与 live 状态均来自拥有父会话的 Host。 */
public sealed partial class SubagentNodeViewModel(
    SessionId id, SessionId? parent, int depth, string mode, string? label, bool hasChildren) : ObservableObject
{
    public SessionId Id { get; } = id;

    [ObservableProperty]
    private SessionId? _parent = parent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Indent))]
    private int _depth = depth;

    [ObservableProperty]
    private string _mode = mode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _label = label;

    [ObservableProperty]
    private bool _hasChildren = hasChildren;

    [ObservableProperty]
    private bool _isLive;

    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Id.Value : Label;

    public string ModeLabel => Mode == SubagentDescriptorPayload.ContinuableMode ? "continuable" : "one-shot";

    /** 树形缩进像素: 根层子代理不缩进, 每深一层加 14px。 */
    public double Indent => Math.Max(0, Depth - 1) * TreeIndentPixels;

    private const double TreeIndentPixels = 14;
}

/** 子代理列表与只读查看状态: Host 查询子树, Host 事件流实时呈现子会话, GUI 不恢复子代理。 */
public sealed partial class SubagentPanelViewModel : ObservableObject, IDisposable
{
    private readonly HostChatSession _chat;
    private readonly SubagentDirectory _directory;
    private readonly Dictionary<SessionId, SubagentNodeViewModel> _byId = [];
    private readonly CancellationTokenSource _lifetime = new();
    private static readonly TimeSpan DefaultOpenRpcTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultBackgroundRefreshTimeout = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _openRpcTimeout;
    private readonly TimeSpan _backgroundRefreshTimeout;
    private SessionId? _root;
    private bool _disposed;
    private bool _wasConnected;
    private long _refreshGeneration;
    private Task? _refreshTask;
    private bool _refreshRequested;
    public event Action<string>? Failed;

    public SubagentPanelViewModel(
        HostChatSession chat,
        TimeSpan? openRpcTimeout = null,
        TimeSpan? backgroundRefreshTimeout = null)
    {
        var timeout = openRpcTimeout ?? DefaultOpenRpcTimeout;
        var refreshTimeout = backgroundRefreshTimeout ?? DefaultBackgroundRefreshTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(refreshTimeout, TimeSpan.Zero);
        _openRpcTimeout = timeout;
        _backgroundRefreshTimeout = refreshTimeout;
        _chat = chat;
        _directory = new SubagentDirectory(chat);
        _wasConnected = _chat.TryGetConnectedClient() is not null;
        _chat.Fleet.Changed += OnFleetChanged;
    }

    public ObservableCollection<SubagentNodeViewModel> Nodes { get; } = [];

    /** 列表/live 状态变化后触发, 供主消息流刷新已展开的子代理卡片。 */
    public event Action? Changed;

    [ObservableProperty]
    private int _liveCount;

    [ObservableProperty]
    private bool _isViewing;

    [ObservableProperty]
    private SubagentConversationViewModel? _viewing;

    [ObservableProperty]
    private SubagentNodeViewModel? _current;

    [ObservableProperty]
    private bool _canPrevious;

    [ObservableProperty]
    private bool _canNext;

    [ObservableProperty]
    private string _positionText = "";

    public bool HasNodes => Nodes.Count > 0;

    public string Badge => LiveCount.ToString();

    /** 切换父会话时重设子树根并关闭可能打开的子代理视图。 */
    public void SetRoot(SessionId root)
    {
        if (_root != root)
        {
            Close();
            ++_refreshGeneration;
            _refreshTask = null;
        }
        _root = root;
        Refresh();
    }

    public void Refresh() => _ = RefreshAsync();

    /** Same-root callers await one owner through publication, including refreshes requested during its RPCs. */
    public Task RefreshAsync()
    {
        _refreshRequested = true;
        return _refreshTask is { IsCompleted: false } pending
            ? pending
            : _refreshTask = RefreshAndReportAsync();
    }

    private async Task RefreshAndReportAsync()
    {
        var generation = _refreshGeneration;
        try
        {
            do
            {
                _refreshRequested = false;
                await RefreshCoreAsync();
            }
            while (!_disposed && generation == _refreshGeneration && _refreshRequested);
        }
        catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!_disposed)
                Failed?.Invoke(error.Message);
        }
    }

    private void OnFleetChanged()
    {
        if (_disposed || _lifetime.IsCancellationRequested)
            return;
        var connected = _chat.TryGetConnectedClient() is not null;
        var reconnected = connected && !_wasConnected;
        _wasConnected = connected;
        if (reconnected && (_root is not null || Viewing?.NeedsLiveResume == true))
            Refresh();
    }

    private async Task RefreshCoreAsync()
    {
        if (_disposed || _lifetime.IsCancellationRequested)
            return;
        var root = _root;
        var generation = _refreshGeneration;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        timeout.CancelAfter(_backgroundRefreshTimeout);
        var activeViewing = Viewing;
        IReadOnlyList<RemoteSubagentInfo>? entries;
        try
        {
            // Background refreshes resolve only the published connected client atomically and never wake parked capped machines.
            entries = root is { } rootId
                ? await _directory.TryDescendantsBackgroundAsync(rootId, timeout.Token).WaitAsync(timeout.Token)
                : [];
        }
        catch (OperationCanceledException) when (!_disposed && !_lifetime.IsCancellationRequested)
        {
            return;
        }
        if (entries is null || _disposed || root != _root || generation != _refreshGeneration)
            return;
        var seen = new HashSet<SessionId>();
        var ordered = new List<SubagentNodeViewModel>();
        foreach (var entry in entries)
        {
            var id = SessionId.Create(entry.SessionId);
            seen.Add(id);
            if (!_byId.TryGetValue(id, out var node))
            {
                node = new SubagentNodeViewModel(id, entry.Parent is null ? null : SessionId.Create(entry.Parent), entry.Depth, entry.Mode, entry.Label, entry.HasChildren)
                {
                    IsLive = entry.IsLive,
                };
                _byId[id] = node;
            }
            else
            {
                node.Parent = entry.Parent is null ? null : SessionId.Create(entry.Parent);
                node.Depth = entry.Depth;
                node.Mode = entry.Mode;
                node.Label = entry.Label;
                node.HasChildren = entry.HasChildren;
                node.IsLive = entry.IsLive;
            }
            ordered.Add(node);
        }
        try
        {
            // 刷新只补新事件: 目录每变一次就整段重下所有兄弟的历史, 会让"有子代理在跑"的会话一直卡在下载上。
            var refreshed = await Task.WhenAll(ordered.Select(node => _directory.TryRefreshBackgroundAsync(node.Id, timeout.Token)))
                .WaitAsync(timeout.Token);
            if (refreshed.Any(item => item is null))
                return;
        }
        catch (OperationCanceledException) when (!_disposed && !_lifetime.IsCancellationRequested)
        {
            return;
        }
        if (_disposed || root != _root || generation != _refreshGeneration)
            return;
        foreach (var stale in _byId.Keys.Where(id => !seen.Contains(id)).ToList())
            _byId.Remove(stale);
        _directory.Retain(seen);
        Nodes.Clear();
        foreach (var node in ordered)
            Nodes.Add(node);
        SyncState();

        if (activeViewing is { NeedsLiveResume: true } && ReferenceEquals(activeViewing, Viewing))
        {
            try
            {
                var latest = await _directory.TryRefreshBackgroundAsync(activeViewing.SessionId, timeout.Token).WaitAsync(timeout.Token);
                if (latest is not null && ReferenceEquals(activeViewing, Viewing) && !_disposed)
                    activeViewing.ResumeAfterReconnect(latest);
            }
            catch (OperationCanceledException) when (!_disposed && !_lifetime.IsCancellationRequested)
            {
            }
        }
    }


    [RelayCommand]
    private async Task OpenAsync(SubagentNodeViewModel? node)
    {
        try
        {
            await OpenCoreAsync(node);
        }
        catch (OperationCanceledException) when (_disposed || _lifetime.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
                Failed?.Invoke("打开子代理超时，请检查连接后重试");
        }
        catch (Exception error)
        {
            if (!_disposed)
                Failed?.Invoke(error.Message);
        }
    }

    private async Task OpenCoreAsync(SubagentNodeViewModel? node)
    {
        if (node is null)
            return;
        var root = _root;
        SubagentHistory history;
        CancellationTokenSource? openTimeout = null;
        if (_chat.TryGetConnectedClient() is null)
        {
            if (_directory.TryGetCachedHistory(node.Id) is not { } cached)
            {
                Failed?.Invoke($"机器 {_chat.Machine} 当前离线，请连接恢复后重试打开子代理");
                return;
            }
            history = cached;
            Failed?.Invoke($"机器 {_chat.Machine} 当前离线，已显示缓存子代理历史");
        }
        else
        {
            openTimeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            openTimeout.CancelAfter(_openRpcTimeout);
            // 先让本机副本追平(通常只是空页), 再交给会话视图: 打开长会话的代价因此是一次而不是每次刷新。
            history = await _directory.RefreshAsync(node.Id, openTimeout.Token).WaitAsync(openTimeout.Token);
        }
        using (openTimeout)
        {
            if (_disposed || root != _root)
                return;
            Viewing?.Dispose();
            Current = node;
            // 会话视图先挂上、再分片投影: 首屏在第一批之后就能出现, 不必等整段历史铺完。
            var viewing = new SubagentConversationViewModel(_chat, _directory, node.Id);
            Viewing = viewing;
            IsViewing = true;
            RefreshNavigation();
            await viewing.ProjectAsync(history, openTimeout?.Token ?? _lifetime.Token);
        }
    }

    [RelayCommand]
    private void Close()
    {
        Viewing?.Dispose();
        Viewing = null;
        Current = null;
        IsViewing = false;
        CanPrevious = false;
        CanNext = false;
        PositionText = "";
    }

    [RelayCommand]
    private void Previous() => Step(-1);

    [RelayCommand]
    private void Next() => Step(1);

    public IReadOnlyList<SessionEvent>? FindEvents(SessionId id) => _directory.FindEvents(id);

    /** 已经载入到哪一条之后, 供卡片判断"这段摘要要不要重算"。 */
    public long NextSeqOf(SessionId id) => _directory.NextSeqOf(id);

    private void Step(int delta)
    {
        if (Current is not { } current)
            return;
        var siblings = Siblings(current);
        var index = siblings.IndexOf(current);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= siblings.Count)
            return;
        _ = OpenAsync(siblings[target]);
    }

    private List<SubagentNodeViewModel> Siblings(SubagentNodeViewModel current)
        => [.. Nodes.Where(node => node.Parent == current.Parent)];

    private void SyncState()
    {
        LiveCount = Nodes.Count(node => node.IsLive);
        OnPropertyChanged(nameof(HasNodes));
        OnPropertyChanged(nameof(Badge));
        if (Current is { } current && !Nodes.Contains(current))
            Close();
        else
            RefreshNavigation();
        Changed?.Invoke();
    }

    private void RefreshNavigation()
    {
        if (Current is not { } current)
        {
            CanPrevious = false;
            CanNext = false;
            PositionText = "";
            return;
        }
        var siblings = Siblings(current);
        var index = siblings.IndexOf(current);
        CanPrevious = index > 0;
        CanNext = index >= 0 && index < siblings.Count - 1;
        PositionText = index >= 0 ? $"{index + 1} / {siblings.Count}" : "";
    }


    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _chat.Fleet.Changed -= OnFleetChanged;
        _lifetime.Cancel();
        Close();
    }
}

/** Read-only child transcript: subscribe to the Host without resuming or writing the child session. */
public sealed class SubagentConversationViewModel : ObservableObject, IDisposable
{
    /** 一片投影最多占 UI 线程这么久就让一帧: 与主会话重放同一口径, 长历史不会把窗口卡到全部投影完。 */
    private const int ProjectionSliceMs = 120;

    /** 一片至多少条事件: 事件本身很便宜时(全是头部 chunk)也不必逐条让帧。 */
    private const int ProjectionBatchSize = 256;

    /** 还没拿到请求头的助手气泡用这个泛称, 缓存里不必把它当模型名存下来。 */
    private const string DefaultAssistantLabel = "助手";

    private readonly HostChatSession _chat;
    private readonly SubagentDirectory _directory;
    private readonly CancellationTokenSource _lifetime = new();
    private SubagentTranscript _transcript = new();
    private long _renderedSeq;
    private long _blocksEndSeq;
    private long _lastTurnEndSeq = -1;
    private bool _needsLiveResume;
    private bool _followingLive;

    internal bool NeedsLiveResume => _needsLiveResume;

    public SubagentConversationViewModel(HostChatSession chat, SubagentDirectory directory, SessionId id)
    {
        _chat = chat;
        _directory = directory;
        SessionId = id;
    }

    public SessionId SessionId { get; }
    public ObservableCollection<MessageViewModel> Messages { get; } = [];

    /**
     * 分片投影历史, 投影完再订阅实时流(两者交错会让渲染游标一会儿跳到新事件、一会儿回到旧批次)。
     *
     * 历史已经在手上(载入那一步完成): 命中投影缓存时 `Events` 只是增量, 前面的气泡直接按缓存还原,
     * 于是"重开一个长对话"的代价只剩这段时间新增的事件。
     */
    public Task ProjectAsync(SubagentHistory history) => ProjectAsync(history, _lifetime.Token);

    internal async Task ProjectAsync(SubagentHistory history, CancellationToken saveCancellationToken)
    {
        if (history.Cached is { } cached)
        {
            _blocksEndSeq = cached.BlocksEndSeq;
            RestoreProjection(cached);
        }
        var batch = new List<SessionEvent>(ProjectionBatchSize);
        var sliceStart = Environment.TickCount64;
        var projected = 0;
        foreach (var sessionEvent in history.Events)
        {
            if (_lifetime.IsCancellationRequested)
                return;
            batch.Add(sessionEvent);
            if (batch.Count < ProjectionBatchSize || Environment.TickCount64 - sliceStart < ProjectionSliceMs)
                continue;
            ApplyBatch(batch);
            projected += batch.Count;
            batch.Clear();
            sliceStart = Environment.TickCount64;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        }
        if (batch.Count > 0)
        {
            ApplyBatch(batch);
            projected += batch.Count;
        }
        _ = FollowAsync(history.NextSeq);
        // 这一份投影覆盖到哪儿已经定了: 存下来, 下次重开(含 GUI 重启)只剩增量。
        if (projected > 0 || history.Cached is null)
            await SaveProjectionAsync(saveCancellationToken);
    }

    /** 只读视图只存消息与渲染游标: 已完成回合按块追加, 活跃尾部与界面状态分开保存。 */
    private async Task SaveProjectionAsync(CancellationToken cancellationToken)
    {
        if (_renderedSeq <= 0 || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            return;
        var latestBoundary = _lastTurnEndSeq >= 0 ? _lastTurnEndSeq + 1 : 0;
        var blocksEnd = Math.Clamp(Math.Max(_blocksEndSeq, latestBoundary), _blocksEndSeq, _renderedSeq);
        var block = blocksEnd > _blocksEndSeq ? CaptureBlock(_blocksEndSeq, blocksEnd) : null;
        var tail = CaptureTail(blocksEnd);
        var request = new ProjectionSaveRequest
        {
            NextSeq = _renderedSeq,
            Contiguous = true,
            TotalEvents = _renderedSeq,
            LogLength = 0,
            BlocksEndSeq = blocksEnd,
            NewBlock = block,
            Tail = tail,
            UiState = ProjectionCapture.CaptureUiState(Messages),
        };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        try
        {
            var result = await _directory.SaveProjectionAsync(SessionId, request, linked.Token).WaitAsync(linked.Token);
            _blocksEndSeq = Math.Max(_blocksEndSeq, result.BlocksEndSeq);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException) { }
    }

    private ProjectionBlock CaptureBlock(long firstSeq, long endSeq)
    {
        var diffs = new List<DiffCardSnapshot>();
        var messages = new List<MessageSnapshot>();
        foreach (var message in Messages)
        {
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < firstSeq || seq >= endSeq)
                continue;
            messages.Add(ProjectionCapture.SnapshotMessage(message, diffs));
        }
        return new ProjectionBlock
        {
            FirstSeq = firstSeq,
            EndSeq = endSeq,
            Messages = messages,
            Trace = [],
            Diffs = diffs,
            Deliverables = [],
        };
    }

    private ProjectionTail CaptureTail(long startSeq)
    {
        var diffs = new List<DiffCardSnapshot>();
        var messages = new List<MessageSnapshot>();
        foreach (var message in Messages)
        {
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < startSeq || seq >= _renderedSeq)
                continue;
            messages.Add(ProjectionCapture.SnapshotMessage(message, diffs));
        }
        return new ProjectionTail
        {
            NextSeq = _renderedSeq,
            RenderedAny = messages.Count > 0 || Messages.Count > 0,
            IsBusy = false,
            CompactionBusy = false,
            RequestHeader = _transcript.Model is { Length: > 0 } model && model != DefaultAssistantLabel
                ? new LlmHeaderSnapshot("", model, null, null, null, null)
                : null,
            Messages = messages,
            Trace = [],
            LastUserMessageSeqs = [],
            PendingToolCalls = [],
            Tokens = new TokenStatsSnapshot(0, 0, 0, null, 0, ""),
            Deliverables = [],
            Diffs = diffs,
        };
    }

    /** 按缓存还原气泡与渲染游标; 还在流的那条接回打开游标, 后续增量继续往里追加。 */
    private void RestoreProjection(ProjectionSnapshot snapshot)
    {
        foreach (var item in snapshot.Messages)
        {
            var kind = (MessageKind)item.Kind;
            var message = new MessageViewModel(item.Role, item.Text, kind, item.IsStreaming)
            {
                Seq = item.Seq,
                Time = item.Time,
                ToolName = item.ToolName,
                ArgumentText = item.ArgumentText,
                RenderSeq = item.RenderSeq,
            };
            message.Detail = item.Detail;
            message.ResultText = item.ResultText;
            message.HasResult = item.HasResult;
            message.IsToolError = item.IsToolError;
            message.IsExpanded = item.IsExpanded;
            Messages.Add(message);
            if (item.IsStreaming)
                _transcript.Adopt(message, kind);
        }
        _renderedSeq = snapshot.NextSeq;
        if (snapshot.RequestHeader is { Model.Length: > 0 } header)
            _transcript.Model = header.Model;
    }

    internal void ResumeAfterReconnect(SubagentHistory latest)
    {
        if (_lifetime.IsCancellationRequested || _followingLive)
            return;
        ApplyBatch(latest.Events);
        if (_renderedSeq > 0)
            _ = SaveProjectionAsync(_lifetime.Token);
        _ = FollowAsync(Math.Max(latest.NextSeq, _renderedSeq));
    }

    private async Task FollowAsync(long fromSeq)
    {
        var machine = _chat.Fleet.Find(_chat.Machine);
        if (machine?.CurrentClient is null)
        {
            _needsLiveResume = true;
            return;
        }
        if (_followingLive)
            return;
        _followingLive = true;
        _needsLiveResume = false;
        try
        {
            await foreach (var item in machine.SubscribeAsync(SessionId.Value, fromSeq, _lifetime.Token))
            {
                if (item.Reset)
                {
                    // 序号被重排过: 本机副本作废, 走同一条历史载入重建, 而不是在这里裸拉一份事件快照。
                    var history = await _directory.ReloadAsync(SessionId, _lifetime.Token);
                    await Dispatcher.UIThread.InvokeAsync(() => RebuildProjectionAsync(history));
                }
                else if (item.Event is { } sessionEvent)
                    Dispatcher.UIThread.Post(() => ApplyBatch([sessionEvent]));
            }
            if (!_lifetime.IsCancellationRequested)
                _needsLiveResume = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_lifetime.IsCancellationRequested)
                _needsLiveResume = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_lifetime.IsCancellationRequested)
                    Messages.Add(new MessageViewModel("错误", error.Message, MessageKind.System, false));
            });
        }
        finally
        {
            _followingLive = false;
        }
    }

    private async Task RebuildProjectionAsync(SubagentHistory history)
    {
        if (_lifetime.IsCancellationRequested)
            return;
        Messages.Clear();
        _transcript = new SubagentTranscript();
        _renderedSeq = 0;
        _blocksEndSeq = 0;
        _lastTurnEndSeq = -1;
        await ProjectAsync(history);
    }

    private void ApplyBatch(IReadOnlyList<SessionEvent> batch)
    {
        if (_lifetime.IsCancellationRequested)
            return;
        foreach (var sessionEvent in batch)
        {
            if (sessionEvent.Seq < _renderedSeq)
                continue;
            _renderedSeq = sessionEvent.Seq + 1;
            if (sessionEvent.Type == SessionEventTypes.TurnEnd)
                _lastTurnEndSeq = sessionEvent.Seq;
            _transcript.Apply(sessionEvent, Messages);
        }
        _transcript.Flush();
    }

    public void Dispose() => _lifetime.Cancel();
}
