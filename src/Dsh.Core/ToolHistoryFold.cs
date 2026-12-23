using Dsh.Llm;

namespace Dsh.Core;

/** Incrementally folds committed request headers and developer tool updates into a capability-independent tool history. */
internal sealed class ToolHistoryFold
{
    private sealed record StoredUpdate(
        MessageId MessageId,
        IReadOnlyList<int> AdditionIndexes,
        IReadOnlyList<string> Removals);

    private readonly List<ToolSchema> _pool = [];
    private readonly Dictionary<string, int> _poolLookup = new(StringComparer.Ordinal);
    private readonly Dictionary<long, IReadOnlyList<int>> _headers = [];
    private readonly Dictionary<string, int> _declared = new(StringComparer.Ordinal);
    private readonly HashSet<string> _availableSet = new(StringComparer.Ordinal);
    private List<int> _active = [];
    private long? _baselineSeq;
    private List<int> _seriesTools = [];
    private readonly List<StoredUpdate> _seriesUpdates = [];
    private bool _seriesHasRemovals;
    private bool _seriesToolsHasDeferred;
    private IReadOnlyList<int>? _fallbackHeader;
    private ToolHistory? _cachedSnapshot;
    private ToolHistory? _cachedAdditionOnlySnapshot;

    public long LastEventSeq { get; private set; } = -1;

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
        _baselineSeq = 0;
        var baseIds = InternTools(history.Tools);
        var activeIds = new Dictionary<string, int>(history.Tools.Count + history.Updates.Count, StringComparer.Ordinal);
        for (var i = 0; i < history.Tools.Count; i++)
        {
            var tool = history.Tools[i];
            if (tool.DeferLoading == true)
                _seriesToolsHasDeferred = true;
            _declared[tool.Name] = baseIds[i];
            _availableSet.Add(tool.Name);
            activeIds[tool.Name] = baseIds[i];
        }
        _seriesTools = [.. baseIds];

        foreach (var update in history.Updates)
        {
            var addIds = InternTools(update.Additions);
            for (var i = 0; i < update.Additions.Count; i++)
            {
                var tool = update.Additions[i];
                _declared[tool.Name] = addIds[i];
                _availableSet.Add(tool.Name);
                activeIds[tool.Name] = addIds[i];
            }
            var removals = update.Removals ?? [];
            if (removals.Count > 0)
            {
                _seriesHasRemovals = true;
                for (var i = 0; i < removals.Count; i++)
                {
                    _availableSet.Remove(removals[i]);
                    activeIds.Remove(removals[i]);
                }
            }
            _seriesUpdates.Add(new StoredUpdate(update.MessageId, addIds, removals));
        }

        if (latestHeaderTools is { Count: > 0 })
        {
            var headerIds = MatchActiveIds(latestHeaderTools, activeIds) ?? InternTools(latestHeaderTools);
            _active = headerIds;
            _fallbackHeader = headerIds;
        }
        else
        {
            _active = [.. activeIds.Values];
        }
        LastEventSeq = lastEventSeq;
        InvalidateCache();
    }

    public ToolHistory Snapshot(bool additionOnly = false)
    {
        var full = _cachedSnapshot ??= BuildSnapshot(_seriesTools, _seriesUpdates);
        if (!additionOnly)
            return full;
        if (_active.Count != _availableSet.Count || _active.Any(id => !_availableSet.Contains(_pool[id].Name)))
            return full;
        if (!_seriesHasRemovals && !_seriesToolsHasDeferred && (_seriesTools.Count > 0 || _seriesUpdates.Count == 0))
            return full;
        return _cachedAdditionOnlySnapshot ??= BuildAdditionOnlySnapshot();
    }

    private ToolHistory BuildSnapshot(List<int> baselineTools, List<StoredUpdate> storedUpdates)
    {
        if (_active.Count != _availableSet.Count
            || _active.Any(id => !_availableSet.Contains(_pool[id].Name)))
        {
            return new ToolHistory(LookupTools(_active), []);
        }

        var updates = new ToolHistoryUpdate[storedUpdates.Count];
        for (var i = 0; i < storedUpdates.Count; i++)
        {
            var update = storedUpdates[i];
            updates[i] = new ToolHistoryUpdate(update.MessageId, LookupTools(update.AdditionIndexes), update.Removals);
        }
        return new ToolHistory(LookupTools(baselineTools), updates);
    }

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
            ClearSeriesState();
            ids = InternTools(tools);
            _baselineSeq = seq;
            for (var index = 0; index < tools.Count; index++)
            {
                var tool = tools[index];
                if (tool.DeferLoading == true)
                    _seriesToolsHasDeferred = true;
                _declared[tool.Name] = ids[index];
                _availableSet.Add(tool.Name);
            }
            _seriesTools = [.. ids];
        }

        _headers[seq] = ids!;
        _fallbackHeader = ids;
        _active = [.. ids!];
        InvalidateCache();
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

        if (removals.Count > 0)
            _seriesHasRemovals = true;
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

    private ToolHistory BuildAdditionOnlySnapshot()
    {
        var active = new Dictionary<string, int>(_seriesTools.Count, StringComparer.Ordinal);
        for (var i = 0; i < _seriesTools.Count; i++)
        {
            var id = _seriesTools[i];
            active[_pool[id].Name] = id;
        }
        var baseline = _seriesTools;
        var retainedFrom = 0;
        for (var index = 0; index < _seriesUpdates.Count; index++)
        {
            var update = _seriesUpdates[index];
            var reset = active.Count == 0 && update.AdditionIndexes.Count > 0;
            for (var i = 0; i < update.AdditionIndexes.Count; i++)
            {
                var id = update.AdditionIndexes[i];
                active[_pool[id].Name] = id;
            }
            if (update.Removals.Count > 0)
            {
                reset = true;
                for (var i = 0; i < update.Removals.Count; i++)
                    active.Remove(update.Removals[i]);
            }
            if (reset)
            {
                baseline = [.. active.Values];
                retainedFrom = index + 1;
            }
        }
        var strippedBaseline = StripDeferredIds(baseline);
        var updates = retainedFrom == 0
            ? _seriesUpdates
            : _seriesUpdates.GetRange(retainedFrom, _seriesUpdates.Count - retainedFrom);
        return BuildSnapshot(strippedBaseline, updates);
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

    private List<int> StripDeferredIds(IReadOnlyList<int> ids)
    {
        var result = new List<int>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            var tool = _pool[id];
            if (tool.DeferLoading == true)
                result.Add(InternTool(tool with { DeferLoading = null }));
            else
                result.Add(id);
        }
        return result;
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
        _poolLookup.Clear();
        _headers.Clear();
        _declared.Clear();
        _availableSet.Clear();
        _seriesTools = [];
        _seriesUpdates.Clear();
        _seriesHasRemovals = false;
        _seriesToolsHasDeferred = false;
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
        var json = tool.CanonicalJson();
        if (!_poolLookup.TryGetValue(json, out var id))
        {
            id = _pool.Count;
            _pool.Add(tool);
            _poolLookup[json] = id;
        }
        return id;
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
