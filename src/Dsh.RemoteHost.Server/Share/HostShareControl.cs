namespace Dsh.RemoteHost.Share;

/** Owns the live HostShareRuntime lifecycle and observes ShutdownTask for automatic cleanup. */
public sealed class HostShareControl(string stateDirectory, HostShareStreamHandler? streamHandler = null) : IAsyncDisposable
{
    public const string PropName = "hostShareControl";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private HostShareIdentity? _identity;
    private string _lastScope = "loopback";
    private Task? _shutdownObserver;
    private bool _disposed;

    public string StateDirectory { get; } = stateDirectory;
    public string State { get; private set; } = "Stopped";
    public HostShareRuntime? Current { get; private set; }
    public HostShareLeaseTracker Leases { get; } = new();
    public HostShareStreamHandler? StreamHandler { get; set; } = streamHandler;
    public HostShareDiagnostics LastDiagnostics { get; private set; } = new(true, "Stopped", "", "loopback", []);
    public HostShareIdentity Identity => _identity ??= HostShareIdentity.LoadOrCreate(StateDirectory);
    public HostShareStore Store => field ??= HostShareStore.LoadOrCreate(StateDirectory);
    public string? TryGetNodeId() => _identity?.NodeId ?? HostShareIdentity.TryReadNodeId(StateDirectory);

    public async Task<HostShareDiagnostics> StartAsync(HostShareStartOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new HostShareStartOptions();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Current is not null ? LastDiagnostics : await StartLockedAsync(options, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<HostShareDiagnostics> StopAsync(CancellationToken cancellationToken = default)
    {
        Task? observer; HostShareDiagnostics diagnostics;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { (diagnostics, observer) = await StopLockedAsync(cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
        if (observer is not null) try { await observer.ConfigureAwait(false); } catch (Exception) { }
        return diagnostics;
    }

    public async Task<HostShareDiagnostics> RestartAsync(HostShareStartOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new HostShareStartOptions();
        Task? observer; HostShareDiagnostics diagnostics;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            (_, observer) = await StopLockedAsync(cancellationToken).ConfigureAwait(false);
            diagnostics = await StartLockedAsync(options, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        if (observer is not null) try { await observer.ConfigureAwait(false); } catch (Exception) { }
        return diagnostics;
    }

    public async ValueTask DisposeAsync()
    {
        Task? observer = null;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            (_, observer) = await StopLockedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        if (observer is not null) try { await observer.ConfigureAwait(false); } catch (Exception) { }
        _gate.Dispose(); _identity?.Dispose();
    }

    private async Task<HostShareDiagnostics> StartLockedAsync(HostShareStartOptions options, CancellationToken cancellationToken)
    {
        _lastScope = string.IsNullOrWhiteSpace(options.ListenScope) ? (options.BindAllInterfaces ? "lan" : "loopback") : options.ListenScope.ToLowerInvariant();
        var handler = options.StreamHandler ?? StreamHandler;
        var effective = handler is not null && options.StreamHandler is null ? options with { StreamHandler = handler } : options;
        var runtime = new HostShareRuntime(StateDirectory, Identity, Store, Leases, effective.StreamHandler);
        var diagnostics = await runtime.TryStartWithStatusAsync(effective, cancellationToken).ConfigureAwait(false);
        if (!diagnostics.Succeeded)
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
            Current = null; State = diagnostics.State; LastDiagnostics = diagnostics;
            return diagnostics;
        }
        Current = runtime; State = "Running"; LastDiagnostics = diagnostics;
        _shutdownObserver = ObserveShutdownAsync(runtime);
        return diagnostics;
    }

    private async Task<(HostShareDiagnostics Diagnostics, Task? Observer)> StopLockedAsync(CancellationToken cancellationToken)
    {
        var (runtime, observer) = (Current, _shutdownObserver);
        Current = null; _shutdownObserver = null; State = "Stopped";
        if (runtime is not null)
        {
            await runtime.StopAsync(cancellationToken).ConfigureAwait(false);
            try { await runtime.ShutdownTask.ConfigureAwait(false); } catch (Exception) { }
            await runtime.DisposeAsync().ConfigureAwait(false);
        }
        LastDiagnostics = new(true, "Stopped", TryGetNodeId() ?? "", _lastScope, []);
        return (LastDiagnostics, observer);
    }

    private async Task ObserveShutdownAsync(HostShareRuntime runtime)
    {
        try { await runtime.ShutdownTask.ConfigureAwait(false); } catch (Exception) { }
        var shouldDispose = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(Current, runtime)) return;
            Current = null; _shutdownObserver = null;
            State = runtime.LastError is null ? "Stopped" : "Error";
            LastDiagnostics = new(runtime.LastError is null, State, TryGetNodeId() ?? "", _lastScope, [], runtime.LastError?.Message,
                runtime.LastError is null ? null : "Check host_share settings and restart host share.");
            shouldDispose = true;
        }
        finally { _gate.Release(); }
        if (shouldDispose) await runtime.DisposeAsync().ConfigureAwait(false);
    }
}
