using Dsh.Core;

namespace Dsh.SessionQuery;

/** 无 SQLite/FTS5 时在会话事件文本上做不区分大小写的子串匹配,多个词以 AND 组合。 */
public sealed class InMemorySessionTextSearch : ISessionTextSearch
{
    private readonly List<IndexedSession> _sessions = [];
    private readonly Dictionary<string, SessionIndexState> _states = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, SessionIndexState> LoadStates()
        => new Dictionary<string, SessionIndexState>(_states, StringComparer.Ordinal);

    public void IndexEvents(string sessionId, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default)
    {
        var indexed = Extract(entries, cancellationToken);
        _sessions.RemoveAll(session => string.Equals(session.Id, sessionId, StringComparison.Ordinal));
        _sessions.Add(new IndexedSession(sessionId, indexed));
        _states[sessionId] = state;
    }

    public bool AppendEvents(string sessionId, long fromSeq, IReadOnlyList<SessionTextEntry> entries, SessionIndexState state, CancellationToken cancellationToken = default)
    {
        if (!_states.TryGetValue(sessionId, out var known) || known.Seq != fromSeq)
            return false;
        var indexed = Extract(entries, cancellationToken);
        if (_sessions.Find(session => string.Equals(session.Id, sessionId, StringComparison.Ordinal)) is { } existing)
            existing.Entries.AddRange(indexed);
        else
            _sessions.Add(new IndexedSession(sessionId, indexed));
        _states[sessionId] = state;
        return true;
    }

    public void RemoveSession(string sessionId)
    {
        _sessions.RemoveAll(session => string.Equals(session.Id, sessionId, StringComparison.Ordinal));
        _states.Remove(sessionId);
    }

    private static List<IndexedEvent> Extract(IReadOnlyList<SessionTextEntry> entries, CancellationToken cancellationToken)
    {
        var indexed = new List<IndexedEvent>();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Text.Length > 0)
                indexed.Add(new IndexedEvent(entry.Seq, entry.Type, entry.Text));
        }
        return indexed;
    }

    public IReadOnlyList<SessionQueryHit> Search(string query, int limit, CancellationToken cancellationToken = default)
    {
        var terms = SessionTextSearchFactory.Split(query)
            .Select(SessionTextSearchFactory.Bare)
            .Where(term => term.Length > 0)
            .ToList();
        if (terms.Count == 0)
            return [];
        var hits = new List<SessionQueryHit>();
        foreach (var session in _sessions)
        {
            foreach (var entry in session.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!terms.All(term => entry.Text.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    continue;
                hits.Add(new SessionQueryHit(session.Id, entry.Seq, entry.Type, Snippet(entry.Text, terms[0])));
                if (hits.Count >= limit)
                    return hits;
            }
        }
        return hits;
    }

    public void Dispose()
    {
        _sessions.Clear();
        _states.Clear();
    }

    private static string Snippet(string text, string term)
    {
        var flat = text.Replace('\n', ' ');
        var start = flat.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return flat;
        var end = start + term.Length;
        return $"{flat[..start]}[{flat[start..end]}]{flat[end..]}";
    }

    private sealed record IndexedSession(string Id, List<IndexedEvent> Entries);

    private sealed record IndexedEvent(long Seq, string Type, string Text);
}
