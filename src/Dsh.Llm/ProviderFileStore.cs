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
    string? OpenAiPurpose = ProviderFilesClient.DefaultOpenAiPurpose)
{
    public const int DefaultExpiresAfterSeconds = 7 * 24 * 60 * 60;
    public const int DefaultRefreshMarginSeconds = 60 * 60;
    public const int DefaultQuotaCleanupBatch = 100;
    public const int DefaultUploadConcurrency = 3;
    public const int DefaultUploadTimeoutMs = 600_000;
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

public sealed class FileRequestBackoff
{
    internal readonly Lock Gate = new();
    public bool HasDecision { get; internal set; }
    public string? SkippedReason { get; internal set; }
}

public sealed class FileResolutionException(Exception innerException)
    : Exception("Files API could not resolve a request image.", innerException);

/** Scope-isolated durable `/v1/files` resolution with in-flight deduplication, quota reclamation, and timeout backoff. */
public sealed class ProviderFileStore
{
    private const string OwnedFilePrefix = "dsh-";
    private const string TimeoutMarker = "PROVIDER_FILES_API_TIMEOUT";
    private const int QuotaPageLimit = 1_000;
    private const int MaxDeleteQuietTimeoutMs = 10_000;
    private const int BatchCommitChunkSize = 32;

    private sealed class UploadBackoff
    {
        public long Interval;
        public long Remaining;
        public string Reason = "";
    }

    private sealed class SharedUpload(string scope, UploadBackoff? previousBackoff, long deadlineMs)
    {
        public readonly CancellationTokenSource Cancellation = new();
        public readonly Lock Gate = new();
        public readonly string Scope = scope;
        public readonly UploadBackoff? PreviousBackoff = previousBackoff;
        public readonly long DeadlineMs = deadlineMs;
        public int Waiters;
        public bool Settled;
        public bool AbsoluteTimedOut;
        public bool TimeoutRecorded;
        public bool CancellationDisposed;
        public Task<ProviderUploadRecord>? Task;
        public TaskCompletionSource<ProviderUploadRecord>? CandidateReady;
        public TaskCompletionSource<ProviderUploadRecord>? CommitReady;
        public ProviderUploadRecord? DeferredCandidate;
        public bool CommitAbandoned;
        public bool DeferredSettling;

        public void TryDisposeCancellationLocked()
        {
            if (Settled && Waiters == 0 && !CancellationDisposed)
            {
                CancellationDisposed = true;
                Cancellation.Dispose();
            }
        }
    }

    private sealed class QuotaRecoveryState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int AvailableSlots;
    }

    private enum QuotaReservation
    {
        None,
        CachedSlot,
        FreshReclaim,
    }

    private readonly ProviderUploadIndex _index;
    private readonly Func<long> _nowMs;
    private readonly Lazy<HttpClient> _fallbackHttpClient = new(static () =>
        new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        });
    private readonly Lock _stateGate = new();
    private readonly Dictionary<string, UploadBackoff> _backoffs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SharedUpload> _inflight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, QuotaRecoveryState> _quotaRecoveries = new(StringComparer.Ordinal);

    public ProviderFileStore(ProviderUploadIndex index, Func<long>? nowMs = null)
    {
        _index = index;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public Task<ProviderUploadRecord> EnsureUploadedAsync(
        ImageAttachmentRef attachment,
        ReadOnlyMemory<byte> bytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken = default,
        FileRequestBackoff? requestBackoff = null)
        => EnsureUploadedAsync(attachment, () => bytes, connection, policy, cancellationToken, requestBackoff);

    public async Task<ProviderUploadRecord> EnsureUploadedAsync(
        ImageAttachmentRef attachment,
        Func<ReadOnlyMemory<byte>> resolveBytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken = default,
        FileRequestBackoff? requestBackoff = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ImageAttachments.EnsureWithinRequestLimit(attachment.Bytes, attachment.Name ?? attachment.AttachmentId);

        var rootUrl = Endpoint.VersionedRoot(connection.BaseUrl);
        var scope = ProviderUploadIndex.ComputeScope(rootUrl, connection.Credential);
        var variantId = ProviderUploadIndex.ComputeVariantId(connection.Spec, attachment);
        var normalizedAttachmentId = ProviderUploadIndex.NormalizeAttachmentDigest(attachment.AttachmentId);
        var marginMs = policy.RefreshMarginSeconds * 1_000L;
        var startedAt = _nowMs();

        var cached = await _index.GetAsync(scope, variantId, startedAt, marginMs, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
            return cached;

        var inflightKey = $"{scope}\0{variantId}";
        var (shared, _) = AcquireSharedUpload(
            inflightKey, attachment, normalizedAttachmentId, variantId, resolveBytes, connection, policy, scope, startedAt, requestBackoff, deferCommit: false);
        return await WaitForSharedAsync(shared, policy, cancellationToken).ConfigureAwait(false);
    }

    internal Task<Dictionary<string, ProviderUploadRecord>> LookupCachedBatchAsync(
        string scope,
        IReadOnlyCollection<string> variantIds,
        ProviderFilePolicy policy,
        CancellationToken cancellationToken)
        => _index.GetManyAsync(scope, variantIds, _nowMs(), policy.RefreshMarginSeconds * 1_000L, cancellationToken);

    internal async Task<Dictionary<string, string>> UploadBatchAsync(
        string scope,
        IReadOnlyList<(ImageAttachmentRef Attachment, string VariantId)> misses,
        Func<ImageAttachmentRef, ReadOnlyMemory<byte>> resolveBytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        FileRequestBackoff requestBackoff,
        CancellationToken signal)
    {
        var ids = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        using var pendingLock = new SemaphoreSlim(1, 1);
        var staged = new List<(string AttachmentId, string InflightKey, ProviderUploadRecord Candidate, SharedUpload Shared, TaskCompletionSource<ProviderUploadRecord> CommitTcs)>();

        async Task FlushCommitsAsync(bool onlyIfChunkFull)
        {
            List<(string AttachmentId, string InflightKey, ProviderUploadRecord Candidate, SharedUpload Shared, TaskCompletionSource<ProviderUploadRecord> CommitTcs)> batch;
            await pendingLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (staged.Count == 0 || (onlyIfChunkFull && staged.Count < BatchCommitChunkSize))
                    return;
                var takeCount = onlyIfChunkFull ? BatchCommitChunkSize : staged.Count;
                batch = staged.GetRange(0, takeCount);
                staged.RemoveRange(0, takeCount);
            }
            finally
            {
                pendingLock.Release();
            }

            try
            {
                var commits = await _index.CommitManyAsync(
                    [.. batch.Select(item => item.Candidate)],
                    _nowMs(),
                    policy.RefreshMarginSeconds * 1_000L,
                    CancellationToken.None).ConfigureAwait(false);

                using var deleteClient = commits.Any(commit => !commit.Accepted) ? CreateClient(connection, policy) : null;
                for (var i = 0; i < batch.Count; i++)
                {
                    var item = batch[i];
                    var commit = commits[i];
                    if (!commit.Accepted && deleteClient is not null)
                        await DeleteQuietlyAsync(deleteClient, item.Candidate.FileId, policy).ConfigureAwait(false);
                    ids[item.AttachmentId] = commit.Record.FileId;
                    item.CommitTcs.TrySetResult(commit.Record);
                    SettleShared(item.InflightKey, item.Shared);
                }
            }
            catch (Exception error)
            {
                using var cleanupClient = CreateClient(connection, policy);
                foreach (var item in batch)
                {
                    await DeleteQuietlyAsync(cleanupClient, item.Candidate.FileId, policy).ConfigureAwait(false);
                    item.CommitTcs.TrySetException(error);
                    SettleShared(item.InflightKey, item.Shared);
                }
                throw;
            }
        }

        var cursor = -1;
        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(signal);
        Exception? failure = null;
        var workerCount = Math.Min(misses.Count, Math.Max(1, policy.UploadConcurrency));
        var workers = Enumerable.Range(0, workerCount).Select(async _ =>
        {
            while (true)
            {
                var index = Interlocked.Increment(ref cursor);
                if (index >= misses.Count || batchCts.IsCancellationRequested)
                    return;

                var (attachment, variantId) = misses[index];
                try
                {
                    signal.ThrowIfCancellationRequested();

                    var inflightKey = $"{scope}\0{variantId}";
                    var normalizedAttachmentId = ProviderUploadIndex.NormalizeAttachmentDigest(attachment.AttachmentId);
                    var (shared, created) = AcquireSharedUpload(
                        inflightKey,
                        attachment,
                        normalizedAttachmentId,
                        variantId,
                        () => resolveBytes(attachment),
                        connection,
                        policy,
                        scope,
                        _nowMs(),
                        requestBackoff,
                        deferCommit: true);
                    if (!created)
                    {
                        var record = await WaitForSharedAsync(shared, policy, batchCts.Token).ConfigureAwait(false);
                        ids[attachment.AttachmentId] = record.FileId;
                        continue;
                    }

                    var candidateReady = shared.CandidateReady!;
                    var commitTcs = shared.CommitReady!;
                    var shouldFlushChunk = false;
                    try
                    {
                        var candidate = await WaitForCandidateAsync(shared, candidateReady.Task, policy, batchCts.Token).ConfigureAwait(false);
                        await pendingLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            staged.Add((attachment.AttachmentId, inflightKey, candidate, shared, commitTcs));
                            shouldFlushChunk = staged.Count >= BatchCommitChunkSize;
                        }
                        finally
                        {
                            pendingLock.Release();
                        }
                    }
                    catch
                    {
                        await AbandonDeferredCandidateAsync(inflightKey, shared, connection, policy).ConfigureAwait(false);
                        throw;
                    }
                    if (shouldFlushChunk)
                        await FlushCommitsAsync(onlyIfChunkFull: true).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (signal.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref failure, new FileResolutionException(error), null);
                    batchCts.Cancel();
                    return;
                }
            }
        });

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            await FlushCommitsAsync(onlyIfChunkFull: false).ConfigureAwait(false);
        }

        signal.ThrowIfCancellationRequested();
        if (failure is not null)
            throw failure;
        return new Dictionary<string, string>(ids, StringComparer.Ordinal);
    }

    private void ThrowIfBackedOff(string scope, FileRequestBackoff? requestBackoff)
    {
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
    }

    public Task InvalidateAsync(
        IReadOnlyList<(ImageAttachmentRef Attachment, string FileId)> generations,
        ProviderFileConnection connection,
        CancellationToken cancellationToken = default)
    {
        var rootUrl = Endpoint.VersionedRoot(connection.BaseUrl);
        var scope = ProviderUploadIndex.ComputeScope(rootUrl, connection.Credential);
        var pairs = generations
            .Select(generation => (ProviderUploadIndex.ComputeVariantId(connection.Spec, generation.Attachment), generation.FileId))
            .ToList();
        return _index.RemoveAsync(scope, pairs, cancellationToken);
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
        var order = connection.Spec == FilesApiSpec.OpenAi ? "asc" : null;
        var owned = new List<ProviderFileObject>();
        while (true)
        {
            var page = await client.ListAsync(after, QuotaPageLimit, order, cancellationToken).ConfigureAwait(false);
            foreach (var file in page.Data)
            {
                if (!file.Filename.StartsWith(OwnedFilePrefix, StringComparison.Ordinal))
                    continue;
                owned.Add(file);
                if (order is not null && owned.Count >= count)
                    break;
            }
            if ((order is not null && owned.Count >= count)
                || !page.HasMore
                || string.IsNullOrEmpty(page.LastId)
                || page.LastId == after)
                break;
            after = page.LastId;
        }
        if (order is null && owned.Count > count)
        {
            owned.Sort(static (left, right) => left.CreatedAtSeconds.CompareTo(right.CreatedAtSeconds));
            owned.RemoveRange(count, owned.Count - count);
        }
        var deletedCount = 0;
        var pruneIndexIds = new List<string>(owned.Count);
        try
        {
            foreach (var file in owned)
            {
                try
                {
                    await client.DeleteAsync(file.Id, cancellationToken).ConfigureAwait(false);
                    deletedCount += 1;
                    pruneIndexIds.Add(file.Id);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (ProviderFilesException error) when (error.Failure.Status == 404)
                {
                    // File already expired or was removed by another process; prune stale local index entries cleanly.
                    pruneIndexIds.Add(file.Id);
                }
                catch (Exception)
                {
                    // Continue deleting remaining owned files so one failed deletion cannot abort quota recovery.
                }
            }
        }
        finally
        {
            if (pruneIndexIds.Count > 0)
                await _index.RemoveByFileIdsAsync(pruneIndexIds, CancellationToken.None).ConfigureAwait(false);
        }
        return deletedCount;
    }

    private SharedUpload? TryAcquireExistingInflight(string inflightKey, ProviderFilePolicy policy)
    {
        if (!_inflight.TryGetValue(inflightKey, out var existing))
            return null;
        var now = _nowMs();
        lock (existing.Gate)
        {
            if (!existing.Settled
                && !existing.CommitAbandoned
                && !existing.DeferredSettling
                && !existing.CancellationDisposed
                && !existing.Cancellation.IsCancellationRequested
                && (policy.UploadTimeoutMs <= 0 || now < existing.DeadlineMs))
            {
                existing.Waiters += 1;
                return existing;
            }
        }
        _inflight.TryRemove(KeyValuePair.Create(inflightKey, existing));
        return null;
    }

    private (SharedUpload Shared, bool Created) AcquireSharedUpload(
        string inflightKey,
        ImageAttachmentRef attachment,
        string normalizedAttachmentId,
        string variantId,
        Func<ReadOnlyMemory<byte>> resolveBytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        string scope,
        long startedAt,
        FileRequestBackoff? requestBackoff,
        bool deferCommit)
    {
        var deadlineMs = policy.UploadTimeoutMs > 0 ? startedAt + policy.UploadTimeoutMs : long.MaxValue;
        while (true)
        {
            if (TryAcquireExistingInflight(inflightKey, policy) is { } existing)
                return (existing, false);

            UploadBackoff? previous;
            lock (_stateGate)
                previous = _backoffs.GetValueOrDefault(scope);

            var created = new SharedUpload(scope, previous, deadlineMs);
            CancellationToken uploadToken;
            TaskCompletionSource<ProviderUploadRecord>? candidateTcs = null;
            TaskCompletionSource<ProviderUploadRecord>? uploadTcs = null;
            lock (created.Gate)
            {
                if (!_inflight.TryAdd(inflightKey, created))
                {
                    created.Cancellation.Dispose();
                    continue;
                }
                try
                {
                    ThrowIfBackedOff(scope, requestBackoff);
                }
                catch
                {
                    created.Settled = true;
                    created.DeferredSettling = true;
                    created.CancellationDisposed = true;
                    created.Cancellation.Dispose();
                    _inflight.TryRemove(KeyValuePair.Create(inflightKey, created));
                    throw;
                }
                if (policy.UploadTimeoutMs > 0)
                    created.Cancellation.CancelAfter(TimeSpan.FromMilliseconds(policy.UploadTimeoutMs));
                created.Waiters = 1;
                uploadToken = created.Cancellation.Token;
                if (deferCommit)
                {
                    var commitTcs = new TaskCompletionSource<ProviderUploadRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
                    candidateTcs = new TaskCompletionSource<ProviderUploadRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
                    created.CandidateReady = candidateTcs;
                    created.CommitReady = commitTcs;
                    created.Task = commitTcs.Task;
                }
                else
                {
                    uploadTcs = new TaskCompletionSource<ProviderUploadRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
                    created.Task = uploadTcs.Task;
                }
            }
            if (deferCommit)
                _ = RunDeferredCandidateAsync(inflightKey, created, candidateTcs!, attachment, normalizedAttachmentId, variantId, resolveBytes, connection, policy, scope, deadlineMs, uploadToken);
            else
                _ = RunUploadOnceAsync(inflightKey, created, uploadTcs!, attachment, normalizedAttachmentId, variantId, resolveBytes, connection, policy, scope, deadlineMs, uploadToken);
            return (created, true);
        }
    }

    private async Task<ProviderUploadRecord> WaitForSharedAsync(SharedUpload shared, ProviderFilePolicy policy, CancellationToken userToken)
    {
        var remainingMs = policy.UploadTimeoutMs > 0 ? Math.Max(1L, shared.DeadlineMs - _nowMs()) : 0L;
        using var timeoutCts = remainingMs > 0 ? new CancellationTokenSource(TimeSpan.FromMilliseconds(remainingMs)) : null;
        using var linked = timeoutCts is null ? null : CancellationTokenSource.CreateLinkedTokenSource(userToken, timeoutCts.Token);
        var waitToken = linked?.Token ?? userToken;
        return await WaitOnSharedTaskLocked(shared, shared.Task!, waitToken, userToken, timeoutCts, cancelOnEmptyOnAbort: true).ConfigureAwait(false);
    }

    private async Task<ProviderUploadRecord> WaitForCandidateAsync(
        SharedUpload shared,
        Task<ProviderUploadRecord> candidateTask,
        ProviderFilePolicy policy,
        CancellationToken userToken)
    {
        var remainingMs = policy.UploadTimeoutMs > 0 ? Math.Max(1L, shared.DeadlineMs - _nowMs()) : 0L;
        using var timeoutCts = remainingMs > 0 ? new CancellationTokenSource(TimeSpan.FromMilliseconds(remainingMs)) : null;
        using var linked = timeoutCts is null ? null : CancellationTokenSource.CreateLinkedTokenSource(userToken, timeoutCts.Token);
        var waitToken = linked?.Token ?? userToken;
        return await WaitOnSharedTaskLocked(shared, candidateTask, waitToken, userToken, timeoutCts, cancelOnEmptyOnAbort: true).ConfigureAwait(false);
    }

    private async Task<ProviderUploadRecord> WaitOnSharedTaskLocked(
        SharedUpload shared,
        Task<ProviderUploadRecord> task,
        CancellationToken waitToken,
        CancellationToken userToken,
        CancellationTokenSource? timeoutCts,
        bool cancelOnEmptyOnAbort)
    {
        var released = false;
        void Release(bool cancelOnEmpty, bool timedOut)
        {
            lock (shared.Gate)
            {
                if (released)
                    return;
                released = true;
                shared.Waiters -= 1;
                if (timedOut && !shared.TimeoutRecorded)
                {
                    shared.TimeoutRecorded = true;
                    RecordTimeoutBackoff(shared.Scope, shared.PreviousBackoff, TimeoutMarker);
                }
                if (cancelOnEmpty && shared.Waiters == 0 && !shared.Settled && !shared.CancellationDisposed)
                    shared.Cancellation.Cancel();
                shared.TryDisposeCancellationLocked();
            }
        }

        try
        {
            waitToken.ThrowIfCancellationRequested();
            return await task.WaitAsync(waitToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!userToken.IsCancellationRequested)
        {
            var timedOut = timeoutCts is { IsCancellationRequested: true } || shared.AbsoluteTimedOut || shared.Cancellation.IsCancellationRequested;
            Release(cancelOnEmpty: cancelOnEmptyOnAbort, timedOut: timedOut);
            throw;
        }
        catch (OperationCanceledException)
        {
            Release(cancelOnEmpty: cancelOnEmptyOnAbort, timedOut: false);
            throw;
        }
        finally
        {
            Release(cancelOnEmpty: false, timedOut: false);
        }
    }

    private void RecordTimeoutBackoff(string scope, UploadBackoff? previous, string reason)
    {
        lock (_stateGate)
        {
            if (_backoffs.TryGetValue(scope, out var current) && !ReferenceEquals(current, previous))
                return;
            var interval = current is not null ? current.Interval * 2 : 1;
            _backoffs[scope] = new UploadBackoff { Interval = interval, Remaining = interval, Reason = reason };
        }
    }

    private void SettleShared(string inflightKey, SharedUpload shared)
    {
        lock (shared.Gate)
        {
            shared.Settled = true;
            shared.DeferredSettling = true;
            shared.TryDisposeCancellationLocked();
        }
        _inflight.TryRemove(KeyValuePair.Create(inflightKey, shared));
    }

    private async Task RunDeferredCandidateAsync(
        string inflightKey,
        SharedUpload shared,
        TaskCompletionSource<ProviderUploadRecord> candidateTcs,
        ImageAttachmentRef attachment,
        string normalizedAttachmentId,
        string variantId,
        Func<ReadOnlyMemory<byte>> resolveBytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        string scope,
        long retryUntilMs,
        CancellationToken token)
    {
        try
        {
            var bytes = resolveBytes();
            ImageAttachments.EnsureWithinRequestLimit(bytes.Length, attachment.Name ?? attachment.AttachmentId);
            using var client = CreateClient(connection, policy);
            var candidate = await UploadWithRetriesAsync(client, attachment, normalizedAttachmentId, variantId, bytes, connection, policy, scope, retryUntilMs, token)
                .ConfigureAwait(false);
            bool handedOff;
            lock (shared.Gate)
            {
                if (!shared.CommitAbandoned)
                {
                    shared.DeferredCandidate = candidate;
                    candidateTcs.TrySetResult(candidate);
                    handedOff = true;
                }
                else
                {
                    handedOff = false;
                }
            }
            if (handedOff)
                return;
            await SettleDeferredCandidateAsync(inflightKey, shared, candidate, connection, policy, client).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (shared.Gate)
                shared.AbsoluteTimedOut = true;
            FailDeferredCandidate(inflightKey, shared, error: null);
        }
        catch (Exception error)
        {
            FailDeferredCandidate(inflightKey, shared, error);
        }
    }

    private async Task AbandonDeferredCandidateAsync(
        string inflightKey,
        SharedUpload shared,
        ProviderFileConnection connection,
        ProviderFilePolicy policy)
    {
        ProviderUploadRecord? candidateToSettle = null;
        lock (shared.Gate)
        {
            shared.CommitAbandoned = true;
            if (!shared.DeferredSettling)
                candidateToSettle = shared.DeferredCandidate;
        }
        if (candidateToSettle is null)
            return;
        await SettleDeferredCandidateAsync(inflightKey, shared, candidateToSettle, connection, policy).ConfigureAwait(false);
    }

    private async Task SettleDeferredCandidateAsync(
        string inflightKey,
        SharedUpload shared,
        ProviderUploadRecord candidate,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        ProviderFilesClient? existingClient = null)
    {
        var candidateTcs = shared.CandidateReady!;
        var commitTcs = shared.CommitReady!;
        bool hasWaiters;
        lock (shared.Gate)
        {
            if (shared.DeferredSettling)
                return;
            shared.DeferredSettling = true;
            hasWaiters = shared.Waiters > 0;
        }

        var ownsClient = existingClient is null;
        var client = existingClient ?? CreateClient(connection, policy);
        try
        {
            if (!hasWaiters)
            {
                await DeleteQuietlyAsync(client, candidate.FileId, policy).ConfigureAwait(false);
                candidateTcs.TrySetCanceled();
                commitTcs.TrySetCanceled();
                return;
            }

            try
            {
                var commit = await _index.CommitAsync(candidate, _nowMs(), policy.RefreshMarginSeconds * 1_000L, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!commit.Accepted)
                    await DeleteQuietlyAsync(client, candidate.FileId, policy).ConfigureAwait(false);
                candidateTcs.TrySetResult(commit.Record);
                commitTcs.TrySetResult(commit.Record);
            }
            catch (Exception error)
            {
                await DeleteQuietlyAsync(client, candidate.FileId, policy).ConfigureAwait(false);
                candidateTcs.TrySetException(error);
                commitTcs.TrySetException(error);
            }
        }
        finally
        {
            if (ownsClient)
                client.Dispose();
            SettleShared(inflightKey, shared);
        }
    }

    private void FailDeferredCandidate(string inflightKey, SharedUpload shared, Exception? error)
    {
        lock (shared.Gate)
        {
            if (shared.DeferredSettling)
                return;
            shared.DeferredSettling = true;
        }
        var candidateTcs = shared.CandidateReady!;
        var commitTcs = shared.CommitReady!;
        if (error is null)
        {
            candidateTcs.TrySetCanceled();
            commitTcs.TrySetCanceled();
        }
        else
        {
            candidateTcs.TrySetException(error);
            commitTcs.TrySetException(error);
        }
        SettleShared(inflightKey, shared);
    }

    private async Task RunUploadOnceAsync(
        string inflightKey,
        SharedUpload shared,
        TaskCompletionSource<ProviderUploadRecord> uploadTcs,
        ImageAttachmentRef attachment,
        string normalizedAttachmentId,
        string variantId,
        Func<ReadOnlyMemory<byte>> resolveBytes,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        string scope,
        long retryUntilMs,
        CancellationToken token)
    {
        try
        {
            var bytes = resolveBytes();
            ImageAttachments.EnsureWithinRequestLimit(bytes.Length, attachment.Name ?? attachment.AttachmentId);
            using var client = CreateClient(connection, policy);
            var candidate = await UploadWithRetriesAsync(client, attachment, normalizedAttachmentId, variantId, bytes, connection, policy, scope, retryUntilMs, token)
                .ConfigureAwait(false);
            UploadIndexCommit commit;
            try
            {
                commit = await _index.CommitAsync(candidate, _nowMs(), policy.RefreshMarginSeconds * 1_000L, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
                await DeleteQuietlyAsync(client, candidate.FileId, policy).ConfigureAwait(false);
                throw;
            }
            if (!commit.Accepted)
                await DeleteQuietlyAsync(client, candidate.FileId, policy).ConfigureAwait(false);
            SettleShared(inflightKey, shared);
            uploadTcs.TrySetResult(commit.Record);
        }
        catch (OperationCanceledException)
        {
            lock (shared.Gate)
                shared.AbsoluteTimedOut = true;
            SettleShared(inflightKey, shared);
            uploadTcs.TrySetCanceled();
        }
        catch (Exception error)
        {
            SettleShared(inflightKey, shared);
            uploadTcs.TrySetException(error);
        }
    }

    private static async Task DeleteQuietlyAsync(ProviderFilesClient client, string fileId, ProviderFilePolicy policy)
    {
        var timeoutMs = policy.UploadTimeoutMs > 0 ? Math.Min(MaxDeleteQuietTimeoutMs, policy.UploadTimeoutMs) : MaxDeleteQuietTimeoutMs;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            await client.DeleteAsync(fileId, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Cleanup failures only affect remote quota and are reclaimed on demand.
        }
    }

    private async Task<ProviderUploadRecord> UploadWithRetriesAsync(
        ProviderFilesClient client,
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
        var reclaimedFresh = false;
        var usedCachedSlot = false;
        var transientAttempts = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ProviderFileObject remote;
            try
            {
                remote = await client.UploadAsync(bytes, attachment.MediaType, OwnedFilename(attachment, variantId), policy.ExpiresAfterSeconds, token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                if (error is ProviderFilesException filesError && filesError.IsQuotaError)
                {
                    if (!reclaimedFresh)
                    {
                        var reservation = await ReserveQuotaSlotAsync(scope, connection, policy, forceFresh: usedCachedSlot, token).ConfigureAwait(false);
                        if (reservation == QuotaReservation.CachedSlot)
                        {
                            usedCachedSlot = true;
                            continue;
                        }
                        if (reservation == QuotaReservation.FreshReclaim)
                        {
                            reclaimedFresh = true;
                            continue;
                        }
                    }
                    throw new LlmException(new LlmFailure(
                        filesError.Failure.Message,
                        LlmFailureCodes.Quota,
                        filesError.Failure.Status,
                        filesError.Failure.ProviderRetryAfterMs), filesError);
                }
                if (error is LlmException { Failure.Code: LlmFailureCodes.RateLimit or LlmFailureCodes.Server or LlmFailureCodes.Transport or LlmFailureCodes.Timeout or LlmFailureCodes.InvalidResponse } retryable
                    && transientAttempts < policy.UploadMaxRetries)
                {
                    var waitMs = Math.Max(retryable.Failure.ProviderRetryAfterMs ?? 0L, policy.UploadRetryDelayMs);
                    if (policy.UploadTimeoutMs > 0 && waitMs >= retryUntilMs - _nowMs())
                        throw;
                    transientAttempts += 1;
                    await Task.Delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                    continue;
                }
                throw;
            }

            if (remote.Bytes != bytes.Length)
            {
                await DeleteQuietlyAsync(client, remote.Id, policy).ConfigureAwait(false);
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

    private async Task<QuotaReservation> ReserveQuotaSlotAsync(
        string scope,
        ProviderFileConnection connection,
        ProviderFilePolicy policy,
        bool forceFresh,
        CancellationToken cancellationToken)
    {
        QuotaRecoveryState state;
        lock (_stateGate)
        {
            if (!_quotaRecoveries.TryGetValue(scope, out state!))
            {
                state = new QuotaRecoveryState();
                _quotaRecoveries[scope] = state;
            }
        }

        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceFresh && state.AvailableSlots > 0)
            {
                state.AvailableSlots -= 1;
                return QuotaReservation.CachedSlot;
            }
            state.AvailableSlots = 0;
            var deleted = await ReclaimOldestOwnedAsync(connection, policy, policy.QuotaCleanupBatch, cancellationToken).ConfigureAwait(false);
            if (deleted <= 0)
                return QuotaReservation.None;
            state.AvailableSlots = deleted - 1;
            return QuotaReservation.FreshReclaim;
        }
        finally
        {
            state.Gate.Release();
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

    private ProviderFilesClient CreateClient(ProviderFileConnection connection, ProviderFilePolicy policy)
        => new(new ProviderFilesClientOptions(
            connection.BaseUrl,
            connection.Spec,
            connection.Credential,
            connection.ExtraHeaders,
            connection.HttpClient ?? _fallbackHttpClient.Value,
            connection.ClientIdentity,
            policy.OpenAiPurpose));
}

public sealed record ImageWireLocation(int MessageIndex, int ImageIndex);

/** Per-request `/v1/files` coordinator handling bounded concurrency, stale-id invalidation, and diagnostics. */
public sealed partial class ProviderRequestFiles(
    ProviderFileStore store,
    ProviderFileConnection connection,
    ProviderFilePolicy policy,
    CancellationToken signal)
{
    private sealed record UsedRequestFile(ImageAttachmentRef Attachment, string FileId, ImageWireLocation Location);

    private readonly List<UsedRequestFile> _used = [];
    private readonly FileRequestBackoff _backoff = new();
    private readonly HashSet<string> _cachedAttachmentIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidatedVariants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidatedCachedVariants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invalidatedFreshVariants = new(StringComparer.Ordinal);
    private bool _usedUnstructuredStaleFallback;

    public void BeginAttempt()
    {
        _used.Clear();
        _cachedAttachmentIds.Clear();
    }

    public async Task<Dictionary<string, string>> ResolveAllAsync(
        IReadOnlyList<ImageAttachmentRef> refs,
        Func<ImageAttachmentRef, ReadOnlyMemory<byte>> resolveBytes)
    {
        if (refs.Count == 0)
            return [];

        var rootUrl = Endpoint.VersionedRoot(connection.BaseUrl);
        var scope = ProviderUploadIndex.ComputeScope(rootUrl, connection.Credential);
        var unique = new List<(ImageAttachmentRef Attachment, string VariantId)>(refs.Count);
        var seenAttachments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attachment in refs)
        {
            if (seenAttachments.Add(attachment.AttachmentId))
                unique.Add((attachment, ProviderUploadIndex.ComputeVariantId(connection.Spec, attachment)));
        }

        foreach (var (attachment, _) in unique)
            ImageAttachments.EnsureWithinRequestLimit(attachment.Bytes, attachment.Name ?? attachment.AttachmentId);

        var hits = await store.LookupCachedBatchAsync(
            scope,
            [.. unique.Select(item => item.VariantId)],
            policy,
            signal).ConfigureAwait(false);

        var ids = new Dictionary<string, string>(unique.Count, StringComparer.Ordinal);
        var misses = new List<(ImageAttachmentRef Attachment, string VariantId)>(unique.Count);
        foreach (var item in unique)
        {
            if (hits.TryGetValue(item.VariantId, out var cached))
            {
                ids[item.Attachment.AttachmentId] = cached.FileId;
                _cachedAttachmentIds.Add(item.Attachment.AttachmentId);
            }
            else
                misses.Add(item);
        }
        if (misses.Count == 0)
            return ids;

        var uploaded = await store.UploadBatchAsync(
            scope,
            misses,
            resolveBytes,
            connection,
            policy,
            _backoff,
            signal).ConfigureAwait(false);
        foreach (var (attachmentId, fileId) in uploaded)
            ids[attachmentId] = fileId;
        return ids;
    }

    public void Record(ImageAttachmentRef attachment, string fileId, ImageWireLocation location)
        => _used.Add(new UsedRequestFile(attachment, fileId, location));

    public Task<bool> TryPrepareStaleRetryAsync(string providerDetail, CancellationToken cancellationToken)
        => TryPrepareStaleRetryAsync(status: 0, providerDetail, cancellationToken);

    public async Task<bool> TryPrepareStaleRetryAsync(int status, string providerDetail, CancellationToken cancellationToken)
    {
        if (_used.Count == 0)
            return false;

        var staleByDetail = IsStaleFileIdError(providerDetail);
        var hasRetryHistory = _invalidatedCachedVariants.Count > 0 || _invalidatedFreshVariants.Count > 0;
        var emptyOrUnstructuredFallback = !staleByDetail
            && !_usedUnstructuredStaleFallback
            && (_cachedAttachmentIds.Count > 0 || hasRetryHistory)
            && string.IsNullOrWhiteSpace(providerDetail)
            && status is 404 or 410;
        if (!staleByDetail && !emptyOrUnstructuredFallback)
            return false;

        var unique = _used
            .Select(item =>
            {
                var variantId = ProviderUploadIndex.ComputeVariantId(connection.Spec, item.Attachment);
                var fromCache = _cachedAttachmentIds.Contains(item.Attachment.AttachmentId);
                return (Item: item, VariantId: variantId, FromCache: fromCache, Key: $"{variantId}\0{item.FileId}");
            })
            .GroupBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(group => group.First())
            .Where(entry => !_invalidatedVariants.Contains(entry.Key)
                && (entry.FromCache
                    ? !_invalidatedCachedVariants.Contains(entry.VariantId)
                    : !_invalidatedFreshVariants.Contains(entry.VariantId)))
            .ToList();
        if (unique.Count == 0)
            return false;

        List<(UsedRequestFile Item, string VariantId, bool FromCache, string Key)> candidates;
        if (staleByDetail)
        {
            var exact = unique.Where(entry => DetailNamesFileId(providerDetail, entry.Item.FileId)).ToList();
            candidates = exact.Count > 0 ? exact : unique;
        }
        else
        {
            var cached = unique.Where(entry => entry.FromCache).ToList();
            candidates = cached.Count > 0 ? cached : unique;
            _usedUnstructuredStaleFallback = true;
        }
        foreach (var entry in candidates)
        {
            _invalidatedVariants.Add(entry.Key);
            (entry.FromCache ? _invalidatedCachedVariants : _invalidatedFreshVariants).Add(entry.VariantId);
        }

        await store.InvalidateAsync([.. candidates.Select(entry => (entry.Item.Attachment, entry.Item.FileId))], connection, cancellationToken)
            .ConfigureAwait(false);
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
