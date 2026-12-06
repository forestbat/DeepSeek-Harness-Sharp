using Dsh.Runtime;

namespace Dsh.Fabric.Runtime;

/** Coordinates start, stop, restart, and graceful-shutdown observation for an embedded Fabric runtime host. */
public sealed class FabricHostControl(string stateDirectory, Func<PermissionRules?>? safetyRulesProvider = null) : IAsyncDisposable
{
    public const string PropName = "fabricHostControl";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;

    public string StateDirectory { get; } = Path.GetFullPath(stateDirectory);
    public string State { get; private set; } = "Stopped";
    public string? EndpointId => Current?.EndpointId ?? Diagnostic?.EndpointId;
    public string? TransportMode => Current?.TransportMode ?? Diagnostic?.Mode;
    public FabricStartupDiagnostics? Diagnostic { get; private set; }
    public FabricRuntimeHost? Current { get; private set; }

    public event Action? StateChanged;

    public FabricHostControl(string stateDirectory, PermissionRules? safetyRules)
        : this(stateDirectory, () => safetyRules)
    {
    }

    public async Task<FabricStartupDiagnostics> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        FabricStartupDiagnostics diagnostics;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Current is not null)
                return Diagnostic ?? Current.Diagnostics;

            diagnostics = await StartCoreLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke();
        return diagnostics;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        FabricRuntimeHost? hostToDispose;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            hostToDispose = Current;
            Current = null;
            State = "Stopped";
            if (Diagnostic is not null)
                Diagnostic = Diagnostic with { Error = null, Remediation = null };
        }
        finally
        {
            _gate.Release();
        }

        if (hostToDispose is not null)
            await hostToDispose.DisposeAsync().ConfigureAwait(false);

        StateChanged?.Invoke();
    }

    public async Task<FabricStartupDiagnostics> RestartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        FabricRuntimeHost? previousHost;
        FabricStartupDiagnostics diagnostics;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            previousHost = Current;
            Current = null;
            State = "Stopped";
        }
        finally
        {
            _gate.Release();
        }

        if (previousHost is not null)
            await previousHost.DisposeAsync().ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Current is not null)
                return Diagnostic ?? Current.Diagnostics;

            diagnostics = await StartCoreLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        StateChanged?.Invoke();
        return diagnostics;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        FabricRuntimeHost? hostToDispose;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            hostToDispose = Current;
            Current = null;
            State = "Stopped";
        }
        finally
        {
            _gate.Release();
        }

        if (hostToDispose is not null)
            await hostToDispose.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task<FabricStartupDiagnostics> StartCoreLockedAsync(CancellationToken cancellationToken)
    {
        var rules = safetyRulesProvider?.Invoke();
        var (host, diagnostics) = await FabricRuntimeHost.TryStartWithStatusAsync(StateDirectory, rules, cancellationToken).ConfigureAwait(false);
        Diagnostic = diagnostics;
        if (host is not null)
        {
            Current = host;
            State = "Running";
            _ = ObserveShutdownAsync(host);
        }
        else
        {
            Current = null;
            State = "Failed";
        }
        return diagnostics;
    }

    private async Task ObserveShutdownAsync(FabricRuntimeHost host)
    {
        try
        {
            await host.ShutdownTask.ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (Volatile.Read(ref _disposed) != 0)
            return;

        var ownsHost = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(Current, host))
            {
                Current = null;
                State = "Stopped";
                ownsHost = true;
            }
        }
        finally
        {
            _gate.Release();
        }

        if (!ownsHost)
            return;

        await host.DisposeAsync().ConfigureAwait(false);
        StateChanged?.Invoke();
    }
}
