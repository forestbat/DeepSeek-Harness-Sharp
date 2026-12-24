using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Workspace;
using Dsh.Gui.Services;
using Dsh.RemoteHost;
using Dsh.Transport;

namespace Dsh.Gui.ViewModels;

public enum DashboardFilter
{
    All,
    Attention,
    Running,
    Idle,
    Exited,
}

public enum DashboardSort
{
    Activity,
    Created,
    Title,
    Status,
}

/** A selectable chip (filter or sort order) of the dashboard toolbar. */
public sealed partial class DashboardChipViewModel(string label, int value) : ObservableObject
{
    public string Label { get; } = label;

    public int Value { get; } = value;

    [ObservableProperty]
    private bool _isSelected;
}

/**
 * The start page: every session of every machine, grouped machine → project → session, with status filters, keyword search and sort orders.
 * It owns one card per session (shared with the command palette and the session header) and keeps the cards and groups in place across updates.
 * Filter, search and sort live here, so leaving for a session and coming back keeps them.
 */
public sealed partial class DashboardViewModel : ObservableObject, IDisposable
{
    /** Relative activity times ("3 分钟前") are re-rendered at this pace. */
    private static readonly TimeSpan ActivityClock = TimeSpan.FromSeconds(30);

    private readonly FleetWorkspace _fleet;
    private readonly GuiSettings? _gui;
    private readonly SessionActions? _actions;
    private readonly Func<(string Machine, string SessionId)>? _current;
    private readonly Func<string, string, bool>? _isFocused;
    private readonly Dictionary<(string Machine, string Session), SessionCardViewModel> _cards = [];
    private readonly Dictionary<string, DashboardMachineViewModel> _machines = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Machine, string? Project), DashboardProjectViewModel> _projects = [];
    private readonly PendingReadStateTracker<(string Machine, string Session)> _readStateTracker = new();
    private readonly Dictionary<string, string?> _lastConnectionIds = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _clock;

    private int _recentLimit;
    private (string Machine, string SessionId)? _lastCurrentKey;
    private bool _suppressLayoutSave;

    public DashboardViewModel(
        FleetWorkspace fleet,
        GuiSettings? gui = null,
        SessionActions? actions = null,
        Func<(string Machine, string SessionId)>? current = null,
        Func<string, string, bool>? isFocused = null)
    {
        _fleet = fleet;
        _gui = gui;
        _actions = actions;
        _current = current;
        _isFocused = isFocused;
        _suppressLayoutSave = true;
        var settings = gui?.Load();
        _recentLimit = settings?.RecentSessionCount ?? 20;
        IsDetailsLayout = settings?.DashboardLayout == GuiSettings.LayoutDetails;
        _suppressLayoutSave = false;
        if (_gui is not null)
            _gui.Changed += OnGuiSettingsChanged;
        FilterChips =
        [
            new("全部", (int)DashboardFilter.All) { IsSelected = true },
            new("需要关注", (int)DashboardFilter.Attention),
            new("运行中", (int)DashboardFilter.Running),
            new("空闲", (int)DashboardFilter.Idle),
            new("已退出", (int)DashboardFilter.Exited),
        ];
        SortChips =
        [
            new("最近活动", (int)DashboardSort.Activity) { IsSelected = true },
            new("创建时间", (int)DashboardSort.Created),
            new("标题", (int)DashboardSort.Title),
            new("状态", (int)DashboardSort.Status),
        ];
        _fleet.Changed += Refresh;
        _clock = new DispatcherTimer(ActivityClock, DispatcherPriority.Background, (_, _) => RefreshTimes());
        _clock.Start();
        Refresh();
    }

    public ObservableCollection<DashboardMachineViewModel> Machines { get; } = [];

    public ObservableCollection<SessionCardViewModel> RecentCards { get; } = [];

    public IReadOnlyList<DashboardChipViewModel> FilterChips { get; }

    public IReadOnlyList<DashboardChipViewModel> SortChips { get; }

    /** Every card of every machine, in machine then project then activity order (the command palette searches these). */
    public IReadOnlyList<SessionCardViewModel> AllCards { get; private set; } = [];

    [ObservableProperty]
    private DashboardFilter _filter = DashboardFilter.All;

    [ObservableProperty]
    private DashboardSort _sort = DashboardSort.Activity;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCardsLayout))]
    [NotifyPropertyChangedFor(nameof(LayoutLabel))]
    private bool _isDetailsLayout;

    public bool IsCardsLayout => !IsDetailsLayout;

    public string LayoutLabel => IsDetailsLayout ? "卡片视图" : "详细信息";

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private int _runningCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttention))]
    private int _attentionCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOfflineMachines))]
    private int _offlineMachineCount;

    [ObservableProperty]
    private int _sessionCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoVisibleSessions))]
    private int _visibleCount;

    public bool HasAttention => AttentionCount > 0;

    public bool HasOfflineMachines => OfflineMachineCount > 0;

    public bool HasNoVisibleSessions => VisibleCount == 0;

    /** Raised when a card asks to be opened (click); the workspace navigates to its session view. */
    public event Action<SessionCardViewModel>? OpenRequested;

    public event Action<SessionCardViewModel>? OpenInWindowRequested;

    public event Action<SessionCardViewModel>? StopRequested;

    public event Action<SessionCardViewModel>? ResumeRequested;

    /** Raised with the machine and project the new session should default to (null when started from the toolbar). */
    public event Action<string?, string?>? NewSessionRequested;

    public event Action<string, string, bool>? ActionReported;

    public SessionCardViewModel? Find(string machine, string sessionId)
        => _cards.GetValueOrDefault((machine, sessionId));

    public void Dispose()
    {
        _fleet.Changed -= Refresh;
        if (_gui is not null)
            _gui.Changed -= OnGuiSettingsChanged;
        _clock.Stop();
    }

    private void OnGuiSettingsChanged()
    {
        if (_gui is null)
            return;
        var limit = _gui.Load().RecentSessionCount;
        if (limit == _recentLimit)
            return;
        _recentLimit = limit;
        CollectionSync.Sync(RecentCards, [.. AllCards.OrderByDescending(card => card.LastActivityAt).Take(_recentLimit)]);
    }

    /** Re-reads the fleet's snapshots and brings cards, groups and counts up to date. */
    public void Refresh()
    {
        var states = _fleet.Client.Statuses().ToDictionary(status => status.Machine, StringComparer.Ordinal);
        ResetReconnectedMachines(states);
        AllCards = UpdateCards(states);
        RunningCount = AllCards.Count(card => card.IsRunning);
        AttentionCount = AllCards.Count(card => card.NeedsAttention);
        OfflineMachineCount = states.Values.Count(status => status.State is MachineConnectionState.Offline or MachineConnectionState.Reconnecting);
        SessionCount = AllCards.Count;
        CollectionSync.Sync(RecentCards, [.. AllCards.OrderByDescending(card => card.LastActivityAt).Take(_recentLimit)]);
        RebuildGroups(states);
    }

    /** Updates current/focus flags on affected cards without rebuilding the fleet tree or reading settings. */
    public void RefreshFocusStates()
    {
        var nextCurrent = _current?.Invoke();
        UpdateCardFocusFlag(_lastCurrentKey);
        UpdateCardFocusFlag(nextCurrent);
        foreach (var (key, card) in _cards)
        {
            if (_isFocused?.Invoke(key.Machine, key.Session) == true || card.IsFocusedView)
                UpdateCardFocusFlag(key);
        }
        _lastCurrentKey = nextCurrent;
    }

    private void UpdateCardFocusFlag((string Machine, string SessionId)? key)
    {
        if (key is not { } target || !_cards.TryGetValue(target, out var card))
            return;
        var isCurrent = _current?.Invoke() is { } current && current.Machine == target.Machine && current.SessionId == target.SessionId;
        var isFocused = _isFocused?.Invoke(target.Machine, target.SessionId) ?? false;
        card.IsCurrent = isCurrent;
        card.IsFocusedView = isFocused;
    }

    partial void OnFilterChanged(DashboardFilter value)
    {
        foreach (var chip in FilterChips)
            chip.IsSelected = chip.Value == (int)value;
        Refresh();
    }

    partial void OnSortChanged(DashboardSort value)
    {
        foreach (var chip in SortChips)
            chip.IsSelected = chip.Value == (int)value;
        Refresh();
    }

    partial void OnSearchTextChanged(string value) => Refresh();

    partial void OnIsDetailsLayoutChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCardsLayout));
        if (_suppressLayoutSave || _gui is null)
            return;
        _gui.Save(_gui.Load() with
        {
            DashboardLayout = value ? GuiSettings.LayoutDetails : GuiSettings.LayoutCards,
        });
    }

    [RelayCommand]
    private void SetLayout(string layout)
        => IsDetailsLayout = layout == GuiSettings.LayoutDetails;

    [RelayCommand]
    private void ToggleLayout() => IsDetailsLayout = !IsDetailsLayout;

    [RelayCommand]
    private void SelectFilter(DashboardChipViewModel? chip)
    {
        if (chip is not null)
            Filter = (DashboardFilter)chip.Value;
    }

    [RelayCommand]
    private void SelectSort(DashboardChipViewModel? chip)
    {
        if (chip is not null)
            Sort = (DashboardSort)chip.Value;
    }

    [RelayCommand]
    private void Open(SessionCardViewModel? card)
    {
        if (card is not null)
            OpenRequested?.Invoke(card);
    }

    [RelayCommand]
    private void OpenInWindow(SessionCardViewModel? card)
    {
        if (card is not null)
            OpenInWindowRequested?.Invoke(card);
    }

    [RelayCommand]
    private void BeginRename(SessionCardViewModel? card)
    {
        if (card is null)
            return;
        card.RenameDraft = card.Title;
        card.IsRenaming = true;
    }

    [RelayCommand]
    private async Task CommitRenameAsync(SessionCardViewModel? card)
    {
        if (card is null || !card.IsRenaming || _actions is null)
            return;
        card.IsRenaming = false;
        var title = card.RenameDraft.Trim();
        if (title.Length == 0 || title == card.Title)
            return;
        try
        {
            await _actions.RenameAsync(ToRef(card), title, CancellationToken.None);
            ActionReported?.Invoke("已重命名", title, false);
            Refresh();
        }
        catch (Exception error) when (error is IOException or JsonRpcException or StreamJsonRpc.RemoteRpcException or InvalidOperationException or OperationCanceledException)
        {
            ActionReported?.Invoke("重命名失败", error.Message, true);
        }
    }

    [RelayCommand]
    private void CancelRename(SessionCardViewModel? card)
    {
        if (card is not null)
            card.IsRenaming = false;
    }

    [RelayCommand]
    private async Task ExportLogAsync(SessionCardViewModel? card)
    {
        if (card is null || _actions is null)
            return;
        try
        {
            var path = await _actions.ExportLogAsync(ToRef(card), CancellationToken.None);
            ActionReported?.Invoke("已导出日志", path, false);
        }
        catch (Exception error) when (error is IOException or JsonRpcException or StreamJsonRpc.RemoteRpcException or InvalidOperationException or OperationCanceledException)
        {
            ActionReported?.Invoke("导出失败", error.Message, true);
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(SessionCardViewModel? card)
    {
        if (card is null || _actions is null)
            return;
        try
        {
            await _actions.DeleteAsync(ToRef(card), CancellationToken.None);
            ActionReported?.Invoke("会话已删除", card.Title, false);
            Refresh();
        }
        catch (Exception error) when (error is IOException or JsonRpcException or StreamJsonRpc.RemoteRpcException or InvalidOperationException or OperationCanceledException)
        {
            ActionReported?.Invoke("删除失败", error.Message, true);
        }
    }

    [RelayCommand]
    private void Stop(SessionCardViewModel? card)
    {
        if (card is { CanStop: true })
            StopRequested?.Invoke(card);
    }

    [RelayCommand]
    private void Resume(SessionCardViewModel? card)
    {
        if (card is { CanResume: true })
            ResumeRequested?.Invoke(card);
    }

    [RelayCommand]
    private void NewSession() => NewSessionRequested?.Invoke(null, null);

    [RelayCommand]
    private void NewSessionOnMachine(DashboardMachineViewModel? machine) => NewSessionRequested?.Invoke(machine?.Name, null);

    /** 停在上限之后的机器只能由用户放行下一轮: 工作台上点一下"重连"就够, 不必绕到机器页。 */
    [RelayCommand]
    private void Reconnect(DashboardMachineViewModel? machine)
    {
        if (machine is null || _fleet.Find(machine.Name) is not { } connection)
            return;
        connection.RequestReconnect();
    }

    [RelayCommand]
    private void NewSessionInProject(DashboardProjectViewModel? project) => NewSessionRequested?.Invoke(project?.Machine, project?.ProjectPath);

    [RelayCommand]
    private void ShowAttention() => Filter = DashboardFilter.Attention;

    public event Action<SessionCardViewModel>? SessionReadStateChanged;

    [RelayCommand]
    private Task MarkReadAsync(SessionCardViewModel? card)
        => SetReadStateAsync(card, acknowledgeThroughTurn: int.MaxValue, manualUnread: false);

    [RelayCommand]
    private Task MarkUnreadAsync(SessionCardViewModel? card)
        => SetReadStateAsync(card, acknowledgeThroughTurn: null, manualUnread: true);

    private async Task SetReadStateAsync(SessionCardViewModel? card, int? acknowledgeThroughTurn, bool? manualUnread)
    {
        if (card is null || _actions is null)
            return;
        var (requestSeq, capturedBaseline) = BeginReadStateUpdate(card.Machine, card.SessionId, card.Session);
        try
        {
            var updated = await _actions.SetReadStateAsync(ToRef(card), acknowledgeThroughTurn, manualUnread, CancellationToken.None);
            if (updated is not null && CompleteReadStateUpdate(card.Machine, card.SessionId, requestSeq, capturedBaseline, updated))
                SessionReadStateChanged?.Invoke(card);
        }
        catch (Exception error) when (error is IOException or JsonRpcException or StreamJsonRpc.RemoteRpcException or InvalidOperationException or OperationCanceledException or NotSupportedException)
        {
            ActionReported?.Invoke("更新已读状态失败", error.Message, true);
        }
    }

    internal (long RequestSeq, RemoteSessionSummary? Baseline) BeginReadStateUpdate(
        string machine,
        string sessionId,
        RemoteSessionSummary? baseline = null)
    {
        var key = (machine, sessionId);
        var currentFleet = FleetSummary(machine, sessionId) ?? baseline ?? _cards.GetValueOrDefault(key)?.Session;
        return _readStateTracker.BeginRequest(key, currentFleet);
    }

    internal bool CompleteReadStateUpdate(
        string machine,
        string sessionId,
        long requestSeq,
        RemoteSessionSummary? capturedBaseline,
        RemoteSessionSummary updated)
    {
        var key = (machine, sessionId);
        if (!_cards.TryGetValue(key, out var card))
            return false;
        var latestFleet = FleetSummary(machine, sessionId);
        if (!_readStateTracker.TryComplete(key, requestSeq, card.Session, updated, capturedBaseline, latestFleet, out var merged))
            return false;
        ApplyMergedCardState(card, merged);
        return true;
    }

    private void ResetReconnectedMachines(Dictionary<string, FleetMachineStatus> states)
    {
        foreach (var (machine, status) in states)
        {
            if (status.State != MachineConnectionState.Connected)
                continue;
            var connId = _fleet.Find(machine)?.Hello?.ConnectionId;
            if (connId is null)
                continue;
            if (_lastConnectionIds.TryGetValue(machine, out var previous)
                && previous is not null
                && !string.Equals(previous, connId, StringComparison.Ordinal))
            {
                _readStateTracker.RemoveWhere(key => string.Equals(key.Machine, machine, StringComparison.Ordinal));
            }
            _lastConnectionIds[machine] = connId;
        }
    }

    private void ApplyMergedCardState(SessionCardViewModel card, RemoteSessionSummary merged)
    {
        var hadAttention = card.NeedsAttention;
        card.Update(merged, card.MachineState);
        AttentionCount = AllCards.Count(item => item.NeedsAttention);
        if (Filter == DashboardFilter.Attention && hadAttention != card.NeedsAttention)
        {
            var states = _fleet.Client.Statuses().ToDictionary(status => status.Machine, StringComparer.Ordinal);
            RebuildGroups(states);
        }
    }

    private RemoteSessionSummary? FleetSummary(string machine, string sessionId)
        => _fleet.Find(machine)?.Sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId, StringComparison.Ordinal));

    private SessionRef ToRef(SessionCardViewModel card)
        => new(
            card.Machine,
            card.SessionId,
            card.Title,
            card.ProjectPath,
            card.Kind,
            card.IsCurrent,
            card.Session);

    private IReadOnlyList<SessionCardViewModel> UpdateCards(Dictionary<string, FleetMachineStatus> states)
    {
        var seen = new HashSet<(string, string)>();
        var cards = new List<SessionCardViewModel>();
        _lastCurrentKey = _current?.Invoke();
        foreach (var (machine, rawSession) in _fleet.Client.Sessions())
        {
            var state = states.TryGetValue(machine, out var status) ? status.State : MachineConnectionState.Offline;
            var key = (machine, rawSession.SessionId);
            var session = _readStateTracker.Resolve(key, rawSession);
            if (_cards.TryGetValue(key, out var card))
                card.Update(session, state);
            else
                _cards[key] = card = new SessionCardViewModel(machine, session) { MachineState = state };
            card.IsCurrent = _lastCurrentKey is { } current && current.Machine == machine && current.SessionId == session.SessionId;
            card.IsFocusedView = _isFocused?.Invoke(machine, session.SessionId) ?? false;
            seen.Add(key);
            cards.Add(card);
        }
        foreach (var stale in _cards.Keys.Where(key => !seen.Contains(key)).ToList())
        {
            _cards.Remove(stale);
            _readStateTracker.Remove(stale);
        }
        return cards;
    }

    private void RebuildGroups(Dictionary<string, FleetMachineStatus> states)
    {
        var visible = AllCards.Where(Matches).ToList();
        VisibleCount = visible.Count;
        var machines = new List<DashboardMachineViewModel>();
        foreach (var status in _fleet.Client.Statuses())
        {
            var machine = MachineGroup(status.Machine);
            machine.Apply(status);
            var mine = visible.Where(card => card.Machine == status.Machine).ToList();
            machine.SessionCount = AllCards.Count(card => card.Machine == status.Machine);
            CollectionSync.Sync(machine.Projects, ProjectsOf(status.Machine, mine));
            machine.NotifyProjectsChanged();
            machines.Add(machine);
        }
        CollectionSync.Sync(Machines, machines);
    }

    private List<DashboardProjectViewModel> ProjectsOf(string machine, IReadOnlyList<SessionCardViewModel> cards)
    {
        var projects = new List<DashboardProjectViewModel>();
        foreach (var group in cards.GroupBy(card => card.ProjectPath).OrderBy(group => group.Key ?? "", StringComparer.Ordinal))
        {
            var key = (machine, group.Key);
            if (!_projects.TryGetValue(key, out var project))
                _projects[key] = project = new DashboardProjectViewModel(machine, group.Key);
            CollectionSync.Sync(project.Sessions, [.. Ordered(group)]);
            projects.Add(project);
        }
        return projects;
    }

    private DashboardMachineViewModel MachineGroup(string name)
    {
        if (!_machines.TryGetValue(name, out var machine))
            _machines[name] = machine = new DashboardMachineViewModel(name);
        return machine;
    }

    private bool Matches(SessionCardViewModel card)
    {
        var search = SearchText.Trim();
        if (search.Length > 0 && !card.SearchText.Contains(search, StringComparison.OrdinalIgnoreCase))
            return false;
        return Filter switch
        {
            DashboardFilter.Attention => card.NeedsAttention,
            DashboardFilter.Running => card.Status == HostSessionStatuses.Running,
            DashboardFilter.Idle => card.Status == HostSessionStatuses.Idle,
            DashboardFilter.Exited => card.IsExited,
            _ => true,
        };
    }

    private IEnumerable<SessionCardViewModel> Ordered(IEnumerable<SessionCardViewModel> cards) => Sort switch
    {
        DashboardSort.Created => cards.OrderByDescending(card => card.CreatedAt),
        DashboardSort.Title => cards.OrderBy(card => card.Title, StringComparer.CurrentCultureIgnoreCase),
        DashboardSort.Status => cards.OrderBy(card => StatusRank(card.Status)).ThenByDescending(card => card.LastActivityAt),
        _ => cards.OrderByDescending(card => card.LastActivityAt),
    };

    /** Status order: what needs the user first, then what is busy, then what is quiet, then what has ended. */
    private static int StatusRank(string status) => status switch
    {
        HostSessionStatuses.WaitingForUser => 0,
        HostSessionStatuses.Running => 1,
        HostSessionStatuses.Idle => 2,
        _ => 3,
    };

    private void RefreshTimes()
    {
        foreach (var card in AllCards)
            card.RefreshActivityText();
    }
}
