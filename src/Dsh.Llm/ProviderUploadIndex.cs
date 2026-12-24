using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dsh.Llm;

public sealed record ProviderUploadRecord(
    string Scope,
    string AttachmentId,
    string VariantId,
    string FileId,
    long Bytes,
    long CreatedAtMs,
    long ExpiresAtMs);

public sealed record UploadIndexCommit(ProviderUploadRecord Record, bool Accepted);

/** Durable v3 attachment-to-file-id index shared across processes under a private file lock, plus optional in-memory mode. */
public sealed class ProviderUploadIndex
{
    public const int FormatVersion = 3;
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);
    private static readonly Lock PathStatesGate = new();
    private static readonly Dictionary<string, WeakReference<PathIndexState>> PathStates = new(StringComparer.Ordinal);

    private sealed class PathIndexState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public bool Loaded;
        public long LastWriteUtcTicks;
        public long Length;
        public FrozenDictionary<string, ProviderUploadRecord>? Lookup;

        public void SetSnapshot(long lastWriteUtcTicks, long length, IReadOnlyList<ProviderUploadRecord> records)
        {
            var dict = new Dictionary<string, ProviderUploadRecord>(records.Count, StringComparer.Ordinal);
            foreach (var record in records)
                dict[$"{record.Scope}\0{record.VariantId}"] = record;
            Lookup = dict.ToFrozenDictionary(StringComparer.Ordinal);
            LastWriteUtcTicks = lastWriteUtcTicks;
            Length = length;
            Loaded = true;
        }

        public void Clear()
        {
            Lookup = null;
            LastWriteUtcTicks = 0;
            Length = 0;
            Loaded = false;
        }
    }

    private readonly SemaphoreSlim _memoryGate = new(1, 1);
    private readonly List<ProviderUploadRecord> _memoryRecords = [];
    private readonly PathIndexState? _pathState;

    public string? IndexPath { get; }

    private ProviderUploadIndex(string? path)
    {
        IndexPath = path is null ? null : System.IO.Path.GetFullPath(path);
        if (IndexPath is not null)
            _pathState = AcquirePathState(IndexPath);
    }

    private static PathIndexState AcquirePathState(string fullPath)
    {
        lock (PathStatesGate)
        {
            if (PathStates.TryGetValue(fullPath, out var existingRef) && existingRef.TryGetTarget(out var existing))
                return existing;
            if (PathStates.Count > 32)
            {
                foreach (var key in PathStates.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray())
                    PathStates.Remove(key);
            }
            var created = new PathIndexState();
            PathStates[fullPath] = new WeakReference<PathIndexState>(created);
            return created;
        }
    }

    public static ProviderUploadIndex ForFile(string path) => new(path);

    public static ProviderUploadIndex CreateInMemory() => new(null);

    public static string ComputeScope(string rootUrl, LlmCredential credential)
    {
        var (name, value) = credential.Header();
        var builder = new StringBuilder();
        builder.Append(rootUrl.TrimEnd('/'));
        builder.Append('\0');
        builder.Append(name.ToLowerInvariant());
        builder.Append('=');
        builder.Append(value);
        if (credential.ExtraHeaders is { Count: > 0 } extra)
        {
            foreach (var (headerName, headerValue) in extra.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append('\0');
                builder.Append(headerName.ToLowerInvariant());
                builder.Append('=');
                builder.Append(headerValue);
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    public static string ComputeVariantId(FilesApiSpec spec, ImageAttachmentRef attachment)
    {
        var normalizedAttachmentId = NormalizeAttachmentDigest(attachment.AttachmentId);
        var identity = string.Create(
            CultureInfo.InvariantCulture,
            $"{spec}\0{normalizedAttachmentId}\0{attachment.MediaType}\0{attachment.Bytes}\0{attachment.Width}\0{attachment.Height}");
        return $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))}";
    }

    public static string NormalizeAttachmentDigest(string attachmentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        var trimmed = attachmentId.Trim();
        var raw = trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? trimmed["sha256:".Length..]
            : trimmed;
        if (raw.Length == 0 || raw.Any(char.IsWhiteSpace))
            throw new ArgumentException("AttachmentId must not be empty or contain whitespace.", nameof(attachmentId));
        return IsHex64IgnoreCase(raw)
            ? $"sha256:{raw.ToLowerInvariant()}"
            : $"sha256:{raw}";
    }

    public async Task<ProviderUploadRecord?> GetAsync(
        string scope,
        string variantId,
        long nowMs,
        long refreshMarginMs,
        CancellationToken cancellationToken = default)
    {
        var batch = await GetManyAsync(scope, [variantId], nowMs, refreshMarginMs, cancellationToken).ConfigureAwait(false);
        return batch.GetValueOrDefault(variantId);
    }

    public async Task<Dictionary<string, ProviderUploadRecord>> GetManyAsync(
        string scope,
        IReadOnlyCollection<string> variantIds,
        long nowMs,
        long refreshMarginMs,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, ProviderUploadRecord>(StringComparer.Ordinal);
        if (variantIds.Count == 0)
            return result;

        if (IndexPath is null)
        {
            var wanted = variantIds as HashSet<string> ?? [.. variantIds];
            await _memoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var candidate in _memoryRecords)
                {
                    if (string.Equals(candidate.Scope, scope, StringComparison.Ordinal)
                        && wanted.Contains(candidate.VariantId)
                        && IsReusable(candidate, nowMs, refreshMarginMs))
                    {
                        result[candidate.VariantId] = candidate;
                    }
                }
                return result;
            }
            finally
            {
                _memoryGate.Release();
            }
        }

        var state = _pathState!;
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var info = new FileInfo(IndexPath);
            if (!info.Exists)
            {
                state.Clear();
                return result;
            }
            if (!state.Loaded || info.LastWriteTimeUtc.Ticks != state.LastWriteUtcTicks || info.Length != state.Length)
            {
                var dir = System.IO.Path.GetDirectoryName(IndexPath);
                if (dir is null || !Directory.Exists(dir))
                {
                    state.Clear();
                    return result;
                }
                EnsurePrivateDirectory(dir);
                await using var lockStream = await AcquireFileLockAsync($"{IndexPath}.lock", cancellationToken).ConfigureAwait(false);
                info.Refresh();
                if (!info.Exists)
                {
                    state.Clear();
                    return result;
                }
                var text = await ReadAllTextSharedAsync(IndexPath, cancellationToken).ConfigureAwait(false);
                var loaded = ParseIndex(text);
                state.SetSnapshot(info.LastWriteTimeUtc.Ticks, info.Length, loaded);
            }
            if (state.Lookup is { } lookup)
            {
                foreach (var variantId in variantIds)
                {
                    var key = $"{scope}\0{variantId}";
                    if (lookup.TryGetValue(key, out var cached) && IsReusable(cached, nowMs, refreshMarginMs))
                        result[variantId] = cached;
                }
            }
            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<UploadIndexCommit> CommitAsync(
        ProviderUploadRecord candidate,
        long nowMs,
        long refreshMarginMs,
        CancellationToken cancellationToken = default)
        => (await CommitManyAsync([candidate], nowMs, refreshMarginMs, cancellationToken).ConfigureAwait(false))[0];

    public async Task<IReadOnlyList<UploadIndexCommit>> CommitManyAsync(
        IReadOnlyList<ProviderUploadRecord> candidates,
        long nowMs,
        long refreshMarginMs,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
            return [];
        foreach (var candidate in candidates)
        {
            if (!IsValidRecord(candidate))
                throw new ArgumentException("Invalid upload record.", nameof(candidate));
        }

        return await WithLockAsync(records =>
        {
            var next = new List<ProviderUploadRecord>(records.Count + candidates.Count);
            var active = new Dictionary<string, ProviderUploadRecord>(records.Count + candidates.Count, StringComparer.Ordinal);
            var pruned = false;
            foreach (var record in records)
            {
                if (!IsReusable(record, nowMs, refreshMarginMs))
                {
                    pruned = true;
                    continue;
                }
                var key = $"{record.Scope}\0{record.VariantId}";
                if (active.TryAdd(key, record))
                    next.Add(record);
                else
                    pruned = true;
            }

            var commits = new UploadIndexCommit[candidates.Count];
            var added = false;
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                var key = $"{candidate.Scope}\0{candidate.VariantId}";
                if (active.TryGetValue(key, out var existing))
                {
                    commits[i] = new UploadIndexCommit(existing, false);
                    continue;
                }
                active[key] = candidate;
                next.Add(candidate);
                commits[i] = new UploadIndexCommit(candidate, true);
                added = true;
            }

            return ((IReadOnlyList<UploadIndexCommit>)commits, pruned || added, added ? next : (pruned ? next : records));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAsync(
        string scope,
        IReadOnlyList<(string VariantId, string FileId)> generations,
        CancellationToken cancellationToken = default)
    {
        var invalidated = generations
            .Select(generation => $"{generation.VariantId}\0{generation.FileId}")
            .ToHashSet(StringComparer.Ordinal);
        await WithLockAsync(records =>
        {
            var next = records.Where(record =>
                !(string.Equals(record.Scope, scope, StringComparison.Ordinal)
                    && invalidated.Contains($"{record.VariantId}\0{record.FileId}")))
                .ToList();
            return (true, next.Count != records.Count, next);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveByFileIdsAsync(
        IReadOnlyCollection<string> fileIds,
        CancellationToken cancellationToken = default)
    {
        if (fileIds.Count == 0)
            return;
        var deleted = fileIds as HashSet<string> ?? [.. fileIds];
        await WithLockAsync(records =>
        {
            var next = records.Where(record => !deleted.Contains(record.FileId)).ToList();
            return (true, next.Count != records.Count, next);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsReusable(ProviderUploadRecord record, long nowMs, long refreshMarginMs)
        => record.ExpiresAtMs - nowMs > refreshMarginMs;

    private async Task<TResult> WithLockAsync<TResult>(
        Func<List<ProviderUploadRecord>, (TResult Result, bool Changed, List<ProviderUploadRecord> Updated)> update,
        CancellationToken cancellationToken)
    {
        if (IndexPath is null)
        {
            await _memoryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (result, changed, updated) = update([.. _memoryRecords]);
                if (changed)
                {
                    _memoryRecords.Clear();
                    _memoryRecords.AddRange(updated);
                }
                return result;
            }
            finally
            {
                _memoryGate.Release();
            }
        }

        var state = _pathState!;
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePrivateDirectory(System.IO.Path.GetDirectoryName(IndexPath)!);
            await using var lockStream = await AcquireFileLockAsync($"{IndexPath}.lock", cancellationToken).ConfigureAwait(false);
            var existing = File.Exists(IndexPath)
                ? ParseIndex(await ReadAllTextSharedAsync(IndexPath, cancellationToken).ConfigureAwait(false))
                : [];
            var (result, changed, updated) = update(existing);
            if (changed)
                await SaveFileAsync(IndexPath, updated, cancellationToken).ConfigureAwait(false);
            var info = new FileInfo(IndexPath);
            if (info.Exists)
                state.SetSnapshot(info.LastWriteTimeUtc.Ticks, info.Length, changed ? updated : existing);
            else
                state.Clear();
            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private static async Task<FileStream> AcquireFileLockAsync(string lockPath, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + LockTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(LockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadAllTextSharedAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SaveFileAsync(
        string path,
        IReadOnlyList<ProviderUploadRecord> records,
        CancellationToken cancellationToken)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var bytes = SerializeIndex(records);
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // Ignore temp cleanup failure; the primary exception is already propagating.
            }
            throw;
        }
    }

    private static void EnsurePrivateDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static byte[] SerializeIndex(IReadOnlyList<ProviderUploadRecord> records)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", FormatVersion);
            writer.WriteStartArray("records");
            foreach (var record in records)
            {
                writer.WriteStartObject();
                writer.WriteString("scope", record.Scope);
                writer.WriteString("attachmentId", record.AttachmentId);
                writer.WriteString("variantId", record.VariantId);
                writer.WriteString("fileId", record.FileId);
                writer.WriteNumber("bytes", record.Bytes);
                writer.WriteNumber("createdAt", record.CreatedAtMs);
                writer.WriteNumber("expiresAt", record.ExpiresAtMs);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    private static List<ProviderUploadRecord> ParseIndex(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("formatVersion", out var versionProp)
                || versionProp.ValueKind != JsonValueKind.Number
                || !versionProp.TryGetInt32(out var version)
                || version != FormatVersion
                || !root.TryGetProperty("records", out var recordsProp)
                || recordsProp.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var records = new List<ProviderUploadRecord>(recordsProp.GetArrayLength());
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in recordsProp.EnumerateArray())
            {
                var record = ParseRecord(item);
                if (record is null || !keys.Add($"{record.Scope}\0{record.VariantId}"))
                    continue;
                records.Add(record);
            }
            return records;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static ProviderUploadRecord? ParseRecord(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            return null;
        if (!TryGetString(item, "scope", out var scope)
            || !TryGetString(item, "attachmentId", out var attachmentId)
            || !TryGetString(item, "variantId", out var variantId)
            || !TryGetString(item, "fileId", out var fileId)
            || !TryGetNonNegativeLong(item, "bytes", out var bytes)
            || !TryGetNonNegativeLong(item, "createdAt", out var createdAt)
            || !TryGetNonNegativeLong(item, "expiresAt", out var expiresAt))
        {
            return null;
        }
        var record = new ProviderUploadRecord(scope, attachmentId, variantId, fileId, bytes, createdAt, expiresAt);
        return IsValidRecord(record) ? record : null;
    }

    private static bool IsValidRecord(ProviderUploadRecord record)
        => IsHex64(record.Scope)
            && IsValidAttachmentDigest(record.AttachmentId)
            && IsPrefixedHex64(record.VariantId)
            && record.FileId.Length > 0
            && record.Bytes >= 0
            && record.CreatedAtMs >= 0
            && record.ExpiresAtMs >= 0;

    private static bool TryGetString(JsonElement element, string name, out string value)
    {
        value = "";
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return false;
        value = prop.GetString() ?? "";
        return true;
    }

    private static bool TryGetNonNegativeLong(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt64(out value)
            && value >= 0;
    }

    private static bool IsHex64(string value)
        => value.Length == 64 && value.All(static ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'));

    private static bool IsHex64IgnoreCase(string value)
        => value.Length == 64 && value.All(static ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F'));

    private static bool IsValidAttachmentDigest(string value)
        => value.StartsWith("sha256:", StringComparison.Ordinal)
            && value.Length > "sha256:".Length
            && !value["sha256:".Length..].Any(char.IsWhiteSpace);

    private static bool IsPrefixedHex64(string value)
        => value.StartsWith("sha256:", StringComparison.Ordinal) && IsHex64(value["sha256:".Length..]);
}
