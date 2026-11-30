using System.Text;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 全量打开时的**负载回读**这条加速路径: 事件不再攥着明文, 而是按序号回读。
 *
 * 两条不变量:
 * 1. 干净的日志走回读, 回读出来的负载与记录原文一致;
 * 2. 日志有损伤时退回"持有明文", 而**修好之后必须能回到回读** —— 不能一次降级就永远降级。
 */
public sealed class SessionPayloadReadBackTests : IDisposable
{
    private const string TestCwd = "/tmp/dsh-readback-proj";
    private const int EventCount = 400;
    private readonly List<string> _roots = [];

    private string NewRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-readback-{Guid.NewGuid():N}");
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

    /**
     * 造一份"打开时基本用不到负载"的日志: 安全决策审计(占真实语料九成以上)与 chunk。
     * 这两类既不是 surface-eligible、也不参与折叠, 所以它们必然走回读 —— 用它才能钉住回读这条路。
     */
    private static List<SessionEvent> BuildEvents(int count)
        =>
        [
            .. Enumerable.Range(0, count).Select(index => new SessionEvent
            {
                Type = SessionEventTypes.AssistantChunk,
                Seq = index,
                Time = 1700000000000 + index,
                Data = new AssistantChunkPayload(1, index % 3, new StreamChunk.TextDelta(0, $"tok{index}")),
            }),
        ];

    private static string WriteLog(string root, SessionHeader header, int count)
    {
        // 一条事件一帧: 回读按页取, 这种形状最能暴露"页边界与帧边界对不齐"的问题。
        using var persistence = new JsonlSessionPersistence(root,
            writeBatch: new JsonlWriteBatch(1, JsonlWriteBatch.DefaultInterval));
        using (var writer = persistence.Create(header))
            writer.Append(BuildEvents(count));
        return JsonlLayout.LogPath(root, header.Cwd, header.Id, JsonlCompression.Zstd);
    }

    /** 打开并取第 seq 条事件: 负载种类与内容。 */
    private static (string Kind, string Text) ReadAt(JsonlSessionPersistence persistence, SessionId id, long seq)
    {
        using var handle = persistence.Open(id, SessionAccess.Read);
        var events = handle.Read();
        var sessionEvent = events[(int)seq];
        Assert.Equal(seq, sessionEvent.Seq);
        var kind = sessionEvent.PayloadSourceKind;
        var payload = Assert.IsType<AssistantChunkPayload>(sessionEvent.Data);
        return (kind, Assert.IsType<StreamChunk.TextDelta>(payload.Chunk).Text);
    }

    /**
     * 干净的日志: 打开之后**没有一条事件持有记录切片**(明文因此可以立即回收)。
     *
     * 打开期间会被访问的那几类(回合/步边界、surface 事件等)当场物化, 其余按序号回读 ——
     * 两种都让明文不常驻; 这里只钉"不持有记录切片"这条不变量, 不钉某一种具体形态。
     */
    [Fact]
    public void CleanLog_DoesNotKeepRecordSlices()
    {
        var root = NewRoot();
        var header = NewHeader();
        WriteLog(root, header, EventCount);

        using var persistence = new JsonlSessionPersistence(root);
        using (var handle = persistence.Open(header.Id, SessionAccess.Read))
        {
            var events = handle.Read();
            Assert.Equal(EventCount, events.Count);
            Assert.All(events, sessionEvent => Assert.NotEqual("record", sessionEvent.PayloadSourceKind));
            // chunk 与打开无关, 必须走回读 —— 否则"常驻只剩事件对象"就不成立。
            Assert.All(events, sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        }
        // 头、中间、尾都抽一条, 覆盖不同的帧。
        foreach (var seq in new long[] { 0, 17, EventCount / 2, EventCount - 1 })
        {
            var (kind, text) = ReadAt(persistence, header.Id, seq);
            Assert.Equal("readback", kind);
            Assert.Equal($"tok{seq}", text);
        }
    }

    /**
     * 损伤日志退回"持有明文", 而**同一条日志修好之后要能回到回读** ——
     * 降级判据只看这一次解析看到的字节, 没有任何"记住它坏过"的状态。
     */
    [Fact]
    public void DamagedLog_FallsBackToHeldPlaintext_AndRecoversOnceRepaired()
    {
        var root = NewRoot();
        var header = NewHeader();
        var logPath = WriteLog(root, header, EventCount);

        // 中间插一条读不出来的记录: 收尾会重编号, seq 与磁盘字节从此对不上。
        byte[] patched;
        using (var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read))
        {
            var buffer = new byte[stream.Length];
            stream.ReadExactly(buffer);
            var scan = ZstdFrames.Scan(buffer);
            var pieces = new List<byte[]> { buffer[scan.Frames[0].Start..scan.Frames[0].End] };
            for (var slot = 1; slot < scan.Frames.Count; slot += 1)
            {
                var frame = scan.Frames[slot];
                pieces.Add(buffer[frame.Start..frame.End]);
                if (slot == 3)
                    pieces.Add(ZstdFrames.CompressFrame(Encoding.UTF8.GetBytes("not-a-session-event-at-all\n")));
            }
            patched = [.. pieces.SelectMany(chunk => chunk)];
        }
        File.WriteAllBytes(logPath, patched);

        var warned = new List<string>();
        using (var damaged = new JsonlSessionPersistence(root, warn: warned.Add))
        {
            using var handle = damaged.Open(header.Id, SessionAccess.Read);
            var events = handle.Read();
            Assert.NotEmpty(warned);
            // 损伤日志: 事件持有记录切片(明文回退), 而不是按序号回读。
            Assert.All(events, sessionEvent => Assert.Equal("record", sessionEvent.PayloadSourceKind));
        }

        // 写打开会按可读前缀重写日志(保留原文作 *.damaged-*); 修好之后应当重新走回读。
        using (var repaired = new JsonlSessionPersistence(root, warn: _ => { }))
        {
            using (var writer = repaired.Open(header.Id, SessionAccess.Write))
                writer.Flush();
            using var handle = repaired.Open(header.Id, SessionAccess.Read);
            var events = handle.Read();
            Assert.All(events, sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        }
    }

    /** 末尾半帧同理: 退回持有明文, 截掉半帧之后回到回读。 */    [Fact]
    public void TornTail_FallsBackToHeldPlaintext_AndRecoversAfterTruncation()
    {
        var root = NewRoot();
        var header = NewHeader();
        var logPath = WriteLog(root, header, EventCount);
        var torn = ZstdFrames.CompressFrame(
            Encoding.UTF8.GetBytes("{\"type\":\"step/start\",\"seq\":999,\"time\":1,\"data\":{}}\n"));
        using (var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write))
            stream.Write(torn.AsSpan(0, torn.Length / 2));

        using var persistence = new JsonlSessionPersistence(root, warn: _ => { });
        using (var handle = persistence.Open(header.Id, SessionAccess.Read))
        {
            var events = handle.Read();
            Assert.All(events, sessionEvent => Assert.Equal("record", sessionEvent.PayloadSourceKind));
        }
        // 截掉半帧发生在**真正落盘一条事件**时(PrepareCommit → TruncateTornTail), 空 Flush 不走那条路。
        using (var writer = persistence.Open(header.Id, SessionAccess.Write))
        {
            writer.Append([
                new SessionEvent
                {
                    Type = SessionEventTypes.AssistantChunk,
                    Seq = EventCount,
                    Time = 1700000009999,
                    Data = new AssistantChunkPayload(1, 0, new StreamChunk.TextDelta(0, "after-truncation")),
                },
            ]);
        }
        using (var handle = persistence.Open(header.Id, SessionAccess.Read))
        {
            var events = handle.Read();
            // 尾巴上多出来的那条是刚从内存写下去的, 它带着自己的负载; 其余应当回到回读。
            Assert.Equal(EventCount + 1, events.Count);
            Assert.All(events.Take(EventCount),
                sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
        }
    }

    /**
     * 策略/授权这类"沿尾窗往回找某一种事件"的查询**不得物化负载**。
     *
     * 负载是惰性回读的: 谓词里先写 `Data is XPayload` 就等于给尾窗里每条事件解一次压+解一次码。
     * 百万条全驻留的会话上单次 `EffectivePolicy` 因此要 38ms, 而 host 给每片日志配一次策略
     * (百万条会话 522 片)乘起来就是 20 秒 —— 这条用例钉住"查策略不碰负载"。
     */
    [Fact]
    public void PolicyLookups_DoNotMaterializePayloads()
    {
        var root = NewRoot();
        var header = NewHeader();
        using (var persistence = new JsonlSessionPersistence(root,
                   writeBatch: new JsonlWriteBatch(1, JsonlWriteBatch.DefaultInterval)))
        {
            using var writer = persistence.Create(header);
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
        }

        using var reopened = new JsonlSessionPersistence(root);
        using var handle = reopened.Open(header.Id, SessionAccess.Read);
        var events = handle.Read();
        var session = Session.FromRestore(header.Id, events, handle.Header, handle.InheritedEventCount);
        Assert.Equal(ApprovalPolicy.Never, ApprovalService.OverrideOf(session));
        Assert.False(ApprovalService.HasGrant(session, "shell"));
        // 除了那条策略事件本身, 没有一条事件应当被读出来过: "readback" 表示负载仍可从日志回读、还没物化。
        Assert.All(events.Take(EventCount), sessionEvent => Assert.Equal("readback", sessionEvent.PayloadSourceKind));
    }

    /**
     * 先取负载、再取时刻/类型: 延迟信封(界面按页读历史时用的那种)不能因为负载解出来就把来源清掉。
     *
     * 时间线(`SessionTimeline.FromEvents`)正是这个顺序: 先读文本(要走负载), 再读 `Time`。
     * 来源被清空之后读时刻就是空引用 —— 打开一份按页读取的长会话, 时间轴直接崩。
     */
    [Fact]
    public void DeferredEnvelope_KeepsTimeAndTypeAfterItsPayloadWasRead()
    {
        var message = new UserMessagePayload(MessageFactory.CreateUserText("你好"));
        SessionEvent source = new()
        {
            Type = message.Type,
            Seq = 7,
            Time = 1700000004242,
            Data = message,
            SurfaceOp = new SurfaceOp.Append(),
        };
        var deferred = SessionEvent.Deferred(7, () => source);
        Assert.Equal("你好", Dsh.Llm.MessageText.Flatten(deferred.Data is UserMessagePayload payload
            ? payload.Message.Content
            : []));
        Assert.Equal(1700000004242, deferred.Time);
        Assert.Equal(message.Type, deferred.Type);
        // 反过来也成立: 先读时刻, 再读负载。
        var other = SessionEvent.Deferred(8, () => source with { Seq = 8 });
        Assert.Equal(1700000004242, other.Time);
        Assert.IsType<UserMessagePayload>(other.Data);
    }
}
