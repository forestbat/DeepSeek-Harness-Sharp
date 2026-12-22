using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dsh.Gui.Services;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Software.Gui;

public sealed record SoftwareItemViewModel(RemoteSoftwareItem Item)
{
    public string Id => Item.Id;
    public string Label => Item.Label;
    public string Kind => Item.Kind;
    public string Category => Item.Category;
    public bool Present => Item.Present;
    public bool IsRecommended => Item.IsRecommended;
    public bool HasUpdate => Item.HasUpdate;
    public string StatusBadge => Item.Present
        ? (HasUpdate ? $"可更新 → {Item.Latest}" : $"已安装 {Item.Version ?? ""}".Trim())
        : "未安装";
    public string OwnershipText => string.IsNullOrWhiteSpace(Item.Ownership) ? "-" : Item.Ownership;
    public string ViaText => string.IsNullOrWhiteSpace(Item.Via) ? "-" : Item.Via;
    public string ScopeText => string.IsNullOrWhiteSpace(Item.Scope) ? "-" : Item.Scope;
    public string? Description => Item.Description;
    public string? LastError => Item.LastError;
    public bool CanInstall => !Item.Present;
    public bool CanUpdate => Item.Present;
}

/** Standalone workspace page view model managing local and remote user-scope software natively in C#. */
public sealed partial class SoftwarePageViewModel : ObservableObject, IDisposable
{
    public const int MaxLogLines = 500;
    public const string CategoryAll = "全部";
    public const string CategoryRecommended = "推荐";

    private readonly Func<string, CancellationToken, Task<IWorkspaceHost>> _hostResolver;
    private readonly Action<Action> _dispatch;
    private readonly List<SoftwareItemViewModel> _allItems = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _runGate = new();
    private readonly Lock _logGate = new();
    private readonly Queue<string> _pendingLogs = new();
    private CancellationTokenSource? _activeRun;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _explainCts;
    private long _loadGeneration;
    private long _explainGeneration;
    private string? _activeRunId;
    private string? _activeRunMachine;
    private bool _logFlushScheduled;
    private bool _disposed;

    public SoftwarePageViewModel(FleetWorkspace? fleet, string? initialMachine = null)
        : this(
            ResolveFromFleet(fleet),
            fleet?.Client.Machines.Select(machine => machine.Machine.Name).ToList() ?? [],
            initialMachine,
            autoLoad: true,
            dispatch: UiThreadDispatch.Post)
    {
    }

    internal SoftwarePageViewModel(
        Func<string, CancellationToken, Task<IWorkspaceHost>> hostResolver,
        IReadOnlyList<string> machines,
        string? initialMachine = null,
        bool autoLoad = false,
        Action<Action>? dispatch = null)
    {
        _hostResolver = hostResolver;
        _dispatch = dispatch ?? (static action => action());
        foreach (var machine in machines)
            Machines.Add(machine);
        Categories.Add(CategoryAll);
        Categories.Add(CategoryRecommended);

        _selectedMachine = initialMachine is not null && Machines.Contains(initialMachine)
            ? initialMachine
            : Machines.FirstOrDefault();

        if (autoLoad && SelectedMachine is not null)
            _ = RefreshAsync();
    }

    public ObservableCollection<string> Machines { get; } = [];
    public ObservableCollection<string> Categories { get; } = [];
    public ObservableCollection<SoftwareItemViewModel> Items { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    [ObservableProperty] private string? _selectedMachine;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedCategory = CategoryAll;
    [ObservableProperty] private bool _onlyMissing;
    [ObservableProperty] private SoftwareItemViewModel? _selectedItem;
    [ObservableProperty] private RemoteSoftwareExplain? _selectedExplain;
    [ObservableProperty] private RemoteSoftwarePlan? _activePlan;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isCapabilityAvailable = true;
    [ObservableProperty] private string _statusMessage = "就绪。";
    [ObservableProperty] private string? _engineVersion;

    public bool HasSelectedExplain => SelectedExplain is not null;
    public bool HasActivePlan => ActivePlan is { Units.Count: > 0 };
    public string LogText => string.Join(Environment.NewLine, LogLines);

    partial void OnSelectedMachineChanged(string? value)
    {
        if (_disposed || value is null)
            return;
        CancelPendingLoad();
        ClearMachineViewState();
        _ = RefreshAsync();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnSelectedCategoryChanged(string value) => ApplyFilter();
    partial void OnOnlyMissingChanged(bool value) => ApplyFilter();
    partial void OnIsLoadingChanged(bool value) => NotifyCommandStates();
    partial void OnIsRunningChanged(bool value) => NotifyCommandStates();
    partial void OnIsCapabilityAvailableChanged(bool value) => NotifyCommandStates();
    partial void OnSelectedExplainChanged(RemoteSoftwareExplain? value) => OnPropertyChanged(nameof(HasSelectedExplain));
    partial void OnActivePlanChanged(RemoteSoftwarePlan? value) => OnPropertyChanged(nameof(HasActivePlan));

    partial void OnSelectedItemChanged(SoftwareItemViewModel? value)
    {
        CancelPendingExplain();
        NotifyCommandStates();
        SelectedExplain = null;
        if (value is not null && IsCapabilityAvailable && !_disposed)
            _ = ExplainSelectedAsync();
    }

    [RelayCommand(CanExecute = nameof(CanQuery))]
    public Task RefreshAsync() => LoadSnapshotAsync(refreshLatest: false);

    [RelayCommand(CanExecute = nameof(CanQuery))]
    public Task CheckUpdatesAsync() => LoadSnapshotAsync(refreshLatest: true);

    [RelayCommand(CanExecute = nameof(CanExplain))]
    public async Task ExplainSelectedAsync()
    {
        if (SelectedMachine is not { } machine || SelectedItem is not { } item)
            return;
        var started = BeginGenerationCts(ref _explainCts, ref _explainGeneration);
        if (started is not var (generation, currentCts))
            return;
        var token = currentCts.Token;

        try
        {
            var host = await _hostResolver(machine, token);
            if (!await RefreshCapabilityAsync(host, token))
            {
                if (generation == Volatile.Read(ref _explainGeneration) && !token.IsCancellationRequested)
                    SetUnsupportedHost(machine);
                return;
            }
            var explain = await host.Software.ExplainAsync(item.Id, token);
            if (generation != Volatile.Read(ref _explainGeneration) || token.IsCancellationRequested)
                return;
            Dispatch(() =>
            {
                if (generation != Volatile.Read(ref _explainGeneration) || _disposed)
                    return;
                SelectedExplain = explain;
                if (explain.Plan is not null)
                    ActivePlan = explain.Plan;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            if (generation == Volatile.Read(ref _explainGeneration))
                Dispatch(() => StatusMessage = $"读取详情失败: {error.Message}");
        }
    }

    private void CancelPendingExplain() => CancelGenerationCts(ref _explainCts, ref _explainGeneration);

    private void CancelPendingLoad() => CancelGenerationCts(ref _loadCts, ref _loadGeneration);

    private (long Generation, CancellationTokenSource Cts)? BeginGenerationCts(
        ref CancellationTokenSource? slot,
        ref long generationCounter)
    {
        var generation = Interlocked.Increment(ref generationCounter);
        var currentCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        CancellationTokenSource? previous;
        lock (_runGate)
        {
            if (_disposed)
            {
                currentCts.Dispose();
                return null;
            }
            previous = slot;
            slot = currentCts;
        }
        previous?.Cancel();
        previous?.Dispose();
        return (generation, currentCts);
    }

    private void CancelGenerationCts(ref CancellationTokenSource? slot, ref long generationCounter)
    {
        Interlocked.Increment(ref generationCounter);
        CancellationTokenSource? previous;
        lock (_runGate)
        {
            previous = slot;
            slot = null;
        }
        previous?.Cancel();
        previous?.Dispose();
    }

    [RelayCommand(CanExecute = nameof(CanMutateSelected))]
    public Task InstallSelectedAsync()
        => SelectedItem is { } item ? RunOperationAsync("install", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanMutateSelected))]
    public Task UpdateSelectedAsync()
        => SelectedItem is { } item ? RunOperationAsync("update", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task InstallItemAsync(SoftwareItemViewModel? item)
        => item is not null ? RunOperationAsync("install", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task UpdateItemAsync(SoftwareItemViewModel? item)
        => item is not null ? RunOperationAsync("update", [item.Id], force: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task UpdateAllAsync() => RunOperationAsync("update", [], force: false);

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task RetryFailedAsync() => RunOperationAsync("retry", [], force: false);

    [RelayCommand(CanExecute = nameof(CanRunBatch))]
    public Task InstallRecommendedBundleAsync()
        => RunOperationAsync("install", [SoftwareProtocol.RecommendedBundleId], force: false);

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public async Task CancelRunAsync()
    {
        string? runId;
        string? machine;
        lock (_runGate)
        {
            if (_activeRun is { } cts)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            runId = _activeRunId;
            machine = _activeRunMachine;
        }
        if (runId is not null && machine is not null)
        {
            try
            {
                var host = await _hostResolver(machine, _lifetime.Token);
                if (host.Supports(SoftwareProtocol.Capability))
                    await host.Software.CancelAsync(runId, CancellationToken.None);
            }
            catch (Exception)
            {
            }
        }
    }

    private bool CanQuery() => !IsLoading && !IsRunning && SelectedMachine is not null;
    private bool CanExplain() => !IsLoading && SelectedMachine is not null && SelectedItem is not null && IsCapabilityAvailable;
    private bool CanMutateSelected() => !IsLoading && !IsRunning && SelectedMachine is not null && SelectedItem is not null && IsCapabilityAvailable;
    private bool CanRunBatch() => !IsLoading && !IsRunning && SelectedMachine is not null && IsCapabilityAvailable;

    private async Task LoadSnapshotAsync(bool refreshLatest)
    {
        if (SelectedMachine is not { } machine)
            return;
        var started = BeginGenerationCts(ref _loadCts, ref _loadGeneration);
        if (started is not var (generation, currentCts))
            return;
        var token = currentCts.Token;
        bool IsCurrent()
            => !_disposed
            && generation == Volatile.Read(ref _loadGeneration)
            && !token.IsCancellationRequested
            && string.Equals(SelectedMachine, machine, StringComparison.Ordinal);

        IsLoading = true;
        StatusMessage = refreshLatest ? $"正在检查 {machine} 上的更新…" : $"正在读取 {machine} 的软件状态…";
        try
        {
            var host = await _hostResolver(machine, token);
            if (!IsCurrent())
                return;
            if (!await RefreshCapabilityAsync(host, token))
            {
                if (IsCurrent())
                    SetUnsupportedHost(machine, generation);
                return;
            }
            var snapshot = await host.Software.StatusAsync(refreshLatest, token);
            if (!IsCurrent())
                return;
            Dispatch(() =>
            {
                if (!IsCurrent())
                    return;
                IsCapabilityAvailable = snapshot.Available;
                EngineVersion = snapshot.Version is null ? null : $"engine {snapshot.Version}";

                _allItems.Clear();
                foreach (var item in snapshot.Items)
                    _allItems.Add(new SoftwareItemViewModel(item));

                RebuildCategories();
                ApplyFilter();
                StatusMessage = $"已加载 {snapshot.Items.Count} 个目录条目。";
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Dispatch(() =>
            {
                if (IsCurrent())
                    StatusMessage = $"读取失败: {error.Message}";
            });
        }
        finally
        {
            Dispatch(() =>
            {
                if (IsCurrent())
                    IsLoading = false;
            });
        }
    }

    private void RebuildCategories()
    {
        var previous = SelectedCategory;
        Categories.Clear();
        Categories.Add(CategoryAll);
        Categories.Add(CategoryRecommended);
        foreach (var category in _allItems
            .Select(item => item.Category)
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase))
        {
            Categories.Add(category);
        }
        SelectedCategory = Categories.Contains(previous) ? previous : CategoryAll;
    }

    private void ApplyFilter()
    {
        var previousId = SelectedItem?.Id;
        var query = SearchText.Trim();
        var filtered = _allItems.Where(item =>
        {
            if (OnlyMissing && item.Present)
                return false;
            if (SelectedCategory == CategoryRecommended && !item.IsRecommended)
                return false;
            if (SelectedCategory != CategoryAll &&
                SelectedCategory != CategoryRecommended &&
                !string.Equals(item.Category, SelectedCategory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (query.Length > 0 &&
                !item.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Label.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !(item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return false;
            }
            return true;
        }).ToList();

        Items.Clear();
        foreach (var item in filtered)
            Items.Add(item);

        SelectedItem = (previousId is not null
            ? Items.FirstOrDefault(item => string.Equals(item.Id, previousId, StringComparison.Ordinal))
            : null) ?? Items.FirstOrDefault();
    }

    private async Task RunOperationAsync(string operation, IReadOnlyList<string> items, bool force)
    {
        if (SelectedMachine is not { } machine || IsRunning)
            return;
        var cts = new CancellationTokenSource();
        var runId = Guid.NewGuid().ToString("N");
        lock (_runGate)
        {
            if (_disposed || _activeRun is not null)
            {
                cts.Dispose();
                return;
            }
            _activeRun = cts;
            _activeRunId = runId;
            _activeRunMachine = machine;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, _lifetime.Token);

        lock (_logGate)
            _pendingLogs.Clear();
        Dispatch(() =>
        {
            IsRunning = true;
            LogLines.Clear();
            OnPropertyChanged(nameof(LogText));
            StatusMessage = $"正在规划 {operation}…";
        });

        try
        {
            var host = await _hostResolver(machine, linked.Token);
            if (!await RefreshCapabilityAsync(host, linked.Token))
            {
                SetUnsupportedHost(machine);
                return;
            }
            var plan = await host.Software.PlanAsync(operation, items, linked.Token);
            Dispatch(() => ActivePlan = plan);
            if (plan.LowSpace is { Count: > 0 } warnings)
            {
                foreach (var warning in warnings)
                    EnqueueLog($"warn: low disk space in {warning.Directory} ({warning.FreeBytes / (1024 * 1024)} MiB free)");
            }
            if (plan.Units.Count == 0)
            {
                Dispatch(() => StatusMessage = "无需更改（所选项目已满足或被跳过）。");
                return;
            }

            Dispatch(() => StatusMessage = $"正在执行 {operation}（共 {plan.Units.Count} 项）…");
            var result = await RemoteSoftwareOperations.RunWithProgressAsync(
                host.Software,
                runId,
                operation,
                items,
                postStatus: text => Dispatch(() => StatusMessage = text),
                appendLog: EnqueueLog,
                force: force,
                planId: plan.PlanId,
                cancellationToken: linked.Token);

            Dispatch(FlushPendingLogs);
            Dispatch(() => StatusMessage = result.Succeeded
                ? $"{operation} 完成：成功 {result.Ok}/{result.Total}。"
                : $"{operation} 结束：成功 {result.Ok}，失败 {result.Failed}。");

            await LoadSnapshotAsync(refreshLatest: false);
        }
        catch (OperationCanceledException)
        {
            Dispatch(() => StatusMessage = "操作已取消。");
        }
        catch (Exception error)
        {
            EnqueueLog($"error: {error.Message}");
            Dispatch(() => StatusMessage = $"执行失败: {error.Message}");
        }
        finally
        {
            Dispatch(FlushPendingLogs);
            CancellationTokenSource? toDispose;
            lock (_runGate)
            {
                toDispose = _activeRun;
                _activeRun = null;
                _activeRunId = null;
                _activeRunMachine = null;
            }
            toDispose?.Dispose();
            Dispatch(() => IsRunning = false);
        }
    }

    internal int PendingLogCount
    {
        get
        {
            lock (_logGate)
                return _pendingLogs.Count;
        }
    }

    private void EnqueueLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        var shouldSchedule = false;
        lock (_logGate)
        {
            while (_pendingLogs.Count >= MaxLogLines)
                _pendingLogs.Dequeue();
            _pendingLogs.Enqueue(line);
            if (!_logFlushScheduled)
            {
                _logFlushScheduled = true;
                shouldSchedule = true;
            }
        }
        if (shouldSchedule)
            Dispatch(FlushPendingLogs);
    }

    private void FlushPendingLogs()
    {
        List<string>? batch = null;
        lock (_logGate)
        {
            _logFlushScheduled = false;
            if (_pendingLogs.Count > 0)
            {
                batch = [.. _pendingLogs];
                _pendingLogs.Clear();
            }
        }
        if (batch is null)
            return;
        if (batch.Count >= MaxLogLines)
        {
            LogLines.Clear();
            foreach (var entry in batch)
                LogLines.Add(entry);
        }
        else
        {
            var excess = LogLines.Count + batch.Count - MaxLogLines;
            for (var i = 0; i < excess && LogLines.Count > 0; i++)
                LogLines.RemoveAt(0);
            foreach (var entry in batch)
                LogLines.Add(entry);
        }
        OnPropertyChanged(nameof(LogText));
    }

    private static async Task<bool> RefreshCapabilityAsync(IWorkspaceHost host, CancellationToken cancellationToken)
    {
        _ = await host.InfoAsync(cancellationToken).ConfigureAwait(false);
        return host.Supports(SoftwareProtocol.Capability);
    }

    private void ClearMachineViewState()
    {
        CancelPendingExplain();
        lock (_logGate)
            _pendingLogs.Clear();
        LogLines.Clear();
        OnPropertyChanged(nameof(LogText));
        EngineVersion = null;
        _allItems.Clear();
        Items.Clear();
        SelectedItem = null;
        SelectedExplain = null;
        ActivePlan = null;
        SelectedCategory = CategoryAll;
        RebuildCategories();
        if (SearchText.Length > 0)
            SearchText = "";
        if (OnlyMissing)
            OnlyMissing = false;
    }

    private void SetUnsupportedHost(string machine, long? expectedLoadGeneration = null)
        => Dispatch(() =>
        {
            if (_disposed || !string.Equals(SelectedMachine, machine, StringComparison.Ordinal))
                return;
            if (expectedLoadGeneration is { } gen && gen != Volatile.Read(ref _loadGeneration))
                return;
            IsCapabilityAvailable = false;
            ClearMachineViewState();
            StatusMessage = $"{machine} 未启用软件管理能力（{SoftwareProtocol.Capability}）。";
        });

    private void NotifyCommandStates()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        CheckUpdatesCommand.NotifyCanExecuteChanged();
        ExplainSelectedCommand.NotifyCanExecuteChanged();
        InstallSelectedCommand.NotifyCanExecuteChanged();
        UpdateSelectedCommand.NotifyCanExecuteChanged();
        InstallItemCommand.NotifyCanExecuteChanged();
        UpdateItemCommand.NotifyCanExecuteChanged();
        UpdateAllCommand.NotifyCanExecuteChanged();
        RetryFailedCommand.NotifyCanExecuteChanged();
        InstallRecommendedBundleCommand.NotifyCanExecuteChanged();
        CancelRunCommand.NotifyCanExecuteChanged();
    }

    private void Dispatch(Action action) => _dispatch(action);

    private static Func<string, CancellationToken, Task<IWorkspaceHost>> ResolveFromFleet(FleetWorkspace? fleet)
        => async (machine, ct) =>
        {
            var connection = fleet?.Find(machine)
                ?? throw new InvalidOperationException($"Machine \"{machine}\" is unavailable.");
            var lease = await connection.WaitConnectedAsync(ct);
            return lease.Client;
        };

    public void Dispose()
    {
        CancellationTokenSource? loadToDispose;
        CancellationTokenSource? explainToDispose;
        lock (_runGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            loadToDispose = _loadCts;
            _loadCts = null;
            explainToDispose = _explainCts;
            _explainCts = null;
            if (_activeRun is { } cts)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
        loadToDispose?.Cancel();
        loadToDispose?.Dispose();
        explainToDispose?.Cancel();
        explainToDispose?.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
