using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Persistence.Database;

/**
 * 数据库后端的读侧派生缓存: 头帧只解一次, 已解出的帧事件按弱引用保留最近读过的一帧。
 *
 * 这些缓存都只是加速: 帧只追加, 旧帧内容不变; 删除、导入与重切时整份作废。
 */
public sealed partial class DatabaseSessionPersistence
{
    private readonly ConcurrentDictionary<SessionId, HeaderFrameCacheEntry> _headerFrames = new();
    private readonly ConcurrentDictionary<SessionId, FramePayloadCache> _framePayloads = new();

    private sealed record HeaderFrameCacheEntry(byte[] Frame, SessionStorageMetadata Decoded);

    private SessionStorageMetadata DecodeHeaderFrameCached(SessionId id, byte[] frame)
    {
        if (_headerFrames.TryGetValue(id, out var cached) && frame.AsSpan().SequenceEqual(cached.Frame))
            return cached.Decoded;
        var decoded = SessionRowCodec.DecodeHeaderFrame(frame);
        _headerFrames[id] = new HeaderFrameCacheEntry(frame, decoded);
        return decoded;
    }

    private void InvalidateReadCaches(SessionId id)
    {
        _byteIndexes.TryRemove(id, out _);
        _headerFrames.TryRemove(id, out _);
        _framePayloads.TryRemove(id, out _);
        _reframePlans.TryRemove(id, out _);
    }

    private FramePayloadCache PayloadCache(SessionId id)
        => _framePayloads.GetOrAdd(id, static _ => new FramePayloadCache());

    private IReadOnlyList<SessionEvent> FrameEvents(SessionId id, long firstSeq, int eventCount, byte[] bytes)
    {
        var cache = PayloadCache(id);
        if (cache.Get(firstSeq) is { } cached)
            return cached;
        var decoded = DecodeFrameEvents(bytes, firstSeq, eventCount);
        cache.Store(firstSeq, decoded);
        return decoded;
    }

    private static List<SessionEvent> DecodeFrameEvents(ReadOnlySpan<byte> bytes, long firstSeq, int eventCount)
        => SessionLogFrameCodec.DecodeFrame(bytes, firstSeq, eventCount);

    private List<SessionEvent>[] DecodeFrameRows(SessionId id,
        IReadOnlyList<(long FirstSeq, int EventCount, byte[] Bytes)> rows)
    {
        var cache = PayloadCache(id);
        var decoded = new List<SessionEvent>?[rows.Count];
        for (var index = 0; index < rows.Count; index += 1)
            decoded[index] = cache.Get(rows[index].FirstSeq);
        var missing = 0;
        for (var index = 0; index < rows.Count; index += 1)
        {
            if (decoded[index] is null)
                missing += 1;
        }
        if (missing == 1)
        {
            for (var index = 0; index < rows.Count; index += 1)
            {
                if (decoded[index] is not null)
                    continue;
                decoded[index] = DecodeFrameEvents(rows[index].Bytes, rows[index].FirstSeq, rows[index].EventCount);
                cache.Store(rows[index].FirstSeq, decoded[index]!);
                break;
            }
        }
        else if (missing > 1)
        {
            try
            {
                Parallel.For(0, rows.Count, index =>
                {
                    if (decoded[index] is null)
                    {
                        decoded[index] = DecodeFrameEvents(rows[index].Bytes, rows[index].FirstSeq,
                            rows[index].EventCount);
                    }
                });
            }
            catch (AggregateException error) when (error.InnerExceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(error.InnerExceptions[0]).Throw();
            }
            for (var index = 0; index < rows.Count; index += 1)
            {
                if (decoded[index] is { } events && cache.Get(rows[index].FirstSeq) is null)
                    cache.Store(rows[index].FirstSeq, events);
            }
        }
        return [.. decoded.Select(events => events!)];
    }

    private sealed class FramePayloadCache
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<long, WeakReference<List<SessionEvent>>> _blocks = [];
        private long _pinnedSeq = long.MinValue;
        private List<SessionEvent>? _pinned;

        public List<SessionEvent>? Get(long firstSeq)
        {
            lock (_gate)
            {
                if (_pinned is { } pinned && _pinnedSeq == firstSeq)
                    return pinned;
                if (!_blocks.TryGetValue(firstSeq, out var reference))
                    return null;
                if (reference.TryGetTarget(out var events))
                    return events;
                _blocks.Remove(firstSeq);
                return null;
            }
        }

        public void Store(long firstSeq, List<SessionEvent> events)
        {
            lock (_gate)
            {
                _blocks[firstSeq] = new WeakReference<List<SessionEvent>>(events);
                _pinnedSeq = firstSeq;
                _pinned = events;
            }
        }
    }
}
