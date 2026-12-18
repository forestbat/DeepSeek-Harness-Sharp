using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Transport;

namespace Dsh.Software.Storage;

public sealed record ToolRecord(
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("via")] string? Via = null,
    [property: JsonPropertyName("scope")] string? Scope = null,
    [property: JsonPropertyName("entry_key")] string? EntryKey = null,
    [property: JsonPropertyName("installed_at")] long? InstalledAt = null);

public sealed record UnitRecord(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("via")] string Via,
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("done_steps")] int DoneSteps = 0,
    [property: JsonPropertyName("route_id")] string? RouteId = null,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record RunRecord(
    string RunId,
    long StartedAt,
    long? FinishedAt,
    IReadOnlyList<UnitRecord> Units,
    IReadOnlyDictionary<string, UnitRecord> ById);

public sealed class SoftwareState
{
    public Dictionary<string, ToolRecord> Tools { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Bundles { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Include { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Exclude { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> LastError { get; } = new(StringComparer.Ordinal);
    public string? LastRunId { get; set; }
}

public sealed record LatestCacheEntry(
    [property: JsonPropertyName("query_key")] string QueryKey,
    [property: JsonPropertyName("checked_at")] long CheckedAt,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("error")] string? Error = null);

internal sealed record SoftwareStateData(
    [property: JsonPropertyName("last_run")] string? LastRun,
    [property: JsonPropertyName("bundles")] List<string>? Bundles,
    [property: JsonPropertyName("include")] List<string>? Include,
    [property: JsonPropertyName("exclude")] List<string>? Exclude,
    [property: JsonPropertyName("seen")] List<string>? Seen,
    [property: JsonPropertyName("last_error")] Dictionary<string, string>? LastError,
    [property: JsonPropertyName("tools")] Dictionary<string, ToolRecord>? Tools);

internal sealed record LatestCacheData(
    [property: JsonPropertyName("items")] Dictionary<string, LatestCacheEntry>? Items);

internal sealed record RunRecordData(
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("started_at")] long StartedAt,
    [property: JsonPropertyName("finished_at")] long? FinishedAt,
    [property: JsonPropertyName("units")] List<UnitRecord>? Units);

/** Persists state.json, latest.json, run logs, and exclusive run lock via owner-only atomic writes. */
public sealed class SoftwareStateStore(string stateDir, string? cacheDir = null)
{
    private const int KeepRuns = 20;

    public string StateDir => stateDir;
    public string StateFilePath => Path.Combine(stateDir, "state.json");
    public string LatestFilePath => Path.Combine(cacheDir ?? stateDir, "latest.json");
    public string LogsDir => Path.Combine(stateDir, "logs");
    public string RunLockPath => Path.Combine(stateDir, "run.lock");

    public IDisposable AcquireRunLock()
    {
        OwnerOnlyFiles.EnsureDirectory(stateDir);
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(RunLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException("Another software operation is already running for this host.", error);
        }
        return new RunLockHandle(lockStream);
    }

    public SoftwareState LoadState()
    {
        SoftwareState state = new();
        if (!File.Exists(StateFilePath))
            return state;

        SoftwareStateData? data;
        try
        {
            data = JsonSerializer.Deserialize(File.ReadAllBytes(StateFilePath), SoftwareJsonContext.Default.SoftwareStateData);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            var broken = $"{StateFilePath}.broken";
            File.Move(StateFilePath, broken, overwrite: true);
            PruneLegacyBrokenBackups();
            return state;
        }

        if (data is null)
            return state;

        state.LastRunId = data.LastRun;
        AddRange(state.Bundles, data.Bundles);
        AddRange(state.Include, data.Include);
        AddRange(state.Exclude, data.Exclude);
        AddRange(state.Seen, data.Seen);
        if (data.LastError is not null)
        {
            foreach (var (id, msg) in data.LastError)
                state.LastError[id] = msg;
        }
        if (data.Tools is not null)
        {
            foreach (var (id, rec) in data.Tools)
                state.Tools[id] = rec;
        }
        return state;
    }

    public void SaveState(SoftwareState state)
    {
        var data = new SoftwareStateData(
            LastRun: state.LastRunId,
            Bundles: state.Bundles.Count > 0 ? [.. state.Bundles.OrderBy(static x => x, StringComparer.Ordinal)] : null,
            Include: state.Include.Count > 0 ? [.. state.Include.OrderBy(static x => x, StringComparer.Ordinal)] : null,
            Exclude: state.Exclude.Count > 0 ? [.. state.Exclude.OrderBy(static x => x, StringComparer.Ordinal)] : null,
            Seen: state.Seen.Count > 0 ? [.. state.Seen.OrderBy(static x => x, StringComparer.Ordinal)] : null,
            LastError: state.LastError.Count > 0 ? state.LastError : null,
            Tools: state.Tools.Count > 0 ? state.Tools : null);

        OwnerOnlyFiles.WriteAtomic(StateFilePath, JsonSerializer.SerializeToUtf8Bytes(data, SoftwareJsonContext.Default.SoftwareStateData));
    }

    public Dictionary<string, LatestCacheEntry> LoadLatestCache()
    {
        Dictionary<string, LatestCacheEntry> result = new(StringComparer.Ordinal);
        if (!File.Exists(LatestFilePath))
            return result;
        try
        {
            var data = JsonSerializer.Deserialize(File.ReadAllBytes(LatestFilePath), SoftwareJsonContext.Default.LatestCacheData);
            if (data?.Items is not null)
            {
                foreach (var (id, entry) in data.Items)
                    result[id] = entry;
            }
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
        }
        return result;
    }

    public void SaveLatestCache(IReadOnlyDictionary<string, LatestCacheEntry> cache)
    {
        var data = new LatestCacheData(new Dictionary<string, LatestCacheEntry>(cache, StringComparer.Ordinal));
        OwnerOnlyFiles.WriteAtomic(LatestFilePath, JsonSerializer.SerializeToUtf8Bytes(data, SoftwareJsonContext.Default.LatestCacheData));
    }

    public RunRecord? LoadLastRun(SoftwareState state)
    {
        if (string.IsNullOrWhiteSpace(state.LastRunId))
            return null;
        var runPath = Path.Combine(LogsDir, state.LastRunId, "run.json");
        if (!File.Exists(runPath))
            return null;
        try
        {
            var data = JsonSerializer.Deserialize(File.ReadAllBytes(runPath), SoftwareJsonContext.Default.RunRecordData);
            if (data is null)
                return null;
            var units = (IReadOnlyList<UnitRecord>)(data.Units ?? []);
            var byId = units.ToDictionary(u => u.Id, StringComparer.Ordinal);
            return new RunRecord(data.RunId, data.StartedAt, data.FinishedAt, units, byId);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return null;
        }
    }

    public void SaveRun(RunRecord run)
    {
        var runPath = Path.Combine(LogsDir, run.RunId, "run.json");
        var data = new RunRecordData(run.RunId, run.StartedAt, run.FinishedAt, [.. run.Units]);
        OwnerOnlyFiles.WriteAtomic(runPath, JsonSerializer.SerializeToUtf8Bytes(data, SoftwareJsonContext.Default.RunRecordData));
    }

    public void PruneRuns()
    {
        if (!Directory.Exists(LogsDir))
            return;
        foreach (var dir in Directory.GetDirectories(LogsDir)
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(KeepRuns))
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    private void PruneLegacyBrokenBackups()
    {
        var dir = Path.GetDirectoryName(StateFilePath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return;
        var prefix = $"{Path.GetFileName(StateFilePath)}.broken-";
        foreach (var path in Directory.EnumerateFiles(dir, $"{prefix}*"))
        {
            SoftwareFileWriter.TryDelete(path);
        }
    }

    private static void AddRange(HashSet<string> target, List<string>? values)
    {
        if (values is null)
            return;
        foreach (var value in values)
            target.Add(value);
    }

    private sealed class RunLockHandle(FileStream stream) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                stream.Dispose();
            }
            catch (IOException)
            {
            }
        }
    }
}
