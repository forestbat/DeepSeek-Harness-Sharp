using Dsh.Llm;

namespace Dsh.Core;

/** Incrementally folds committed request headers and developer tool updates into a capability-independent tool history. */
internal sealed class ToolHistoryFold
{
    private sealed record HeaderEntry(long Seq, IReadOnlyList<int> ToolIndexes);
    private sealed record StoredUpdate(MessageId MessageId, IReadOnlyList<int> AdditionIndexes);

    private readonly List<ToolSchema> _pool = [];
    private readonly List<string> _poolJson = [];
    private readonly Dictionary<string, int> _poolLookup = new(StringComparer.Ordinal);
    private readonly Dictionary<long, HeaderEntry> _headers = [];
    private readonly Dictionary<string, int> _declared = new(StringComparer.Ordinal);
    private List<int> _active = [];
    private readonly List<string> _available = [];
    private readonly HashSet<string> _availableSet = new(StringComparer.Ordinal);
    private long? _baselineSeq;
    private List<int> _seriesTools = [];
    private readonly List<StoredUpdate> _seriesUpdates = [];

    public void Reset()
    {
        _pool.Clear();
        _poolJson.Clear();
        _poolLookup.Clear();
        _headers.Clear();
        _declared.Clear();
        _active = [];
        _available.Clear();
        _availableSet.Clear();
        _baselineSeq = null;
        _seriesTools = [];
        _seriesUpdates.Clear();
    }

    public void Apply(SessionEvent sessionEvent)
    {
        switch (sessionEvent.Type)
        {
            case SessionEventTypes.RequestHeader when sessionEvent.Data is RequestHeaderPayload header:
                ApplyHeader(sessionEvent.Seq, header);
                break;
            case SessionEventTypes.DeveloperMessage when sessionEvent.Data is DeveloperMessagePayload developer:
                ApplyDeveloper(developer);
                break;
        }
    }

    public ToolHistory Snapshot()
    {
        if (_active.Count != _available.Count
            || _active.Any(id => !_availableSet.Contains(_pool[id].Name)))
        {
            return new ToolHistory(LookupTools(_active), []);
        }

        var updates = new List<ToolHistoryUpdate>(_seriesUpdates.Count);
        foreach (var update in _seriesUpdates)
            updates.Add(new ToolHistoryUpdate(update.MessageId, LookupTools(update.AdditionIndexes)));
        return new ToolHistory(LookupTools(_seriesTools), updates);
    }

    private void ApplyHeader(long seq, RequestHeaderPayload payload)
    {
        var tools = payload.Header.Tools ?? [];
        var ids = InternTools(tools);
        _headers[seq] = new HeaderEntry(seq, ids);

        var redeclared = false;
        for (var index = 0; index < tools.Count; index++)
        {
            if (_declared.TryGetValue(tools[index].Name, out var prior) && prior != ids[index])
            {
                redeclared = true;
                break;
            }
        }

        if (_baselineSeq is null
            || payload.Reason == RequestHeaderReasons.Series
            || payload.StartsSeries
            || redeclared)
        {
            _baselineSeq = seq;
            _declared.Clear();
            for (var index = 0; index < tools.Count; index++)
                _declared[tools[index].Name] = ids[index];
            _seriesTools = [.. ids];
            _seriesUpdates.Clear();
            _available.Clear();
            _availableSet.Clear();
            foreach (var tool in tools)
            {
                if (_availableSet.Add(tool.Name))
                    _available.Add(tool.Name);
            }
        }

        _active = [.. ids];
    }

    private void ApplyDeveloper(DeveloperMessagePayload payload)
    {
        HeaderEntry? header = null;
        if (payload.HeaderSeq is { } headerSeq && !_headers.TryGetValue(headerSeq, out header))
            header = null;

        var additions = new List<int>();
        foreach (var block in payload.Message.Content)
        {
            if (block is ToolAdditionBlock addition)
            {
                if (header is null)
                    throw new InvalidOperationException($"tool history: missing header {payload.HeaderSeq} for {addition.ToolName}");
                var match = header.ToolIndexes.FirstOrDefault(id => _pool[id].Name == addition.ToolName);
                var found = header.ToolIndexes.Any(id => _pool[id].Name == addition.ToolName);
                if (!found)
                    throw new InvalidOperationException($"tool history: missing definition for {addition.ToolName}");
                additions.Add(match);
                _declared[addition.ToolName] = match;
                if (_availableSet.Add(addition.ToolName))
                    _available.Add(addition.ToolName);
            }
            else if (block is ToolRemovalBlock removal && _availableSet.Remove(removal.ToolName))
            {
                _available.RemoveAll(name => name == removal.ToolName);
            }
        }

        _seriesUpdates.Add(new StoredUpdate(payload.Message.Id, additions));
    }

    private List<int> InternTools(IReadOnlyList<ToolSchema> tools)
    {
        var ids = new List<int>(tools.Count);
        foreach (var tool in tools)
        {
            var json = DshJson.Serialize(tool);
            if (!_poolLookup.TryGetValue(json, out var id))
            {
                id = _pool.Count;
                _pool.Add(tool);
                _poolJson.Add(json);
                _poolLookup[json] = id;
            }
            ids.Add(id);
        }
        return ids;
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
