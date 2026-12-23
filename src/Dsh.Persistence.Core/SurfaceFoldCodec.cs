using System.Text.Json;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Persistence;

/**
 * 表面折叠检查点的编码: 节点序号按差值 varint 存, 尾部信息(request/header、request/context)单独一段 JSON。
 *
 * JSONL 后端的 `.surface` 旁车与数据库后端的 `surface_fold` 行共用这一份格式 —— 同一份检查点在两个后端之间
 * 搬动时不至于因为编码不同而失效。
 */
internal static class SurfaceFoldCodec
{
    public static byte[] EncodeNodes(IReadOnlyList<long> nodes)
    {
        var buffer = new List<byte>(nodes.Count * 2);
        long previous = 0;
        foreach (var seq in nodes)
        {
            var delta = seq - previous;
            previous = seq;
            var value = (ulong)delta;
            while (value >= 0x80)
            {
                buffer.Add((byte)(value | 0x80));
                value >>= 7;
            }
            buffer.Add((byte)value);
        }
        return [.. buffer];
    }

    /** 没有节点条数时按负载解到底: 数据库只存事件条数, 不另存节点数。 */
    public static List<long> DecodeAll(byte[] payload) => DecodeNodes(payload, int.MaxValue);

    public static List<long> DecodeNodes(byte[] payload, int count)
    {
        var nodes = new List<long>(Math.Min(count, payload.Length));
        long previous = 0;
        var cursor = 0;
        while (cursor < payload.Length && nodes.Count < count)
        {
            ulong value = 0;
            var shift = 0;
            while (cursor < payload.Length)
            {
                var current = payload[cursor];
                cursor += 1;
                value |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                    break;
                shift += 7;
            }
            previous += (long)value;
            nodes.Add(previous);
        }
        if (nodes.Count != count && count != int.MaxValue)
            throw new FormatException("surface fold nodes are truncated");
        return nodes;
    }

    public static byte[] EncodeMeta(SurfaceFoldSnapshot fold)
    {
        var meta = new SurfaceFoldMeta(fold.RequestHeader, fold.RequestContext, fold.ToolHistory, fold.ToolHistoryLastSeq);
        return JsonSerializer.SerializeToUtf8Bytes(meta, DshCoreJsonContext.Default.SurfaceFoldMeta);
    }

    /** Per-session meta cache keyed by SessionId with exact structural comparison over cloned schema snapshots. */
    internal sealed class MetaCache
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<SessionId, (SurfaceFoldMeta Snapshot, byte[] Bytes)> _entries = [];

        public byte[] Encode(SessionId id, SurfaceFoldSnapshot fold)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(id, out var cached) && MetaMatches(cached.Snapshot, fold))
                    return cached.Bytes;
            }
            var snapshot = new SurfaceFoldMeta(CloneHeader(fold.RequestHeader), fold.RequestContext, CloneHistory(fold.ToolHistory), fold.ToolHistoryLastSeq);
            var encoded = JsonSerializer.SerializeToUtf8Bytes(snapshot, DshCoreJsonContext.Default.SurfaceFoldMeta);
            lock (_gate)
                _entries[id] = (snapshot, encoded);
            return encoded;
        }

        public void Remove(SessionId id)
        {
            lock (_gate)
                _entries.Remove(id);
        }

        public void Clear()
        {
            lock (_gate)
                _entries.Clear();
        }

        private static bool MetaMatches(SurfaceFoldMeta cached, SurfaceFoldSnapshot fold)
            => cached.ToolHistoryLastSeq == fold.ToolHistoryLastSeq
                && Equals(cached.RequestContext, fold.RequestContext)
                && HeaderMatches(cached.RequestHeader, fold.RequestHeader)
                && HistoryMatches(cached.ToolHistory, fold.ToolHistory);

        private static bool HeaderMatches(EpochHeader? a, EpochHeader? b)
        {
            if (a is null || b is null)
                return a is null && b is null;
            return a.Config.Equals(b.Config)
                && Equals(a.AdapterDefaults, b.AdapterDefaults)
                && ToolListsMatch(a.Tools, b.Tools);
        }

        private static bool HistoryMatches(ToolHistory? a, ToolHistory? b)
        {
            if (a is null || b is null)
                return a is null && b is null;
            if (!ToolListsMatch(a.Tools, b.Tools) || a.Updates.Count != b.Updates.Count)
                return false;
            for (var i = 0; i < a.Updates.Count; i++)
            {
                var ua = a.Updates[i];
                var ub = b.Updates[i];
                if (ua.MessageId != ub.MessageId
                    || !ToolListsMatch(ua.Additions, ub.Additions)
                    || !ua.Removals.SequenceEqual(ub.Removals))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ToolListsMatch(IReadOnlyList<ToolSchema>? a, IReadOnlyList<ToolSchema>? b)
        {
            if (a is null || b is null)
                return a is null && b is null;
            if (a.Count != b.Count)
                return false;
            for (var i = 0; i < a.Count; i++)
            {
                if (!ToolSchema.StructurallyEquals(a[i], b[i]))
                    return false;
            }
            return true;
        }

        private static EpochHeader? CloneHeader(EpochHeader? header)
            => header is null
                ? null
                : header with
                {
                    Config = header.Config.Stop is { } stop ? header.Config with { Stop = [.. stop] } : header.Config,
                    Tools = CloneTools(header.Tools),
                };

        private static ToolHistory? CloneHistory(ToolHistory? history)
            => history is null
                ? null
                : new ToolHistory(
                    CloneTools(history.Tools) ?? [],
                    [.. history.Updates.Select(u => u with { Additions = CloneTools(u.Additions) ?? [] })]);

        private static IReadOnlyList<ToolSchema>? CloneTools(IReadOnlyList<ToolSchema>? tools)
            => tools is null ? null : [.. tools.Select(t => t with { Parameters = (System.Text.Json.Nodes.JsonObject)t.Parameters.DeepClone() })];
    }

    public static SurfaceFoldMeta? DecodeMeta(byte[] payload)
    {
        try
        {
            return JsonSerializer.Deserialize(payload, DshCoreJsonContext.Default.SurfaceFoldMeta);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}


