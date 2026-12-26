using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Dsh.Llm;

public sealed record ProviderFilePolicy(
    int ExpiresAfterSeconds = ProviderFilePolicy.DefaultExpiresAfterSeconds,
    int RefreshMarginSeconds = ProviderFilePolicy.DefaultRefreshMarginSeconds,
    int QuotaCleanupBatch = ProviderFilePolicy.DefaultQuotaCleanupBatch,
    int UploadConcurrency = ProviderFilePolicy.DefaultUploadConcurrency,
    int UploadTimeoutMs = ProviderFilePolicy.DefaultUploadTimeoutMs,
    int UploadMaxRetries = ProviderFilePolicy.DefaultUploadMaxRetries,
    int UploadRetryDelayMs = ProviderFilePolicy.DefaultUploadRetryDelayMs,
    string? OpenAiPurpose = "vision")
{
    public const int DefaultExpiresAfterSeconds = 7 * 24 * 60 * 60;
    public const int DefaultRefreshMarginSeconds = 60 * 60;
    public const int DefaultQuotaCleanupBatch = 100;
    public const int DefaultUploadConcurrency = 3;
    public const int DefaultUploadTimeoutMs = 20_000;
    public const int DefaultUploadMaxRetries = 2;
    public const int DefaultUploadRetryDelayMs = 500;
}

public sealed record ProviderFileConnection(
    string BaseUrl,
    FilesApiSpec Spec,
    LlmCredential Credential,
    IReadOnlyDictionary<string, string>? ExtraHeaders = null,
    HttpClient? HttpClient = null,
    AppIdentity? ClientIdentity = null);

public sealed record ProviderFileReference(ProviderUploadRecord Record, bool Uploaded);

public sealed class FileRequestBackoff
{
    internal readonly Lock Gate = new();
    public bool HasDecision { get; internal set; }
    public string? SkippedReason { get; internal set; }
}

public sealed class FileResolutionException(Exception innerException)
    : Exception("Files API could not resolve a request image.", innerException);

public sealed class UploadTimeoutException(string message) : Exception(message);

/** Scope-isolated durable `/v1/files` resolution with in-flight deduplication, quota reclamation, and timeout backoff. */
public sealed class ProviderFileStore
{
    private const string OwnedFilePrefix = "dsh-";
    private const string TimeoutMarker = "PROVIDER_FILES_API_TIMEOUT";
    private const int QuotaPageLimit = 1_000;

    private sealed class UploadBackoff
    {
        public long Interval;
        public long Remaining;
        public string Reason = "";
    }

    private sealed class SharedUpload
    {
        public readonly CancellationTokenSource Cancellation = new();
        public readonly Lock Gate = new();
        public readonly TaskCompletionSource<ProviderFileReference> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters;
        public bool Settled;
        public Action<string>? OnUploadTimeout;
        public Task<ProviderFileReference> Task => Completion.Task;
    }

    private sealed class QuotaRecoveryState
    {
        public Task<int>? InflightTask;
    }

    private readonly ProviderUploadIndex _index;
    private readonly Func<long> _nowMs;
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, UploadBackoff> _backoffs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SharedUpload> _inflight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QuotaRecoveryState> _quotaRecoveries = new(StringComparer.Ordinal);

    public ProviderFileStore(ProviderUploadIndex index, Func<long>? nowMs = null)
    {
        _index = index;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public async Task<ProviderFileReference> EnsureUploadedAsync(
        ImageAttachmentRef attachment,
        ReadOnlyMemory<byte> bytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken = default,
        FileRequestBackoff? requestBackoff = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length > ImageAttachments.MaxBytes)
        {
            throw new LlmException(new LlmFailure(
                $"Image exceeds the {ImageAttachments.MaxBytes / (1024 * 1024)} MiB per-image limit.",
                LlmFailureCodes.InvalidRequest));
        }

        using var client = CreateClient(connection, policy);
        var scope = ProviderUploadIndex.ComputeScope(client.RootUrl, connection.Credential);
        var variantId = ProviderUploadIndex.ComputeVariantId(connection.Spec, attachment);
        var normalizedAttachmentId = ProviderUploadIndex.NormalizeAttachmentDigest(attachment.AttachmentId);
        var marginMs = policy.RefreshMarginSeconds * 1_000L;
        var startedAt = _nowMs();

        var cached = await _index.GetAsync(scope, variantId, startedAt, marginMs, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
            return new ProviderFileReference(cached, Uploaded: false);

        requestBackoff ??= new FileRequestBackoff();
        string? skippedReason;
        lock (requestBackoff.Gate)
        {
            if (!requestBackoff.HasDecision)
            {
                lock (_stateGate)
                {
                    if (_backoffs.TryGetValue(scope, out var backoff) && backoff.Remaining > 0)
                    {
                        backoff.Remaining -= 1;
                        requestBackoff.SkippedReason = backoff.Reason;
                    }
                }
                requestBackoff.HasDecision = true;
            }
            skippedReason = requestBackoff.SkippedReason;
        }
        if (!string.IsNullOrEmpty(skippedReason))
        {
            throw new LlmException(new LlmFailure(
                $"Files API upload skipped after a timeout: {skippedReason}",
                LlmFailureCodes.FilesApiSkipped));
        }

        using var timeoutCts = policy.UploadTimeoutMs > 0
            ? new CancellationTokenSource(TimeSpan.FromMilliseconds(policy.UploadTimeoutMs))
            : null;
        using var linked = timeoutCts is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var waitToken = linked?.Token ?? cancellationToken;

        var inflightKey = $"{scope}\0{variantId}";
        var shared = AcquireSharedUpload(inflightKey, attachment, normalizedAttachmentId, variantId, bytes, connection, policy, scope, startedAt + policy.UploadTimeoutMs);
        return await WaitForSharedAsync(shared, waitToken, () => timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested).ConfigureAwait(false);
    }

    public Task InvalidateAsync(
        IReadOnlyList<(ImageAttachmentRef Attachment, string FileId)> generations,
        ProviderFileConnection connection,
        CancellationToken cancellationToken = default)
    {
        var rootUrl = ProviderFilesClient.VersionedRoot(connection.BaseUrl);
        var scope = ProviderUploadIndex.ComputeScope(rootUrl, connection.Credential);
        var pairs = generations
            .Select(generation => (ProviderUploadIndex.ComputeVariantId(connection.Spec, generation.Attachment), generation.FileId))
            .ToList();
        return _index.RemoveAsync(scope, pairs, cancellationToken);
    }

    public async Task<bool> ReleaseAsync(
        ImageAttachmentRef attachment,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken = default)
    {
        using var client = CreateClient(connection, policy);
        var scope = ProviderUploadIndex.ComputeScope(client.RootUrl, connection.Credential);
        var variantId = ProviderUploadIndex.ComputeVariantId(connection.Spec, attachment);
        var record = await _index.GetAsync(scope, variantId, _nowMs(), policy.RefreshMarginSeconds * 1_000L, cancellationToken)
            .ConfigureAwait(false);
        if (record is null)
            return false;
        await client.DeleteAsync(record.FileId, cancellationToken).ConfigureAwait(false);
        await _index.RemoveAsync(scope, [(variantId, record.FileId)], cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<int> ReclaimOldestOwnedAsync(
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        int count,
        CancellationToken cancellationToken = default)
    {
        if (count <= 0)
            return 0;
        using var client = CreateClient(connection, policy);
        string? after = null;
        var owned = new List<ProviderFileObject>();
        while (true)
        {
            var page = await client.ListAsync(after, QuotaPageLimit, cancellationToken).ConfigureAwait(false);
            foreach (var file in page.Data)
            {
                if (file.Filename.StartsWith(OwnedFilePrefix, StringComparison.Ordinal))
                    owned.Add(file);
            }
            owned.Sort(static (left, right) => left.CreatedAtSeconds.CompareTo(right.CreatedAtSeconds));
            if (owned.Count > count)
                owned.RemoveRange(count, owned.Count - count);
            if (!page.HasMore || string.IsNullOrEmpty(page.LastId) || page.LastId == after)
                break;
            after = page.LastId;
        }
        foreach (var file in owned)
            await client.DeleteAsync(file.Id, cancellationToken).ConfigureAwait(false);
        return owned.Count;
    }

    public async Task<int> ReleaseAllAsync(
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken = default)
    {
        var total = 0;
        while (true)
        {
            var deleted = await ReclaimOldestOwnedAsync(connection, policy, QuotaPageLimit, cancellationToken).ConfigureAwait(false);
            total += deleted;
            if (deleted < QuotaPageLimit)
                break;
        }
        var scope = ProviderUploadIndex.ComputeScope(ProviderFilesClient.VersionedRoot(connection.BaseUrl), connection.Credential);
        await _index.ClearAsync(scope, cancellationToken).ConfigureAwait(false);
        return total;
    }

    private SharedUpload AcquireSharedUpload(
        string inflightKey,
        ImageAttachmentRef attachment,
        string normalizedAttachmentId,
        string variantId,
        ReadOnlyMemory<byte> bytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        string scope,
        long retryUntilMs)
    {
        while (true)
        {
            if (_inflight.TryGetValue(inflightKey, out var existing))
            {
                if (!existing.Cancellation.IsCancellationRequested)
                    return existing;
                _inflight.TryRemove(KeyValuePair.Create(inflightKey, existing));
            }

            var created = new SharedUpload();
            if (!_inflight.TryAdd(inflightKey, created))
                continue;

            _ = RunUploadOnceAsync(inflightKey, created, attachment, normalizedAttachmentId, variantId, bytes, connection, policy, scope, retryUntilMs);
            return created;
        }
    }

    private async Task<ProviderFileReference> WaitForSharedAsync(SharedUpload shared, CancellationToken callerToken, Func<bool> isTimeout)
    {
        callerToken.ThrowIfCancellationRequested();
        lock (shared.Gate)
            shared.Waiters += 1;

        var released = false;
        void Release(bool cancelOnEmpty, bool timedOut)
        {
            lock (shared.Gate)
            {
                if (released)
                    return;
                released = true;
                shared.Waiters -= 1;
                if (timedOut)
                    shared.OnUploadTimeout?.Invoke(TimeoutMarker);
                if (cancelOnEmpty && shared.Waiters == 0 && !shared.Settled)
                    shared.Cancellation.Cancel();
            }
        }

        try
        {
            return await shared.Task.WaitAsync(callerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            Release(cancelOnEmpty: true, timedOut: isTimeout());
            throw;
        }
        finally
        {
            Release(cancelOnEmpty: false, timedOut: false);
        }
    }

    private async Task RunUploadOnceAsync(
        string inflightKey,
        SharedUpload shared,
        ImageAttachmentRef attachment,
        string normalizedAttachmentId,
        string variantId,
        ReadOnlyMemory<byte> bytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        string scope,
        long retryUntilMs)
    {
        try
        {
            var token = shared.Cancellation.Token;
            using var client = CreateClient(connection, policy);
            var candidate = await UploadWithRetriesAsync(client, shared, attachment, normalizedAttachmentId, variantId, bytes, connection, policy, scope, retryUntilMs, token)
                .ConfigureAwait(false);
            var commit = await _index.CommitAsync(candidate, _nowMs(), policy.RefreshMarginSeconds * 1_000L, CancellationToken.None)
                .ConfigureAwait(false);
            if (!commit.Accepted)
            {
                try
                {
                    await client.DeleteAsync(candidate.FileId, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Duplicate remote cleanup failures only affect quota and are reclaimed on demand.
                }
            }
            shared.Completion.TrySetResult(new ProviderFileReference(commit.Record, Uploaded: commit.Accepted));
        }
        catch (OperationCanceledException)
        {
            shared.Completion.TrySetCanceled(shared.Cancellation.Token);
        }
        catch (Exception error)
        {
            shared.Completion.TrySetException(error);
        }
        finally
        {
            lock (shared.Gate)
                shared.Settled = true;
            _inflight.TryRemove(KeyValuePair.Create(inflightKey, shared));
        }
    }

    private async Task<ProviderUploadRecord> UploadWithRetriesAsync(
        ProviderFilesClient client,
        SharedUpload shared,
        ImageAttachmentRef attachment,
        string normalizedAttachmentId,
        string variantId,
        ReadOnlyMemory<byte> bytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        string scope,
        long retryUntilMs,
        CancellationToken token)
    {
        var reclaimed = false;
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            UploadBackoff? previous;
            lock (_stateGate)
                previous = _backoffs.GetValueOrDefault(scope);

            shared.OnUploadTimeout = reason =>
            {
                lock (_stateGate)
                {
                    if (_backoffs.TryGetValue(scope, out var current) && !ReferenceEquals(current, previous))
                        return;
                    var interval = current is not null ? current.Interval * 2 : 1;
                    _backoffs[scope] = new UploadBackoff { Interval = interval, Remaining = interval, Reason = reason };
                }
            };

            ProviderFileObject remote;
            try
            {
                remote = await client.UploadAsync(bytes, attachment.MediaType, OwnedFilename(attachment, variantId), policy.ExpiresAfterSeconds, token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (attempt < policy.UploadMaxRetries)
            {
                shared.OnUploadTimeout = null;
                if (error is ProviderFilesException filesError && filesError.IsQuotaError)
                {
                    if (reclaimed || !await ReserveQuotaSlotAsync(scope, connection, policy, token).ConfigureAwait(false))
                        throw;
                    reclaimed = true;
                    continue;
                }
                if (error is ProviderFilesException rateLimit && rateLimit.Failure.Code == LlmFailureCodes.RateLimit)
                {
                    var waitMs = Math.Max(rateLimit.Failure.ProviderRetryAfterMs ?? 0L, policy.UploadRetryDelayMs);
                    if (waitMs >= retryUntilMs - _nowMs())
                        throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                    continue;
                }
                throw;
            }
            finally
            {
                shared.OnUploadTimeout = null;
            }

            if (remote.Bytes != bytes.Length)
            {
                throw new LlmException(new LlmFailure(
                    "Files API upload response size does not match submitted image.",
                    LlmFailureCodes.InvalidResponse));
            }
            if (!token.IsCancellationRequested)
            {
                lock (_stateGate)
                    _backoffs.Remove(scope);
            }
            var createdMs = remote.CreatedAtSeconds * 1_000L;
            var expiresMs = (remote.ExpiresAtSeconds ?? (remote.CreatedAtSeconds + policy.ExpiresAfterSeconds)) * 1_000L;
            return new ProviderUploadRecord(scope, normalizedAttachmentId, variantId, remote.Id, remote.Bytes, createdMs, expiresMs);
        }
    }

    private async Task<bool> ReserveQuotaSlotAsync(
        string scope,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken)
    {
        Task<int>? previous;
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateGate)
        {
            _quotaRecoveries.TryGetValue(scope, out var state);
            previous = state?.InflightTask;
            _quotaRecoveries[scope] = new QuotaRecoveryState { InflightTask = completion.Task };
        }

        var available = 0;
        try
        {
            available = previous is null ? 0 : await previous.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (available > 0)
            {
                available -= 1;
                return true;
            }
            var deleted = await ReclaimOldestOwnedAsync(connection, policy, policy.QuotaCleanupBatch, cancellationToken).ConfigureAwait(false);
            available = Math.Max(0, deleted - 1);
            return deleted > 0;
        }
        finally
        {
            completion.TrySetResult(available);
            lock (_stateGate)
            {
                if (_quotaRecoveries.TryGetValue(scope, out var current) && ReferenceEquals(current.InflightTask, completion.Task))
                    _quotaRecoveries.Remove(scope);
            }
        }
    }

    private static string OwnedFilename(ImageAttachmentRef attachment, string variantId)
    {
        var ext = attachment.MediaType switch
        {
            "image/png" => "png",
            "image/jpeg" => "jpeg",
            "image/webp" => "webp",
            "image/gif" => "gif",
            "image/avif" => "avif",
            _ => "bin",
        };
        var att = OffloadedImages.DigestPrefix(attachment.AttachmentId);
        var variant = OffloadedImages.DigestPrefix(variantId);
        return $"{OwnedFilePrefix}{att}-{variant}.{ext}";
    }

    private static ProviderFilesClient CreateClient(ProviderFileConnection connection, ProviderFilePolicy policy)
        => new(new ProviderFilesClientOptions(
            connection.BaseUrl,
            connection.Spec,
            connection.Credential,
            connection.ExtraHeaders,
            connection.HttpClient,
            connection.ClientIdentity,
            policy.OpenAiPurpose));
}

public sealed record ImageWireLocation(int MessageIndex, int ImageIndex);

/** Per-request `/v1/files` coordinator handling bounded concurrency, stale-id invalidation, and diagnostics. */
public sealed partial class ProviderRequestFiles(
    ProviderFileStore store,
    ProviderFileConnection connection,
    ProviderFilePolicy policy,
    CancellationToken signal,
    Action? onActivity = null)
{
    private sealed record UsedRequestFile(ImageAttachmentRef Attachment, string FileId, ImageWireLocation Location);

    private readonly List<UsedRequestFile> _used = [];
    private readonly FileRequestBackoff _backoff = new();
    private bool _retried;

    public void BeginAttempt() => _used.Clear();

    public async Task<Dictionary<string, string>> ResolveAllAsync(
        IReadOnlyList<ImageAttachmentRef> refs,
        Func<ImageAttachmentRef, ReadOnlyMemory<byte>> resolveBytes)
    {
        var ids = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        if (refs.Count == 0)
            return [];

        var cursor = -1;
        using var batch = CancellationTokenSource.CreateLinkedTokenSource(signal);
        Exception? failure = null;
        var workerCount = Math.Min(refs.Count, Math.Max(1, policy.UploadConcurrency));
        var workers = Enumerable.Range(0, workerCount).Select(async _ =>
        {
            while (true)
            {
                var index = Interlocked.Increment(ref cursor);
                if (index >= refs.Count || batch.IsCancellationRequested)
                    return;

                var attachment = refs[index];
                try
                {
                    var bytes = resolveBytes(attachment);
                    var reference = await store.EnsureUploadedAsync(attachment, bytes, connection, policy, batch.Token, _backoff)
                        .ConfigureAwait(false);
                    ids[attachment.AttachmentId] = reference.Record.FileId;
                    onActivity?.Invoke();
                }
                catch (OperationCanceledException) when (signal.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref failure, new FileResolutionException(error), null);
                    batch.Cancel();
                    return;
                }
            }
        });

        await Task.WhenAll(workers).ConfigureAwait(false);
        signal.ThrowIfCancellationRequested();
        if (failure is not null)
            throw failure;
        return new Dictionary<string, string>(ids, StringComparer.Ordinal);
    }

    public void Record(ImageAttachmentRef attachment, string fileId, ImageWireLocation location)
        => _used.Add(new UsedRequestFile(attachment, fileId, location));

    public async Task<bool> TryPrepareStaleRetryAsync(string providerDetail, CancellationToken cancellationToken)
    {
        if (_used.Count == 0 || !IsStaleFileIdError(providerDetail))
            return false;
        var unique = _used
            .GroupBy(item => $"{ProviderUploadIndex.ComputeVariantId(connection.Spec, item.Attachment)}\0{item.FileId}", StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        var exact = unique.Where(item => DetailNamesFileId(providerDetail, item.FileId)).ToList();
        var candidates = exact.Count > 0 ? exact : unique;
        await store.InvalidateAsync([.. candidates.Select(item => (item.Attachment, item.FileId))], connection, cancellationToken)
            .ConfigureAwait(false);
        if (_retried)
            return false;
        _retried = true;
        return true;
    }

    public string FormatImageErrorMessage(int status, string message, string detail)
    {
        if (status != 400 || _used.Count == 0 || !RejectedImagePattern().IsMatch(detail))
            return message;
        var exact = _used.FirstOrDefault(item => DetailNamesFileId(detail, item.FileId));
        var target = exact ?? (_used.Count == 1 ? _used[0] : null);
        if (target is not null)
            return $"Provider rejected image {Describe(target)}: {message}.";
        var candidates = _used
            .GroupBy(item => $"{item.Attachment.AttachmentId}\0{item.Location.MessageIndex}\0{item.Location.ImageIndex}", StringComparer.Ordinal)
            .Select(group => Describe(group.First()));
        return $"Provider rejected a request image: {message}. Candidate images: {string.Join("; ", candidates)}.";
    }

    private static string Describe(UsedRequestFile file)
    {
        var name = file.Attachment.Name ?? file.Attachment.AttachmentId;
        return $"\"{name}\" at message {file.Location.MessageIndex}, image {file.Location.ImageIndex} ({file.Attachment.MediaType}, {file.Attachment.Width}x{file.Attachment.Height}px)";
    }

    private static bool IsStaleFileIdError(string detail)
        => FileKeywordPattern().IsMatch(detail) && (FileMissingPattern().IsMatch(detail) || FileInvalidPattern().IsMatch(detail));

    private static bool DetailNamesFileId(string detail, string fileId)
    {
        var index = detail.IndexOf(fileId, StringComparison.Ordinal);
        while (index >= 0)
        {
            var beforeOk = index == 0 || !IsTokenChar(detail[index - 1]);
            var afterIndex = index + fileId.Length;
            var afterOk = afterIndex >= detail.Length || !IsTokenChar(detail[afterIndex]);
            if (beforeOk && afterOk)
                return true;
            index = detail.IndexOf(fileId, index + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static bool IsTokenChar(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '-';

    [GeneratedRegex("""\bfile(?:[_ -]?(?:id|api|not[_ -]?found|deleted|expired))?""", RegexOptions.IgnoreCase)]
    private static partial Regex FileKeywordPattern();

    [GeneratedRegex("""(?:expired|not[_ -]?found|deleted|do(?:es)? not exist|not created under (?:this|your) account)""", RegexOptions.IgnoreCase)]
    private static partial Regex FileMissingPattern();

    [GeneratedRegex("""(?:invalid.{0,20}file[_ -]?(?:id|api)|file[_ -]?(?:id|api).{0,20}invalid)""", RegexOptions.IgnoreCase)]
    private static partial Regex FileInvalidPattern();

    [GeneratedRegex("""(?:(?:unsupported|invalid|cannot read|failed to (?:decode|process)).{0,40}image|image.{0,40}(?:unsupported|invalid|cannot be decoded))""", RegexOptions.IgnoreCase)]
    private static partial Regex RejectedImagePattern();
}
