using Dsh.Software.Toml;

namespace Dsh.Software.Storage;

public sealed record ToolRecord(
    string? Version = null,
    string? Via = null,
    string? Scope = null,
    string? EntryKey = null,
    long? InstalledAt = null);

public sealed record ConfigRecord(
    bool Applied = false,
    IReadOnlyList<string>? Changed = null,
    long? AppliedAt = null);

public sealed record UnitRecord(
    string Id,
    string Kind,
    string Action,
    string Via,
    string Scope,
    string Status,
    int DoneSteps = 0,
    string? RouteId = null,
    string? Version = null,
    string? Error = null,
    IReadOnlyList<string>? ChangedSteps = null);

public sealed record RunRecord(
    string RunId,
    long StartedAt,
    long? FinishedAt,
    IReadOnlyList<UnitRecord> Units,
    IReadOnlyDictionary<string, UnitRecord> ById,
    bool Unrecorded = false);

public sealed class SoftwareState
{
    public Dictionary<string, ToolRecord> Tools { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ConfigRecord> Configs { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Bundles { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Include { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Exclude { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> LastError { get; } = new(StringComparer.Ordinal);
    public string? LastRunId { get; set; }
}

public sealed record LatestCacheEntry(
    string QueryKey,
    long CheckedAt,
    string? Version = null,
    string? Error = null);

/** Persists state.toml, latest.toml, run logs, exclusive run lock, and crash journals. */
public sealed class SoftwareStateStore(string stateDir)
{
    private const int KeepRuns = 20;

    public string StateDir => stateDir;
    public string StateFilePath => Path.Combine(stateDir, "state.toml");
    public string LatestFilePath => Path.Combine(stateDir, "latest.toml");
    public string BackupsDir => Path.Combine(stateDir, "backups");
    public string LogsDir => Path.Combine(stateDir, "logs");
    public string RunLockPath => Path.Combine(stateDir, "run.lock");

    public IDisposable AcquireRunLock(string runId)
    {
        Directory.CreateDirectory(stateDir);
        FileStream? lockStream = null;
        try
        {
            lockStream = new FileStream(RunLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new InvalidOperationException("Another software operation is already running for this host.", error);
        }
        return new RunLockHandle(lockStream, runId);
    }

    public SoftwareState LoadState()
    {
        SoftwareState state = new();
        if (!File.Exists(StateFilePath))
            return state;

        TomlTableValue root;
        try
        {
            root = SoftwareToml.Parse(File.ReadAllText(StateFilePath), StateFilePath);
        }
        catch (Exception error) when (error is FormatException or IOException)
        {
            var broken = $"{StateFilePath}.broken-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            File.Move(StateFilePath, broken, overwrite: true);
            return state;
        }

        if (root.Entries.TryGetValue("last_run", out var lastRunVal))
            state.LastRunId = lastRunVal.AsString();

        LoadStringSet(root, "bundles", state.Bundles);
        LoadStringSet(root, "include", state.Include);
        LoadStringSet(root, "exclude", state.Exclude);
        LoadStringSet(root, "seen", state.Seen);

        if (root.Entries.TryGetValue("last_error", out var errVal) && errVal is TomlTableValue errTable)
        {
            foreach (var (id, val) in errTable.Entries)
            {
                if (val.AsString() is { } msg)
                    state.LastError[id] = msg;
            }
        }

        if (root.Entries.TryGetValue("tools", out var toolsVal) && toolsVal is TomlTableValue toolsTable)
        {
            foreach (var (id, val) in toolsTable.Entries)
            {
                if (val is not TomlTableValue t)
                    continue;
                state.Tools[id] = new ToolRecord(
                    Version: ReadString(t, "version"),
                    Via: ReadString(t, "via"),
                    Scope: ReadString(t, "scope"),
                    EntryKey: ReadString(t, "entry_key"),
                    InstalledAt: ReadLong(t, "installed_at"));
            }
        }

        if (root.Entries.TryGetValue("configs", out var cfgVal) && cfgVal is TomlTableValue cfgTable)
        {
            foreach (var (id, val) in cfgTable.Entries)
            {
                if (val is not TomlTableValue t)
                    continue;
                state.Configs[id] = new ConfigRecord(
                    Applied: t.Entries.TryGetValue("applied", out var a) && a.AsBool() == true,
                    Changed: ReadStringList(t, "changed"),
                    AppliedAt: ReadLong(t, "applied_at"));
            }
        }

        return state;
    }

    public void SaveState(SoftwareState state)
    {
        Dictionary<string, TomlValue> root = new(StringComparer.Ordinal);
        if (state.LastRunId is not null)
            root["last_run"] = new TomlStringValue(state.LastRunId);
        if (state.Bundles.Count > 0)
            root["bundles"] = ToTomlArray(state.Bundles.OrderBy(static x => x, StringComparer.Ordinal));
        if (state.Include.Count > 0)
            root["include"] = ToTomlArray(state.Include.OrderBy(static x => x, StringComparer.Ordinal));
        if (state.Exclude.Count > 0)
            root["exclude"] = ToTomlArray(state.Exclude.OrderBy(static x => x, StringComparer.Ordinal));
        if (state.Seen.Count > 0)
            root["seen"] = ToTomlArray(state.Seen.OrderBy(static x => x, StringComparer.Ordinal));
        if (state.LastError.Count > 0)
        {
            Dictionary<string, TomlValue> errMap = new(StringComparer.Ordinal);
            foreach (var (id, msg) in state.LastError.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                errMap[id] = new TomlStringValue(msg);
            root["last_error"] = new TomlTableValue(errMap);
        }
        if (state.Tools.Count > 0)
        {
            Dictionary<string, TomlValue> toolsMap = new(StringComparer.Ordinal);
            foreach (var (id, rec) in state.Tools.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                Dictionary<string, TomlValue> entry = new(StringComparer.Ordinal);
                if (rec.Version is not null) entry["version"] = new TomlStringValue(rec.Version);
                if (rec.Via is not null) entry["via"] = new TomlStringValue(rec.Via);
                if (rec.Scope is not null) entry["scope"] = new TomlStringValue(rec.Scope);
                if (rec.EntryKey is not null) entry["entry_key"] = new TomlStringValue(rec.EntryKey);
                if (rec.InstalledAt is not null) entry["installed_at"] = new TomlIntValue(rec.InstalledAt.Value);
                toolsMap[id] = new TomlTableValue(entry);
            }
            root["tools"] = new TomlTableValue(toolsMap);
        }
        if (state.Configs.Count > 0)
        {
            Dictionary<string, TomlValue> cfgMap = new(StringComparer.Ordinal);
            foreach (var (id, rec) in state.Configs.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                Dictionary<string, TomlValue> entry = new(StringComparer.Ordinal)
                {
                    ["applied"] = new TomlBoolValue(rec.Applied),
                };
                if (rec.Changed is { Count: > 0 }) entry["changed"] = ToTomlArray(rec.Changed);
                if (rec.AppliedAt is not null) entry["applied_at"] = new TomlIntValue(rec.AppliedAt.Value);
                cfgMap[id] = new TomlTableValue(entry);
            }
            root["configs"] = new TomlTableValue(cfgMap);
        }

        SoftwareFs.AtomicWriteText(
            StateFilePath,
            SoftwareToml.Serialize(new TomlTableValue(root)),
            OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public Dictionary<string, LatestCacheEntry> LoadLatestCache()
    {
        Dictionary<string, LatestCacheEntry> result = new(StringComparer.Ordinal);
        if (!File.Exists(LatestFilePath))
            return result;
        try
        {
            var root = SoftwareToml.Parse(File.ReadAllText(LatestFilePath), LatestFilePath);
            if (!root.Entries.TryGetValue("items", out var itemsVal) || itemsVal is not TomlTableValue items)
                return result;
            foreach (var (id, entryVal) in items.Entries)
            {
                if (entryVal is not TomlTableValue t)
                    continue;
                var queryKey = ReadString(t, "query_key") ?? "";
                var checkedAt = ReadLong(t, "checked_at") ?? 0;
                result[id] = new LatestCacheEntry(queryKey, checkedAt, ReadString(t, "version"), ReadString(t, "error"));
            }
        }
        catch (Exception error) when (error is FormatException or IOException)
        {
        }
        return result;
    }

    public void SaveLatestCache(IReadOnlyDictionary<string, LatestCacheEntry> cache)
    {
        Dictionary<string, TomlValue> items = new(StringComparer.Ordinal);
        foreach (var (id, entry) in cache.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            Dictionary<string, TomlValue> fields = new(StringComparer.Ordinal)
            {
                ["query_key"] = new TomlStringValue(entry.QueryKey),
                ["checked_at"] = new TomlIntValue(entry.CheckedAt),
            };
            if (entry.Version is not null) fields["version"] = new TomlStringValue(entry.Version);
            if (entry.Error is not null) fields["error"] = new TomlStringValue(entry.Error);
            items[id] = new TomlTableValue(fields);
        }
        SoftwareFs.AtomicWriteText(
            LatestFilePath,
            SoftwareToml.Serialize(new TomlTableValue(new Dictionary<string, TomlValue> { ["items"] = new TomlTableValue(items) })),
            OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public RunRecord? LoadLastRun(SoftwareState state)
    {
        if (string.IsNullOrWhiteSpace(state.LastRunId))
            return null;
        var runPath = Path.Combine(LogsDir, state.LastRunId, "run.toml");
        if (!File.Exists(runPath))
            return null;
        try
        {
            var root = SoftwareToml.Parse(File.ReadAllText(runPath), runPath);
            var runId = ReadString(root, "run_id") ?? state.LastRunId;
            var startedAt = ReadLong(root, "started_at") ?? 0;
            var finishedAt = ReadLong(root, "finished_at");
            List<UnitRecord> units = [];
            if (root.Entries.TryGetValue("units", out var unitsVal) && unitsVal is TomlArrayValue arr)
            {
                foreach (var item in arr.Items.OfType<TomlTableValue>())
                {
                    units.Add(new UnitRecord(
                        Id: ReadString(item, "id") ?? "",
                        Kind: ReadString(item, "kind") ?? "",
                        Action: ReadString(item, "action") ?? "",
                        Via: ReadString(item, "via") ?? "",
                        Scope: ReadString(item, "scope") ?? "",
                        Status: ReadString(item, "status") ?? "pending",
                        DoneSteps: (int)(ReadLong(item, "done_steps") ?? 0),
                        RouteId: ReadString(item, "route_id"),
                        Version: ReadString(item, "version"),
                        Error: ReadString(item, "error"),
                        ChangedSteps: ReadStringList(item, "changed_steps")));
                }
            }
            Dictionary<string, UnitRecord> byId = units.ToDictionary(u => u.Id, StringComparer.Ordinal);
            return new RunRecord(runId, startedAt, finishedAt, units, byId);
        }
        catch (Exception error) when (error is FormatException or IOException)
        {
            return null;
        }
    }

    public void SaveRun(RunRecord run)
    {
        var dir = Path.Combine(LogsDir, run.RunId);
        Directory.CreateDirectory(dir);
        List<TomlValue> units = [];
        foreach (var unit in run.Units)
        {
            Dictionary<string, TomlValue> u = new(StringComparer.Ordinal)
            {
                ["id"] = new TomlStringValue(unit.Id),
                ["kind"] = new TomlStringValue(unit.Kind),
                ["action"] = new TomlStringValue(unit.Action),
                ["via"] = new TomlStringValue(unit.Via),
                ["scope"] = new TomlStringValue(unit.Scope),
                ["status"] = new TomlStringValue(unit.Status),
                ["done_steps"] = new TomlIntValue(unit.DoneSteps),
            };
            if (unit.RouteId is not null) u["route_id"] = new TomlStringValue(unit.RouteId);
            if (unit.Version is not null) u["version"] = new TomlStringValue(unit.Version);
            if (unit.Error is not null) u["error"] = new TomlStringValue(unit.Error);
            if (unit.ChangedSteps is { Count: > 0 }) u["changed_steps"] = ToTomlArray(unit.ChangedSteps);
            units.Add(new TomlTableValue(u));
        }

        Dictionary<string, TomlValue> root = new(StringComparer.Ordinal)
        {
            ["run_id"] = new TomlStringValue(run.RunId),
            ["started_at"] = new TomlIntValue(run.StartedAt),
            ["units"] = new TomlArrayValue(units),
        };
        if (run.FinishedAt is not null)
            root["finished_at"] = new TomlIntValue(run.FinishedAt.Value);

        SoftwareFs.AtomicWriteText(
            Path.Combine(dir, "run.toml"),
            SoftwareToml.Serialize(new TomlTableValue(root)),
            OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void PruneRuns()
    {
        if (!Directory.Exists(LogsDir))
            return;
        var dirs = Directory.GetDirectories(LogsDir)
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Skip(KeepRuns)
            .ToList();
        foreach (var dir in dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    public string UnitLogPath(string runId, string unitId)
        => Path.Combine(LogsDir, runId, $"{unitId}.log");

    public void AppendJournalLine(string runId, string unitId, string kind, string entry)
    {
        var dir = Path.Combine(LogsDir, runId);
        Directory.CreateDirectory(dir);
        File.AppendAllText(Path.Combine(dir, $"{unitId}.{kind}"), entry + Environment.NewLine);
    }

    public IReadOnlyList<string> ReadJournalLines(string runId, string unitId, string kind)
    {
        var path = Path.Combine(LogsDir, runId, $"{unitId}.{kind}");
        return File.Exists(path) ? [.. File.ReadAllLines(path).Where(l => l.Length > 0)] : [];
    }

    private static void LoadStringSet(TomlTableValue root, string key, HashSet<string> target)
    {
        if (root.Entries.TryGetValue(key, out var val) && val is TomlArrayValue arr)
        {
            foreach (var item in arr.Items)
            {
                if (item.AsString() is { } str)
                    target.Add(str);
            }
        }
    }

    private static TomlArrayValue ToTomlArray(IEnumerable<string> items)
        => new([.. items.Select(item => (TomlValue)new TomlStringValue(item))]);

    private static string? ReadString(TomlTableValue table, string key)
        => table.Entries.TryGetValue(key, out var val) ? val.AsString() : null;

    private static long? ReadLong(TomlTableValue table, string key)
        => table.Entries.TryGetValue(key, out var val) ? val.AsInt() : null;

    private static List<string> ReadStringList(TomlTableValue table, string key)
        => table.Entries.TryGetValue(key, out var val) && val is TomlArrayValue arr
            ? [.. arr.Items.Select(i => i.AsString()).OfType<string>()]
            : [];

    private sealed class RunLockHandle(FileStream stream, string runId) : IDisposable
    {
        private int _disposed;
        public string RunId { get; } = runId;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                stream.Dispose();
        }
    }
}
