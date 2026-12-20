using System.Text.Json;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Agent;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 数据库后端的契约行为: 与 JSONL 后端跑同一份断言(建/追加/落盘/重开/窗口/切片/导入导出/并发提交)。
 */
public sealed class DatabaseSessionPersistenceTests : IDisposable
{
    private const string TestCwd = "/tmp/dsh-db-persist";
    private readonly List<string> _roots = [];

    private string NewRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dsh-db-{Guid.NewGuid():N}");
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

    private DatabaseSessionPersistence Open(string root, EventStoreOptions? options = null)
        => new(Path.Combine(root, "sessions.db"), options, warn: _ => { });

    private static SessionHeader NewHeader(string? cwd = TestCwd)
    {
        var id = SessionId.Create(Guid.NewGuid().ToString("N"));
        return new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 1700000000000,
            Cwd = cwd,
            IsSeeded = false,
        };
    }

    private static Session BuildSourceSession()
    {
        var header = NewHeader();
        var session = Session.Create(header.Id, header: header);
        session.Append(new TurnStartPayload(1));
        session.Append(new StepStartPayload(1, 1));
        for (var index = 0; index < 5; index += 1)
            session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, $"tok{index}")));
        session.Append(new AssistantMessagePayload(1, 1,
            MessageFactory.CreateAssistantMessage([new TextBlock("done")], "deepseek", "deepseek-chat")),
            new SurfaceOp.Append(), [2, 3, 4, 6]);
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        return session;
    }

    private static void AssertEventsEqual(IReadOnlyList<SessionEvent> expected, IReadOnlyList<SessionEvent> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (left, right) in expected.Zip(actual))
            Assert.Equal(JsonSerializer.Serialize(left, DshJson.Options), JsonSerializer.Serialize(right, DshJson.Options));
    }

    [Fact]
    public void RoundTrip_AppendFlushReadReopen()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using (var persistence = Open(root))
        {
            using var handle = persistence.Create(session.Header);
            handle.Append([.. events.Take(2)]);
            handle.Append([.. events.Skip(2)]);
            handle.Flush();
            Assert.Equal(events.Count, persistence.StoredEventCount(session.Header.Id));
            handle.Close();
        }
        using (var reopened = Open(root))
        {
            var snapshot = reopened.Stat(session.Header.Id);
            Assert.NotNull(snapshot);
            Assert.Equal(events.Count, snapshot.EventCount);
            Assert.Equal(session.Header.Cwd, snapshot.Header.Cwd);
            using var reader = reopened.Open(session.Header.Id, SessionAccess.Read);
            AssertEventsEqual(events, reader.Read());
            AssertEventsEqual([.. events.Skip(2).Take(3)], reader.Read(2, 3));
            Assert.Empty(reader.Read(events.Count));
            Assert.Equal(events.Count, reader.Count);
            Assert.Single(reopened.List(), entry => entry.Header.Id == session.Header.Id);
        }
    }

    [Fact]
    public void BoundaryEvents_CommitWithoutExplicitFlush()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        using var persistence = Open(root);
        using var handle = persistence.Create(session.Header);
        var turnStart = session.SnapshotEvents()[0];
        handle.Append([turnStart]);
        // 回合边界不攒批: Append 返回时事件已在库里。
        Assert.Equal(1, persistence.StoredEventCount(session.Header.Id));
    }

    [Fact]
    public void WindowedOpen_MatchesFullRead()
    {
        var root = NewRoot();
        var session = BuildChunkedSession(120);
        var events = session.SnapshotEvents();
        // 帧按提交批次切: 一次追加只落一帧, 所以这里把条数/字节预算调小, 切出足够多帧,
        // 窗口才可能真的窄于整份日志(生产里大日志天然是多帧)。
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            writeBatch: new DatabaseWriteBatch(MaxEvents: 2, MaxPlaintextBytes: 1024, Interval: TimeSpan.FromMilliseconds(1)),
            warn: _ => { });
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        using var reader = persistence.Open(session.Header.Id, SessionAccess.Read);
        var window = persistence.TryOpenWindow(session.Header.Id);
        Assert.NotNull(window);
        var tail = window.Value;
        Assert.Equal(events.Count, tail.TotalEvents);
        Assert.True(tail.ResidentFrom > 0);
        AssertEventsEqual([.. events.Skip((int)tail.ResidentFrom)], tail.Resident);
        // 前缀按帧读回来: 一段一段往上接, 拼起来必须与整份读一致。
        var prefix = new List<SessionEvent>();
        var from = tail.ResidentFrom;
        while (from > 0)
        {
            var block = tail.ReadPage!(from - 1);
            Assert.NotEmpty(block);
            prefix.InsertRange(0, block.Where(item => item.Seq < from));
            from = block[0].Seq;
        }
        AssertEventsEqual([.. events.Take((int)tail.ResidentFrom)], prefix);
        _ = reader;
    }

    [Fact]
    public void LogSlice_MatchesJsonlContentHash()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        var jsonlRoot = Path.Combine(root, "jsonl");
        using var jsonl = new JsonlSessionPersistence(jsonlRoot);
        using (var handle = jsonl.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        var jsonlSlice = jsonl.TryReadLogSlice(session.Header.Id, 0, int.MaxValue);
        Assert.NotNull(jsonlSlice);

        using var database = Open(root);
        using (var handle = database.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        var databaseSlice = database.TryReadLogSlice(session.Header.Id, 0, int.MaxValue);
        Assert.NotNull(databaseSlice);
        Assert.Equal(jsonlSlice.ContentHash, databaseSlice.ContentHash);
        Assert.Equal(jsonlSlice.Bytes, databaseSlice.Bytes);
        Assert.Equal(jsonlSlice.EventCount, databaseSlice.EventCount);
    }

    [Fact]
    public void ImportFromJsonl_ThenExportBack_KeepsEvents()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        var jsonlRoot = Path.Combine(root, "jsonl");
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        using (var handle = jsonl.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }

        using (var database = Open(root))
        {
            Assert.Equal(1, database.ImportFrom(jsonlRoot));
            using var reader = database.Open(session.Header.Id, SessionAccess.Read);
            AssertEventsEqual(events, reader.Read());
            var exported = database.ExportTo(Path.Combine(root, "exported"), session.Header.Id);
            Assert.True(File.Exists(exported));
        }

        using var roundTrip = new JsonlSessionPersistence(Path.Combine(root, "exported"));
        using var reopened = roundTrip.Open(session.Header.Id, SessionAccess.Read);
        AssertEventsEqual(events, reopened.Read());
    }

    [Fact]
    public void RenameAndDelete()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        persistence.Rename(session.Header.Id, "renamed");
        using (var reader = persistence.Open(session.Header.Id, SessionAccess.Read))
            Assert.Equal("renamed", reader.Header.Title);
        Assert.Equal("renamed", persistence.Stat(session.Header.Id)?.Header.Title);

        persistence.Delete(session.Header.Id);
        Assert.Null(persistence.Stat(session.Header.Id));
        Assert.Equal(0, persistence.StoredEventCount(session.Header.Id));
        Assert.DoesNotContain(persistence.List(), entry => entry.Header.Id == session.Header.Id);
    }

    /** 并发打开/关闭读句柄与改名同时发生: `_handles` 的增删枚举都在锁内, 不应再破坏内部集合。 */
    [Fact]
    public async Task ConcurrentReadHandlesAndRename_DoNotCorruptOpenHandles()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        var renamed = Task.Run(() =>
        {
            for (var round = 0; round < 20; round += 1)
                persistence.Rename(session.Header.Id, $"renamed-{round}");
        }, TestContext.Current.CancellationToken);
        Parallel.For(0, 8, worker =>
        {
            for (var round = 0; round < 80; round += 1)
            {
                using var reader = persistence.Open(session.Header.Id, SessionAccess.Read);
                Assert.Equal(events.Count, reader.Count);
                if (round % 20 == 0)
                    Assert.NotNull(persistence.Stat(session.Header.Id));
            }
        });
        await renamed;
        Assert.Equal("renamed-19", persistence.Stat(session.Header.Id)?.Header.Title);
        using var final = persistence.Open(session.Header.Id, SessionAccess.Read);
        Assert.Equal("renamed-19", final.Header.Title);
    }

    [Fact]
    public void SurfaceFold_RoundTrip()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        var fold = new SurfaceFoldSnapshot([0L, 2L, 4L], events.Count, events.Count, 0);
        persistence.SaveSurfaceFold(session.Header.Id, fold);
        var loaded = persistence.TryLoadSurfaceFold(session.Header.Id);
        Assert.NotNull(loaded);
        Assert.Equal([0L, 2L, 4L], loaded.Nodes);
        persistence.DropSurfaceFold(session.Header.Id);
        Assert.Null(persistence.TryLoadSurfaceFold(session.Header.Id));
    }

    /** 折叠检查点的节点编码自身要能往返(它是 SaveSurfaceFold 读不回来的第一嫌疑人)。 */
    [Fact]
    public void SurfaceFoldCodec_RoundTripsIncreasingNodes()
    {
        var nodes = Enumerable.Range(0, 400).Select(index => (long)(index * 7)).ToList();
        var payload = SurfaceFoldCodec.EncodeNodes(nodes);
        var decoded = SurfaceFoldCodec.DecodeAll(payload);
        Assert.Equal(nodes, decoded);
    }

    /** 端到端: 按产品恢复路径打开一次、写下检查点, 再读必须一模一样地拿回来。 */
    [Fact]
    public void FoldCheckpoint_FromRestorePath_RoundTrips()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            warn: message => Console.Error.WriteLine($"[warn] {message}"));
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        SurfaceFoldSnapshot fold;
        using (var handle = persistence.Open(session.Header.Id, SessionAccess.Read))
        {
            var opened = SessionRestore.Restore(session.Header.Id, persistence, handle);
            _ = opened.DeriveMessages();
            // 恢复路径自己就该留下检查点: 不必等宿主下一次落盘(等不到的时候就是"每次冷启动都整份读")。
            // 恢复出来的会话比日志多一条(end-seed 标记), 交给持久化层的那份必须已经裁到已落盘条数 ——
            // 库后端会整份拒收越界的检查点, 裁在前一步才是两个后端都走得通的那一份。
            fold = opened.FoldSnapshot() ?? throw new InvalidOperationException("折叠没有跟上日志末尾");
        }
        var loaded = persistence.TryLoadSurfaceFold(session.Header.Id);
        Assert.NotNull(loaded);
        // 恢复出来的会话确实比日志多一条(否则下面的裁剪就是在测一个不存在的情形)。
        Assert.Equal(events.Count + 1, fold.TotalEvents);
        Assert.Equal(events.Count, loaded.TotalEvents);
        Assert.All(loaded.Nodes, seq => Assert.InRange(seq, 0, events.Count - 1));
        Assert.Equal([.. fold.Nodes.Where(seq => seq < events.Count)], loaded.Nodes);
    }

    /** 越界的检查点(声明比库里的还多)按已落盘条数裁掉, 而不是整份丢弃: 丢掉等于每次恢复都白折一遍。 */
    [Fact]
    public void SurfaceFold_BeyondTheStoredTail_IsClippedNotDropped()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        // 恢复出来的会话会比日志多一条(合成收尾/end-seed): 节点与条数都越界。
        var overshoot = new SurfaceFoldSnapshot(
            [0L, 2L, events.Count + 3], events.Count + 1, events.Count + 1, 0);
        persistence.SaveSurfaceFold(session.Header.Id, overshoot);
        var loaded = persistence.TryLoadSurfaceFold(session.Header.Id);
        Assert.NotNull(loaded);
        Assert.Equal(events.Count, loaded.TotalEvents);
        Assert.Equal([0L, 2L], loaded.Nodes);
    }

    /** 部分进度(只折了一部分)的检查点也必须能存能读: 只读打开不会折到日志末尾。 */    [Fact]
    public void SurfaceFold_PartialProgress_RoundTrips()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        // 折过前两条事件: 进度 2, 表面节点只能落在 [0,2) 内(产品写的检查点就是这个形状)。
        var partial = new SurfaceFoldSnapshot([0L, 1L], 0, 2, 0);
        persistence.SaveSurfaceFold(session.Header.Id, partial);
        var loaded = persistence.TryLoadSurfaceFold(session.Header.Id);
        Assert.NotNull(loaded);
        Assert.Equal([0L, 1L], loaded.Nodes);
        Assert.Equal(2, loaded.TotalEvents);
    }

    [Fact]
    public void StaleNumber_RenumbersBufferedTail()
    {
        var root = NewRoot();
        var header = NewHeader();
        // 关掉定时落盘: 本用例要制造"缓冲还没落盘, 号就被别人用掉"这一幕。
        var manual = new DatabaseWriteBatch(int.MaxValue, int.MaxValue, TimeSpan.FromHours(1));
        using var mine = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"), writeBatch: manual, warn: _ => { });
        using var handle = mine.Create(header);
        var session = Session.Create(header.Id, header: header);
        handle.TailSource = from => [.. session.SnapshotEvents(from)];
        handle.RebaseSource = session.RebaseUnsaved;
        session.AttachSequencer(handle.Sequencer);

        handle.Append([session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "a"))),
            session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "b")))]);
        handle.Flush();
        Assert.Equal(2, mine.StoredEventCount(header.Id));

        // 本进程接着发出 2、3 两号并交给句柄(句柄缓冲, 还没落盘)。
        handle.Append([session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "c"))),
            session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "d")))]);
        Assert.Equal(4, session.Seq);

        // 另一个宿主把 2 号写进了同一个库(它按库里的条数发号, 顺序完全合法)。
        using (var rival = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"), writeBatch: manual, warn: _ => { }))
        using (var rivalHandle = rival.Open(header.Id, SessionAccess.Write))
        {
            rivalHandle.Append([new SessionEvent
            {
                Type = new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "rival")).Type,
                Seq = 2,
                Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "rival")),
            }]);
            rivalHandle.Flush();
        }

        var renumbered = new List<(long From, long Delta)>();
        session.Renumbered += (_, from, delta) => renumbered.Add((from, delta));
        handle.Flush();

        Assert.Equal([(2L, 1L)], renumbered);
        using var reader = mine.Open(header.Id, SessionAccess.Read);
        Assert.Equal([0L, 1L, 2L, 3L, 4L], reader.Read().Select(sessionEvent => sessionEvent.Seq));
    }
    [Fact]
    public void ConcurrentSessions_AllCommittedWithGroupCommit()
    {
        var root = NewRoot();
        const int sessions = 32;
        const int perSession = 12;
        using var persistence = Open(root, new EventStoreOptions
        {
            Lanes = CommitLaneOptions.Default with { LaneCount = 4, WindowMilliseconds = 5 },
        });
        var headers = new SessionHeader[sessions];
        var sessionsList = new Session[sessions];
        for (var index = 0; index < sessions; index += 1)
        {
            sessionsList[index] = BuildChunkedSession(perSession);
            headers[index] = sessionsList[index].Header;
        }
        Parallel.For(0, sessions, index =>
        {
            using var handle = persistence.Create(headers[index]);
            handle.Append(sessionsList[index].SnapshotEvents());
            handle.Flush();
        });
        for (var index = 0; index < sessions; index += 1)
        {
            using var reader = persistence.Open(headers[index].Id, SessionAccess.Read);
            Assert.Equal(perSession + 2, reader.Count);
            AssertEventsEqual(sessionsList[index].SnapshotEvents(), reader.Read());
        }
        var (commits, batches) = persistence.CommitCounters;
        Assert.True(commits > 0);
        Assert.True(batches >= sessions);
        Assert.True(commits < batches, $"expected group commit to merge batches ({commits} commits for {batches} batches)");
    }

    [Fact]
    public void Handoff_TransfersSliceAndContinuesSequence()
    {
        var sourceRoot = NewRoot();
        var targetRoot = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var source = Open(sourceRoot);
        using (var handle = source.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        // 交接就是"把源端的帧视图交给目标端": 与导入/导出同一条共享契约, 没有另一套切片格式。
        var frames = source.TryReadLogFrames(session.Header.Id);
        Assert.NotNull(frames);
        Assert.True(frames.TotalEventCount > 0);

        using var target = Open(targetRoot);
        target.ImportLog(frames, generation: 1);
        Assert.Equal(events.Count, target.StoredEventCount(session.Header.Id));
        using (var reader = target.Open(session.Header.Id, SessionAccess.Read))
            AssertEventsEqual(events, reader.Read());

        using var writer = target.Open(session.Header.Id, SessionAccess.Write);
        var next = new SessionEvent
        {
            Type = new TurnStartPayload(2).Type,
            Seq = events.Count,
            Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Data = new TurnStartPayload(2),
        };
        writer.Append([next]);
        writer.Flush();
        using var reloaded = target.Open(session.Header.Id, SessionAccess.Read);
        Assert.Equal(events.Count + 1, reloaded.Count);
        Assert.Equal(events.Count, reloaded.Read(events.Count, 1).Single().Seq);
    }

    [Fact]
    public void Backup_ProducesOpenableCopy()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        var copyPath = Path.Combine(root, "backup.db");
        persistence.Backup(copyPath);
        Assert.True(File.Exists(copyPath));
        using var copy = new DatabaseSessionPersistence(copyPath, warn: _ => { });
        using var reader = copy.Open(session.Header.Id, SessionAccess.Read);
        AssertEventsEqual(events, reader.Read());
    }

    [Fact]
    public void IoUringDriver_FallsBackToSyncWhenUnavailable()
    {
        var root = NewRoot();
        var warnings = new List<string>();
        using var persistence = new DatabaseSessionPersistence(Path.Combine(root, "sessions.db"),
            new EventStoreOptions { Driver = TursoIoDriver.IoUring }, warn: warnings.Add);
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        using var reader = persistence.Open(session.Header.Id, SessionAccess.Read);
        AssertEventsEqual(events, reader.Read());
        // Windows 与内核 <5.19 上 io_uring 不可用: 必须退回同步并把原因喊出来。
        if (OperatingSystem.IsWindows())
            Assert.Contains(warnings, message => message.Contains("io_uring", StringComparison.Ordinal));
    }

    /**
     * 会话库打开时启用了引擎的 MVCC 被动 checkpoint: 否则 `PRAGMA wal_checkpoint(PASSIVE)` 会被引擎拒绝,
     * 提交触发的自动 checkpoint 只能走全程阻塞读写的 Truncate。
     */
    [Fact]
    public void PassiveCheckpointFeature_IsEnabledForTheSessionDatabase()
    {
        var root = NewRoot();
        using var store = EventStore.Open(Path.Combine(root, "sessions.db"), EventStoreOptions.Default, warn: _ => { });
        using var lease = store.RentReader();
        long? busy = null;
        lease.Connection.Query("PRAGMA wal_checkpoint(PASSIVE)", null, statement => busy = statement.Int(0));
        Assert.NotNull(busy);
    }

    [Fact]
    public void ManySessions_EachFlushIsDurable()
    {
        var root = NewRoot();
        const int count = 200;
        using var persistence = Open(root);
        var sessions = Enumerable.Range(0, count).Select(_ => BuildChunkedSession(4)).ToArray();
        Parallel.For(0, count, index =>
        {
            using var handle = persistence.Create(sessions[index].Header);
            handle.Append(sessions[index].SnapshotEvents());
            handle.Flush();
        });
        Assert.Equal(count, persistence.List().Count);
        var (commits, batches) = persistence.CommitCounters;
        Assert.True(batches >= count);
        Assert.True(commits <= batches);
    }
    [Fact]
    public void Plugin_WiresDatabaseBackendFromSettings()
    {
        var root = NewRoot();
        var context = new Context();
        using var persistence = Dsh.Persistence.Database.Plugin.Create(
            DshPaths.Resolve(root),
            new SessionStorageSettings { Backend = SessionStorageSettings.DatabaseBackend },
            context.LoggerFor("test"));
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        using var reader = persistence.Open(session.Header.Id, Dsh.Core.SessionAccess.Read);
        AssertEventsEqual(events, reader.Read());
        Assert.True(File.Exists(Path.Combine(root, "sessions.db")));
    }

    /**
     * 两个后端分成两个插件包, 由 `storage.session_store.backend` 决定谁注册会话库。
     *
     * 两个包都被启用时只能有一个提供者: 没被选中的那个必须什么都不注册, 否则服务重复注册。
     */
    [Fact]
    public void OnlyTheSelectedBackendRegistersTheStore()
    {
        var root = NewRoot();
        var context = new Context();
        context.SetOwn("dshHomePath", root);
        _ = new Dsh.Interaction.CommandsService(context);
        context.SetOwn(SessionStorageSettings.PropName,
            new SessionStorageSettings { Backend = SessionStorageSettings.DatabaseBackend });
        using var database = new Dsh.Persistence.Database.Plugin(Dsh.Persistence.Database.Plugin.DatabaseBackend)
            .Apply(context, null);
        using var file = new Dsh.Persistence.Plugin(Dsh.Persistence.Plugin.FileBackend).Apply(context, null);
        var persistence = context.Get<ISessionPersistence>(ISessionPersistence.ServiceName);
        Assert.IsType<DatabaseSessionPersistence>(persistence);
    }
    [Fact]
    public void EscrowedFrames_AreReplayedOnNextOpen()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        string escrowPath;
        using (var persistence = Open(root))
        {
            using var handle = persistence.Create(session.Header);
            handle.Append([.. events.Take(2)]);
            handle.Flush();
            // 引擎写不进去(盘满/IO/损坏)时的动作: 这一段编成帧另存, 下次打开重放。
            persistence.SaveUnsavedTail(session.Header, 0, [.. events.Skip(2)], new IOException("disk full"));
            escrowPath = Assert.Single(Directory.GetFiles(root, "sessions.db.pending-*.log"));
        }
        Assert.True(File.Exists(escrowPath));

        using (var reopened = Open(root))
        {
            Assert.Equal(events.Count, reopened.StoredEventCount(session.Header.Id));
            using var reader = reopened.Open(session.Header.Id, SessionAccess.Read);
            AssertEventsEqual(events, reader.Read());
        }
        Assert.False(File.Exists(escrowPath));
    }

    [Fact]
    public void EscrowedFrames_AreKeptWhenTheyNoLongerFitTheLog()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var persistence = Open(root);
        using (var handle = persistence.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        // 会话已经写到末尾了, 再重放同一段就是重复: 文件必须原样留着, 不能悄悄插进去。
        persistence.SaveUnsavedTail(session.Header, 0, [.. events.Skip(2)], new IOException("disk full"));
        var escrowPath = Assert.Single(Directory.GetFiles(root, "sessions.db.pending-*.log"));
        using var reopened = Open(root);
        Assert.Equal(events.Count, reopened.StoredEventCount(session.Header.Id));
        Assert.True(File.Exists(escrowPath));
    }
    private static Session BuildChunkedSession(int chunkCount)
    {
        var header = NewHeader();
        var session = Session.Create(header.Id, header: header);
        session.Append(new TurnStartPayload(1));
        session.Append(new StepStartPayload(1, 1));
        for (var index = 0; index < chunkCount; index += 1)
            session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, $"tok{index}")));
        return session;
    }

    /**
     * 帧表收拾的判据不能误伤正常会话: 写进去的库本来就是按预算并过帧的, 所以永远答"不需要",
     * 强行收拾也应当是 no-op, 读回来的事件一条不少。
     */
    [Fact]
    public void ReframeStoredLog_LeavesPackedRowsAlone()
    {
        var root = NewRoot();
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using (var persistence = Open(root))
        {
            using var handle = persistence.Create(session.Header);
            handle.Append(events);
            handle.Flush();
            handle.Close();
            Assert.False(persistence.NeedsReframe(session.Header.Id), "正常写入的库不该被判为需要收拾");
            Assert.False(persistence.TryReframeStoredLog(session.Header.Id), "没有碎帧时收拾应当是 no-op");
        }
        using (var reopened = Open(root))
        {
            using var reader = reopened.Open(session.Header.Id, SessionAccess.Read);
            AssertEventsEqual(events, reader.Read());
        }
    }

    /** 库早就存在(里面有旧会话)时, jsonl 目录里的会话同样要同步进来。 */
    [Fact]
    public void SyncFromJsonl_ImportsMissingSessionsIntoAnExistingDatabase()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var inDatabase = BuildSourceSession();
        var inJsonl = BuildSourceSession();
        using var database = Open(root);
        using (var handle = database.Create(inDatabase.Header))
        {
            handle.Append(inDatabase.SnapshotEvents());
            handle.Flush();
        }
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        {
            using (var handle = jsonl.Create(inJsonl.Header))
            {
                handle.Append(inJsonl.SnapshotEvents());
                handle.Flush();
            }
            jsonl.Rename(inJsonl.Header.Id, "renamed in jsonl");
        }
        Assert.Equal(1, database.SyncFrom(jsonlRoot));
        AssertEventsEqual(inJsonl.SnapshotEvents(), ReadAll(database, inJsonl.Header.Id));
        Assert.Equal("renamed in jsonl", database.Stat(inJsonl.Header.Id)?.Header.Title);
        AssertEventsEqual(inDatabase.SnapshotEvents(), ReadAll(database, inDatabase.Header.Id));
        // 记账之后没有变化的第二次同步什么都不做
        Assert.Equal(0, database.SyncFrom(jsonlRoot));
    }

    /** 库里有这份会话的旧版本(条数更少): jsonl 后来多写出来的那段要接进库。 */
    [Fact]
    public void SyncFromJsonl_AppendsTheJsonlTailToASessionAlreadyInTheDatabase()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var database = Open(root);
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        {
            using (var handle = jsonl.Create(session.Header))
            {
                handle.Append([.. events.Take(3)]);
                handle.Flush();
            }
            Assert.Equal(1, database.ImportFrom(jsonlRoot));
            Assert.Equal(3, database.StoredEventCount(session.Header.Id));
            using (var handle = jsonl.Open(session.Header.Id, SessionAccess.Write))
            {
                handle.Append([.. events.Skip(3)]);
                handle.Flush();
            }
        }
        Assert.Equal(1, database.SyncFrom(jsonlRoot));
        AssertEventsEqual(events, ReadAll(database, session.Header.Id));
    }

    /** 库比 jsonl 新(库里写到后面, jsonl 那边动过但条数更少): 不能拿 jsonl 的旧历史盖回来。 */
    [Fact]
    public void SyncFromJsonl_LeavesASessionTheDatabaseIsAheadOfAlone()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        using (var handle = jsonl.Create(session.Header))
        {
            handle.Append([.. events.Take(3)]);
            handle.Flush();
        }
        using var database = Open(root);
        Assert.Equal(1, database.SyncFrom(jsonlRoot));
        using (var handle = database.Open(session.Header.Id, SessionAccess.Write))
        {
            handle.Append([.. events.Skip(3)]);
            handle.Flush();
        }
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        using (var handle = jsonl.Open(session.Header.Id, SessionAccess.Write))
        {
            handle.Append([.. events.Skip(3).Take(1)]);
            handle.Flush();
        }
        Assert.Equal(0, database.SyncFrom(jsonlRoot));
        AssertEventsEqual(events, ReadAll(database, session.Header.Id));
    }

    /** 库尾落在 jsonl 帧中间(jsonl 是粗帧): 接缝那一帧要重切成从库尾开始的一段, 不能因为帧起点不等于库尾就同步失败。 */
    [Fact]
    public void SyncFromJsonl_AppendsATailWhoseFirstFrameStraddlesTheSeam()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using var database = Open(root);
        using (var handle = database.Create(session.Header))
        {
            handle.Append([.. events.Take(3)]);
            handle.Flush();
        }
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        using (var handle = jsonl.Create(session.Header))
        {
            // 一次追加写成同一帧: 库尾(3)正好落在这一帧中间, 帧边界接不上库尾
            handle.Append(events);
            handle.Flush();
        }
        var logPath = JsonlLayout.LogPath(jsonlRoot, session.Header.Cwd, session.Header.Id, JsonlCompression.Zstd);
        var index = SessionLogIndex.TryLoad(logPath);
        Assert.NotNull(index);
        Assert.Contains(index.Frames, frame => frame.FirstSeq < 3 && frame.FirstSeq + frame.EventCount > 3);
        Assert.Equal(1, database.SyncFrom(jsonlRoot));
        AssertEventsEqual(events, ReadAll(database, session.Header.Id));
    }

    /** 恢复时补的 session/end-seed 两侧时刻不同, 但它仍是同一条历史: 接缝算接得上, 尾巴照常接。 */
    [Fact]
    public void SyncFromJsonl_AppendsTailAfterAnEndSeedMarkerWhoseTimeDiffers()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var header = NewHeader();
        var turnStart = MakeEvent(new TurnStartPayload(1), 0);
        var chunk = MakeEvent(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "a")), 1);
        var inDatabase = new[]
        {
            turnStart, chunk,
            MakeEvent(new SessionEndSeedPayload(), 2, time: 1700000000900),
        };
        var inJsonl = new[]
        {
            turnStart, chunk,
            MakeEvent(new SessionEndSeedPayload(), 2, time: 1700000000100),
            MakeEvent(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "b")), 3),
        };
        using var database = Open(root);
        using (var handle = database.Create(header))
        {
            handle.Append(inDatabase);
            handle.Flush();
        }
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        using (var handle = jsonl.Create(header))
        {
            handle.Append(inJsonl);
            handle.Flush();
        }
        Assert.Equal(1, database.SyncFrom(jsonlRoot));
        AssertEventsEqual([turnStart, chunk, inDatabase[2], inJsonl[3]], ReadAll(database, header.Id));
    }

    /** 同步时把 jsonl 旁的折叠检查点一并搬进库: 刚切到库后打开大会话不必把整条历史重折一遍。 */
    [Fact]
    public void SyncFromJsonl_CarriesTheFoldCheckpointIntoTheDatabase()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var imported = BuildSourceSession();
        var appended = BuildSourceSession();
        using var database = Open(root);
        using (var handle = database.Create(appended.Header))
        {
            handle.Append([.. appended.SnapshotEvents().Take(3)]);
            handle.Flush();
        }
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        {
            using (var handle = jsonl.Create(imported.Header))
            {
                handle.Append(imported.SnapshotEvents());
                handle.Flush();
            }
            using (var handle = jsonl.Create(appended.Header))
            {
                handle.Append(appended.SnapshotEvents());
                handle.Flush();
            }
            jsonl.SaveSurfaceFold(imported.Header.Id, new SurfaceFoldSnapshot([0L, 2L], 0, 5, 0));
            jsonl.SaveSurfaceFold(appended.Header.Id, new SurfaceFoldSnapshot([0L, 2L, 4L], 0, 7, 0));
        }
        Assert.Equal(2, database.SyncFrom(jsonlRoot));
        var importedFold = database.TryLoadSurfaceFold(imported.Header.Id);
        Assert.NotNull(importedFold);
        Assert.Equal(5, importedFold!.TotalEvents);
        Assert.Equal([0L, 2L], importedFold.Nodes);
        Assert.Equal(7, database.TryLoadSurfaceFold(appended.Header.Id)?.TotalEvents);
        AssertEventsEqual(appended.SnapshotEvents(), ReadAll(database, appended.Header.Id));
    }

    /** 明文 jsonl(没有帧索引)走"读事件 + 同一套切帧规则"这条路, 头部读取也只读开头那一段。 */
    [Fact]
    public void SyncFromJsonl_ImportsAPlainTextLog()
    {
        var root = NewRoot();
        var jsonlRoot = Path.Combine(root, "sessions");
        var session = BuildSourceSession();
        var events = session.SnapshotEvents();
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot, compression: JsonlCompression.None))
        using (var handle = jsonl.Create(session.Header))
        {
            handle.Append(events);
            handle.Flush();
        }
        using var database = Open(root);
        Assert.Equal(1, database.SyncFrom(jsonlRoot));
        AssertEventsEqual(events, ReadAll(database, session.Header.Id));
    }

    /** 用户从 jsonl 切到 database: 库文件早就存在(上一次 database 时期留下的), jsonl 里的会话照样要进来。 */
    [Fact]
    public void PluginCreate_SyncsJsonlSessionsIntoAnExistingDatabase()
    {
        var root = NewRoot();
        var paths = DshPaths.Resolve(root);
        var settings = new SessionStorageSettings { Backend = SessionStorageSettings.DatabaseBackend };
        var context = new Context();
        var logger = context.LoggerFor("test");
        var inDatabase = BuildSourceSession();
        using (var first = Dsh.Persistence.Database.Plugin.Create(paths, settings, logger))
        {
            using var handle = first.Create(inDatabase.Header);
            handle.Append(inDatabase.SnapshotEvents());
            handle.Flush();
        }
        // 库建好之后, 用户还在日常的 jsonl 后端里写了一份新会话
        var inJsonl = BuildSourceSession();
        using (var jsonl = new JsonlSessionPersistence(paths.SessionsPath))
        using (var handle = jsonl.Create(inJsonl.Header))
        {
            handle.Append(inJsonl.SnapshotEvents());
            handle.Flush();
        }
        using var reopened = Dsh.Persistence.Database.Plugin.Create(paths, settings, logger);
        AssertEventsEqual(inJsonl.SnapshotEvents(), ReadAll(reopened, inJsonl.Header.Id));
        AssertEventsEqual(inDatabase.SnapshotEvents(), ReadAll(reopened, inDatabase.Header.Id));
    }

    private static IReadOnlyList<SessionEvent> ReadAll(DatabaseSessionPersistence persistence, SessionId id)
    {
        using var handle = persistence.Open(id, SessionAccess.Read);
        return handle.Read();
    }

    private static SessionEvent MakeEvent(SessionEventPayload payload, long seq, long? time = null)
        => new()
        {
            Type = payload.Type,
            Seq = seq,
            Time = time ?? 1700000000000 + seq,
            Data = payload,
        };
}





















