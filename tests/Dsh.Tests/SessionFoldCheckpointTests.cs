using System.Text;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Dsh.Runtime.Logging;

namespace Dsh.Tests;

/**
 * 折叠检查点的约定: 按读页写, 带上 request/header 与 request/context 的折叠值;
 * 命中检查点才窗口化, 且窗口化与整份恢复必须给出逐条相同的消息(R2/R4)。
 */
public sealed class SessionFoldCheckpointTests : IDisposable
{
    private const string TestCwd = "/tmp/dsh-fold-checkpoint";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dsh-fold-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Checkpoint_CarriesRequestHeaderAndContext_AndWindowedRestoreMatchesFull()
    {
        using var persistence = new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        var header = NewHeader();
        using var handle = persistence.Create(header);
        var session = Session.Create(header.Id, header: header);
        session.AttachSequencer(handle.Sequencer);

        var expectedHeader = new EpochHeader(
            new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat", Temperature: 0.2),
            AdapterDefaults: null,
            Tools: null);
        var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);

        handle.Append([session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial))]);
        handle.Append([session.Append(expectedContext)]);
        for (var turn = 1; turn <= 3; turn += 1)
        {
            handle.Append([
                session.Append(new TurnStartPayload(turn)),
                session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append()),
                session.Append(new AssistantMessagePayload(1, turn,
                    MessageFactory.CreateAssistantMessage([new TextBlock($"回答 {turn}")], "deepseek", "deepseek-chat")), new SurfaceOp.Append()),
                session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
            ]);
        }
        handle.Flush();

        // 折叠到日志末尾之后才写检查点; 检查点本身带着请求头/上下文。
        var full = session.DeriveMessages();
        var fold = session.FoldSnapshotIfDue();
        Assert.NotNull(fold);
        Assert.NotNull(fold!.RequestHeader);
        Assert.Equal("deepseek-chat", fold.RequestContext?.Model);
        persistence.SaveSurfaceFold(session.Id, fold);

        var adopted = persistence.TryLoadSurfaceFold(session.Id);
        Assert.NotNull(adopted);
        Assert.NotNull(adopted!.RequestHeader);
        Assert.Equal("deepseek-chat", adopted.RequestContext?.Model);

        var paged = persistence.TryOpenWindow(session.Id);
        Assert.NotNull(paged);
        var windowed = Session.FromWindow(session.Id, paged!.Value, header, 0, adopted);
        windowed.AssertFullyFolded();

        // R2: 两条路径的消息逐条一致; R4: 请求头/上下文恢复后可用。
        Assert.Equal(full.Count, windowed.DeriveMessages().Count);
        Assert.True(RequestHeader.Equals(expectedHeader, Assert.IsType<EpochHeader>(windowed.RequestHeader())));
        Assert.Equal("deepseek-chat", windowed.RequestContext()?.Model);
    }

    /**
     * 旧检查点(请求头/上下文还没进快照时写的)仍然走窗口化恢复: 这两个字段从日志里补回来。
     *
     * 反过来做(缺头就整份恢复)会把 2 秒的冷启动拖成 5 秒 —— 教训记在验收报告里。
     */
    [Fact]
    public void LegacyCheckpointWithoutHeader_StillRestoresWindowed_AndBackfillsFromTheLog()
    {
        using var persistence = new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        var header = NewHeader();
        using var handle = persistence.Create(header);
        var session = Session.Create(header.Id, header: header);
        session.AttachSequencer(handle.Sequencer);
        var expected = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
        var context = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
        handle.Append([session.Append(new RequestHeaderPayload(expected, RequestHeaderReasons.Initial))]);
        handle.Append([session.Append(context)]);
        for (var turn = 1; turn <= 3; turn += 1)
        {
            handle.Append([
                session.Append(new TurnStartPayload(turn)),
                session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append()),
                session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
            ]);
        }
        handle.Flush();
        // 与上面那条一样: 先折一遍, 才轮到"该写检查点了"的判定。
        _ = session.DeriveMessages();
        var fold = session.FoldSnapshotIfDue();
        Assert.NotNull(fold);
        var adoptedCandidate = fold! with { RequestHeader = null, RequestContext = null, OffloadTracked = false };
        // Simulate legacy format missing header, context, and offload tracking.
        persistence.SaveSurfaceFold(session.Id, adoptedCandidate);

        var adopted = persistence.TryLoadSurfaceFold(session.Id)!;
        Assert.Null(adopted.RequestHeader);
        Assert.False(adopted.OffloadTracked);
        var paged = persistence.TryOpenWindow(session.Id)!.Value;
        var windowed = Session.FromWindow(session.Id, paged, header, 0, adopted);
        Assert.Null(windowed.RequestHeader());

        // 补回: 与 AgentLoop.BackfillFoldMeta 同一件事(这里直接调产品入口)。
        windowed.AdoptFoldMeta(expected, context);
        Assert.True(RequestHeader.Equals(expected, Assert.IsType<EpochHeader>(windowed.RequestHeader())));
        Assert.Equal("deepseek-chat", windowed.RequestContext()?.Model);
    }

    /**
     * 检查点折过的那几条, 窗口重放时**不得再折一次**。
     *
     * 检查点折到日志末尾, 尾窗常驻的又是同一批事件 —— 两者本来重叠。以前的 `ValidateNext` 不看
     * "这条已经折过", 于是把一条**早期的** `session/revert` 折到已经长到末尾的表面上: 它声明的
     * `replace` 区间是当时的, 与现在的表面末尾对不上, 恢复整份会话直接失败
     * ("must cover [...] back from seq ...")。用户看到的是这份日志从此打不开。
     */
    [Fact]
    public void WindowedRestore_DoesNotRefoldEventsTheCheckpointAlreadyCovered()
    {
        using var persistence = new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        var header = NewHeader();
        using var handle = persistence.Create(header);
        var session = Session.Create(header.Id, header: header);
        session.AttachSequencer(handle.Sequencer);
        // 第 1 回合: 一条用户消息; 第 2 回合: 再来一条, 然后把它回退掉(replace 覆盖到那一轮为止)。
        handle.Append([
            session.Append(new TurnStartPayload(1)),
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText("第一个问题")), new SurfaceOp.Append()),
            session.Append(new TurnEndPayload(1, new TurnEndReason.Completed())),
        ]);
        var reverted = session.Append(new UserMessagePayload(MessageFactory.CreateUserText("第二个问题")), new SurfaceOp.Append());
        handle.Append([reverted, session.Append(new TurnEndPayload(2, new TurnEndReason.Completed()))]);
        handle.Append([session.Append(new SessionRevertPayload(reverted.Seq, "改主意了"), new SurfaceOp.Replace(reverted.Seq, reverted.Seq))]);
        // 回退之后继续写: 表面末尾因此远远超过那次回退覆盖的区间。
        for (var turn = 3; turn <= 12; turn += 1)
        {
            handle.Append([
                session.Append(new TurnStartPayload(turn)),
                session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"第 {turn} 个问题")), new SurfaceOp.Append()),
                session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
            ]);
        }
        handle.Flush();
        // 整份恢复并写完检查点(与 SessionRestore 走同一条路), 之后重开就只剩尾窗 + 检查点。
        using (var reader = persistence.Open(header.Id, SessionAccess.Read))
        {
            var full = SessionRestore.Restore(header.Id, persistence, reader);
            _ = full.DeriveMessages();
        }
        Assert.NotNull(persistence.TryLoadSurfaceFold(header.Id));

        // 尾窗覆盖到那条回退事件(窗口重放会再次经过它), 检查点也已折过它: 以前在这里抛。
        var paged = persistence.TryOpenWindow(header.Id)!.Value;
        var adopted = persistence.TryLoadSurfaceFold(header.Id);
        using var reopened = persistence.Open(header.Id, SessionAccess.Read);
        var windowed = Session.FromWindow(header.Id, paged, reopened.Header, 0, adopted);
        windowed.AssertFullyFolded();
        // 回退仍然生效: 被收掉的那条消息不在消息序列里。
        var messages = windowed.DeriveMessages();
        Assert.DoesNotContain(messages, message => message.Content.OfType<TextBlock>().Any(block => block.Text == "第二个问题"));
        Assert.Contains(messages, message => message.Content.OfType<TextBlock>().Any(block => block.Text == "第一个问题"));
    }

    /**
     * 越界的检查点按已落盘条数裁掉, 而不是整份不写。
     *
     * 恢复时补的收尾事件还在内存里: 照原样写下去, 节点指向日志之外、声明条数多于日志。
     * 两个后端都按同一个 `ClipTo` 裁 —— 整份丢弃的后果是"每次恢复都白折一遍", 而库那边冷开就是整份重折。
     */
    [Fact]
    public void OvershootingCheckpoint_IsClippedToTheDurableTail()
    {
        var header = NewHeader();
        var session = Session.Create(header.Id, header: header);
        for (var turn = 1; turn <= 3; turn += 1)
        {
            session.Append(new TurnStartPayload(turn));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append());
        }
        _ = session.DeriveMessages();
        var fold = session.FoldSnapshot()!;
        var stored = fold.TotalEvents - 2;
        var clipped = fold.ClipTo(stored);
        Assert.NotNull(clipped);
        Assert.Equal(stored, clipped!.TotalEvents);
        Assert.All(clipped.Nodes, seq => Assert.InRange(seq, 0, stored - 1));
        Assert.Equal([.. fold.Nodes.Where(seq => seq < stored)], clipped.Nodes);
        // 裁到第一个节点之前就是一个都留不下: 那种日志没有可省的折叠, 不写空检查点。
        Assert.Null(fold.ClipTo(fold.Nodes[0]));
        Assert.Null(fold.ClipTo(0));
    }

    /**
     * 折成空表面照样要落检查点: 整条历史被 `rewind` 撤销到起点之后, 表面一个节点都不剩,
     * 但"折到第 N 条"这件事仍然值钱 —— 不记下来, 每次打开都要把整条前缀重折一遍(近百万事件就是十几秒)。
     */
    [Fact]
    public void EmptyFold_IsStillCheckpointedAndAdopted()
    {
        var header = NewHeader();
        var session = Session.Create(header.Id, header: header);
        for (var turn = 1; turn <= 3; turn += 1)
        {
            session.Append(new TurnStartPayload(turn));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"问题 {turn}")), new SurfaceOp.Append());
        }
        _ = session.DeriveMessages();
        Assert.NotEmpty(session.SurfaceManager.Nodes);
        // 撤销到起点: 表面上一条都不剩。
        session.Revert(0);
        _ = session.DeriveMessages();
        Assert.Empty(session.SurfaceManager.Nodes);
        Assert.Empty(session.DeriveMessages());

        var empty = session.FoldSnapshot();
        Assert.NotNull(empty);
        Assert.Empty(empty!.Nodes);
        var durable = empty.ClipTo(session.Seq);
        Assert.NotNull(durable);
        Assert.Empty(durable!.Nodes);
        Assert.Equal(session.Seq, durable.TotalEvents);

        // 读回来的空检查点必须被采纳: 折叠进度直接停在日志末尾, 不必重折前缀。
        var adopted = Session.FromWindow(
            header.Id,
            new SessionWindow(durable.TotalEvents, durable.TotalEvents, [], null),
            header,
            0,
            durable);
        Assert.Equal(durable.TotalEvents - 1, adopted.SurfaceManager.FoldedThrough);
        Assert.Empty(adopted.DeriveMessages());
    }

    /** 检查点落在回合结束: 同一个回合内不重复写, 折过下一个回合结束才再写一次。 */
    [Fact]
    public void FoldSnapshotIfDue_WritesOncePerTurnEnd()
    {
        var header = NewHeader();
        var session = Session.Create(header.Id, header: header);
        session.Append(new TurnStartPayload(1));
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        _ = session.DeriveMessages();
        Assert.NotNull(session.FoldSnapshotIfDue());
        session.Append(new StepStartPayload(2, 1));
        _ = session.DeriveMessages();
        Assert.Null(session.FoldSnapshotIfDue());
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        _ = session.DeriveMessages();
        Assert.NotNull(session.FoldSnapshotIfDue());
    }

    /** 旧格式检查点(Meta 缺 offloadTracked 字段)在窗口打开与首次派生期间不得整段回扫前缀, 且显式 false 缺页时不阻断头回填。 */
    [Fact]
    public async Task LegacyCheckpointMissingOffloadTrackedField_OpensWindowedWithoutPrefixScan_AndExplicitFalseBackfillsSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        using var persistence = new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        var header = NewHeader();
        var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
        var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
        SessionEvent? lastResidentUser = null;
        using (var handle = persistence.Create(header))
        {
            var session = Session.Create(header.Id, header: header);
            session.AttachSequencer(handle.Sequencer);
            handle.Append([session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial))]);
            handle.Append([session.Append(expectedContext)]);
            handle.Flush();
            for (var turn = 1; turn <= 4; turn += 1)
            {
                var turnStart = session.Append(new TurnStartPayload(turn));
                lastResidentUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"旧问题 {turn}")), new SurfaceOp.Append());
                var turnEnd = session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
                handle.Append([turnStart, lastResidentUser, turnEnd]);
                handle.Flush();
            }
            _ = session.DeriveMessages();
            var fold = session.FoldSnapshotIfDue()!;
            persistence.SaveSurfaceFold(header.Id, fold);
        }

        // Rewrite Frame 3 to legacy metadata JSON omitting offloadTracked completely.
        var sidecarPath = Directory.GetFiles(_root, "*.surface", SearchOption.AllDirectories).Single();
        var originalBytes = File.ReadAllBytes(sidecarPath);
        var scan = ZstdFrames.Scan(originalBytes);
        Assert.Equal(3, scan.Frames.Count);
        var legacyMetaJson = """{"requestHeader":{"config":{"provider":"deepseek","model":"deepseek-chat"}},"requestContext":{"provider":"deepseek","model":"deepseek-chat","contextWindow":128000}}""";
        var legacyFrame = ZstdFrames.CompressFrame(Encoding.UTF8.GetBytes(legacyMetaJson), ct);
        using (var rebuilt = new MemoryStream())
        {
            rebuilt.Write(originalBytes, 0, scan.Frames[2].Start);
            rebuilt.Write(legacyFrame, 0, legacyFrame.Length);
            File.WriteAllBytes(sidecarPath, rebuilt.ToArray());
        }

        var loadedLegacy = persistence.TryLoadSurfaceFold(header.Id)!;
        Assert.True(loadedLegacy.OffloadTracked);
        var prefixReads = 0;
        var counted = new CountingWindowPersistence(persistence, onReadPage: () => Interlocked.Increment(ref prefixReads), throwOnPage: false);
        using (var reader = counted.Open(header.Id, SessionAccess.Read))
        {
            var restored = SessionRestore.Restore(header.Id, counted, reader);
            Assert.NotNull(restored.DeriveEventMessage(restored.EventAt(lastResidentUser!.Seq)!));
            Assert.Null(restored.SurfaceManager.OffloadedIndexesFor(lastResidentUser.Seq));
        }
        await Task.Delay(50, ct);
        Assert.Equal(0, Volatile.Read(ref prefixReads));

        // Explicit OffloadTracked: false with missing header/context and unreadable prefix pages still backfills header/context off the tail.
        var explicitFalse = loadedLegacy with { RequestHeader = null, RequestContext = null, OffloadTracked = false };
        persistence.SaveSurfaceFold(header.Id, explicitFalse);
        Assert.False(persistence.TryLoadSurfaceFold(header.Id)!.OffloadTracked);
        var failingPrefix = new CountingWindowPersistence(persistence, onReadPage: () => Interlocked.Increment(ref prefixReads), throwOnPage: true);
        Session explicitRestored;
        using (var reader = failingPrefix.Open(header.Id, SessionAccess.Read))
            explicitRestored = SessionRestore.Restore(header.Id, failingPrefix, reader);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((explicitRestored.RequestHeader() is null
                || persistence.TryLoadSurfaceFold(header.Id)?.RequestHeader is null)
               && DateTime.UtcNow < deadline)
            await Task.Delay(15, ct);
        Assert.NotNull(explicitRestored.RequestHeader());
        Assert.Equal("deepseek-chat", explicitRestored.RequestContext()?.Model);
        var upgradedMeta = persistence.TryLoadSurfaceFold(header.Id)!;
        Assert.False(upgradedMeta.OffloadTracked);
        Assert.Equal(expectedHeader.Config.Model, upgradedMeta.RequestHeader?.Config.Model);
        Assert.Equal(expectedContext.Model, upgradedMeta.RequestContext?.Model);

        var secondOpenTailReads = 0;
        var secondOpenCounter = new CountingWindowPersistence(
            persistence,
            onReadPage: () => { },
            onTailRead: () => Interlocked.Increment(ref secondOpenTailReads));
        using (var reader = secondOpenCounter.Open(header.Id, SessionAccess.Read))
        {
            var secondRestored = SessionRestore.Restore(header.Id, secondOpenCounter, reader);
            Assert.Equal(expectedHeader.Config.Model, secondRestored.RequestHeader()?.Config.Model);
            Assert.Equal(expectedContext.Model, secondRestored.RequestContext()?.Model);
        }
        await Task.Delay(50, ct);
        Assert.Equal(0, Volatile.Read(ref secondOpenTailReads));
    }

    [Fact]
    public async Task ExplicitFalseOffloadTracked_BackfillsAndUpgradesCheckpoint_WithoutBlockingInitialDerive()
    {
        var ct = TestContext.Current.CancellationToken;
        using var persistence = new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        var header = NewHeader();
        var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
        var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
        var img = new ImageAttachmentRef(new string('a', 64), "image/png", 1024, 512, 512, "img.png");
        SessionEvent? imgUser = null;
        SessionEvent? lastResidentUser = null;
        using (var handle = persistence.Create(header))
        {
            var session = Session.Create(header.Id, header: header);
            session.AttachSequencer(handle.Sequencer);
            var h = session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial));
            var c = session.Append(expectedContext);
            var t1 = session.Append(new TurnStartPayload(1));
            imgUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
            var e1 = session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
            handle.Append([h, c, t1, imgUser, e1]);
            handle.Flush();

            var off = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(imgUser.Seq, [0])]));
            handle.Append([off]);
            handle.Flush();

            for (var turn = 2; turn <= 4; turn += 1)
            {
                var ts = session.Append(new TurnStartPayload(turn));
                lastResidentUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn {turn}")), new SurfaceOp.Append());
                var te = session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
                handle.Append([ts, lastResidentUser, te]);
                handle.Flush();
            }
            _ = session.DeriveMessages();
            var fold = session.FoldSnapshotIfDue()!;
            persistence.SaveSurfaceFold(header.Id, fold);
        }

        // Downgrade checkpoint to explicit OffloadTracked: false with missing header/context while retaining resident tail structure.
        var saved = persistence.TryLoadSurfaceFold(header.Id)!;
        persistence.SaveSurfaceFold(header.Id, saved with { RequestHeader = null, RequestContext = null, OffloadedImages = null, OffloadTracked = false });
        Assert.False(persistence.TryLoadSurfaceFold(header.Id)!.OffloadTracked);

        // Pause only the offload-only prefix frame behind a barrier while BackfillFoldMetaAsync is running, proving initial DeriveMessages neither blocks nor hangs on _gate.
        var offloadSeq = imgUser!.Seq + 2;
        var prefixReads = 0;
        var prefixStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new CountingWindowPersistence(
            persistence,
            onReadPage: () => Interlocked.Increment(ref prefixReads),
            interceptPage: (seq, innerRead) =>
            {
                if (seq == offloadSeq)
                {
                    prefixStarted.TrySetResult();
                    releasePrefix.Task.GetAwaiter().GetResult();
                }
                return innerRead(seq);
            });
        Session restored;
        using (var reader = paused.Open(header.Id, SessionAccess.Read))
            restored = SessionRestore.Restore(header.Id, paused, reader);

        await prefixStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var initialMessages = restored.DeriveMessages();
        Assert.Equal(4, initialMessages.Count);
        Assert.False(releasePrefix.Task.IsCompleted);
        Assert.False(restored.SurfaceManager.IsOffloadSynced);

        releasePrefix.TrySetResult();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((!restored.SurfaceManager.IsOffloadSynced || persistence.TryLoadSurfaceFold(header.Id)?.OffloadTracked != true)
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15, ct);
        }
        Assert.True(restored.SurfaceManager.IsOffloadSynced);
        var upgraded = persistence.TryLoadSurfaceFold(header.Id)!;
        Assert.True(upgraded.OffloadTracked);
        Assert.NotNull(upgraded.OffloadedImages);
        Assert.Equal(expectedHeader.Config.Model, upgraded.RequestHeader?.Config.Model);
        Assert.Equal(expectedContext.Model, upgraded.RequestContext?.Model);
        var syncedMessages = restored.DeriveMessages();
        Assert.True(Assert.IsType<ImageBlock>(syncedMessages[0].Content[0]).Offloaded);

        // Re-opening after upgrade must perform zero backfill/offload scans and never read offload frame even when deriving full history.
        var seqsRead = new System.Collections.Concurrent.ConcurrentBag<long>();
        var countedReopen = new CountingWindowPersistence(
            persistence,
            onReadPage: () => { },
            interceptPage: (seq, innerRead) =>
            {
                seqsRead.Add(seq);
                return innerRead(seq);
            });
        using (var reader = countedReopen.Open(header.Id, SessionAccess.Read))
        {
            var reopened = SessionRestore.Restore(header.Id, countedReopen, reader);
            Assert.True(reopened.SurfaceManager.IsOffloadSynced);
            Assert.NotNull(reopened.DeriveEventMessage(reopened.EventAt(lastResidentUser!.Seq)!));
            Assert.Null(reopened.SurfaceManager.OffloadedIndexesFor(lastResidentUser.Seq));
            await Task.Delay(50, ct);
            Assert.Empty(seqsRead);
            var msgs = reopened.DeriveMessages();
            Assert.True(Assert.IsType<ImageBlock>(msgs[0].Content[0]).Offloaded);
        }
        Assert.DoesNotContain(offloadSeq, seqsRead);
    }

    [Fact]
    public async Task ExplicitFalseOffloadTracked_KeepsSyncDeferredAfterGapFailure_UntilExplicitSyncRecovers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var persistence = new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        var header = NewHeader();
        var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
        var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
        var img = new ImageAttachmentRef(new string('b', 64), "image/png", 1024, 512, 512, "deferred-gap.png");
        SessionEvent? imgUser = null;
        SessionEvent? lastResidentUser = null;
        using (var handle = persistence.Create(header))
        {
            var session = Session.Create(header.Id, header: header);
            session.AttachSequencer(handle.Sequencer);
            handle.Append([
                session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial)),
                session.Append(expectedContext),
                session.Append(new TurnStartPayload(1)),
                imgUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append()),
                session.Append(new TurnEndPayload(1, new TurnEndReason.Completed())),
            ]);
            handle.Flush();
            handle.Append([
                session.Append(new ImageOffloadPayload([new ImageOffloadTarget(imgUser.Seq, [0])])),
            ]);
            handle.Flush();
            for (var turn = 2; turn <= 4; turn += 1)
            {
                handle.Append([
                    session.Append(new TurnStartPayload(turn)),
                    lastResidentUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn {turn}")), new SurfaceOp.Append()),
                    session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
                ]);
                handle.Flush();
            }
            _ = session.DeriveMessages();
            persistence.SaveSurfaceFold(header.Id, session.FoldSnapshotIfDue()!);
        }

        var saved = persistence.TryLoadSurfaceFold(header.Id)!;
        persistence.SaveSurfaceFold(header.Id, saved with { RequestHeader = null, RequestContext = null, OffloadedImages = null, OffloadTracked = false });

        var offloadSeq = imgUser!.Seq + 2;
        var offloadAttempts = 0;
        var miss = 1;
        var initialGapHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backfillSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var counted = new CountingWindowPersistence(
            persistence,
            onReadPage: () => { },
            interceptPage: (seq, innerRead) =>
            {
                if (seq == offloadSeq)
                {
                    Interlocked.Increment(ref offloadAttempts);
                    if (Volatile.Read(ref miss) == 1)
                    {
                        initialGapHit.TrySetResult();
                        throw new SessionEventUnavailableException(seq);
                    }
                }
                return innerRead(seq);
            },
            onSaveBackfill: (id, fold) =>
            {
                var ok = persistence.TrySaveBackfillSurfaceFold(id, fold);
                backfillSaved.TrySetResult();
                return ok;
            });

        Session restored;
        using (var reader = counted.Open(header.Id, SessionAccess.Read))
            restored = SessionRestore.Restore(header.Id, counted, reader);

        await initialGapHit.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await backfillSaved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Initial gap leaves sync deferred and persists header/context backfill with OffloadTracked = false; derive/index queries never scan the prefix.
        var deriveElapsed = System.Diagnostics.Stopwatch.StartNew();
        var derivedDuringGap = restored.DeriveMessages();
        var offloadsDuringGap = restored.SurfaceManager.OffloadedIndexesFor(lastResidentUser!.Seq);
        deriveElapsed.Stop();
        Assert.Equal(4, derivedDuringGap.Count);
        Assert.Null(offloadsDuringGap);
        Assert.False(restored.SurfaceManager.IsOffloadSynced);
        Assert.Equal(1, Volatile.Read(ref offloadAttempts));
        Assert.True(deriveElapsed.Elapsed < TimeSpan.FromSeconds(1), $"DeriveMessages blocked for {deriveElapsed.Elapsed}");
        var duringGapFold = persistence.TryLoadSurfaceFold(header.Id)!;
        Assert.False(duringGapFold.OffloadTracked);
        Assert.Equal(expectedHeader.Config.Model, duringGapFold.RequestHeader?.Config.Model);
        Assert.Equal(expectedContext.Model, duringGapFold.RequestContext?.Model);

        // Once the gap clears, explicit SyncPrefixOffloads completes the prefix scan, clears defer, and upgrades the persisted checkpoint.
        Volatile.Write(ref miss, 0);
        Assert.True(restored.SurfaceManager.SyncPrefixOffloads());
        Assert.Equal(2, Volatile.Read(ref offloadAttempts));
        Assert.True(restored.SurfaceManager.IsOffloadSynced);
        var upgraded = persistence.TryLoadSurfaceFold(header.Id)!;
        Assert.True(upgraded.OffloadTracked);
        Assert.NotNull(upgraded.OffloadedImages);
        Assert.Equal(expectedHeader.Config.Model, upgraded.RequestHeader?.Config.Model);
        Assert.Equal(expectedContext.Model, upgraded.RequestContext?.Model);
        Assert.Equal([0], restored.SurfaceManager.OffloadedIndexesFor(imgUser.Seq));
        Assert.True(Assert.IsType<ImageBlock>(restored.DeriveMessages()[0].Content[0]).Offloaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackfillFoldMeta_PersistsHeaderContextOnlyUpgrade_AndDoesNotOverwriteNewerCheckpoints(bool useDatabase)
    {
        var ct = TestContext.Current.CancellationToken;
        ISessionPersistence rawPersistence = useDatabase
            ? new DatabaseSessionPersistence(Path.Combine(_root, "sessions.db"))
            : new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        try
        {
            var header = NewHeader();
            var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
            var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
            using (var handle = rawPersistence.Create(header))
            {
                var session = Session.Create(header.Id, header: header);
                session.AttachSequencer(handle.Sequencer);
                handle.Append([
                    session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial)),
                    session.Append(expectedContext),
                ]);
                handle.Flush();
                for (var turn = 1; turn <= 4; turn += 1)
                {
                    handle.Append([
                        session.Append(new TurnStartPayload(turn)),
                        session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn {turn}")), new SurfaceOp.Append()),
                        session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
                    ]);
                    handle.Flush();
                }
                _ = session.DeriveMessages();
                rawPersistence.SaveSurfaceFold(header.Id, session.FoldSnapshotIfDue()!);
            }

            // 1. Header/context-only upgrade with OffloadTracked: true persists backfilled meta and eliminates tail scans on subsequent opens.
            var fullCheckpoint = rawPersistence.TryLoadSurfaceFold(header.Id)!;
            Assert.True(fullCheckpoint.OffloadTracked);
            rawPersistence.SaveSurfaceFold(header.Id, fullCheckpoint with { RequestHeader = null, RequestContext = null });

            using (var reader = rawPersistence.Open(header.Id, SessionAccess.Read))
                _ = SessionRestore.Restore(header.Id, rawPersistence, reader);

            var metaDeadline = DateTime.UtcNow.AddSeconds(5);
            while (rawPersistence.TryLoadSurfaceFold(header.Id)?.RequestHeader is null && DateTime.UtcNow < metaDeadline)
                await Task.Delay(15, ct);
            var metaPersisted = rawPersistence.TryLoadSurfaceFold(header.Id)!;
            Assert.Equal(expectedHeader.Config.Model, metaPersisted.RequestHeader?.Config.Model);
            Assert.Equal(expectedContext.Model, metaPersisted.RequestContext?.Model);
            Assert.True(metaPersisted.OffloadTracked);

            var secondOpenTailReads = 0;
            var secondOpenCounter = new CountingWindowPersistence(
                rawPersistence,
                onReadPage: () => { },
                onTailRead: () => Interlocked.Increment(ref secondOpenTailReads));
            using (var reader = secondOpenCounter.Open(header.Id, SessionAccess.Read))
            {
                var reopened = SessionRestore.Restore(header.Id, secondOpenCounter, reader);
                Assert.Equal(expectedHeader.Config.Model, reopened.RequestHeader()?.Config.Model);
                Assert.Equal(expectedContext.Model, reopened.RequestContext()?.Model);
            }
            await Task.Delay(50, ct);
            Assert.Equal(0, Volatile.Read(ref secondOpenTailReads));

            // 2. Concurrent foreground advance while background backfill is scanning tail must not regress TotalEvents to stale counts.
            var initialTotal = rawPersistence.TryLoadSurfaceFold(header.Id)!.TotalEvents;
            rawPersistence.SaveSurfaceFold(header.Id, metaPersisted with { RequestHeader = null, RequestContext = null });
            var tailStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var saveAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var concurrentPersistence = new CountingWindowPersistence(
                rawPersistence,
                onReadPage: () => { },
                interceptTailRead: (offset, length, innerRead) =>
                {
                    tailStarted.TrySetResult();
                    releaseTail.Task.GetAwaiter().GetResult();
                    return innerRead(offset, length);
                },
                onSaveBackfill: (id, fold) =>
                {
                    var result = rawPersistence.TrySaveBackfillSurfaceFold(id, fold);
                    saveAttempted.TrySetResult();
                    return result;
                });

            Session liveSession;
            using (var reader = concurrentPersistence.Open(header.Id, SessionAccess.Read))
                liveSession = SessionRestore.Restore(header.Id, concurrentPersistence, reader);

            await tailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            long advancedTotal;
            using (var logging = LoggingSetup.Create(new LoggingOptions { Level = "Error" }))
            {
                var context = new Context(logging);
                using var wiring = PersistenceWiring.WirePersistence(context, rawPersistence);
                await context.Events.Parallel(new SessionCreatedNotification(liveSession));
                liveSession.Append(new TurnStartPayload(5));
                liveSession.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 5")), new SurfaceOp.Append());
                liveSession.Append(new TurnEndPayload(5, new TurnEndReason.Completed()));
                await context.Events.Parallel(new SessionFlushNotification(liveSession));
                _ = liveSession.DeriveMessages();
                var newerFold = liveSession.FoldSnapshot()!;
                advancedTotal = newerFold.TotalEvents;
                Assert.True(advancedTotal > initialTotal);
                rawPersistence.SaveSurfaceFold(header.Id, newerFold);
                await context.Events.Parallel(new SessionDisposedNotification(liveSession));
            }

            // Simulate an even newer checkpoint written by another writer before releasing paused backfill: TrySaveBackfillSurfaceFold refuses stale snapshot.
            var snapshotBeforeRelease = rawPersistence.TryLoadSurfaceFold(header.Id)!;
            Assert.False(rawPersistence.TrySaveBackfillSurfaceFold(header.Id, snapshotBeforeRelease with { TotalEvents = initialTotal }));
            Assert.Equal(advancedTotal, rawPersistence.TryLoadSurfaceFold(header.Id)!.TotalEvents);

            releaseTail.TrySetResult();
            await saveAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var afterBackfill = rawPersistence.TryLoadSurfaceFold(header.Id)!;
            Assert.Equal(advancedTotal, afterBackfill.TotalEvents);
            Assert.Equal(expectedHeader.Config.Model, afterBackfill.RequestHeader?.Config.Model);
            Assert.Equal(expectedContext.Model, afterBackfill.RequestContext?.Model);
            // 3. External writer advancing checkpoint while paused backfill has stale session TotalEvents must not overwrite newer TotalEvents on disk.
            var extTailStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var extReleaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var extSaveAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var extPersistence = new CountingWindowPersistence(
                rawPersistence,
                onReadPage: () => { },
                interceptTailRead: (offset, length, innerRead) =>
                {
                    extTailStarted.TrySetResult();
                    extReleaseTail.Task.GetAwaiter().GetResult();
                    return innerRead(offset, length);
                },
                onSaveBackfill: (id, fold) =>
                {
                    var result = rawPersistence.TrySaveBackfillSurfaceFold(id, fold);
                    extSaveAttempted.TrySetResult();
                    return result;
                });
            rawPersistence.SaveSurfaceFold(header.Id, rawPersistence.TryLoadSurfaceFold(header.Id)! with { RequestHeader = null, RequestContext = null });
            using (var reader = extPersistence.Open(header.Id, SessionAccess.Read))
                _ = SessionRestore.Restore(header.Id, extPersistence, reader);

            await extTailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            long extNewerTotal;
            using (var logging = LoggingSetup.Create(new LoggingOptions { Level = "Error" }))
            {
                var context = new Context(logging);
                using var wiring = PersistenceWiring.WirePersistence(context, rawPersistence);
                Session extSession;
                using (var extHandle = rawPersistence.Open(header.Id, SessionAccess.Read))
                    extSession = Session.FromRestore(header.Id, extHandle.Read(), extHandle.Header, extHandle.InheritedEventCount);
                await context.Events.Parallel(new SessionCreatedNotification(extSession));
                extSession.Append(new TurnStartPayload(6));
                extSession.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 6")), new SurfaceOp.Append());
                extSession.Append(new TurnEndPayload(6, new TurnEndReason.Completed()));
                await context.Events.Parallel(new SessionFlushNotification(extSession));
                _ = extSession.DeriveMessages();
                var extFold = extSession.FoldSnapshot()!;
                extNewerTotal = extFold.TotalEvents;
                Assert.True(extNewerTotal > advancedTotal);
                rawPersistence.SaveSurfaceFold(header.Id, extFold);
                await context.Events.Parallel(new SessionDisposedNotification(extSession));
            }
            extReleaseTail.TrySetResult();
            await extSaveAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(extNewerTotal, rawPersistence.TryLoadSurfaceFold(header.Id)!.TotalEvents);
        }
        finally
        {
            if (rawPersistence is IDisposable disposable)
                disposable.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitSyncPrefixOffloads_AfterGapFailure_CoalescesConcurrentCallers_AndUpgradesCheckpoint(bool useDatabase)
    {
        var ct = TestContext.Current.CancellationToken;
        ISessionPersistence persistence = useDatabase
            ? new DatabaseSessionPersistence(Path.Combine(_root, "explicit-sync-upgrade.db"))
            : new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        try
        {
            var header = NewHeader();
            var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
            var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
            var img = new ImageAttachmentRef(new string('c', 64), "image/png", 1024, 512, 512, "explicit-sync.png");
            SessionEvent? imgUser = null;
            SessionEvent? lastResidentUser = null;
            using (var handle = persistence.Create(header))
            {
                var session = Session.Create(header.Id, header: header);
                session.AttachSequencer(handle.Sequencer);
                handle.Append([
                    session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial)),
                    session.Append(expectedContext),
                    session.Append(new TurnStartPayload(1)),
                    imgUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append()),
                    session.Append(new TurnEndPayload(1, new TurnEndReason.Completed())),
                ]);
                handle.Flush();
                handle.Append([
                    session.Append(new ImageOffloadPayload([new ImageOffloadTarget(imgUser.Seq, [0])])),
                ]);
                handle.Flush();
                for (var turn = 2; turn <= 4; turn += 1)
                {
                    handle.Append([
                        session.Append(new TurnStartPayload(turn)),
                        lastResidentUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn {turn}")), new SurfaceOp.Append()),
                        session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
                    ]);
                    handle.Flush();
                }
                _ = session.DeriveMessages();
                persistence.SaveSurfaceFold(header.Id, session.FoldSnapshotIfDue()!);
            }

            var saved = persistence.TryLoadSurfaceFold(header.Id)!;
            persistence.SaveSurfaceFold(header.Id, saved with { RequestHeader = null, RequestContext = null, OffloadedImages = null, OffloadTracked = false });

            var offloadSeq = imgUser!.Seq + 2;
            var offloadAttempts = 0;
            var miss = 1;
            var initialGapHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var backfillSaved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recoveryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var counted = new CountingWindowPersistence(
                persistence,
                onReadPage: () => { },
                interceptPage: (seq, innerRead) =>
                {
                    if (seq == offloadSeq)
                    {
                        var attempt = Interlocked.Increment(ref offloadAttempts);
                        if (attempt == 1 && Volatile.Read(ref miss) == 1)
                        {
                            initialGapHit.TrySetResult();
                            throw new SessionEventUnavailableException(seq);
                        }
                        if (attempt == 2)
                        {
                            recoveryEntered.TrySetResult();
                            releaseRecovery.Task.GetAwaiter().GetResult();
                        }
                    }
                    return innerRead(seq);
                },
                onSaveBackfill: (id, fold) =>
                {
                    var ok = persistence.TrySaveBackfillSurfaceFold(id, fold);
                    backfillSaved.TrySetResult();
                    return ok;
                });

            Session restored;
            using (var reader = counted.Open(header.Id, SessionAccess.Read))
                restored = SessionRestore.Restore(header.Id, counted, reader);

            await initialGapHit.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await backfillSaved.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            // While deferred after initial gap failure, repeated DeriveMessages / OffloadedIndexesFor do not scan the prefix.
            _ = restored.DeriveMessages();
            _ = restored.SurfaceManager.OffloadedIndexesFor(lastResidentUser!.Seq);
            Assert.Equal(1, Volatile.Read(ref offloadAttempts));
            Assert.False(restored.SurfaceManager.IsOffloadSynced);

            // Recover the page and trigger concurrent explicit SyncPrefixOffloads callers while foreground queries also stay non-blocking.
            Volatile.Write(ref miss, 0);
            var syncOne = Task.Run(() => restored.SurfaceManager.SyncPrefixOffloads(), ct);
            await recoveryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var syncTwo = Task.Run(() => restored.SurfaceManager.SyncPrefixOffloads(), ct);
            await Task.Delay(30, ct);
            var deriveWatch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(4, restored.DeriveMessages().Count);
            Assert.Null(restored.SurfaceManager.OffloadedIndexesFor(lastResidentUser.Seq));
            deriveWatch.Stop();
            Assert.True(deriveWatch.Elapsed < TimeSpan.FromSeconds(1), $"DeriveMessages blocked while explicit sync was in flight: {deriveWatch.Elapsed}");
            Assert.Equal(2, Volatile.Read(ref offloadAttempts));

            releaseRecovery.TrySetResult();
            var results = await Task.WhenAll(syncOne, syncTwo).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal([true, true], results);
            Assert.True(restored.SurfaceManager.IsOffloadSynced);
            var upgraded = persistence.TryLoadSurfaceFold(header.Id)!;
            Assert.True(upgraded.OffloadTracked);
            Assert.NotNull(upgraded.OffloadedImages);
            Assert.Equal(expectedHeader.Config.Model, upgraded.RequestHeader?.Config.Model);
            Assert.Equal(expectedContext.Model, upgraded.RequestContext?.Model);
            Assert.Equal([0], restored.SurfaceManager.OffloadedIndexesFor(imgUser.Seq));
            Assert.True(Assert.IsType<ImageBlock>(restored.DeriveMessages()[0].Content[0]).Offloaded);
        }
        finally
        {
            if (persistence is IDisposable disposable)
                disposable.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameTotalEvents_ConcurrentBackfillMerge_PreservesBothOffloadAndHeaderContext(bool useDatabase)
    {
        ISessionPersistence persistence = useDatabase
            ? new DatabaseSessionPersistence(Path.Combine(_root, "merge.db"))
            : new JsonlSessionPersistence(_root, compression: JsonlCompression.Zstd);
        try
        {
            var header = NewHeader();
            var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
            var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
            var img = new ImageAttachmentRef(new string('d', 64), "image/png", 1024, 512, 512, "merge.png");
            SurfaceFoldSnapshot fullFold;
            using (var handle = persistence.Create(header))
            {
                var session = Session.Create(header.Id, header: header);
                session.AttachSequencer(handle.Sequencer);
                handle.Append([
                    session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial)),
                    session.Append(expectedContext),
                    session.Append(new TurnStartPayload(1)),
                ]);
                var imgUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
                handle.Append([imgUser, session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()))]);
                handle.Flush();
                handle.Append([session.Append(new ImageOffloadPayload([new ImageOffloadTarget(imgUser.Seq, [0])]))]);
                handle.Flush();
                for (var turn = 2; turn <= 3; turn += 1)
                {
                    handle.Append([
                        session.Append(new TurnStartPayload(turn)),
                        session.Append(new UserMessagePayload(MessageFactory.CreateUserText($"turn {turn}")), new SurfaceOp.Append()),
                        session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed())),
                    ]);
                    handle.Flush();
                }
                _ = session.DeriveMessages();
                fullFold = session.FoldSnapshotIfDue()!;
            }

            // 1. Offload-synced checkpoint without header/context followed by header/context backfill without offload sync preserves both.
            persistence.SaveSurfaceFold(header.Id, fullFold with
            {
                RequestHeader = null,
                RequestContext = null,
                ToolHistory = null,
                ToolHistoryLastSeq = null,
            });
            Assert.True(persistence.TrySaveBackfillSurfaceFold(header.Id, fullFold with
            {
                OffloadTracked = false,
                OffloadedImages = null,
                ToolHistory = null,
                ToolHistoryLastSeq = null,
                ReplaceGeneration = Math.Max(0, fullFold.ReplaceGeneration - 1),
            }));
            var mergedOne = persistence.TryLoadSurfaceFold(header.Id)!;
            Assert.True(mergedOne.OffloadTracked);
            Assert.NotNull(mergedOne.OffloadedImages);
            Assert.Equal(expectedHeader.Config.Model, mergedOne.RequestHeader?.Config.Model);
            Assert.Equal(expectedContext.Model, mergedOne.RequestContext?.Model);
            Assert.Equal(fullFold.ReplaceGeneration, mergedOne.ReplaceGeneration);

            // 2. Header/context checkpoint without offload sync followed by offload-synced backfill without header/context preserves both.
            persistence.SaveSurfaceFold(header.Id, fullFold with
            {
                OffloadTracked = false,
                OffloadedImages = null,
            });
            Assert.True(persistence.TrySaveBackfillSurfaceFold(header.Id, fullFold with
            {
                RequestHeader = null,
                RequestContext = null,
                ToolHistory = null,
                ToolHistoryLastSeq = null,
            }));
            var mergedTwo = persistence.TryLoadSurfaceFold(header.Id)!;
            Assert.True(mergedTwo.OffloadTracked);
            Assert.NotNull(mergedTwo.OffloadedImages);
            Assert.Equal(expectedHeader.Config.Model, mergedTwo.RequestHeader?.Config.Model);
            Assert.Equal(expectedContext.Model, mergedTwo.RequestContext?.Model);
            Assert.Equal(fullFold.TotalEvents, mergedTwo.TotalEvents);
        }
        finally
        {
            if (persistence is IDisposable disposable)
                disposable.Dispose();
        }
    }

    [Fact]
    public async Task DatabaseSaveSurfaceFold_RejectsStaleGeneration_WhenGenerationChangesBetweenReadAndTransaction()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = new DatabaseSessionPersistence(Path.Combine(_root, "gen-race.db"));
        var header = NewHeader();
        var expectedHeader = new EpochHeader(new LlmCallConfig(Provider: "deepseek", Model: "deepseek-chat"));
        var expectedContext = new RequestContextPayload("deepseek", "deepseek-chat", 128_000);
        SurfaceFoldSnapshot foldGen0;
        SurfaceFoldSnapshot foldGen1;
        SessionLogFrames framesGen0;
        SessionLogFrames framesGen1;
        using (var handle = db.Create(header))
        {
            var session = Session.Create(header.Id, header: header);
            session.AttachSequencer(handle.Sequencer);
            handle.Append([
                session.Append(new RequestHeaderPayload(expectedHeader, RequestHeaderReasons.Initial)),
                session.Append(expectedContext),
                session.Append(new TurnStartPayload(1)),
                session.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 1")), new SurfaceOp.Append()),
                session.Append(new TurnEndPayload(1, new TurnEndReason.Completed())),
            ]);
            handle.Flush();
            _ = session.DeriveMessages();
            foldGen0 = session.FoldSnapshotIfDue()!;
            framesGen0 = db.TryReadLogFrames(header.Id)!;

            handle.Append([
                session.Append(new TurnStartPayload(2)),
                session.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 2")), new SurfaceOp.Append()),
                session.Append(new TurnEndPayload(2, new TurnEndReason.Completed())),
            ]);
            handle.Flush();
            _ = session.DeriveMessages();
            foldGen1 = session.FoldSnapshotIfDue()!;
            framesGen1 = db.TryReadLogFrames(header.Id)!;
        }

        // Start DB at generation 0 with foldGen0, then hold Admin gate while concurrent ImportLog(gen=1) + newer fold commit.
        db.ImportLog(framesGen0, generation: 0);
        db.SaveSurfaceFold(header.Id, foldGen0);

        var adminHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAdmin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adminTask = Task.Run(() =>
        {
            db.Store.Admin(_ =>
            {
                adminHeld.TrySetResult();
                releaseAdmin.Task.GetAwaiter().GetResult();
                db.ImportLog(framesGen1, generation: 1);
                db.SaveSurfaceFold(header.Id, foldGen1);
            });
        }, ct);

        await adminHeld.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var staleBackfillTask = Task.Run(() => db.TrySaveBackfillSurfaceFold(header.Id, foldGen0), ct);
        await Task.Delay(30, ct);
        releaseAdmin.TrySetResult();

        await adminTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(await staleBackfillTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var loaded = db.TryLoadSurfaceFold(header.Id)!;
        Assert.Equal(foldGen1.TotalEvents, loaded.TotalEvents);

        // A lower-generation log state must also never overwrite an existing higher-generation surface_fold row.
        db.ImportLog(framesGen1, generation: 2);
        db.SaveSurfaceFold(header.Id, foldGen1);
        db.ImportLog(framesGen0, generation: 1);
        Assert.False(db.TrySaveBackfillSurfaceFold(header.Id, foldGen0));
    }

    private sealed class CountingWindowPersistence(
        ISessionPersistence inner,
        Action onReadPage,
        bool throwOnPage = false,
        Func<long, SessionEventBlockReader, IReadOnlyList<SessionEvent>>? interceptPage = null,
        Action? onTailRead = null,
        Func<long, long?, Func<long, long?, IReadOnlyList<SessionEvent>>, IReadOnlyList<SessionEvent>>? interceptTailRead = null,
        Func<SessionId, SurfaceFoldSnapshot, bool>? onSaveBackfill = null) : ISessionPersistence
    {
        public ISessionHandle Create(SessionHeader header, long? inheritedEventCount = null) => inner.Create(header, inheritedEventCount);
        public ISessionHandle Open(SessionId id, SessionAccess access)
        {
            var handle = inner.Open(id, access);
            return access == SessionAccess.Read && (onTailRead is not null || interceptTailRead is not null)
                ? new CountingSessionHandle(handle, onTailRead, interceptTailRead)
                : handle;
        }
        public SessionPersistenceSnapshot? Stat(SessionId id) => inner.Stat(id);
        public IReadOnlyList<SessionPersistenceSnapshot> List() => inner.List();
        public long StoredEventCount(SessionId id) => inner.StoredEventCount(id);
        public void Rename(SessionId id, string title) => inner.Rename(id, title);
        public void Delete(SessionId id) => inner.Delete(id);
        public event Action<SessionId>? Deleted
        {
            add => inner.Deleted += value;
            remove => inner.Deleted -= value;
        }
        public SurfaceFoldSnapshot? TryLoadSurfaceFold(SessionId id) => inner.TryLoadSurfaceFold(id);
        public void SaveSurfaceFold(SessionId id, SurfaceFoldSnapshot fold) => inner.SaveSurfaceFold(id, fold);
        public bool TrySaveBackfillSurfaceFold(SessionId id, SurfaceFoldSnapshot fold)
            => onSaveBackfill?.Invoke(id, fold) ?? inner.TrySaveBackfillSurfaceFold(id, fold);
        public void DropSurfaceFold(SessionId id) => inner.DropSurfaceFold(id);

        private sealed class CountingSessionHandle(
            ISessionHandle inner,
            Action? onTailRead,
            Func<long, long?, Func<long, long?, IReadOnlyList<SessionEvent>>, IReadOnlyList<SessionEvent>>? interceptTailRead) : ISessionHandle
        {
            public SessionId Id => inner.Id;
            public SessionHeader Header => inner.Header;
            public long InheritedEventCount => inner.InheritedEventCount;
            public SessionAccess Access => inner.Access;
            public long Count => inner.Count;
            public Func<long, IReadOnlyList<SessionEvent>>? TailSource { get => inner.TailSource; set => inner.TailSource = value; }
            public Func<long, IReadOnlyList<SessionEvent>>? RebaseSource { get => inner.RebaseSource; set => inner.RebaseSource = value; }
            public ISessionSequencer? Sequencer => inner.Sequencer;
            public IReadOnlyList<SessionEvent> Read(long offset = 0, long? length = null)
            {
                onTailRead?.Invoke();
                return interceptTailRead is not null
                    ? interceptTailRead(offset, length, (off, len) => inner.Read(off, len))
                    : inner.Read(offset, length);
            }
            public void Append(IReadOnlyList<SessionEvent> events) => inner.Append(events);
            public void Flush() => inner.Flush();
            public void Close() => inner.Close();
            public void Dispose() => inner.Dispose();
        }

        public SessionWindow? TryOpenWindow(SessionId id)
        {
            if (inner.TryOpenWindow(id) is not { } window)
                return null;
            if (window.ReadPage is not { } innerReadPage)
                return window;
            return window with
            {
                ReadPage = seq =>
                {
                    onReadPage();
                    if (interceptPage is not null)
                        return interceptPage(seq, innerReadPage);
                    if (throwOnPage)
                        throw new SessionEventUnavailableException(seq);
                    return innerReadPage(seq);
                },
            };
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
            IsSeeded = false
        };
    }
}

