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

    public static ReadOnlyMemory<byte> EncodeMeta(SurfaceFoldSnapshot fold)
    {
        if (fold.MetaCache.Value is { } cache)
            return cache.Encode(fold);
        var meta = new SurfaceFoldMeta(
            fold.RequestHeader,
            fold.RequestContext,
            fold.ToolHistory,
            fold.ToolHistoryLastSeq,
            fold.OffloadedImages,
            OffloadTracked: fold.OffloadTracked);
        return JsonSerializer.SerializeToUtf8Bytes(meta, DshCoreJsonContext.Default.SurfaceFoldMeta);
    }

    public static bool ResolveOffloadTracked(SurfaceFoldMeta? meta)
        => meta?.OffloadTracked ?? meta?.OffloadedImages is not { Count: > 0 };

    public static SurfaceFoldMeta? DecodeMeta(ReadOnlySpan<byte> payload)
    {
        try
        {
            var meta = JsonSerializer.Deserialize(payload, DshCoreJsonContext.Default.SurfaceFoldMeta);
            if (meta?.OffloadedImages is { Count: > 0 } offloaded && offloaded.Any(target => target is null || target.ImageIndexes is null))
            {
                var cleaned = offloaded.Where(target => target is not null && target.ImageIndexes is not null).ToList();
                meta = meta with { OffloadedImages = cleaned.Count == 0 ? null : cleaned };
            }
            return meta;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}


