using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Core;

/**
 * Coordinates multi-provider OAuth sign-in flows, manual code submission, multi-account selection,
 * and cross-process token refreshes on top of OAuthCredentialStore.
 */
public sealed class AuthFlowService : Service, IAuthFlowService, IDisposable
{
    // 取消后等待登录任务收尾的上限: 与 GUI 退出收尾的 DisposeTimeoutSeconds(5 秒)对齐,
    // 不响应取消的 provider 不能把后续 Login/Logout 永久卡死, 超时就放弃收尾继续。
    private static readonly TimeSpan CancelWaitTimeout = TimeSpan.FromSeconds(5);

    private sealed class ProviderState
    {
        public CancellationTokenSource? Attempt { get; set; }
        public Task? AttemptTask { get; set; }
        public TaskCompletionSource<string?>? PendingPrompt { get; set; }
        public OAuthFlowPhase Phase { get; set; } = OAuthFlowPhase.SignedOut;
        public string? AuthorizeUrl { get; set; }
        public string? RedirectUri { get; set; }
        public string? UserCode { get; set; }
        public string? VerificationUri { get; set; }
        public string? VerificationUriComplete { get; set; }
        public DateTimeOffset? DeviceCodeExpiresAt { get; set; }
        public string? PromptMessage { get; set; }
        public bool PromptIsSecret { get; set; }
        public string? ProgressMessage { get; set; }
        public string? FailureCode { get; set; }
        public string? FailureDetail { get; set; }
    }

    private sealed class RegistrationSubscription(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private sealed class FlowUi(
        AuthFlowService owner,
        string providerId,
        Func<string, bool, string?, CancellationToken, Task<string?>>? promptHandler) : IOAuthFlowUi
    {
        public void ShowAuthorizationUrl(string authorizeUrl, string? redirectUri = null)
            => owner.UpdateState(providerId, state =>
            {
                state.Phase = OAuthFlowPhase.WaitingBrowser;
                state.AuthorizeUrl = authorizeUrl;
                state.RedirectUri = redirectUri;
                state.FailureCode = null;
                state.FailureDetail = null;
            });

        public void ShowDeviceCode(
            string userCode,
            string verificationUri,
            DateTimeOffset? expiresAt = null,
            string? verificationUriComplete = null)
            => owner.UpdateState(providerId, state =>
            {
                state.Phase = OAuthFlowPhase.WaitingDeviceCode;
                state.UserCode = userCode;
                state.VerificationUri = verificationUri;
                state.VerificationUriComplete = verificationUriComplete;
                state.DeviceCodeExpiresAt = expiresAt;
                state.AuthorizeUrl = verificationUriComplete ?? verificationUri;
                state.FailureCode = null;
                state.FailureDetail = null;
            });

        public void ReportProgress(string message)
            => owner.UpdateState(providerId, state =>
            {
                if (state.Phase is OAuthFlowPhase.WaitingBrowser or OAuthFlowPhase.WaitingDeviceCode)
                    state.Phase = OAuthFlowPhase.Exchanging;
                state.ProgressMessage = message;
            });

        public async Task<string?> PromptAsync(
            string message,
            bool isSecret = false,
            string? placeholder = null,
            CancellationToken cancellationToken = default)
        {
            if (promptHandler is not null)
                return await promptHandler(message, isSecret, placeholder, cancellationToken).ConfigureAwait(false);
            return await owner.AwaitManualInputAsync(providerId, message, isSecret, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly OAuthCredentialStore _store;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IOAuthFlowProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProviderState> _states = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public AuthFlowService(Context ctx, OAuthCredentialStore store) : base(ctx, IAuthFlowService.ServiceName)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _store.Changed += OnStoreChanged;
    }

    public event Action<string>? Changed;

    public IDisposable RegisterProvider(IOAuthFlowProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var providerId = provider.Descriptor.ProviderId;
        lock (_gate)
        {
            if (_providers.ContainsKey(providerId))
                throw new InvalidOperationException($"OAuth provider '{providerId}' is already registered.");
            _providers[providerId] = provider;
        }
        RaiseChanged(providerId);
        return new RegistrationSubscription(() =>
        {
            bool removed;
            lock (_gate)
                removed = _providers.TryGetValue(providerId, out var current)
                    && ReferenceEquals(current, provider)
                    && _providers.Remove(providerId);
            if (removed)
                RaiseChanged(providerId);
        });
    }

    public IReadOnlyList<OAuthProviderDescriptor> ListProviders()
    {
        lock (_gate)
            return [.. _providers.Values.Select(provider => provider.Descriptor).OrderBy(entry => entry.ProviderId, StringComparer.Ordinal)];
    }

    public OAuthFlowSnapshot GetSnapshot(string providerId)
    {
        providerId ??= "";
        OAuthProviderDescriptor? descriptor;
        OAuthFlowPhase phase;
        string? authorizeUrl;
        string? redirectUri;
        string? userCode;
        string? verificationUri;
        string? verificationUriComplete;
        DateTimeOffset? deviceCodeExpiresAt;
        string? promptMessage;
        bool promptIsSecret;
        string? progressMessage;
        string? failureCode;
        string? failureDetail;
        lock (_gate)
        {
            _providers.TryGetValue(providerId, out var provider);
            descriptor = provider?.Descriptor;
            _states.TryGetValue(providerId, out var state);
            phase = state?.Phase ?? OAuthFlowPhase.SignedOut;
            authorizeUrl = state?.AuthorizeUrl;
            redirectUri = state?.RedirectUri;
            userCode = state?.UserCode;
            verificationUri = state?.VerificationUri;
            verificationUriComplete = state?.VerificationUriComplete;
            deviceCodeExpiresAt = state?.DeviceCodeExpiresAt;
            promptMessage = state?.PromptMessage;
            promptIsSecret = state?.PromptIsSecret ?? false;
            progressMessage = state?.ProgressMessage;
            failureCode = state?.FailureCode;
            failureDetail = state?.FailureDetail;
        }
        // providerId 可能来自用户输入(/provider add 的名字、设置页输入框), 不合规时
        // 视为"未登录"而不是抛 ArgumentException 打断调用方; 凭据存储那边保持严格校验。
        OAuthProviderBucket? bucket;
        try
        {
            bucket = string.IsNullOrWhiteSpace(providerId) ? null : _store.ReadBucket(providerId);
        }
        catch (ArgumentException)
        {
            bucket = null;
        }
        IReadOnlyList<OAuthAccountSummary> accounts = bucket is null
            ? []
            : [.. bucket.Accounts.Select(slot => new OAuthAccountSummary(
                slot.AccountKey,
                slot.Label,
                slot.Email,
                slot.ExpiresAtUnixMs,
                slot.CooldownUntilUnixMs,
                string.Equals(slot.AccountKey, bucket.ActiveAccountKey, StringComparison.Ordinal)))];
        var effectivePhase = phase != OAuthFlowPhase.SignedOut
            ? phase
            : accounts.Count > 0 ? OAuthFlowPhase.SignedIn : OAuthFlowPhase.SignedOut;
        return new OAuthFlowSnapshot(
            providerId,
            descriptor?.DisplayName ?? providerId,
            descriptor?.Kind ?? OAuthFlowKind.BrowserPkce,
            effectivePhase,
            authorizeUrl,
            redirectUri,
            userCode,
            verificationUri,
            verificationUriComplete,
            deviceCodeExpiresAt,
            promptMessage,
            promptIsSecret,
            progressMessage,
            failureCode,
            failureDetail,
            bucket?.ActiveAccountKey,
            accounts,
            descriptor?.SupportsMultiAccount ?? true,
            descriptor?.RiskNotice);
    }

    public IReadOnlyList<OAuthFlowSnapshot> GetAllSnapshots()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var id in _providers.Keys)
                ids.Add(id);
            foreach (var id in _states.Keys)
                ids.Add(id);
        }
        foreach (var id in _store.ListProviders())
            ids.Add(id);
        return [.. ids.OrderBy(id => id, StringComparer.Ordinal).Select(GetSnapshot)];
    }

    public async Task<OAuthFlowSnapshot> LoginAsync(
        string providerId,
        OAuthFlowLoginRequest? request = null,
        Func<string, bool, string?, CancellationToken, Task<string?>>? promptHandler = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var provider = RequireProvider(providerId);
        await CancelAsync(providerId).ConfigureAwait(false);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InitializeAttempt(providerId, attempt, completion.Task);
        try
        {
            var ui = new FlowUi(this, providerId, promptHandler);
            var slot = await provider.LoginAsync(ui, request ?? new OAuthFlowLoginRequest(), attempt.Token).ConfigureAwait(false);
            UpdateState(providerId, state =>
            {
                state.Phase = OAuthFlowPhase.Exchanging;
                state.PromptMessage = null;
            });
            await _store.UpsertAccountAsync(providerId, slot, setActive: true, attempt.Token).ConfigureAwait(false);
            ResetTransientState(providerId, OAuthFlowPhase.SignedIn, null, null);
            return GetSnapshot(providerId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || attempt.IsCancellationRequested)
        {
            ResetTransientState(providerId, OAuthFlowPhase.Cancelled, nameof(OAuthFailure.Cancelled), "Authentication cancelled.");
            throw;
        }
        catch (OAuthException error)
        {
            ResetTransientState(providerId, OAuthFlowPhase.Failed, error.Failure.ToString(), error.Detail);
            throw;
        }
        finally
        {
            ClearAttempt(providerId, attempt);
            completion.TrySetResult();
        }
    }

    public Task SubmitInputAsync(string providerId, string? value)
    {
        TaskCompletionSource<string?>? pending;
        lock (_gate)
        {
            _states.TryGetValue(providerId, out var state);
            pending = state?.PendingPrompt;
            if (state is not null && pending is not null)
            {
                state.PendingPrompt = null;
                state.PromptMessage = null;
                state.Phase = OAuthFlowPhase.Exchanging;
            }
        }
        pending?.TrySetResult(value);
        if (pending is not null)
            RaiseChanged(providerId);
        return Task.CompletedTask;
    }

    public async Task CancelAsync(string providerId)
    {
        CancellationTokenSource? attempt = null;
        Task? attemptTask = null;
        TaskCompletionSource<string?>? pendingPrompt = null;
        lock (_gate)
        {
            if (_states.TryGetValue(providerId, out var state))
            {
                attempt = state.Attempt;
                attemptTask = state.AttemptTask;
                pendingPrompt = state.PendingPrompt;
                state.PendingPrompt = null;
            }
        }
        pendingPrompt?.TrySetCanceled();
        TryCancel(attempt);
        if (attemptTask is not null)
        {
            using var waitCts = new CancellationTokenSource();
            await Task.WhenAny(attemptTask, Task.Delay(CancelWaitTimeout, waitCts.Token)).ConfigureAwait(false);
            waitCts.Cancel();
        }
    }

    // LoginAsync 的 using 会在退出时释放 CTS, 而 state 里可能还留着引用:
    // "点取消的同一瞬间登录完成"时 Cancel() 会撞上已释放的 CTS, 这里吞掉该竞态。
    private static void TryCancel(CancellationTokenSource? attempt)
    {
        try
        {
            attempt?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task SetActiveAccountAsync(string providerId, string accountKey, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _store.SetActiveAccountAsync(providerId, accountKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task LogoutAsync(string providerId, string? accountKey = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await CancelAsync(providerId).ConfigureAwait(false);
        var provider = FindProvider(providerId);
        // providerId 可能来自用户输入(/provider add 的名字、设置页输入框), 不合规时
        // 视为"未登录"而不是抛 ArgumentException 打断调用方; 凭据存储那边保持严格校验。
        OAuthProviderBucket? bucket;
        try
        {
            bucket = string.IsNullOrWhiteSpace(providerId) ? null : _store.ReadBucket(providerId);
        }
        catch (ArgumentException)
        {
            bucket = null;
        }
        if (bucket is not null)
        {
            var toRevoke = accountKey is null
                ? bucket.Accounts
                : [.. bucket.Accounts.Where(slot => string.Equals(slot.AccountKey, accountKey, StringComparison.Ordinal))];
            if (accountKey is null)
                await _store.ClearProviderAsync(providerId, cancellationToken).ConfigureAwait(false);
            else
                await _store.RemoveAccountAsync(providerId, accountKey, cancellationToken).ConfigureAwait(false);
            if (provider is not null)
                await NotifyProviderLogoutAsync(provider, toRevoke, cancellationToken).ConfigureAwait(false);
        }
        var remaining = bucket is null ? null : _store.ReadBucket(providerId);
        ResetTransientState(providerId, remaining is { Accounts.Count: > 0 } ? OAuthFlowPhase.SignedIn : OAuthFlowPhase.SignedOut, null, null);
    }

    public async Task<OAuthAccountSlot?> ResolveValidCredentialAsync(
        string providerId,
        bool forceRefresh = false,
        string? failingAccessToken = null,
        string? accountKey = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var provider = FindProvider(providerId);
        if (provider is not null)
        {
            return await _store.ResolveOrRefreshAsync(
                providerId,
                provider.RefreshAsync,
                forceRefresh,
                failingAccessToken,
                accountKey: accountKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        if (forceRefresh)
            return null;
        var slot = _store.SelectUsableAccount(providerId);
        if (slot is null)
            return null;
        var nowMs = TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();
        return slot.ExpiresAtUnixMs > 0 && slot.ExpiresAtUnixMs <= nowMs ? null : slot;
    }

    public Task<OAuthAccountSlot?> RotateRateLimitedAsync(
        string providerId,
        string accountKey,
        TimeSpan cooldownDuration,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _store.MarkRateLimitedAndRotateAsync(providerId, accountKey, cooldownDuration, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _store.Changed -= OnStoreChanged;
        List<CancellationTokenSource> attempts = [];
        List<TaskCompletionSource<string?>> prompts = [];
        lock (_gate)
        {
            foreach (var state in _states.Values)
            {
                if (state.Attempt is not null)
                    attempts.Add(state.Attempt);
                if (state.PendingPrompt is not null)
                    prompts.Add(state.PendingPrompt);
                state.PendingPrompt = null;
            }
        }
        foreach (var prompt in prompts)
            prompt.TrySetCanceled();
        foreach (var attempt in attempts)
            TryCancel(attempt);
    }

    private IOAuthFlowProvider RequireProvider(string providerId)
        => FindProvider(providerId)
            ?? throw new OAuthException(OAuthFailure.Configuration, providerId, "OAuth provider is not registered.");

    private IOAuthFlowProvider? FindProvider(string providerId)
    {
        lock (_gate)
            return _providers.GetValueOrDefault(providerId);
    }

    private void InitializeAttempt(string providerId, CancellationTokenSource attempt, Task attemptTask)
    {
        lock (_gate)
        {
            var state = GetOrCreateStateLocked(providerId);
            state.Attempt = attempt;
            state.AttemptTask = attemptTask;
            state.Phase = OAuthFlowPhase.Initializing;
            state.AuthorizeUrl = null;
            state.RedirectUri = null;
            state.UserCode = null;
            state.VerificationUri = null;
            state.VerificationUriComplete = null;
            state.DeviceCodeExpiresAt = null;
            state.PromptMessage = null;
            state.PromptIsSecret = false;
            state.ProgressMessage = null;
            state.FailureCode = null;
            state.FailureDetail = null;
        }
        RaiseChanged(providerId);
    }

    private void ClearAttempt(string providerId, CancellationTokenSource attempt)
    {
        TaskCompletionSource<string?>? pendingPrompt = null;
        lock (_gate)
        {
            if (_states.TryGetValue(providerId, out var state) && ReferenceEquals(state.Attempt, attempt))
            {
                state.Attempt = null;
                state.AttemptTask = null;
                pendingPrompt = state.PendingPrompt;
                state.PendingPrompt = null;
            }
        }
        // 置空前先取消, 否则 AwaitManualInputAsync 会挂在一个永远不完成的 TCS 上。
        pendingPrompt?.TrySetCanceled();
    }

    private void UpdateState(string providerId, Action<ProviderState> mutate)
    {
        lock (_gate)
            mutate(GetOrCreateStateLocked(providerId));
        RaiseChanged(providerId);
    }

    private void ResetTransientState(string providerId, OAuthFlowPhase phase, string? failureCode, string? failureDetail)
    {
        lock (_gate)
        {
            var state = GetOrCreateStateLocked(providerId);
            state.Phase = phase;
            state.AuthorizeUrl = null;
            state.RedirectUri = null;
            state.UserCode = null;
            state.VerificationUri = null;
            state.VerificationUriComplete = null;
            state.DeviceCodeExpiresAt = null;
            state.PromptMessage = null;
            state.PromptIsSecret = false;
            state.ProgressMessage = null;
            state.FailureCode = failureCode;
            state.FailureDetail = failureDetail;
        }
        RaiseChanged(providerId);
    }

    private async Task<string?> AwaitManualInputAsync(
        string providerId,
        string message,
        bool isSecret,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            var state = GetOrCreateStateLocked(providerId);
            state.PendingPrompt?.TrySetCanceled();
            state.PendingPrompt = tcs;
            state.Phase = OAuthFlowPhase.WaitingManualInput;
            state.PromptMessage = message;
            state.PromptIsSecret = isSecret;
        }
        RaiseChanged(providerId);
        using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return await tcs.Task.ConfigureAwait(false);
    }

    private ProviderState GetOrCreateStateLocked(string providerId)
    {
        if (!_states.TryGetValue(providerId, out var state))
        {
            state = new ProviderState();
            _states[providerId] = state;
        }
        return state;
    }

    private static async Task NotifyProviderLogoutAsync(
        IOAuthFlowProvider provider,
        IReadOnlyList<OAuthAccountSlot> slots,
        CancellationToken cancellationToken)
    {
        foreach (var slot in slots)
        {
            try
            {
                await provider.LogoutAsync(slot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Local credential removal already succeeded; ignore remote revocation errors.
            }
        }
    }

    private void OnStoreChanged(string providerId)
    {
        bool inFlight;
        lock (_gate)
            inFlight = _states.TryGetValue(providerId, out var state) && state.Attempt is not null;
        if (!inFlight)
            RaiseChanged(providerId);
    }

    private void RaiseChanged(string providerId) => Changed?.Invoke(providerId);
}
