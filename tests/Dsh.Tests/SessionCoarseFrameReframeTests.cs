using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 帧粒度退化的日志(整段历史一帧)在写打开时按现在的帧预算重写一遍。
 *
 * 现场形状: 15MB 的日志里有一帧 10.1MB 压缩 / 163.7MB 明文, 任何落在它里面的一页都要整帧解压(3–5s),
 * 于是"往上翻更早的历史"根本没法做。重写只改帧边界, 事件一条不差。
 */
public sealed class SessionCoarseFrameReframeTests : IDisposable
{
    /** 一帧要装到 8MB 明文(帧预算 × 8)才算退化: 30k 条事件正好越过这条线。 */
    private const int EventCount = 30_000;

    /** 合并用例的条数: 只要"帧数远多于预算应有的数量"成立就够了。 */
    private const int MergeEventCount = 4_000;
    private readonly List<string> _roots = [];

    [Fact]
    public void WriteOpen_ReframesALogWhoseFramesAreTooCoarseToPage()
    {
        var root = NewRoot();
        var header = NewHeader(root);
        var events = BuildEvents(header, EventCount);
        // 造出"一帧装下整段历史"的老形状: 写批次给一个巨大的明文字节预算。
        var coarse = new JsonlWriteBatch(int.MaxValue, TimeSpan.FromMilliseconds(10))
        {
            MaxPlaintextBytes = 256 * 1024 * 1024,
        };
        using (var writer = new JsonlSessionPersistence(root, packChunks: false, writeBatch: coarse).Create(header))
            writer.Append(events);

        var logPath = JsonlLayout.LogPath(root, header.Cwd, header.Id, JsonlCompression.Zstd);
        var before = SessionLogIndex.TryLoad(logPath);
        Assert.NotNull(before);
        var coarseSizes = PlaintextSizes(logPath, before);
        Assert.True(coarseSizes.Skip(1).Any(size => size > JsonlWriteBatch.DefaultMaxPlaintextBytes),
            $"precondition: some frame must exceed the write budget, got [{string.Join(",", coarseSizes.Skip(1))}]");

        var warnings = new List<string>();
        using (var store = new JsonlSessionPersistence(root, warn: warnings.Add))
        {
            using var writer = store.Open(header.Id, SessionAccess.Write);
            Assert.Equal(events.Count, writer.Count);
        }

        Assert.Contains(warnings, warning => warning.Contains("re-framed", StringComparison.Ordinal));
        var after = SessionLogIndex.TryLoad(logPath);
        Assert.NotNull(after);
        Assert.True(after.Frames.Count > before.Frames.Count,
            $"the log must be cut into more frames than before ({before.Frames.Count} -> {after.Frames.Count})");
        // 重写之后每一帧都小到"翻一页只解一帧": 明文回到帧预算以内。
        var sizes = PlaintextSizes(logPath, after);
        foreach (var (size, slot) in sizes.Select((size, slot) => (size, slot)).Skip(1))
            Assert.True(size <= JsonlWriteBatch.DefaultMaxPlaintextBytes,
                $"frame {slot} still holds {size} plaintext bytes");

        // 事件一条不差, 序号也连续。
        using var reopened = new JsonlSessionPersistence(root);
        using var reader = reopened.Open(header.Id, SessionAccess.Read);
        var restored = reader.Read();
        Assert.Equal(events.Count, restored.Count);
        for (var index = 0; index < restored.Count; index += 1)
        {
            Assert.Equal(events[index].Seq, restored[index].Seq);
            Assert.Equal(events[index].Data.GetType(), restored[index].Data.GetType());
        }
    }

    /** 正常的帧粒度不该被重写: 重写会改文件的修改时间, 也会白付一次整份压缩。 */
    [Fact]
    public void WriteOpen_LeavesAWellFramedLogAlone()
    {
        var root = NewRoot();
        var header = NewHeader(root);
        var events = BuildEvents(header, EventCount);
        using (var writer = new JsonlSessionPersistence(root).Create(header))
        {
            for (var offset = 0; offset < events.Count; offset += 500)
                writer.Append([.. events.Skip(offset).Take(500)]);
        }
        var logPath = JsonlLayout.LogPath(root, header.Cwd, header.Id, JsonlCompression.Zstd);
        var stamp = new FileInfo(logPath).LastWriteTimeUtc;

        var warnings = new List<string>();
        using (var store = new JsonlSessionPersistence(root, warn: warnings.Add))
        {
            using var writer = store.Open(header.Id, SessionAccess.Write);
            Assert.Equal(events.Count, writer.Count);
        }

        Assert.DoesNotContain(warnings, warning => warning.Contains("re-framed", StringComparison.Ordinal));
        Assert.Equal(stamp, new FileInfo(logPath).LastWriteTimeUtc);
    }

    /**
     * 反过来的一半: 旧日志"一条事件一帧", 帧数远多于按写盘预算应有的数量 —— 写打开时要把它们合成粗帧。
     *
     * 这不是为了随机访问(那些帧本来就小), 而是为了体积: 帧与帧之间的键名/常量冗余只有合成一帧才压得掉
     * (现场实测 383MB → 17MB, 见 plans/会话历史传输-分页与分块流-2026-12-10.md §6)。
     * 判据是相对的("平均一帧的明文不到预算的 1/4"), 所以这里不写死帧数, 只断言"帧数少了一个数量级"。
     */
    [Fact]
    public void WriteOpen_MergesAFramePerEventLogUpToTheWriteBudget()
    {
        var root = NewRoot();
        var header = NewHeader(root);
        // 一条事件一帧的日志写起来是逐帧 fsync: 条数压到够触发合并即可, 不必用整份 30k。
        var events = BuildEvents(header, MergeEventCount);
        // 造出"一条事件一帧"的老形状: 一批只攒一条事件, 帧预算给足, 于是一帧一条。
        var perEvent = new JsonlWriteBatch(MaxEvents: 1, TimeSpan.FromMilliseconds(10))
        {
            MaxPlaintextBytes = 256 * 1024 * 1024,
        };
        using (var writer = new JsonlSessionPersistence(root, packChunks: false, writeBatch: perEvent).Create(header))
            writer.Append(events);

        var logPath = JsonlLayout.LogPath(root, header.Cwd, header.Id, JsonlCompression.Zstd);
        var before = SessionLogIndex.TryLoad(logPath);
        Assert.NotNull(before);
        Assert.True(before.Frames.Count > events.Count / 2,
            $"precondition: the log should hold roughly one frame per event, got {before.Frames.Count} frames for {events.Count} events");

        var warnings = new List<string>();
        using (var store = new JsonlSessionPersistence(root, warn: warnings.Add))
        {
            using var writer = store.Open(header.Id, SessionAccess.Write);
            Assert.Equal(events.Count, writer.Count);
        }

        Assert.Contains(warnings, warning => warning.Contains("merged", StringComparison.Ordinal));
        var after = SessionLogIndex.TryLoad(logPath);
        Assert.NotNull(after);
        Assert.True(after.Frames.Count * 4 < before.Frames.Count,
            $"合并之后帧数应少一个数量级 ({before.Frames.Count} -> {after.Frames.Count})");
        // 每一帧仍然不超过写盘预算: 合并不是把整份历史塞进一帧。
        var sizes = PlaintextSizes(logPath, after);
        foreach (var (size, slot) in sizes.Select((size, slot) => (size, slot)).Skip(1))
            Assert.True(size <= JsonlWriteBatch.DefaultMaxPlaintextBytes,
                $"frame {slot} holds {size} plaintext bytes after merging");
        Assert.Equal(events.Count, after.EventCount);

        // 事件一条不差、序号连续: 合并只重组帧边界, 一条事件都不解码/不改号。
        using var reopened = new JsonlSessionPersistence(root);
        using var reader = reopened.Open(header.Id, SessionAccess.Read);
        var restored = reader.Read();
        Assert.Equal(events.Count, restored.Count);
        for (var index = 0; index < restored.Count; index += 1)
        {
            Assert.Equal(events[index].Seq, restored[index].Seq);
            Assert.Equal(events[index].Data.GetType(), restored[index].Data.GetType());
        }
    }

    /**
     * 重切帧不能让检查点作废。
     *
     * 旁车(`*.surface`)按"日志长度不许变短"验真, 而重切会把日志压小(383MB → 17MB 那种),
     * 不把旁车按新长度重写一遍, 这份会话以后每次打开都判定检查点失效、整份恢复 ——
     * 实测 79 万/98 万条的两份真实会话都掉回全量打开(residentFrom=0), 而它们本来是窗口化打开的。
     */
    [Fact]
    public void Reframe_KeepsTheSurfaceCheckpointUsable()
    {
        var root = NewRoot();
        var header = NewHeader(root);
        var events = BuildEvents(header, MergeEventCount);
        var perEvent = new JsonlWriteBatch(MaxEvents: 1, TimeSpan.FromMilliseconds(10))
        {
            MaxPlaintextBytes = 256 * 1024 * 1024,
        };
        using (var writer = new JsonlSessionPersistence(root, packChunks: false, writeBatch: perEvent).Create(header))
            writer.Append(events);

        var logPath = JsonlLayout.LogPath(root, header.Cwd, header.Id, JsonlCompression.Zstd);
        long[] nodes = [0, 1, 2];
        using (var store = new JsonlSessionPersistence(root))
        {
            store.SaveSurfaceFold(header.Id, new SurfaceFoldSnapshot(
                nodes, new FileInfo(logPath).Length, events.Count, ReplaceGeneration: 1, null, null));
            Assert.NotNull(store.TryLoadSurfaceFold(header.Id));
        }
        var lengthBefore = new FileInfo(logPath).Length;

        var warnings = new List<string>();
        using (var store = new JsonlSessionPersistence(root, warn: warnings.Add))
        {
            using var writer = store.Open(header.Id, SessionAccess.Write);
            Assert.Equal(events.Count, writer.Count);
        }

        Assert.Contains(warnings, warning => warning.Contains("merged", StringComparison.Ordinal));
        var lengthAfter = new FileInfo(logPath).Length;
        Assert.True(lengthAfter < lengthBefore, $"precondition: merging must shrink the log ({lengthBefore} -> {lengthAfter})");

        using var reopened = new JsonlSessionPersistence(root);
        var adopted = reopened.TryLoadSurfaceFold(header.Id);
        Assert.NotNull(adopted);
        Assert.Equal(nodes, adopted.Nodes);
        Assert.Equal(events.Count, adopted.TotalEvents);
    }

    /** 每帧解压后的字节数(取自帧头), 只读帧头不解压。 */
    private static long[] PlaintextSizes(string logPath, SessionLogIndex index)
    {
        var ranges = index.Frames.Select(frame => new ZstdFrames.FrameRange((int)frame.Start, (int)frame.End)).ToList();
        var sizes = ZstdFrames.PlaintextSizes(File.ReadAllBytes(logPath), ranges);
        Assert.NotNull(sizes);
        return sizes;
    }

    private string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-reframe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _roots.Add(root);
        return root;
    }

    private static SessionHeader NewHeader(string root) => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = SessionId.Create(Guid.NewGuid().ToString("N")),
        CreatedAt = 1_700_000_000_000,
        Cwd = Path.Combine(root, "workspace"),
        IsSeeded = false,
    };

    /** 现场比例: 大量 chunk, 每 40 个回合一次请求头与请求上下文。 */
    private static List<SessionEvent> BuildEvents(SessionHeader header, int count)
    {
        var session = Session.Create(header.Id, null, header);
        var turn = 1;
        while (session.Seq < count)
        {
            if (turn % 40 == 1)
            {
                session.Append(new RequestHeaderPayload(
                    new EpochHeader(new LlmCallConfig("deepseek-official", "deepseek-v4-flash")),
                    RequestHeaderReasons.Initial));
                if (session.Seq >= count) break;
                session.Append(new RequestContextPayload("deepseek-official", "deepseek-v4-flash"));
                if (session.Seq >= count) break;
            }
            session.Append(new TurnStartPayload(turn));
            if (session.Seq >= count) break;
            session.Append(new StepStartPayload(turn, 1));
            if (session.Seq >= count) break;
            session.Append(new AssistantChunkPayload(turn, 1, new StreamChunk.TextDelta(0, $"chunk {session.Seq} 行内容\n")));
            if (session.Seq >= count) break;
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"q{turn}")), new SurfaceOp.Append());
            if (session.Seq >= count) break;
            session.Append(
                new AssistantMessagePayload(turn, 1,
                    MessageFactory.CreateAssistantMessage([new TextBlock($"a{turn}")], "deepseek-official", "deepseek-v4-flash")),
                new SurfaceOp.Append(),
                [session.Seq - 2]);
            turn += 1;
        }
        return [.. session.SnapshotEvents()];
    }

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}