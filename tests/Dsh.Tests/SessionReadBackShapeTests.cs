using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 回读在**不理想形状**下的完整性 —— 这是"只加载半截"那类事故的复发面。
 *
 * 三条都直接来自历史事故（`会话打不开与只加载一部分-根因与修复-2026-11-20.md`）:
 * 1. 巨型帧: 一帧装下几千上万条, 一页落在帧中间; 回读必须能取出页里没有的那一条, 而不是报错或给空;
 * 2. 索引与日志对不上: 索引被外力改坏后, 回读要跟窗口读一样丢掉索引重切, 而不是"打开很快、点开某条炸";
 * 3. 逐条核对: 回读出来的每一条都必须与直接按帧解码的结果逐字段相同(不是"条数对就行")。
 */
public sealed class SessionReadBackShapeTests : IDisposable
{
    private const string TestCwd = "/tmp/dsh-readback-shape";
    private readonly List<string> _roots = [];

    private string NewRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-readback-shape-{Guid.NewGuid():N}");
        _roots.Add(dir);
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
            catch (IOException)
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

    private static List<SessionEvent> BuildEvents(int count)
        =>
        [
            .. Enumerable.Range(0, count).Select(index => new SessionEvent
            {
                Type = SessionEventTypes.AssistantChunk,
                Seq = index,
                Time = 1700000000000 + index,
                Data = new AssistantChunkPayload(1, index % 5, new StreamChunk.TextDelta(index % 5, $"tok{index}")),
            }),
        ];

    /**
     * **巨型帧**: 一帧装下全部事件, 于是一页(4096)完全落在这一帧内部。
     * 回读必须逐条给出正确的负载, 而且第 4096 条之后的"跨界页"也不能少。
     */
    [Fact]
    public void GiantFrame_ReadsEveryPageBackCorrectly()
    {
        const int count = 12_000;
        var root = NewRoot();
        var header = NewHeader();
        var events = BuildEvents(count);
        var coarse = new JsonlWriteBatch(JsonlWriteBatch.DefaultMaxEvents, TimeSpan.FromMilliseconds(10))
        {
            MaxPlaintextBytes = 256 * 1024 * 1024,
        };
        using (var writer = new JsonlSessionPersistence(root, packChunks: false, writeBatch: coarse).Create(header))
            writer.Append(events);

        using var persistence = new JsonlSessionPersistence(root, warn: _ => { });
        using var handle = persistence.Open(header.Id, SessionAccess.Read);
        var loaded = handle.Read();
        Assert.Equal(count, loaded.Count);
        // 这份日志一帧装完, 所以事件必然走回读(不持有记录切片)。
        Assert.All(loaded, sessionEvent => Assert.NotEqual("record", sessionEvent.PayloadSourceKind));

        // 逐条核对: 每一条都必须能解出自己的负载, 内容与写下去的一致。
        for (var index = 0; index < loaded.Count; index += 1)
        {
            var sessionEvent = loaded[index];
            Assert.Equal(index, sessionEvent.Seq);
            var payload = Assert.IsType<AssistantChunkPayload>(sessionEvent.Data);
            var delta = Assert.IsType<StreamChunk.TextDelta>(payload.Chunk);
            Assert.Equal($"tok{index}", delta.Text);
        }
    }

    /**
     * **索引被改坏**: 回读必须与窗口读一样走"丢掉索引重切", 而不是抛异常或返回空。
     * 这条钉的是历史事故里那个"打开很快、点开某条消息才炸"的形态。
     */
    [Fact]
    public void CorruptFrameIndex_StillReadsEveryPayloadBack()
    {
        const int count = 9_000;
        var root = NewRoot();
        var header = NewHeader();
        using (var writer = new JsonlSessionPersistence(root, packChunks: false,
                   writeBatch: new JsonlWriteBatch(1, JsonlWriteBatch.DefaultInterval)).Create(header))
            writer.Append(BuildEvents(count));

        var logPath = JsonlLayout.LogPath(root, header.Cwd, header.Id, JsonlCompression.Zstd);
        var sidecar = $"{logPath}.frames";
        Assert.True(File.Exists(sidecar), "precondition: 写盘时应当已经写出帧索引");
        // 把索引的边整个改坏: 之后的帧边界全部对不上。
        var bytes = File.ReadAllBytes(sidecar);
        for (var slot = 24; slot < bytes.Length; slot += 7)
            bytes[slot] ^= 0xFF;
        File.WriteAllBytes(sidecar, bytes);

        using var persistence = new JsonlSessionPersistence(root, warn: _ => { });
        using var handle = persistence.Open(header.Id, SessionAccess.Read);
        var loaded = handle.Read();
        Assert.Equal(count, loaded.Count);
        for (var index = 0; index < loaded.Count; index += 1)
        {
            var payload = Assert.IsType<AssistantChunkPayload>(loaded[index].Data);
            Assert.Equal($"tok{index}", Assert.IsType<StreamChunk.TextDelta>(payload.Chunk).Text);
        }
    }

    /** 稀疏访问: 只取每隔一段的若干条(模拟跳到某条消息), 内容同样必须精确。 */
    [Fact]
    public void SparseAccess_ReturnsTheExactRecords()
    {
        const int count = 20_000;
        var root = NewRoot();
        var header = NewHeader();
        using (var writer = new JsonlSessionPersistence(root, packChunks: false,
                   writeBatch: new JsonlWriteBatch(500, JsonlWriteBatch.DefaultInterval)).Create(header))
            writer.Append(BuildEvents(count));

        using var persistence = new JsonlSessionPersistence(root, warn: _ => { });
        using var handle = persistence.Open(header.Id, SessionAccess.Read);
        var loaded = handle.Read();
        foreach (var seq in new long[] { 0, 1, 4_095, 4_096, 4_097, 8_191, count / 2, count - 1 })
        {
            var payload = Assert.IsType<AssistantChunkPayload>(loaded[(int)seq].Data);
            Assert.Equal($"tok{seq}", Assert.IsType<StreamChunk.TextDelta>(payload.Chunk).Text);
        }
        // 反序访问(时间线、LastEventWhere 那种走法)同样要正确。
        for (var seq = count - 1; seq >= 0; seq -= 997)
        {
            var payload = Assert.IsType<AssistantChunkPayload>(loaded[seq].Data);
            Assert.Equal($"tok{seq}", Assert.IsType<StreamChunk.TextDelta>(payload.Chunk).Text);
        }
    }
}
