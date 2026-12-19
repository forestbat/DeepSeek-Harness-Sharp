using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;

namespace Dsh.Tests;

/**
 * 数据库后端按字节取日志块的索引缓存: 首次构建后随提交延长, 重切与删除会作废它。
 */
public sealed class DatabaseSessionLogChunkTests : IDisposable
{
    private const string TestCwd = "/tmp/dsh-db-chunk";
    private readonly List<string> _roots = [];

    private string NewRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-chunk-{Guid.NewGuid():N}");
        _roots.Add(dir);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static SessionHeader NewHeader()
    {
        var id = SessionId.Create(Guid.NewGuid().ToString("N"));
        return new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 1700000000000,
            Cwd = TestCwd,
            IsSeeded = false,
        };
    }

    private static Session BuildSession(SessionHeader header, int chunks)
    {
        var session = Session.Create(header.Id, header: header);
        session.Append(new TurnStartPayload(1));
        session.Append(new StepStartPayload(1, 1));
        for (var index = 0; index < chunks; index += 1)
            session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, $"tok{index}")));
        return session;
    }

    private static void AssertChunkMatchesSlice(DatabaseSessionPersistence persistence, SessionId id)
    {
        var chunk = persistence.TryReadLogChunk(id, 0, int.MaxValue);
        var slice = persistence.TryReadLogSlice(id, 0, int.MaxValue);
        Assert.NotNull(chunk);
        Assert.NotNull(slice);
        Assert.Equal(slice.Bytes, chunk.Bytes);
        Assert.Equal(slice.ContentHash, chunk.ContentHash);
        Assert.Equal(slice.EventCount, chunk.EventCount);
        Assert.Equal(slice.TotalEventCount, chunk.TotalEventCount);
    }

    [Fact]
    public void WindowPage_UsesTheCoveringFrameAsTheBlock()
    {
        var root = NewRoot();
        var header = NewHeader();
        var session = BuildSession(header, 4_600);
        var events = session.SnapshotEvents();
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"), warn: _ => { });
        using (var handle = persistence.Create(header))
        {
            handle.Append([.. events.Take(4_500)]);
            handle.Flush();
            handle.Append([.. events.Skip(4_500)]);
            handle.Flush();
        }
        var frames = persistence.TryReadLogFrames(header.Id)!.ReadFrames(0, int.MaxValue).ToList();
        Assert.True(frames.Count >= 2);
        var window = persistence.TryOpenWindow(header.Id);
        Assert.NotNull(window);
        var block = window.Value.ReadPage!(frames[0].FirstSeq);
        Assert.Equal(frames[0].EventCount, block.Count);
        Assert.Equal(Enumerable.Range(0, frames[0].EventCount).Select(index => (long)index), block.Select(item => item.Seq));

        var secondFrom = frames[1].FirstSeq;
        var second = window.Value.ReadPage!(secondFrom);
        Assert.Equal(frames[1].EventCount, second.Count);
        Assert.Equal(secondFrom, second[0].Seq);
        Assert.Equal(frames[1].FirstSeq + frames[1].EventCount - 1, second[^1].Seq);
    }

    [Fact]
    public void Reframe_MergesSingleEventFramesButSkipsOpenWriter()
    {
        var root = NewRoot();
        var header = NewHeader();
        var session = BuildSession(header, 24);
        var events = session.SnapshotEvents();
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            writeBatch: new DatabaseWriteBatch(MaxEvents: 1, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1)),
            warn: _ => { });
        using (var handle = persistence.Create(header))
        {
            handle.Append(events);
            handle.Flush();
        }
        Assert.True(persistence.NeedsReframe(header.Id));
        using (var writer = persistence.Open(header.Id, SessionAccess.Write))
        {
            Assert.False(persistence.TryReframeStoredLog(header.Id));
            writer.Close();
        }
        Assert.True(persistence.TryReframeStoredLog(header.Id));
        Assert.False(persistence.NeedsReframe(header.Id));
        using var reader = persistence.Open(header.Id, SessionAccess.Read);
        var restored = reader.Read();
        Assert.Equal(events.Count, restored.Count);
        Assert.Equal(events.Select(item => item.Seq), restored.Select(item => item.Seq));
    }

    [Fact]
    public void LogChunk_ExtendsCachedOffsetsAfterAppend()
    {
        var root = NewRoot();
        var header = NewHeader();
        var session = BuildSession(header, 12);
        var events = session.SnapshotEvents();
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            writeBatch: new DatabaseWriteBatch(MaxEvents: 3, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1)),
            warn: _ => { });
        using var handle = persistence.Create(header);
        handle.Append([.. events.Take(6)]);
        handle.Flush();
        AssertChunkMatchesSlice(persistence, header.Id);
        var before = persistence.TryReadLogChunk(header.Id, 0, int.MaxValue)!;

        handle.Append([.. events.Skip(6)]);
        handle.Flush();
        AssertChunkMatchesSlice(persistence, header.Id);
        var after = persistence.TryReadLogChunk(header.Id, 0, int.MaxValue)!;
        Assert.Equal(events.Count, after.EventCount);
        Assert.True(after.Bytes.Length > before.Bytes.Length);
        var tail = persistence.TryReadLogChunk(header.Id, before.NextByte, int.MaxValue);
        Assert.NotNull(tail);
        Assert.Equal(before.NextByte, tail.FromByte);
    }

    [Fact]
    public void LogChunk_ReframeInvalidatesCachedOffsets()
    {
        var root = NewRoot();
        var header = NewHeader();
        var session = BuildSession(header, 8);
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            writeBatch: new DatabaseWriteBatch(MaxEvents: 1, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1)),
            warn: _ => { });
        using (var handle = persistence.Create(header))
        {
            handle.Append(session.SnapshotEvents());
            handle.Flush();
        }
        AssertChunkMatchesSlice(persistence, header.Id);
        Assert.True(persistence.NeedsReframe(header.Id));
        Assert.True(persistence.TryReframeStoredLog(header.Id));
        Assert.False(persistence.NeedsReframe(header.Id));
        AssertChunkMatchesSlice(persistence, header.Id);
    }

    [Fact]
    public void LogChunk_DeleteAndRecreateInvalidatesCachedOffsets()
    {
        var root = NewRoot();
        var header = NewHeader();
        var first = BuildSession(header, 10);
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            writeBatch: new DatabaseWriteBatch(MaxEvents: 2, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1)),
            warn: _ => { });
        using (var handle = persistence.Create(header))
        {
            handle.Append(first.SnapshotEvents());
            handle.Flush();
        }
        AssertChunkMatchesSlice(persistence, header.Id);
        var before = persistence.TryReadLogChunk(header.Id, 0, int.MaxValue)!;

        persistence.Delete(header.Id);
        var second = BuildSession(header, 4);
        using (var handle = persistence.Create(header))
        {
            handle.Append(second.SnapshotEvents());
            handle.Flush();
        }
        AssertChunkMatchesSlice(persistence, header.Id);
        var after = persistence.TryReadLogChunk(header.Id, 0, int.MaxValue)!;
        Assert.Equal(second.SnapshotEvents().Count, after.EventCount);
        Assert.NotEqual(before.Bytes, after.Bytes);
    }
}
