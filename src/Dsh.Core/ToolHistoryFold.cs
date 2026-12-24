using Dsh.Llm;

namespace Dsh.Core;

/** Incrementally folds committed request headers and developer tool updates into a capability-independent tool history. */
internal sealed class ToolHistoryFold
{
    private sealed record StoredUpdate(
        MessageId MessageId,
        IReadOnlyList<int> AdditionIndexes,
        IReadOnlyList<string> Removals);

    private readonly record struct PoolBucketKey(string Name, string Description, bool? DeferLoading, int PropertyCount);

    private readonly List<ToolSchema> _pool = [];
    private readonly Dictionary<PoolBucketKey, List<int>> _poolBuckets = [];
    private readonly Dictionary<long, IReadOnlyList<int>> _headers = [];
    private readonly Dictionary<string, int> _declared = new(StringComparer.Ordinal);
    private readonly HashSet<string> _availableSet = new(StringComparer.Ordinal);
    private List<int> _active = [];
    private long? _baselineSeq;
    private List<int> _seriesTools = [];
    private readonly List<StoredUpdate> _seriesUpdates = [];
    private IReadOnlyList<int>? _fallbackHeader;
    private ToolHistory? _cachedSnapshot;
    private ToolHistory? _cachedAdditionOnlySnapshot;

    public ToolHistoryFold() { }

    private ToolHistoryFold(ToolHistoryFold source)
    {
        _pool.AddRange(source._pool);
        foreach (var (key, bucket) in source._poolBuckets)
            _poolBuckets[key] = [.. bucket];
        _headers = new(source._headers);
        _declared = new(source._declared, StringComparer.Ordinal);
        _availableSet = new(source._availableSet, StringComparer.Ordinal);
        _active = [.. source._active];
        _baselineSeq = source._baselineSeq;
        _seriesTools = [.. source._seriesTools];
        _seriesUpdates.AddRange(source._seriesUpdates);
        _fallbackHeader = source._fallbackHeader;
        LastEventSeq = source.LastEventSeq;
    }

    public long LastEventSeq { get; private set; } = -1;

    public ToolHistoryFold Clone() => new(this);

    public void Reset()
    {
        ClearSeriesState();
        _baselineSeq = null;
        _active = [];
        _fallbackHeader = null;
        LastEventSeq = -1;
        InvalidateCache();
    }

    public void Apply(SessionEvent sessionEvent)
    {
        switch (sessionEvent.Type)
        {
            case SessionEventTypes.RequestHeader when sessionEvent.Data is RequestHeaderPayload header:
                ApplyHeader(sessionEvent.Seq, header);
                break;
            case SessionEventTypes.DeveloperMessage when sessionEvent.Data is DeveloperMessagePayload developer:
                ApplyDeveloper(sessionEvent.Seq, developer);
                break;
        }
    }

    public void CacheHeader(long seq, RequestHeaderPayload payload)
    {
        var ids = InternTools(payload.Header.Tools ?? []);
        _headers[seq] = ids;
        _fallbackHeader = ids;
    }

    public void Restore(ToolHistory history, IReadOnlyList<ToolSchema>? latestHeaderTools = null, long lastEventSeq = -1)
    {
        Reset();
        var baseIds = EstablishBaseline(0, history.Tools);
        var activeIds = new Dictionary<string, int>(history.Tools.Count + history.Updates.Count, StringComparer.Ordinal);
        for (var i = 0; i < history.Tools.Count; i++)
            activeIds[history.Tools[i].Name] = baseIds[i];

        foreach (var update in history.Updates)
        {
            var addIds = InternTools(update.Additions);
            for (var i = 0; i < update.Additions.Count; i++)
            {
                var name = update.Additions[i].Name;
                _declared[name] = addIds[i];
                _availableSet.Add(name);
                activeIds[name] = addIds[i];
            }
            foreach (var removal in update.Removals)
            {
                _availableSet.Remove(removal);
                activeIds.Remove(removal);
            }
            _seriesUpdates.Add(new StoredUpdate(update.MessageId, addIds, update.Removals));
        }

        _active = latestHeaderTools is { Count: > 0 }
            ? MatchActiveIds(latestHeaderTools, activeIds) ?? InternTools(latestHeaderTools)
            : [.. activeIds.Values];
        _fallbackHeader = latestHeaderTools is { Count: > 0 } ? _active : null;
        LastEventSeq = lastEventSeq;
        InvalidateCache();
    }

    public ToolHistory Snapshot(bool additionOnly = false)
    {
        var full = _cachedSnapshot ??= BuildSnapshot(_seriesTools, _seriesUpdates);
        if (!additionOnly || !IsConsistentActiveSeries)
            return full;
        return _cachedAdditionOnlySnapshot ??= ToolUpdates.RebaseAdditionOnly(full);
    }

    private bool IsConsistentActiveSeries
        => _active.Count == _availableSet.Count && !_active.Any(id => !_availableSet.Contains(_pool[id].Name));

    private ToolHistory BuildSnapshot(List<int> baselineTools, List<StoredUpdate> storedUpdates)
    {
        if (!IsConsistentActiveSeries)
            return new ToolHistory(LookupTools(_active), []);

        var updates = new ToolHistoryUpdate[storedUpdates.Count];
        for (var i = 0; i < storedUpdates.Count; i++)
        {
            var update = storedUpdates[i];
            updates[i] = new ToolHistoryUpdate(update.MessageId, LookupTools(update.AdditionIndexes), update.Removals);
        }
        return new ToolHistory(LookupTools(baselineTools), updates);
    }

    // Non-resetting header tool changes expect a paired developer delta; unpaired headers fall back to the active baseline in BuildSnapshot.
    private void ApplyHeader(long seq, RequestHeaderPayload payload)
    {
        LastEventSeq = Math.Max(LastEventSeq, seq);
        var tools = payload.Header.Tools ?? [];
        var (ids, redeclared) = _baselineSeq is not null && !payload.StartsSeries && payload.Reason != RequestHeaderReasons.Series
            ? InternAndCheckRedeclared(tools)
            : (null, false);

        if (_baselineSeq is null
            || payload.Reason == RequestHeaderReasons.Series
            || payload.StartsSeries
            || redeclared)
        {
            ids = EstablishBaseline(seq, tools);
        }

        _headers[seq] = ids!;
        _fallbackHeader = ids;
        _active = [.. ids!];
        InvalidateCache();
    }

    private List<int> EstablishBaseline(long seq, IReadOnlyList<ToolSchema> tools)
    {
        ClearSeriesState();
        var ids = InternTools(tools);
        _baselineSeq = seq;
        for (var index = 0; index < tools.Count; index++)
        {
            var name = tools[index].Name;
            _declared[name] = ids[index];
            _availableSet.Add(name);
        }
        _seriesTools = [.. ids];
        return ids;
    }

    private void ApplyDeveloper(long seq, DeveloperMessagePayload payload)
    {
        LastEventSeq = Math.Max(LastEventSeq, seq);
        IReadOnlyList<int>? headerTools = null;
        if (payload.HeaderSeq is { } headerSeq && _headers.TryGetValue(headerSeq, out var foundHeader))
            headerTools = foundHeader;

        var additions = new List<int>();
        var removals = new List<string>();
        var unresolvedAddition = false;
        foreach (var block in payload.Message.Content)
        {
            if (block is ToolAdditionBlock addition)
            {
                var resolved = ResolveAdditionToolId(headerTools, addition.ToolName);
                if (resolved is not { } match)
                {
                    unresolvedAddition = true;
                    continue;
                }
                additions.Add(match);
                _declared[addition.ToolName] = match;
                _availableSet.Add(addition.ToolName);
            }
            else if (block is ToolRemovalBlock removal && _availableSet.Remove(removal.ToolName))
            {
                removals.Add(removal.ToolName);
            }
        }

        if (unresolvedAddition && additions.Count == 0 && removals.Count == 0)
            return;

        _seriesUpdates.Add(new StoredUpdate(payload.Message.Id, additions, removals));
        InvalidateCache();
    }

    private int? ResolveAdditionToolId(IReadOnlyList<int>? headerTools, string toolName)
    {
        if (headerTools is not null && FindToolIndex(headerTools, toolName) is { } inHeader)
            return inHeader;
        if (_fallbackHeader is not null && FindToolIndex(_fallbackHeader, toolName) is { } inFallback)
            return inFallback;
        return _declared.TryGetValue(toolName, out var known) ? known : null;
    }

    private List<int>? MatchActiveIds(IReadOnlyList<ToolSchema> tools, Dictionary<string, int> activeIds)
    {
        if (tools.Count != activeIds.Count)
            return null;
        var matched = new List<int>(tools.Count);
        for (var i = 0; i < tools.Count; i++)
        {
            var tool = tools[i];
            if (!activeIds.TryGetValue(tool.Name, out var id) || !ToolSchema.StructurallyEquals(_pool[id], tool))
                return null;
            matched.Add(id);
        }
        return matched;
    }

    private int? FindToolIndex(IReadOnlyList<int> toolIndexes, string toolName)
    {
        for (var i = 0; i < toolIndexes.Count; i++)
        {
            var id = toolIndexes[i];
            if (_pool[id].Name == toolName)
                return id;
        }
        return null;
    }

    private (List<int> Ids, bool Redeclared) InternAndCheckRedeclared(IReadOnlyList<ToolSchema> tools)
    {
        var redeclared = false;
        var ids = InternTools(tools);
        for (var index = 0; index < tools.Count; index++)
        {
            if (_declared.TryGetValue(tools[index].Name, out var prior) && prior != ids[index])
            {
                redeclared = true;
                break;
            }
        }
        return (ids, redeclared);
    }

    private void ClearSeriesState()
    {
        _pool.Clear();
        _poolBuckets.Clear();
        _headers.Clear();
        _declared.Clear();
        _availableSet.Clear();
        _seriesTools = [];
        _seriesUpdates.Clear();
        _fallbackHeader = null;
    }

    private void InvalidateCache()
    {
        _cachedSnapshot = null;
        _cachedAdditionOnlySnapshot = null;
    }

    private List<int> InternTools(IReadOnlyList<ToolSchema> tools)
    {
        var ids = new List<int>(tools.Count);
        foreach (var tool in tools)
            ids.Add(InternTool(tool));
        return ids;
    }

    private int InternTool(ToolSchema tool)
    {
        var key = new PoolBucketKey(tool.Name, tool.Description, tool.DeferLoading, tool.Parameters?.Count ?? 0);
        if (!_poolBuckets.TryGetValue(key, out var bucket))
        {
            bucket = [];
            _poolBuckets[key] = bucket;
        }
        for (var i = bucket.Count - 1; i >= 0; i--)
        {
            var id = bucket[i];
            if (ToolSchema.StructurallyEquals(_pool[id], tool))
                return id;
        }
        var created = _pool.Count;
        _pool.Add(tool);
        bucket.Add(created);
        return created;
    }

    private IReadOnlyList<ToolSchema> LookupTools(IReadOnlyList<int> ids)
    {
        if (ids.Count == 0)
            return [];
        var result = new ToolSchema[ids.Count];
        for (var index = 0; index < ids.Count; index++)
            result[index] = _pool[ids[index]];
        return result;
    }
}
