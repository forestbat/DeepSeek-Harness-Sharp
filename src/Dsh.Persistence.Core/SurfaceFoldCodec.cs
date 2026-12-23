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

    /** Bounded per-SessionId meta cache keyed by structural content hash so interleaved sessions hit cleanly and mutable schema edits invalidate immediately. */
    internal sealed class MetaCache
    {
        private const int MaxSessions = 8;
        private readonly Lock _gate = new();
        private readonly Dictionary<SessionId, (ulong Digest, long? LastSeq, byte[] Bytes)> _entries = [];

        public byte[] Encode(SessionId id, SurfaceFoldSnapshot fold)
        {
            var digest = ComputeDigest(fold);
            lock (_gate)
            {
                if (_entries.TryGetValue(id, out var cached)
                    && cached.Digest == digest
                    && cached.LastSeq == fold.ToolHistoryLastSeq)
                {
                    return cached.Bytes;
                }
            }
            var encoded = EncodeMeta(fold);
            lock (_gate)
            {
                if (_entries.Count >= MaxSessions && !_entries.ContainsKey(id))
                    _entries.Clear();
                _entries[id] = (digest, fold.ToolHistoryLastSeq, encoded);
            }
            return encoded;
        }

        public void Clear()
        {
            lock (_gate)
                _entries.Clear();
        }

        private static ulong ComputeDigest(SurfaceFoldSnapshot fold)
        {
            var hash = (ulong)HashCode.Combine(
                fold.RequestHeader?.Config,
                fold.RequestHeader?.AdapterDefaults,
                fold.RequestContext);
            if (fold.RequestHeader?.Tools is { } tools)
            {
                for (var i = 0; i < tools.Count; i++)
                    hash = unchecked(hash * 0x100000001B3UL ^ tools[i].StructuralHash());
            }
            if (fold.ToolHistory is { } history)
            {
                for (var i = 0; i < history.Tools.Count; i++)
                    hash = unchecked(hash * 0x100000001B3UL ^ history.Tools[i].StructuralHash());
                for (var i = 0; i < history.Updates.Count; i++)
                {
                    var u = history.Updates[i];
                    hash = unchecked(hash * 0x100000001B3UL ^ (ulong)StringComparer.Ordinal.GetHashCode(u.MessageId.Value));
                    for (var j = 0; j < u.Additions.Count; j++)
                        hash = unchecked(hash * 0x100000001B3UL ^ u.Additions[j].StructuralHash());
                    for (var j = 0; j < u.Removals.Count; j++)
                        hash = unchecked(hash * 0x100000001B3UL ^ (ulong)StringComparer.Ordinal.GetHashCode(u.Removals[j]));
                }
            }
            return hash;
        }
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


