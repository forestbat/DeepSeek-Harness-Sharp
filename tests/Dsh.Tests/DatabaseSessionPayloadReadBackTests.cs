using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;

namespace Dsh.Tests;

/**
 * 数据库后端全量打开的负载回读: 事件只留信封, 负载按序号从所在帧取回。
 *
 * 关键不变量:
 * 1. 干净日志的全量读取不持有解压明文切片, 访问负载后内容与直接读一致;
 * 2. 回读按帧缓存且覆盖任意帧形状, 顺序/稀疏/倒序访问都正确;
 * 3. 追加与重切之后, 已返回的事件仍能按序号回读自己的负载。
 */
public sealed class DatabaseSessionPayloadReadBackTests : IDisposable
{
    private const string TestCwd = "/tmp/dsh-db-readback";
    private const int EventCount = 400;
    private readonly List<string> _roots = [];

    private string NewRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-db-readback-{Guid.NewGuid():N}");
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

    /** chunk 事件不在打开期必读类型里, 必然走回读 —— 用它钉住回读路径。 */
    private static List<SessionEvent> BuildEvents(int count, int start = 0)
        => [.. Enumerable.Range(start, count).Select(index => new SessionEvent
        {
            Type = SessionEventTypes.AssistantChunk,
            Seq = index,
            Time = 1700000000000 + index,
            Data = new AssistantChunkPayload(1, index % 3, new StreamChunk.TextDelta(0, $"tok{index}")),
        })];

    private static DatabaseSessionPersistence NewPersistence(string root, DatabaseWriteBatch? batch = null,
        bool packChunks = false)
        => new(Path.Combine(root, "sessions.db"), writeBatch: batch, packChunks: packChunks, warn: _ => { });

    private static void Write(string root, SessionHeader header, List<SessionEvent> events, DatabaseWriteBatch batch)
    {
        using var persistence = NewPersistence(root, batch);
        using var writer = persistence.Create(header);
        writer.Append(events);
        writer.Flush();
    }

    private static void AssertPayload(IReadOnlyList<SessionEvent> events, long seq)
    {
        Assert.Equal(seq, events[(int)seq].Seq);
        var payload = Assert.IsType<AssistantChunkPayload>(events[(int)seq].Data);
        var delta = Assert.IsType<StreamChunk.TextDelta>(payload.Chunk);
        Assert.Equal($"tok{seq}", delta.Text);
    }

    [Fact]
    public void FullRead_DoesNotKeepRecordSlices_AndReadsPayloadBack()
    {
        var root = NewRoot();
        var header = NewHeader();
        Write(root, header, BuildEvents(EventCount), new DatabaseWriteBatch(37, 4096, TimeSpan.FromMilliseconds(1)));

        using var persistence = NewPersistence(root);
        var loaded = ReadAll(persistence, header.Id);
        Assert.Equal(EventCount, loaded.Count);
        Assert.All(loaded, sessionEvent => Assert.NotEqual("record", sessionEvent.PayloadSourceKind));
        Assert.All(loaded, sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        Assert.All(loaded, sessionEvent => Assert.Equal(0, sessionEvent.RecordLength));

        // 头、中间、尾与帧边界附近都抽查; 访问时句柄已经关闭, 负载仍由持久化层回读。
        foreach (var seq in new long[] { 0, 1, 36, 37, 38, EventCount / 2, EventCount - 1 })
            AssertPayload(loaded, seq);
        Assert.Equal("materialized", loaded[0].PayloadSourceKind);
        Assert.Equal("materialized", loaded[1].PayloadSourceKind);
        Assert.Equal("readback", loaded[2].PayloadSourceKind);
    }

    [Fact]
    public void GiantFrame_SparseAndReverseAccess_ReadsExactPayloads()
    {
        const int count = 5_000;
        var root = NewRoot();
        var header = NewHeader();
        // 一帧装下全部事件: 回读必须能在同一巨帧内按序号精确定位, 而不是重新打印或漏条。
        Write(root, header, BuildEvents(count), new DatabaseWriteBatch(int.MaxValue, 256 * 1024 * 1024,
            TimeSpan.FromMilliseconds(1)));

        using var persistence = NewPersistence(root);
        var loaded = ReadAll(persistence, header.Id);
        Assert.Equal(count, loaded.Count);
        Assert.All(loaded, sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        foreach (var seq in new long[] { 0, 1, 4_095, 4_096, 4_097, count / 2, count - 1 })
            AssertPayload(loaded, seq);
        for (var seq = count - 1; seq >= 0; seq -= 997)
            AssertPayload(loaded, seq);
        for (var seq = 0; seq < count; seq += 1)
            AssertPayload(loaded, seq);
    }

    [Fact]
    public void FullRead_AfterAppendAndReframe_StillReadsEveryPayloadBack()
    {
        var root = NewRoot();
        var header = NewHeader();
        var batch = new DatabaseWriteBatch(1, 1024, TimeSpan.FromMilliseconds(1));
        Write(root, header, BuildEvents(120), batch);

        using var persistence = NewPersistence(root, batch);
        var first = ReadAll(persistence, header.Id);
        Assert.All(first, sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        AssertPayload(first, 0);
        AssertPayload(first, 60);

        using (var writer = persistence.Open(header.Id, SessionAccess.Write))
        {
            writer.Append(BuildEvents(80, 120));
            writer.Flush();
        }
        AssertPayload(first, 119);
        var appended = ReadAll(persistence, header.Id);
        Assert.Equal(200, appended.Count);
        AssertPayload(appended, 199);

        Assert.True(persistence.TryReframeStoredLog(header.Id));
        // 重切改变了帧边界; 之前读出来的事件和重新读取的事件都要按序号取回各自负载。
        AssertPayload(first, 60);
        AssertPayload(first, 119);
        var reframed = ReadAll(persistence, header.Id);
        Assert.Equal(200, reframed.Count);
        Assert.All(reframed, sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        foreach (var seq in new long[] { 0, 1, 61, 120, 199 })
            AssertPayload(reframed, seq);
    }

    [Fact]
    public void PolicyLookup_DoesNotMaterializePayloads()
    {
        var root = NewRoot();
        var header = NewHeader();
        var batch = new DatabaseWriteBatch(37, 4096, TimeSpan.FromMilliseconds(1));
        using (var persistence = NewPersistence(root, batch))
        using (var writer = persistence.Create(header))
        {
            writer.Append(BuildEvents(EventCount));
            writer.Append([
                new SessionEvent
                {
                    Type = ApprovalEvents.Policy,
                    Seq = EventCount,
                    Time = 1700000009999,
                    Data = new ApprovalPolicyPayload(ApprovalPolicy.Never),
                },
            ]);
            writer.Flush();
        }

        using var reopened = NewPersistence(root);
        var loaded = ReadAll(reopened, header.Id);
        var session = Session.FromRestore(header.Id, loaded, header, 0);
        Assert.Equal(ApprovalPolicy.Never, ApprovalService.OverrideOf(session));
        Assert.False(ApprovalService.HasGrant(session, "shell"));
        Assert.All(loaded.Take(EventCount), sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
    }

    private static IReadOnlyList<SessionEvent> ReadAll(DatabaseSessionPersistence persistence, SessionId id)
    {
        using var handle = persistence.Open(id, SessionAccess.Read);
        return handle.Read();
    }
}
