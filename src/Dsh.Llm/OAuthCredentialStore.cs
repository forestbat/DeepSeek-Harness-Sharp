using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Dsh.Runtime;

namespace Dsh.Llm;

/** Safe, structured OAuth error categories; messages never carry raw tokens or response bodies. */
public enum OAuthFailure
{
    Network,
    Protocol,
    Storage,
    Expired,
    Cancelled,
    AccessDenied,
    Configuration,
    RateLimited,
}

public sealed class OAuthException(OAuthFailure failure, string? provider = null, string? detail = null)
    : Exception(BuildMessage(failure, provider, detail))
{
    public OAuthFailure Failure { get; } = failure;

    public string? Provider { get; } = provider;

    public string? Detail { get; } = detail;

    private static string BuildMessage(OAuthFailure failure, string? provider, string? detail)
    {
        var scope = provider is { Length: > 0 } ? provider : "oauth";
        return detail is { Length: > 0 } ? $"oauth({scope}): {failure} ({detail})" : $"oauth({scope}): {failure}";
    }
}

/** Single stored OAuth subscription account within a provider bucket. */
public sealed record OAuthAccountSlot(
    string AccountKey,
    string? Label,
    string? Email,
    string AccessToken,
    string? RefreshToken,
    long ExpiresAtUnixMs,
    string? AccountId = null,
    string? ProjectId = null,
    string? BaseUrl = null,
    IReadOnlyDictionary<string, string>? Extra = null,
    OAuthDpopKey? DpopKey = null,
    long? CooldownUntilUnixMs = null,
    long UpdatedAtUnixMs = 0,
    /** Dynamically issued OAuth client_id (e.g. Sign-in with ChatGPT); distinct from AccountId. */
    string? ClientId = null)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(
            $"AccountKey = {AccountKey}, Label = {Label}, Email = {Email}, AccessToken = ***, "
            + $"RefreshToken = {(RefreshToken is null ? "null" : "***")}, ExpiresAtUnixMs = {ExpiresAtUnixMs}, "
            + $"AccountId = {AccountId}, ProjectId = {ProjectId}, BaseUrl = {BaseUrl}, "
            + $"Extra = {(Extra is null ? "null" : $"[{Extra.Count} entries]")}, "
            + $"DpopKey = {(DpopKey is null ? "null" : "***")}, CooldownUntilUnixMs = {CooldownUntilUnixMs}, UpdatedAtUnixMs = {UpdatedAtUnixMs}");
        return true;
    }
}

/** Versioned per-provider OAuth credential container persisted to `<root>/credentials/oauth/<provider>.json`. */
public sealed record OAuthProviderBucket(
    int Version,
    string ProviderId,
    string? ActiveAccountKey,
    IReadOnlyList<OAuthAccountSlot> Accounts);

internal sealed record OAuthDeviceIdentity(string Id);

/**
 * Encrypted/owner-only multi-provider OAuth store with multi-account slots, rate-limit cooldown rotation,
 * and cross-process file locking + double-checked token refresh deduplication.
 */
public sealed class OAuthCredentialStore : IDisposable
{
    public const string ServiceName = "oauthCredentials";

    public const int SchemaVersion = 1;

    private const string DeviceFileName = "device-id.json";

    // 跨进程文件锁的重试退避: 起步与 SessionWriteTicket 的锁重试一致(5ms),
    // 上限 100ms 把等待期间的唤醒压到每秒 10 次; 总等待有界, 见 LockWaitTimeout。
    private const int LockRetryInitialMs = 5;

    private const int LockRetryMaxMs = 100;

    // 持锁方最长的一次临界区是 ResolveOrRefreshAsync 里的一次令牌刷新 HTTP 请求,
    // 其上界取 HttpClient 的默认超时(100 秒, BCL 规范值); 等不到就报 Storage 错误,
    // 不让默认 cancellationToken 的调用方永久挂住。
    private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(100);

    private static readonly TimeSpan DefaultRefreshLeadTime = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan MinimumCooldown = TimeSpan.FromSeconds(1);

    private readonly string _directory;
    private readonly ISecretProtector _protector;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    // 按 bucket 文件路径缓存已解密的 bucket, 以文件 mtime+长度判失效:
    // 自身写入立即更新缓存, 外部进程写入在下次读取时因 stat 变化而重读。
    // 避免 GetSnapshot/GetAllSnapshots 每次 UI 刷新都读盘 + DPAPI 解密。
    private readonly ConcurrentDictionary<string, (DateTime MtimeUtc, long Length, OAuthProviderBucket Bucket)> _cache =
        new(StringComparer.Ordinal);

    private bool _disposed;

    public OAuthCredentialStore(
        string directory,
        ISecretProtector? protector = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _protector = protector ?? OAuthSecretProtector.Create();
        _clock = timeProvider ?? TimeProvider.System;
    }

    private string DevicePath => Path.Combine(_directory, DeviceFileName);

    /** Fires outside store locks after a provider bucket changes on disk. */
    public event Action<string>? Changed;

    /**
     * Resolves `<credentials partition>/oauth` from the unified DshPaths only:
     * the root (including storage.root / .storage-root handling) is decided once at boot,
     * never re-derived here from environment variables.
     */
    public static string ResolveDirectory(Context ctx)
    {
        var paths = DshPaths.FromContext(ctx)
            ?? throw new InvalidOperationException("dshPaths/dshHomePath is required for OAuthCredentialStore");
        return Path.Combine(paths.CredentialsPath, "oauth");
    }

    public string BucketPath(string providerId)
        => Path.Combine(_directory, $"{ValidateProviderId(providerId)}.json");

    public IReadOnlyList<string> ListProviders()
    {
        if (!Directory.Exists(_directory))
            return [];
        var providers = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, DeviceFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            var providerId = Path.GetFileNameWithoutExtension(name);
            var bucket = ReadBucketCore(file);
            if (bucket is { Accounts.Count: > 0 })
                providers.Add(bucket.ProviderId.Length > 0 ? bucket.ProviderId : providerId);
        }
        providers.Sort(StringComparer.Ordinal);
        return providers;
    }

    public OAuthProviderBucket? ReadBucket(string providerId)
        => ReadBucketCore(BucketPath(providerId));

    public OAuthAccountSlot? SelectUsableAccount(string providerId)
    {
        var bucket = ReadBucket(providerId);
        return bucket is null ? null : SelectUsableSlot(bucket, _clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    public async Task<OAuthProviderBucket> UpsertAccountAsync(
        string providerId,
        OAuthAccountSlot slot,
        bool setActive = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedId = ValidateProviderId(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(slot.AccountKey);
        OAuthProviderBucket updated;
        await using (await AcquireLockAsync(normalizedId, cancellationToken).ConfigureAwait(false))
        {
            var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            var normalizedSlot = slot with { UpdatedAtUnixMs = nowMs };
            var existing = ReadBucketCore(BucketPath(normalizedId), useCache: false);
            var accounts = existing is null ? new List<OAuthAccountSlot>() : new List<OAuthAccountSlot>(existing.Accounts);
            var index = accounts.FindIndex(entry => string.Equals(entry.AccountKey, normalizedSlot.AccountKey, StringComparison.Ordinal));
            if (index >= 0)
                accounts[index] = normalizedSlot;
            else
                accounts.Add(normalizedSlot);
            var activeKey = setActive || existing?.ActiveAccountKey is null
                ? normalizedSlot.AccountKey
                : existing.ActiveAccountKey;
            updated = new OAuthProviderBucket(SchemaVersion, normalizedId, activeKey, accounts);
            WriteBucketCore(normalizedId, updated);
        }
        Changed?.Invoke(normalizedId);
        return updated;
    }

    public async Task<OAuthProviderBucket?> SetActiveAccountAsync(
        string providerId,
        string accountKey,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedId = ValidateProviderId(providerId);
        OAuthProviderBucket? updated;
        await using (await AcquireLockAsync(normalizedId, cancellationToken).ConfigureAwait(false))
        {
            var existing = ReadBucketCore(BucketPath(normalizedId), useCache: false);
            if (existing is null)
                return null;
            if (!existing.Accounts.Any(entry => string.Equals(entry.AccountKey, accountKey, StringComparison.Ordinal)))
                throw new OAuthException(OAuthFailure.Configuration, normalizedId, "Account slot does not exist.");
            updated = existing with { ActiveAccountKey = accountKey };
            WriteBucketCore(normalizedId, updated);
        }
        Changed?.Invoke(normalizedId);
        return updated;
    }

    public async Task<bool> RemoveAccountAsync(
        string providerId,
        string accountKey,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedId = ValidateProviderId(providerId);
        var removed = false;
        await using (await AcquireLockAsync(normalizedId, cancellationToken).ConfigureAwait(false))
        {
            var existing = ReadBucketCore(BucketPath(normalizedId), useCache: false);
            if (existing is null)
                return false;
            var remaining = existing.Accounts
                .Where(entry => !string.Equals(entry.AccountKey, accountKey, StringComparison.Ordinal))
                .ToList();
            removed = remaining.Count != existing.Accounts.Count;
            if (!removed)
                return false;
            if (remaining.Count == 0)
            {
                OAuthProtectedFile.TryDelete(BucketPath(normalizedId));
                _cache.TryRemove(BucketPath(normalizedId), out _);
            }
            else
            {
                var activeKey = string.Equals(existing.ActiveAccountKey, accountKey, StringComparison.Ordinal)
                    ? SelectNextActiveKey(remaining, _clock.GetUtcNow().ToUnixTimeMilliseconds())
                    : existing.ActiveAccountKey;
                WriteBucketCore(normalizedId, new OAuthProviderBucket(SchemaVersion, normalizedId, activeKey, remaining));
            }
        }
        Changed?.Invoke(normalizedId);
        return true;
    }

    public async Task ClearProviderAsync(string providerId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedId = ValidateProviderId(providerId);
        await using (await AcquireLockAsync(normalizedId, cancellationToken).ConfigureAwait(false))
        {
            OAuthProtectedFile.TryDelete(BucketPath(normalizedId));
            _cache.TryRemove(BucketPath(normalizedId), out _);
        }
        Changed?.Invoke(normalizedId);
    }

    /**
     * Resolves an active usable slot and refreshes it under a cross-process file lock when near expiry or forced.
     * Double-checks the persisted slot after acquiring the lock to avoid redundant single-use refresh calls.
     */
    public async Task<OAuthAccountSlot?> ResolveOrRefreshAsync(
        string providerId,
        Func<OAuthAccountSlot, CancellationToken, Task<OAuthAccountSlot>> refresher,
        bool forceRefresh = false,
        string? failingAccessToken = null,
        TimeSpan? refreshLeadTime = null,
        string? accountKey = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(refresher);
        var normalizedId = ValidateProviderId(providerId);
        var leadMs = (long)Math.Max(0, (refreshLeadTime ?? DefaultRefreshLeadTime).TotalMilliseconds);
        var fastSlot = TryResolveFreshWithoutLock(normalizedId, accountKey, forceRefresh, leadMs);
        if (fastSlot is not null)
            return fastSlot;

        OAuthAccountSlot? result;
        var updatedDisk = false;
        await using (await AcquireLockAsync(normalizedId, cancellationToken).ConfigureAwait(false))
        {
            var bucket = ReadBucketCore(BucketPath(normalizedId), useCache: false);
            if (bucket is null)
                return null;
            var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            var target = ResolveTargetSlot(bucket, accountKey, nowMs);
            if (target is null)
                return null;
            if (CanSkipRefresh(target, forceRefresh, failingAccessToken, nowMs, leadMs))
                return target;
            if (target.RefreshToken is not { Length: > 0 })
            {
                if (!forceRefresh && target.ExpiresAtUnixMs > nowMs)
                    return target;
                throw new OAuthException(OAuthFailure.Expired, normalizedId, "OAuth token expired and cannot be refreshed.");
            }
            var refreshed = await refresher(target, cancellationToken).ConfigureAwait(false);
            result = MergeRefreshedSlot(target, refreshed, nowMs);
            var accounts = new List<OAuthAccountSlot>(bucket.Accounts);
            var index = accounts.FindIndex(entry => string.Equals(entry.AccountKey, target.AccountKey, StringComparison.Ordinal));
            if (index >= 0)
                accounts[index] = result;
            else
                accounts.Add(result);
            WriteBucketCore(normalizedId, bucket with { Accounts = accounts });
            updatedDisk = true;
        }
        if (updatedDisk)
            Changed?.Invoke(normalizedId);
        return result;
    }

    /** Marks the failing account slot with a cooldown and promotes the next healthy slot if one exists. */
    public async Task<OAuthAccountSlot?> MarkRateLimitedAndRotateAsync(
        string providerId,
        string accountKey,
        TimeSpan cooldownDuration,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var normalizedId = ValidateProviderId(providerId);
        OAuthAccountSlot? rotated;
        await using (await AcquireLockAsync(normalizedId, cancellationToken).ConfigureAwait(false))
        {
            var bucket = ReadBucketCore(BucketPath(normalizedId), useCache: false);
            if (bucket is null)
                return null;
            var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            var cooldownMs = Math.Max((long)MinimumCooldown.TotalMilliseconds, (long)cooldownDuration.TotalMilliseconds);
            var updatedAccounts = bucket.Accounts.Select(slot =>
                string.Equals(slot.AccountKey, accountKey, StringComparison.Ordinal)
                    ? slot with { CooldownUntilUnixMs = nowMs + cooldownMs, UpdatedAtUnixMs = nowMs }
                    : slot).ToList();
            rotated = updatedAccounts.FirstOrDefault(slot =>
                !string.Equals(slot.AccountKey, accountKey, StringComparison.Ordinal) && !IsInCooldown(slot, nowMs));
            var nextActiveKey = rotated?.AccountKey ?? bucket.ActiveAccountKey;
            WriteBucketCore(normalizedId, new OAuthProviderBucket(SchemaVersion, normalizedId, nextActiveKey, updatedAccounts));
        }
        Changed?.Invoke(normalizedId);
        return rotated;
    }

    public async Task<string> GetOrCreateDeviceIdAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var existing = ReadDevice();
        if (existing is not null)
            return existing.Id;
        await using (await AcquireLockAsync("_device-id", cancellationToken).ConfigureAwait(false))
        {
            existing = ReadDevice();
            if (existing is not null)
                return existing.Id;
            var created = new OAuthDeviceIdentity(Guid.NewGuid().ToString("D"));
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(created, DshLlmJsonContext.Default.OAuthDeviceIdentity);
                OAuthProtectedFile.WriteBytes(DevicePath, bytes, _protector);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new OAuthException(OAuthFailure.Storage, detail: "Failed to persist OAuth device identity.");
            }
            return created.Id;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var gate in _gates.Values)
            gate.Dispose();
        _gates.Clear();
        _cache.Clear();
    }

    private OAuthAccountSlot? TryResolveFreshWithoutLock(string providerId, string? accountKey, bool forceRefresh, long leadMs)
    {
        if (forceRefresh)
            return null;
        var bucket = ReadBucket(providerId);
        if (bucket is null)
            return null;
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var slot = ResolveTargetSlot(bucket, accountKey, nowMs);
        return slot is not null && IsFresh(slot, nowMs, leadMs) ? slot : null;
    }

    private static bool CanSkipRefresh(
        OAuthAccountSlot current,
        bool forceRefresh,
        string? failingAccessToken,
        long nowMs,
        long leadMs)
    {
        if (!forceRefresh)
            return IsFresh(current, nowMs, leadMs);
        // When forcing refresh after a 401, another process may have already rotated past the failing token.
        return failingAccessToken is { Length: > 0 }
            && !string.Equals(current.AccessToken, failingAccessToken, StringComparison.Ordinal)
            && IsFresh(current, nowMs, leadMs);
    }

    private static bool IsFresh(OAuthAccountSlot slot, long nowMs, long leadMs)
        => slot.AccessToken.Length > 0 && (slot.ExpiresAtUnixMs == 0 || slot.ExpiresAtUnixMs > nowMs + leadMs);

    private static OAuthAccountSlot? ResolveTargetSlot(OAuthProviderBucket bucket, string? accountKey, long nowMs)
    {
        if (accountKey is { Length: > 0 })
            return bucket.Accounts.FirstOrDefault(slot => string.Equals(slot.AccountKey, accountKey, StringComparison.Ordinal));
        return SelectUsableSlot(bucket, nowMs);
    }

    private static OAuthAccountSlot? SelectUsableSlot(OAuthProviderBucket bucket, long nowMs)
    {
        if (bucket.ActiveAccountKey is { Length: > 0 } activeKey)
        {
            var active = bucket.Accounts.FirstOrDefault(slot => string.Equals(slot.AccountKey, activeKey, StringComparison.Ordinal));
            if (active is not null && !IsInCooldown(active, nowMs))
                return active;
        }
        return bucket.Accounts.FirstOrDefault(slot => !IsInCooldown(slot, nowMs));
    }

    private static string? SelectNextActiveKey(IReadOnlyList<OAuthAccountSlot> accounts, long nowMs)
        => (accounts.FirstOrDefault(slot => !IsInCooldown(slot, nowMs)) ?? accounts.FirstOrDefault())?.AccountKey;

    private static bool IsInCooldown(OAuthAccountSlot slot, long nowMs)
        => slot.CooldownUntilUnixMs is { } until && until > nowMs;

    private static OAuthAccountSlot MergeRefreshedSlot(OAuthAccountSlot existing, OAuthAccountSlot refreshed, long nowMs)
        => refreshed with
        {
            AccountKey = string.IsNullOrWhiteSpace(refreshed.AccountKey) ? existing.AccountKey : refreshed.AccountKey,
            Label = refreshed.Label ?? existing.Label,
            Email = refreshed.Email ?? existing.Email,
            RefreshToken = refreshed.RefreshToken is { Length: > 0 } ? refreshed.RefreshToken : existing.RefreshToken,
            AccountId = refreshed.AccountId ?? existing.AccountId,
            ProjectId = refreshed.ProjectId ?? existing.ProjectId,
            BaseUrl = refreshed.BaseUrl ?? existing.BaseUrl,
            Extra = refreshed.Extra ?? existing.Extra,
            DpopKey = refreshed.DpopKey ?? existing.DpopKey,
            CooldownUntilUnixMs = null,
            UpdatedAtUnixMs = nowMs,
        };

    private OAuthProviderBucket? ReadBucketCore(string path, bool useCache = true)
    {
        // 锁内二次核对/读-改-写必须绕过缓存: mtime 粒度粗的卷上, 另一进程同 tick 换等长令牌会命中旧缓存。
        if (!useCache)
            _cache.TryRemove(path, out _);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _cache.TryRemove(path, out _);
            return null;
        }
        if (useCache
            && _cache.TryGetValue(path, out var cached)
            && cached.MtimeUtc == info.LastWriteTimeUtc
            && cached.Length == info.Length)
            return cached.Bucket;
        var payload = OAuthProtectedFile.ReadBytes(path, _protector);
        if (payload is null)
        {
            _cache.TryRemove(path, out _);
            return null;
        }
        try
        {
            var bucket = JsonSerializer.Deserialize(payload, DshLlmJsonContext.Default.OAuthProviderBucket);
            if (bucket is null || bucket.Version != SchemaVersion || string.IsNullOrWhiteSpace(bucket.ProviderId))
            {
                _cache.TryRemove(path, out _);
                return null;
            }
            if (useCache)
                _cache[path] = (info.LastWriteTimeUtc, info.Length, bucket);
            return bucket;
        }
        catch (JsonException)
        {
            _cache.TryRemove(path, out _);
            return null;
        }
    }

    private void WriteBucketCore(string providerId, OAuthProviderBucket bucket)
    {
        try
        {
            var path = BucketPath(providerId);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(bucket, DshLlmJsonContext.Default.OAuthProviderBucket);
            OAuthProtectedFile.WriteBytes(path, bytes, _protector);
            // 写后不 stat 回填缓存: rename 与 stat 之间另一进程写入会把旧内容记到对方 mtime 上。
            // 写少读多, 直接失效, 下次读自然重填。
            _cache.TryRemove(path, out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new OAuthException(OAuthFailure.Storage, providerId, "Failed to persist OAuth credentials.");
        }
    }

    private OAuthDeviceIdentity? ReadDevice()
    {
        var payload = OAuthProtectedFile.ReadBytes(DevicePath, _protector);
        if (payload is null)
            return null;
        try
        {
            var identity = JsonSerializer.Deserialize(payload, DshLlmJsonContext.Default.OAuthDeviceIdentity);
            return string.IsNullOrWhiteSpace(identity?.Id) ? null : identity;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<ProviderLockHandle> AcquireLockAsync(string lockKey, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(lockKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            OAuthProtectedFile.EnsureDirectory(_directory);
            var lockPath = Path.Combine(_directory, $"{lockKey}.lock");
            var stream = await OpenExclusiveLockAsync(lockPath, cancellationToken).ConfigureAwait(false);
            return new ProviderLockHandle(gate, stream);
        }
        catch (Exception)
        {
            gate.Release();
            throw;
        }
    }

    private async Task<FileStream> OpenExclusiveLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        var delayMs = LockRetryInitialMs;
        // 锁等待是真实 I/O 等待, 不走注入的 _clock(测试时钟不推进时会把等待冻住)。
        var deadline = DateTimeOffset.UtcNow + LockWaitTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                    throw new OAuthException(OAuthFailure.Storage, detail: "Timed out acquiring OAuth credential lock file.");
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
                delayMs = Math.Min(LockRetryMaxMs, delayMs * 2);
            }
            catch (UnauthorizedAccessException)
            {
                throw new OAuthException(OAuthFailure.Storage, detail: "Cannot acquire OAuth credential lock file.");
            }
        }
    }

    private static string ValidateProviderId(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            throw new ArgumentException("Provider identifier cannot be empty.", nameof(providerId));
        var normalized = providerId.Trim().ToLowerInvariant();
        foreach (var ch in normalized)
        {
            var valid = ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.';
            if (!valid)
                throw new ArgumentException($"Invalid provider identifier '{providerId}'.", nameof(providerId));
        }
        if (normalized is "." or ".." || normalized.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException($"Invalid provider identifier '{providerId}'.", nameof(providerId));
        return normalized;
    }

    private sealed class ProviderLockHandle(SemaphoreSlim gate, FileStream lockFile) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await lockFile.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
