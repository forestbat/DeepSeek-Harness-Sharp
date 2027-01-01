using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dsh.Tests;

/**
 * 投影缓存(阶段 3)的验收: **缓存恢复出来的界面必须与新鲜投影逐项相同**。
 *
 * 这类缓存一旦有偏差, 表现是"重开之后少一段/样式不同", 比慢难排查得多, 所以这里比较的是视图模型的
 * 全部可见字段(消息、轨迹、统计、交付物), 而不是"看起来差不多"。
 * 两处有意的排除: 轨迹时刻(取投影那一刻的墙上时间, 两次投影必然不同)与耗时类统计(重放时机器的快慢)。
 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class ProjectionCacheTests
{
    [Fact]
    public async Task Store_AcceptsABusyPrefix_AndRejectsAGappedProjection()
    {
        var root = TempTree.CreateDirectory("dsh-projection-prefix");
        try
        {
            var cache = new ProjectionCache(root);
            var busy = Snapshot(nextSeq: 8, totalEvents: 8) with { IsBusy = true };
            var compaction = Snapshot(nextSeq: 8, totalEvents: 8) with { CompactionBusy = true };

            await cache.SaveAsync("local", "busy-1", ToRequest(busy), TestContext.Current.CancellationToken);
            await cache.SaveAsync("local", "busy-2", ToRequest(compaction), TestContext.Current.CancellationToken);

            Assert.True(Directory.Exists(cache.PathFor("local", "busy-1")), "a busy prefix must still be cacheable");
            Assert.True(Directory.Exists(cache.PathFor("local", "busy-2")));

            var gapped = Snapshot(nextSeq: 8, totalEvents: 8) with { Contiguous = false };
            await cache.SaveAsync("local", "gapped", ToRequest(gapped), TestContext.Current.CancellationToken);
            Assert.False(Directory.Exists(cache.PathFor("local", "gapped")), "a projection with a hole must not be cached");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /** 前缀不必覆盖到日志末尾: 落后于当前总条数的那一份照样是合法缓存, 剩下的由调用方按增量补。 */
    [Fact]
    public async Task Store_KeepsAPrefixThatIsBehindTheLogTail()
    {
        var root = TempTree.CreateDirectory("dsh-projection-prefix-short");
        try
        {
            var cache = new ProjectionCache(root);
            await cache.SaveAsync("local", "p-1", ToRequest(Snapshot(nextSeq: 5, totalEvents: 5)), TestContext.Current.CancellationToken);
            var loaded = cache.TryLoad("local", "p-1", logLength: 4096, totalEvents: 500);
            Assert.NotNull(loaded);
            Assert.Equal(5, loaded.NextSeq);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /**
     * 已存的块与这一次投影对不上(同一段折成了别的消息条数)时: 新的整块要把旧块换掉, 而不是被丢掉。
     *
     * 旧行为: 新块盖住的是已经存过的区段, 于是被当成"没有新内容"丢掉, 只换掉尾部与界面状态 ——
     * 清单里的消息条数从此与界面状态永远差一条, 以后每次打开都判为未命中整段重放(界面一直"落后 N 条")。
     */
    [Fact]
    public async Task Store_ReplacesAStaleBlockWithTheFullReCapture_InsteadOfAnUnusableCache()
    {
        var root = TempTree.CreateDirectory("dsh-projection-stale-blocks");
        try
        {
            var cache = new ProjectionCache(root);
            await cache.SaveAsync("local", "stale", Blocked(nextSeq: 12, blockEnd: 10, messages: 1), TestContext.Current.CancellationToken);
            Assert.Equal("m0", Assert.Single(cache.TryLoad("local", "stale", 4096, 12)!.Messages).Text);

            // 这条会话被整段重新投影了一遍: 同一区间里现在有两条消息(一段思考被拆成两段)。
            await cache.SaveAsync("local", "stale", Blocked(nextSeq: 12, blockEnd: 10, messages: 2), TestContext.Current.CancellationToken);
            var loaded = cache.TryLoad("local", "stale", 4096, 12);
            Assert.NotNull(loaded);
            Assert.Equal(2, loaded.Messages.Count);
            Assert.Equal(["m0", "m1"], loaded.Messages.Select(message => message.Text));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /** 一份对不上的快照(清单条数与界面状态不一致)不许写下去: 写下去就是一份永远命不中的缓存。 */
    [Fact]
    public async Task Store_RefusesASnapshotWhoseUiStatesDoNotMatchItsMessages()
    {
        var root = TempTree.CreateDirectory("dsh-projection-mismatch");
        try
        {
            var cache = new ProjectionCache(root);
            await cache.SaveAsync("local", "mismatch", Blocked(nextSeq: 12, blockEnd: 10, messages: 1), TestContext.Current.CancellationToken);
            var refused = Blocked(nextSeq: 12, blockEnd: 10, messages: 1) with
            {
                UiState = new ProjectionUiState
                {
                    States = [new MessageUiState(0, false, false, 0), new MessageUiState(1, false, false, 0)],
                },
            };
            await cache.SaveAsync("local", "mismatch", refused, TestContext.Current.CancellationToken);
            var loaded = cache.TryLoad("local", "mismatch", 4096, 12);
            Assert.NotNull(loaded);
            Assert.Single(loaded.Messages);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /** 一段已完成回合的块(覆盖 [0, blockEnd))加一份空尾部: 块里放 messages 条消息。 */
    private static ProjectionSaveRequest Blocked(long nextSeq, long blockEnd, int messages)
    {
        var items = Enumerable.Range(0, messages)
            .Select(index => new MessageSnapshot
            {
                Role = "你", Kind = (int)MessageKind.User, Text = $"m{index}", RenderSeq = index, Detail = "",
                IsExpanded = true, IsStreaming = false, Feedback = 0, ToolName = "", ArgumentText = "",
                ResultText = "", HasResult = false, IsToolError = false, IsDiffExpanded = false, IsSubagentTool = false,
            })
            .ToList();
        return new ProjectionSaveRequest
        {
            NextSeq = nextSeq,
            Contiguous = true,
            TotalEvents = nextSeq,
            LogLength = 4096,
            LastEventTime = 1700000000000,
            LastEventType = "user/message",
            BlocksEndSeq = blockEnd,
            NewBlock = new ProjectionBlock
            {
                FirstSeq = 0, EndSeq = blockEnd, Messages = items, Trace = [], Diffs = [], Deliverables = [],
            },
            Tail = new ProjectionTail
            {
                NextSeq = nextSeq, RenderedAny = true, IsBusy = false, CompactionBusy = false,
                Messages = [], Trace = [], LastUserMessageSeqs = [], PendingToolCalls = [],
                Tokens = new TokenStatsSnapshot(0, 0, 0, null, 0, ""), Deliverables = [], Diffs = [], Queued = [],
            },
            UiState = new ProjectionUiState
            {
                States = [.. items.Select((item, index) => new MessageUiState(index, item.IsExpanded, item.IsDiffExpanded, item.Feedback))],
            },
        };
    }

    /** 一份最小的合法投影: 一条用户消息, 覆盖到第 nextSeq 条, 日志修订 4096 字节。 */
    private static ProjectionSnapshot Snapshot(long nextSeq, long totalEvents) => new()
    {
        FormatVersion = ProjectionSnapshot.CurrentFormatVersion,
        NextSeq = nextSeq,
        Contiguous = true,
        TotalEvents = totalEvents,
        LogLength = 4096,
        LastEventTime = 1700000000000,
        LastEventType = "user/message",
        RenderedAny = true,
        IsBusy = false,
        CompactionBusy = false,
        Messages = [new MessageSnapshot
        {
            Role = "你", Kind = (int)MessageKind.User, Text = "hi", RenderSeq = 0, Detail = "",
            IsExpanded = true, IsStreaming = false, Feedback = 0, ToolName = "", ArgumentText = "",
            ResultText = "", HasResult = false, IsToolError = false, IsDiffExpanded = false, IsSubagentTool = false,
        }],
        Trace = [],
        LastUserMessageSeqs = [0],
        PendingToolCalls = [],
        Tokens = new TokenStatsSnapshot(0, 0, 0, null, 0, ""),
        Deliverables = [],
        Diffs = [],
    };

    private static ProjectionSaveRequest ToRequest(ProjectionSnapshot snapshot)
        => new()
        {
            NextSeq = snapshot.NextSeq,
            Contiguous = snapshot.Contiguous,
            TotalEvents = snapshot.TotalEvents,
            LogLength = snapshot.LogLength,
            LastEventTime = snapshot.LastEventTime,
            LastEventType = snapshot.LastEventType,
            BlocksEndSeq = 0,
            Tail = new ProjectionTail
            {
                NextSeq = snapshot.NextSeq,
                RenderedAny = snapshot.RenderedAny,
                IsBusy = snapshot.IsBusy,
                CompactionBusy = snapshot.CompactionBusy,
                RequestHeader = snapshot.RequestHeader,
                Messages = snapshot.Messages,
                Trace = snapshot.Trace,
                LastUserMessageSeqs = snapshot.LastUserMessageSeqs,
                PendingToolCalls = snapshot.PendingToolCalls,
                Tokens = snapshot.Tokens,
                Deliverables = snapshot.Deliverables,
                Diffs = snapshot.Diffs,
                DisplayTurn = snapshot.DisplayTurn,
                CurrentDisplayTurn = snapshot.CurrentDisplayTurn,
                Queued = snapshot.Queued,
            },
            UiState = new ProjectionUiState
            {
                States = [.. snapshot.Messages.Select((message, index) =>
                    new MessageUiState(index, message.IsExpanded, message.IsDiffExpanded, message.Feedback))],
            },
        };

    /** 存储层自己的规矩: 修订至少不能变小、锚点必须指同一条事件、坏文件当作没命中。 */
    [Fact]
    public async Task Store_RejectsStaleRevisionsAndCorruptFiles()
    {
        var root = TempTree.CreateDirectory("dsh-projection-cache");
        var cache = new ProjectionCache(root);
        var snapshot = Snapshot(nextSeq: 8, totalEvents: 8);
        await cache.SaveAsync("local", "s-1", ToRequest(snapshot), TestContext.Current.CancellationToken);

        var directory = cache.PathFor("local", "s-1");
        Assert.True(File.Exists(Path.Combine(directory, "manifest.json")), $"cache manifest missing: {directory}");
        Assert.True(File.Exists(Path.Combine(directory, "tail.bin")));
        Assert.True(File.Exists(Path.Combine(directory, "ui.bin")));
        var loaded = cache.TryLoad("local", "s-1", 4096, 8);
        Assert.NotNull(loaded);
        Assert.Equal(8, loaded.NextSeq);
        Assert.Equal("hi", Assert.Single(loaded.Messages).Text);
        // 日志变短(回退)或条数变少: 前缀不再可信。
        Assert.Null(cache.TryLoad("local", "s-1", 2048, 8));
        Assert.Null(cache.TryLoad("local", "s-1", 4096, 4));
        // 锚点: 同位置的那条事件换了(回退后又追加到同样长度)就不认。
        Assert.True(ProjectionCache.AnchorMatches(loaded, Anchor(7, 1700000000000, "user/message")));
        Assert.False(ProjectionCache.AnchorMatches(loaded, Anchor(7, 1700000000001, "user/message")));
        Assert.False(ProjectionCache.AnchorMatches(loaded, Anchor(7, 1700000000000, "assistant/message")));
        Assert.False(ProjectionCache.AnchorMatches(loaded, Anchor(6, 1700000000000, "user/message")));

        await File.WriteAllBytesAsync(
            Path.Combine(directory, "manifest.json"), [9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9], TestContext.Current.CancellationToken);
        Assert.Null(cache.TryLoad("local", "s-1", 4096, 8));
        Directory.Delete(root, recursive: true);
    }

    /** 新请求取代旧请求: 最终落盘的是最新一份, 并发等待的调用方都能等到结果。 */
    [Fact]
    public async Task NewerSaveSupersedesConcurrentOlderSave_AndDropCancelsInFlightSave()
    {
        var root = TempTree.CreateDirectory("projection-order");
        try
        {
            var cache = new ProjectionCache(root);
            var stale = Snapshot(nextSeq: 8, totalEvents: 8) with
            {
                Trace = [.. Enumerable.Range(0, 5000).Select(i => new TraceSnapshot
                {
                    Seq = i,
                    Kind = 0,
                    Title = $"item-{i}",
                    Detail = "detail",
                    Time = "00:00:00",
                    Message = 0,
                })],
            };
            var newer = Snapshot(nextSeq: 8, totalEvents: 8) with
            {
                Messages = [Snapshot(8, 8).Messages[0] with { Feedback = (int)MessageFeedback.Disliked }],
            };

            var firstSave = cache.SaveAsync("local", "race", ToRequest(stale), TestContext.Current.CancellationToken);
            var secondSave = cache.SaveAsync("local", "race", ToRequest(newer), TestContext.Current.CancellationToken);
            await Task.WhenAll(firstSave, secondSave);

            var loaded = cache.TryLoad("local", "race", 4096, 8);
            Assert.NotNull(loaded);
            Assert.Equal((int)MessageFeedback.Disliked, Assert.Single(loaded.Messages).Feedback);

            var droppedSave = cache.SaveAsync("local", "drop-race", ToRequest(stale), TestContext.Current.CancellationToken);
            cache.Drop("local", "drop-race");
            await droppedSave;
            Assert.Null(cache.TryLoad("local", "drop-race", 4096, 8));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 已完成回合写成块, 活跃尾部与 UI 旁车分开; 恢复时把块下标、trace 引用与界面状态拼回同一份投影。 */
    [Fact]
    public async Task ChunkedStore_AppendsBlocksAndRestoresTailAndUiState()
    {
        var root = TempTree.CreateDirectory("projection-chunks");
        try
        {
            var cache = new ProjectionCache(root);
            var ui = new ProjectionUiState { States = [new(0, true, false, 0), new(1, false, true, (int)MessageFeedback.Disliked)] };
            var first = new ProjectionSaveRequest
            {
                NextSeq = 8,
                Contiguous = true,
                TotalEvents = 8,
                LogLength = 4096,
                LastEventTime = 100,
                LastEventType = "turn/end",
                BlocksEndSeq = 4,
                NewBlock = new ProjectionBlock
                {
                    FirstSeq = 0,
                    EndSeq = 4,
                    Messages =
                    [
                        new MessageSnapshot
                        {
                            Role = "你", Kind = (int)MessageKind.User, Text = "first", Seq = 1, RenderSeq = 1, Detail = "",
                            IsExpanded = true, IsStreaming = false, Feedback = 0, ToolName = "", ArgumentText = "",
                            ResultText = "", HasResult = false, IsToolError = false, IsDiffExpanded = false, IsSubagentTool = false,
                        },
                    ],
                    Trace = [new TraceSnapshot { Seq = 2, Kind = 0, Title = "第 1 轮", Detail = "", Time = "00:00:01", Message = 0 }],
                    Diffs = [new DiffCardSnapshot("a.txt", "meta", [])],
                    Deliverables = [],
                },
                Tail = new ProjectionTail
                {
                    NextSeq = 8, RenderedAny = true, IsBusy = true, CompactionBusy = false,
                    Messages =
                    [
                        new MessageSnapshot
                        {
                            Role = "工具", Kind = (int)MessageKind.Tool, Text = "bash", Seq = 5, RenderSeq = 5, Detail = "",
                            IsExpanded = false, IsStreaming = false, Feedback = 0, ToolName = "bash", ArgumentText = "{}",
                            ResultText = "", HasResult = true, IsToolError = false, IsDiffExpanded = false, IsSubagentTool = false,
                            Diff = 0,
                        },
                    ],
                    Trace = [new TraceSnapshot { Seq = 5, Kind = 1, Title = "工具 bash", Detail = "{}", Time = "00:00:02", Message = 1 }],
                    LastUserMessageSeqs = [1], PendingToolCalls = [], Tokens = new TokenStatsSnapshot(0, 0, 0, null, 0, ""),
                    Deliverables = [], Diffs = [new DiffCardSnapshot("b.txt", "meta", [])],
                },
                UiState = ui,
            };
            await cache.SaveAsync("local", "chunked", first, TestContext.Current.CancellationToken);
            var loaded = cache.TryLoad("local", "chunked", logLength: 8192, totalEvents: 8);
            Assert.NotNull(loaded);
            Assert.Equal(4, loaded.BlocksEndSeq);
            Assert.Equal(["first", "bash"], loaded.Messages.Select(message => message.Text));
            Assert.Equal([0, 1], loaded.Trace.Select(trace => trace.Message));
            Assert.Equal(["a.txt", "b.txt"], loaded.Diffs.Select(diff => diff.Title));
            Assert.Equal("bash", loaded.Messages[1].ToolName);
            Assert.Equal((int)MessageFeedback.Disliked, loaded.Messages[1].Feedback);
            Assert.False(loaded.Messages[1].IsExpanded);
            Assert.True(loaded.Messages[1].IsDiffExpanded);
            Assert.True(File.Exists(Path.Combine(cache.PathFor("local", "chunked"), "blocks", "0-4.bin")));

            // 第二个保存把 [0, 8) 合并块送达(模拟上次落盘后又有新回合): 已知的 [0,4) 保留, 只追加剩下的 [4,8)。
            var second = first with
            {
                NextSeq = 8,
                BlocksEndSeq = 8,
                NewBlock = new ProjectionBlock
                {
                    FirstSeq = 0,
                    EndSeq = 8,
                    Messages =
                    [
                        first.NewBlock!.Messages[0],
                        first.Tail.Messages[0] with { Diff = 1 },
                    ],
                    Trace = first.NewBlock.Trace.Concat(first.Tail.Trace).ToArray(),
                    Diffs = first.NewBlock.Diffs.Concat(first.Tail.Diffs).ToArray(),
                    Deliverables = [],
                },
                Tail = first.Tail with { NextSeq = 8, IsBusy = false, Messages = [], Trace = [], Diffs = [] },
            };
            await cache.SaveAsync("local", "chunked", second, TestContext.Current.CancellationToken);
            var merged = cache.TryLoad("local", "chunked", logLength: 8192, totalEvents: 8);
            Assert.NotNull(merged);
            Assert.Equal(8, merged.BlocksEndSeq);
            Assert.Equal(["first", "bash"], merged.Messages.Select(message => message.Text));
            Assert.Equal(["a.txt", "b.txt"], merged.Diffs.Select(diff => diff.Title));
            var blocks = Directory.GetFiles(Path.Combine(cache.PathFor("local", "chunked"), "blocks"));
            Assert.Contains(blocks, path => path.EndsWith("0-4.bin", StringComparison.Ordinal));
            Assert.Contains(blocks, path => path.EndsWith("4-8.bin", StringComparison.Ordinal));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private static SessionEvent Anchor(long seq, long time, string type)
        => new SessionEvent { Type = type, Seq = seq, Time = time, Data = new TurnStartPayload(1) };
    [Fact]
    public async Task CachedProjection_EqualsAFreshReplay() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        AppendTranscript(environment.Agent.Session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        Assert.Null(first.CachedProjection);
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        var expected = Dump(fresh);
        Assert.NotEmpty(fresh.Messages);
        await fresh.SaveProjectionAsync();

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        // 命中缓存意味着整段历史没有取回来: 增量正好是空的。
        Assert.Empty(second.Events);
        await using var restored = new MainViewModel(environment.App, second);
        await restored.ProjectionCompleted;
        Assert.Equal(expected, Dump(restored));
    });

    /** 缓存之后又追加了事件: 只剩下增量要走重放, 结果仍须与整段重放一致。 */
    [Fact]
    public async Task CachePlusDelta_EqualsAFreshReplay() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        await fresh.SaveProjectionAsync();
        first.Dispose();

        Append(session, new TurnStartPayload(2));
        Append(session, new UserMessagePayload(new UserMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("再补一条消息")],
        }));
        Append(session, new TurnEndPayload(2, new TurnEndReason.Completed()));
        await FlushSessionsAsync(environment);

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        Assert.NotEmpty(second.Events);
        Assert.All(second.Events, sessionEvent => Assert.True(sessionEvent.Seq >= second.CachedProjection.NextSeq));
        var delta = new MainViewModel(environment.App, second);
        await delta.ProjectionCompleted;

        var whole = await environment.OpenChatAsync(id);
        Assert.Null(whole.CachedProjection);
        await using var reference = new MainViewModel(environment.App, whole);
        await reference.ProjectionCompleted;
        Assert.Equal(Dump(reference), Dump(delta));
    });

    /** 缓存命中的会话上重载只追加了尾部时不许重建整屏(切模型/推理档位就是这条路径)。 */
    [Fact]
    public async Task ReloadOnACachedSession_DoesNotResetTheTranscript() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var saveFirst = new MainViewModel(environment.App, first);
        await saveFirst.ProjectionCompleted;
        await saveFirst.SaveProjectionAsync();
        first.Dispose();

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        var resets = 0;
        second.Reset += () => { resets += 1; return Task.CompletedTask; };
        try
        {
            Append(session, new TurnStartPayload(2));
            Append(session, new UserMessagePayload(new UserMessage
            {
                Id = MessageFactory.NewId(),
                Content = [new TextBlock("切档位之后的一条")],
            }));
            Append(session, new TurnEndPayload(2, new TurnEndReason.Completed()));
            await FlushSessionsAsync(environment);

            await second.ReloadAsync();

            Assert.Equal(0, resets);
            Assert.Contains(second.Events, sessionEvent => sessionEvent.Data is UserMessagePayload);
        }
        finally
        {
            second.Dispose();
        }
    });

    /**
     * 日志变短之后, 旧缓存不得再用: 修订对不上就整段重放。
     *
     * "变短"只有存储层这一个来源(打开时的损伤修复会丢掉读不出来的记录), 所以现场按字节层造:
     * 先 flush 出一份完整日志, 再用产品写入路径把前 5 条事件重新落盘覆盖掉它, 然后从磁盘重新打开。
     */
    [Fact]
    public async Task ShorterLog_DoesNotUseTheCache() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        await fresh.SaveProjectionAsync();
        first.Dispose();

        // 只留下"请求头/上下文/回合开始/步开始/用户消息"这 5 条: 助手回复与工具结果都在被丢掉的那一段里。
        RewriteLogWithTheFirstEvents(environment, session, keep: 5);

        var second = await environment.OpenChatAsync(id, cache);
        Assert.Null(second.CachedProjection);
        await using var replayed = new MainViewModel(environment.App, second);
        await replayed.ProjectionCompleted;
        Assert.DoesNotContain(replayed.Messages, message => message.Text.Contains("看完了", StringComparison.Ordinal));
    });

    /**
     * 把会话日志换成"只含前 keep 条事件"的那一份: 事件从活会话取, 编码与落盘全走产品的写入路径。
     * 活会话要从登记表里放掉, 否则宿主拿内存那份喂界面, 磁盘上变短了也看不出来。
     */
    private static void RewriteLogWithTheFirstEvents(GuiTestEnvironment environment, Session session, int keep)
    {
        var events = session.SnapshotEvents().Take(keep).ToArray();
        var persistence = environment.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!;
        environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Release(session.Id);
        persistence.Delete(session.Id);
        using var handle = persistence.Create(session.Header);
        handle.Append(events);
        handle.Flush();
    }

    /** 缓存文件坏了(半截/乱码)不许影响会话: 当作没命中, 照常整段重放。 */
    [Fact]
    public async Task CorruptCacheFile_FallsBackToFullReplay() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        AppendTranscript(environment.Agent.Session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        var expected = Dump(fresh);
        await fresh.SaveProjectionAsync();
        first.Dispose();

        var manifest = Path.Combine(cache.PathFor(MachineSpec.LocalName, id.Value), "manifest.json");
        Assert.True(File.Exists(manifest));
        // 打开会话时那次保存是后台发起的, 可能晚于上面显式等待的那次落盘。不等它写静就写坏文件的话,
        // 它会用一份有效快照盖掉这堆垃圾, 于是"缓存坏了"这条根本没被验证到(实测 CI 上偶发)。
        await SettledWriteTimeAsync(manifest);
        await File.WriteAllBytesAsync(manifest, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], TestContext.Current.CancellationToken);

        var second = await environment.OpenChatAsync(id, cache);
        Assert.Null(second.CachedProjection);
        await using var replayed = new MainViewModel(environment.App, second);
        await replayed.ProjectionCompleted;
        Assert.Equal(expected, Dump(replayed));
    });

    /** 用户自己的界面状态(折叠、点赞、diff 卡片的展开)也要跟着投影一起活下来。 */
    [Fact]
    public async Task UserInterfaceStateSurvivesTheCache() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        AppendDiffTranscript(environment.Agent.Session, 10);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var viewModel = new MainViewModel(environment.App, first);
        await viewModel.ProjectionCompleted;
        {
            var assistant = viewModel.Messages.First(message => message.Kind == MessageKind.Assistant && message.Text.Length > 0);
            assistant.Feedback = MessageFeedback.Disliked;
            var tool = viewModel.Messages.First(message => message.Kind == MessageKind.Tool);
            Assert.True(tool.HasDiff, "precondition: replay should attach the diff card");
            tool.IsExpanded = true;
            tool.IsDiffExpanded = true;
            await viewModel.SaveProjectionAsync();
        }
        first.Dispose();

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        await using var restored = new MainViewModel(environment.App, second);
        await restored.ProjectionCompleted;
        var restoredAssistant = restored.Messages.First(message => message.Kind == MessageKind.Assistant && message.Text.Length > 0);
        Assert.Equal(MessageFeedback.Disliked, restoredAssistant.Feedback);
        var restoredTool = restored.Messages.First(message => message.Kind == MessageKind.Tool);
        Assert.True(restoredTool.IsExpanded);
        Assert.True(restoredTool.IsDiffExpanded);
        Assert.True(restoredTool.HasDiff);
        Assert.Equal(10, Assert.IsType<DiffCard>(restoredTool.Diff).TotalLines);
    });

    /**
     * 命中缓存且没有新事件时: 连续打开同一会话不许重写缓存文件。
     *
     * 重写的代价在抓快照那一步(UI 线程遍历整个投影, 实测单次 940–1356MB 分配)+ 编码(~1s)+ 写 5.6MB,
     * 而存下去的与磁盘上那份覆盖的是同一条末事件。判据成立时字节与 mtime 都不该动。
     */
    [Fact]
    public async Task ReopeningAnUnchangedSession_DoesNotRewriteTheCache() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        AppendTranscript(environment.Agent.Session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;
        var directory = cache.PathFor(MachineSpec.LocalName, id.Value);

        var first = await environment.OpenChatAsync(id, cache);
        // 不 Dispose 这个视图模型: 它会连 Fleet 一起关掉, 而下面还要在同一个环境里重开会话。
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        await fresh.SaveProjectionAsync();
        first.Dispose();
        Assert.True(Directory.Exists(directory), $"cache directory missing: {directory}");
        var manifest = Path.Combine(directory, "manifest.json");
        await SettledWriteTimeAsync(manifest);
        var fingerprint = await CacheFingerprintAsync(directory);

        for (var round = 1; round <= 3; round += 1)
        {
            var again = await environment.OpenChatAsync(id, cache);
            Assert.NotNull(again.CachedProjection);
            var reopened = new MainViewModel(environment.App, again);
            await reopened.ProjectionCompleted;
            await reopened.SaveProjectionAsync();
            again.Dispose();
            // 视图模型构造时那次保存是"发了不管"的, 等文件写静下来再断言, 免得把迟到的写入算成通过。
            await SettledWriteTimeAsync(manifest);
            Assert.Equal(fingerprint, await CacheFingerprintAsync(directory));
        }
    });

    private static async Task<IReadOnlyList<string>> CacheFingerprintAsync(string directory)
    {
        var lines = new List<string>();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal))
        {
            var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
            lines.Add($"{Path.GetRelativePath(directory, file)}|{File.GetLastWriteTimeUtc(file).Ticks}|{Convert.ToHexString(SHA256.HashData(bytes))}");
        }
        return lines;
    }

    /**
     * 一回合跑完(实时事件带到 turn/end)就存一次投影缓存, 不必等到下次切会话才让缓存追上历史。
     *
     * 判据是"不重新打开会话, 缓存自己前进了": 先让打开时那份落盘, 再往同一个活会话里补一整个回合,
     * 等缓存覆盖到这个新回合的末尾。
     */
    [Fact]
    public async Task FinishingATurn_SavesTheProjectionCache() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;
        var first = await environment.OpenChatAsync(id, cache);
        try
        {
            var viewModel = new MainViewModel(environment.App, first);
            await GuiTestEnvironment.WaitForAsync(viewModel, () => viewModel.LastOpenCost is not null);
            var opened = await WaitForCacheAsync(cache, id, session.Seq);
            Assert.NotNull(opened);
            Assert.Equal(session.Seq, opened.NextSeq);

            Append(session, new TurnStartPayload(2));
            Append(session, new UserMessagePayload(new UserMessage
            {
                Id = MessageFactory.NewId(),
                Content = [new TextBlock("第二回合")],
            }));
            Append(session, new AssistantMessagePayload(2, 1, new AssistantMessage
            {
                Id = MessageFactory.NewId(),
                Content = [new TextBlock("收到")],
                ModelSource = new ModelMessageSource("deepseek-official", "deepseek-v4-flash"),
            }, new TokenUsage(10, 5, CacheReadTokens: 0)));
            Append(session, new TurnEndPayload(2, new TurnEndReason.Completed()));
            await FlushSessionsAsync(environment);

            await GuiTestEnvironment.WaitForAsync(viewModel.Messages,
                () => viewModel.Messages.Any(message => message.BodyText.Contains("第二回合", StringComparison.Ordinal)),
                () => GuiTestEnvironment.DescribeChatState(viewModel));
            var saved = await WaitForCacheAsync(cache, id, session.Seq);
            Assert.NotNull(saved);
            Assert.True(saved.NextSeq > opened.NextSeq, $"cache did not advance after turn end: {opened.NextSeq} -> {saved.NextSeq}");
            Assert.Equal(session.Seq, saved.NextSeq);
        }
        finally
        {
            first.Dispose();
        }
    });

    /** 等缓存覆盖到 total 条事件为止: 保存是后台任务, 不拿"什么时候写静"当被测行为。 */
    private static async Task<ProjectionSnapshot?> WaitForCacheAsync(ProjectionCache cache, SessionId id, long total)
    {
        var saved = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, total);
        await TestWait.EventuallyAsync(
            () => (saved = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, total)) is { } snapshot
                && snapshot.NextSeq >= total,
            TestContext.Current.CancellationToken, CacheWriteBudget, CachePollInterval);
        return saved is { } last && last.NextSeq >= total ? last : null;
    }

    /**
     * 正在跑的会话也要能存缓存, 并且恢复出来的界面与整段重放一致。
     *
     * 这是"大会话永远没有缓存"那类缺陷的回归: 以前 `SaveAsync` 见到 `IsBusy` 直接拒写,
     * 于是一个连续跑着回合的会话(实测有 47 分钟一直在跑的那种)每次切换都要从 0 重放几秒。
     * 前缀语义下忙闲由恢复后的尾部重放重新算出来, 存下来的那份仍然可以接着用。
     */
    [Fact]
    public async Task ABusySession_StillCachesItsPrefix() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        // 开一个回合但不收尾: 界面处于"正在跑"的状态(用户正是在这种时候切走)。
        Append(session, new TurnStartPayload(2));
        Append(session, new StepStartPayload(2, 1));
        await FlushSessionsAsync(environment);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;
        var directory = cache.PathFor(MachineSpec.LocalName, id.Value);

        var first = await environment.OpenChatAsync(id, cache);
        var busy = new MainViewModel(environment.App, first);
        await busy.ProjectionCompleted;
        Assert.True(busy.IsBusy, "precondition: 打开之后界面应当处于忙碌态");
        var expected = Dump(busy);
        await busy.SaveProjectionAsync();
        first.Dispose();
        Assert.True(Directory.Exists(directory), $"正在跑的会话也必须写缓存: {directory}");
        Assert.True(cache.TryLoad(MachineSpec.LocalName, id.Value, logLength: 1 << 20, totalEvents: session.Seq)?.IsBusy,
            "忙碌标记要原样存下来(恢复后由尾部重放校正)");

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        await using var restored = new MainViewModel(environment.App, second);
        await restored.ProjectionCompleted;
        Assert.Equal(expected, Dump(restored));
    });

    /** 等缓存文件的 mtime 写静下来: 打开会话时那次保存是后台发起的, 可能晚于显式等待的那次落盘。 */
    private static async Task<DateTime> SettledWriteTimeAsync(string path)
    {
        var seen = File.GetLastWriteTimeUtc(path);
        // 先等一个间隔: 后台保存可能还没落地, 立刻读到"没变"是假象。
        await Task.Delay(CachePollInterval, TestContext.Current.CancellationToken);
        await TestWait.EventuallyAsync(
            () =>
            {
                var current = File.GetLastWriteTimeUtc(path);
                if (current == seen) return true;
                seen = current;
                return false;
            }, TestContext.Current.CancellationToken, CacheWriteBudget, CachePollInterval);
        return seen;
    }

    /** 上一用例的反面: 追加了新事件之后仍要重写 —— 判据是"修订没变", 不是"有缓存就不写"。 */
    [Fact]
    public async Task AppendingEvents_RewritesTheCache() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        await fresh.SaveProjectionAsync();
        first.Dispose();
        var written = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, long.MaxValue);
        Assert.NotNull(written);

        Append(session, new TurnStartPayload(2));
        Append(session, new UserMessagePayload(new UserMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("再补一条")],
        }));
        Append(session, new TurnEndPayload(2, new TurnEndReason.Completed()));
        await FlushSessionsAsync(environment);

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        var reopened = new MainViewModel(environment.App, second);
        await reopened.ProjectionCompleted;
        await reopened.SaveProjectionAsync();
        second.Dispose();

        var rewritten = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, long.MaxValue);
        Assert.NotNull(rewritten);
        Assert.True(rewritten.NextSeq > written.NextSeq, $"cache was not rewritten: {written.NextSeq} -> {rewritten.NextSeq}");
    });

    /** 追加一个新回合只新增该回合的块; 只改界面状态时块与尾部字节保持不变, 只更新 UI 旁车与清单。 */
    [Fact]
    public async Task AppendingATurn_AppendsOnlyANewBlock_AndUiStateSaveLeavesBlocksUntouched() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        AppendTranscript(session);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;
        var directory = cache.PathFor(MachineSpec.LocalName, id.Value);
        var manifest = Path.Combine(directory, "manifest.json");

        var first = await environment.OpenChatAsync(id, cache);
        var opened = new MainViewModel(environment.App, first);
        await opened.ProjectionCompleted;
        await opened.SaveProjectionAsync();
        first.Dispose();
        await SettledWriteTimeAsync(manifest);
        var firstBlocks = await BlockHashesAsync(directory);
        Assert.Single(firstBlocks);

        Append(session, new TurnStartPayload(2));
        Append(session, new UserMessagePayload(new UserMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("第二回合")],
        }));
        Append(session, new AssistantMessagePayload(2, 1, new AssistantMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("收到")],
            ModelSource = new ModelMessageSource("deepseek-official", "deepseek-v4-flash"),
        }, new TokenUsage(10, 5, CacheReadTokens: 0)));
        Append(session, new TurnEndPayload(2, new TurnEndReason.Completed()));
        await FlushSessionsAsync(environment);

        var second = await environment.OpenChatAsync(id, cache);
        var reopened = new MainViewModel(environment.App, second);
        await GuiTestEnvironment.WaitForAsync(reopened.Messages,
            () => reopened.Messages.Any(message => message.BodyText.Contains("第二回合", StringComparison.Ordinal)),
            () => GuiTestEnvironment.DescribeChatState(reopened));
        await reopened.SaveProjectionAsync();
        second.Dispose();
        await SettledWriteTimeAsync(manifest);
        var secondBlocks = await BlockHashesAsync(directory);
        Assert.True(secondBlocks.Count > firstBlocks.Count, "new turn should append a block");
        foreach (var (name, hash) in firstBlocks)
            Assert.Equal(hash, secondBlocks[name]);
        var loaded = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, long.MaxValue);
        Assert.NotNull(loaded);
        Assert.Contains(loaded.Messages, message => message.Text == "第二回合");

        var third = await environment.OpenChatAsync(id, cache);
        var restored = new MainViewModel(environment.App, third);
        await restored.ProjectionCompleted;
        var assistant = restored.Messages.First(message => message.Kind == MessageKind.Assistant && message.Text.Length > 0);
        assistant.Feedback = MessageFeedback.Liked;
        await restored.SaveProjectionAsync();
        third.Dispose();
        await SettledWriteTimeAsync(manifest);
        var afterUiSave = await BlockHashesAsync(directory);
        Assert.Equal(secondBlocks.Count, afterUiSave.Count);
        foreach (var (name, hash) in secondBlocks)
            Assert.Equal(hash, afterUiSave[name]);
    });

    /** 分块缓存恢复后必须拿到完整用户消息与宿主时间线, 且能跳到任意一条消息。 */
    [Fact]
    public async Task ChunkedCache_KeepsFullHistory_AndJumpsToAnyMessage() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var session = environment.Agent.Session;
        for (var turn = 1; turn <= 3; turn += 1)
            AppendUserTurn(session, turn);
        await FlushSessionsAsync(environment);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var initial = new MainViewModel(environment.App, first);
        await GuiTestEnvironment.WaitForAsync(initial.Messages,
            () => initial.Messages.Count(message => message.IsUser) == 3,
            () => GuiTestEnvironment.DescribeChatState(initial));
        await initial.SaveProjectionAsync();
        first.Dispose();

        for (var turn = 4; turn <= 5; turn += 1)
            AppendUserTurn(session, turn);
        await FlushSessionsAsync(environment);

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        var middle = new MainViewModel(environment.App, second);
        await GuiTestEnvironment.WaitForAsync(middle.Messages,
            () => middle.Messages.Count(message => message.IsUser) == 5,
            () => GuiTestEnvironment.DescribeChatState(middle));
        await middle.SaveProjectionAsync();
        second.Dispose();

        var third = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(third.CachedProjection);
        await using var restored = new MainViewModel(environment.App, third);
        await GuiTestEnvironment.WaitForAsync(restored.Messages,
            () => restored.Messages.Count(message => message.IsUser) == 5,
            () => GuiTestEnvironment.DescribeChatState(restored));
        Assert.Equal(
            ["message-1", "message-2", "message-3", "message-4", "message-5"],
            restored.Messages.Where(message => message.IsUser).Select(message => message.Text));
        await GuiTestEnvironment.WaitForAsync(restored.TimelineEntries, () => restored.TimelineEntries.Count == 5);
        MessageViewModel? scrolled = null;
        restored.ScrollRequested += requested => scrolled = requested;
        foreach (var text in new[] { "message-1", "message-3", "message-5" })
        {
            var target = Assert.Single(restored.Messages, message => message.IsUser && message.Text == text);
            scrolled = null;
            restored.JumpToMessageCommand.Execute(target);
            Assert.Same(target, scrolled);
        }
    });

    private static void AppendUserTurn(Session session, int turn)
    {
        Append(session, new TurnStartPayload(turn));
        Append(session, new UserMessagePayload(MessageFactory.CreateUserText($"message-{turn}")));
        Append(session, new TurnEndPayload(turn, new TurnEndReason.Completed()));
    }

    private static async Task<Dictionary<string, string>> BlockHashesAsync(string directory)
    {
        var blocks = Path.Combine(directory, "blocks");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(blocks))
            return result;
        foreach (var file in Directory.GetFiles(blocks))
        {
            var bytes = await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken);
            result[Path.GetFileName(file)] = Convert.ToHexString(SHA256.HashData(bytes));
        }
        return result;
    }

    /**
     * 大 diff 的正文不进缓存: 只留前 MaxStoredLines 行预览 + 来源事件序号; 展开时回头取原始事件,
     * 按重放同一条提取路径(DiffCardExtractor)还原全文。
     */
    [Fact]
    public async Task DiffBodyIsStoredAsAPreview_AndRefetchedWhenExpanded() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        AppendDiffTranscript(environment.Agent.Session, DiffTranscriptLines);
        var cache = ProjectionCache.ForHome(environment.App.Home.Root);
        var id = environment.Agent.Id;

        var first = await environment.OpenChatAsync(id, cache);
        var fresh = new MainViewModel(environment.App, first);
        await fresh.ProjectionCompleted;
        Assert.Equal(DiffTranscriptLines, Assert.Single(fresh.Messages, message => message.HasDiff).Diff!.Lines.Count);
        await fresh.SaveProjectionAsync();
        first.Dispose();

        var stored = cache.TryLoad(MachineSpec.LocalName, id.Value, long.MaxValue, long.MaxValue);
        Assert.NotNull(stored);
        var storedCard = Assert.Single(stored.Diffs);
        Assert.Equal(DiffTranscriptLines, storedCard.LineCount);
        Assert.Equal(DiffCardSnapshot.MaxStoredLines, storedCard.Lines.Count);
        var storedMessage = stored.Messages.First(message => message.Diff is not null);
        Assert.NotNull(storedMessage.DiffResultSeq);

        var second = await environment.OpenChatAsync(id, cache);
        Assert.NotNull(second.CachedProjection);
        await using var restored = new MainViewModel(environment.App, second);
        await restored.ProjectionCompleted;
        var tool = restored.Messages.First(message => message.HasDiff);
        var preview = Assert.IsType<DiffCard>(tool.Diff);
        Assert.Equal(DiffTranscriptLines, preview.TotalLines);
        Assert.Equal(DiffCardSnapshot.MaxStoredLines, preview.Lines.Count);
        Assert.Equal(storedMessage.DiffResultSeq, tool.DiffSourceSeq);

        tool.IsDiffExpanded = true;
        await GuiTestEnvironment.WaitForAsync(tool, () => tool.Diff is { } card && card.Lines.Count == DiffTranscriptLines);
        Assert.Equal(DiffTranscriptLines, tool.Diff!.Lines.Count);
        Assert.Equal(DiffTranscriptLines, tool.Diff.TotalLines);
        // 正文到手之后不再需要来源序号: 再展开一次也不必回头取。
        Assert.Null(tool.DiffSourceSeq);
    });

    /** 一段带大 diff 的转录: 工具参数里是 DiffTranscriptLines 行的 unified diff, 提取出的卡片正好那么多行。 */
    private static void AppendDiffTranscript(Session session, int addedLines)
    {
        var callId = ToolCallId.Create("call-diff-1");
        var patch = new StringBuilder("--- a/big.txt\n+++ b/big.txt\n");
        patch.Append($"@@ -0,0 +1,{addedLines} @@\n");
        for (var line = 1; line <= addedLines; line += 1)
            patch.Append($"+line {line}\n");
        Append(session, new TurnStartPayload(1));
        Append(session, new StepStartPayload(1, 1));
        Append(session, new UserMessagePayload(new UserMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("改一份大文件")],
        }));
        Append(session, new ToolCallPayload(1, 1, callId, "apply_patch", JsonSerializer.Serialize(new { patch = patch.ToString() })));
        Append(session, new ToolResultPayload(1, 1, new ToolResultMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new ToolResultBlock(callId, [new TextBlock("已写入 big.txt")])],
            ToolSource = new ToolMessageSource(callId),
        }));
        Append(session, new AssistantMessagePayload(1, 1, new AssistantMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("改完了。")],
            ModelSource = new ModelMessageSource("deepseek-official", "deepseek-v4-flash"),
        }, new TokenUsage(10, 20, CacheReadTokens: 0)));
        Append(session, new TurnEndPayload(1, new TurnEndReason.Completed()));
    }

    private const int DiffTranscriptLines = 600;

    /** 缓存保存是后台发起的, 轮询等它写静: 5 秒预算与 25 毫秒间隔。 */
    private static readonly TimeSpan CacheWriteBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CachePollInterval = TimeSpan.FromMilliseconds(25);

    /** 写盘一次: 宿主报的修订(日志长度/事件条数)取自磁盘, 不落盘就等于"日志没变"。 */
    private static async Task FlushSessionsAsync(GuiTestEnvironment environment)
    {
        var store = environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        foreach (var live in store.List())
            await store.Flush(live);
    }

    /** 一段覆盖各类渲染分支的转录: 思考/正文/工具/结果/交付物/审批/统计。 */
    private static void AppendTranscript(Session session)
    {
        var config = new LlmCallConfig("deepseek-official", "deepseek-v4-flash", ReasoningEffortId.Create("high"));
        var callId = ToolCallId.Create("call-cache-1");
        Append(session, new RequestHeaderPayload(new EpochHeader(config), RequestHeaderReasons.Initial));
        Append(session, new RequestContextPayload("deepseek-official", "deepseek-v4-flash", 1_000_000));
        Append(session, new TurnStartPayload(1));
        Append(session, new StepStartPayload(1, 1));
        Append(session, new UserMessagePayload(new UserMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("把方案落成代码")],
        }));
        Append(session, new AssistantChunkPayload(1, 1, new StreamChunk.BlockStart(0, "reasoning")));
        Append(session, new AssistantChunkPayload(1, 1, new StreamChunk.ReasoningDelta(0, "先确认现有投影")));
        Append(session, new AssistantChunkPayload(1, 1, new StreamChunk.BlockStart(1, "text")));
        Append(session, new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(1, "我先看一遍代码。")));
        Append(session, new ToolCallPayload(1, 1, callId, "bash", """{"command":"ls"}"""));
        Append(session, new ToolResultPayload(1, 1, new ToolResultMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new ToolResultBlock(callId, [new TextBlock("a.txt b.txt")])],
            ToolSource = new ToolMessageSource(callId),
        }));
        Append(session, new AssistantMessagePayload(1, 1, new AssistantMessage
        {
            Id = MessageFactory.NewId(),
            Content = [new TextBlock("看完了, 一共两个文件。")],
            ModelSource = new ModelMessageSource("deepseek-official", "deepseek-v4-flash"),
        }, new TokenUsage(1200, 300, CacheReadTokens: 800)));
        Append(session, new DeliverablesPresentedPayload(
            1, callId, [new PresentedFile(Path.Combine(Path.GetTempPath(), "projection-cache-report.md"), "方案")]));
        Append(session, new ApprovalAskedPayload("ask-cache-1", "bash", callId, "需要执行命令", """{"command":"ls"}"""));
        Append(session, new TurnEndPayload(1, new TurnEndReason.Completed()));
    }

    /** 可进表面的三类事件(user/assistant/tool)必须带 surfaceOp, 其余不许带。 */
    private static void Append(Session session, SessionEventPayload payload)
    {
        if (Surface.IsSurfaceEligibleType(payload.Type))
            session.Append(payload, new SurfaceOp.Append());
        else
            session.Append(payload);
    }

    /**
     * 视图模型的可比较形态。排除项都写在注释里: 轨迹时刻是"投影那一刻"的墙上时间, 两次投影不可能相同;
     * 耗时/首 token/吞吐量取决于重放时机器快慢, 同一份日志重放两次都未必一致。
     */
    private static IReadOnlyList<string> Dump(MainViewModel viewModel) =>
    [
        .. viewModel.Messages.Select(message =>
            $"msg|{message.Role}|{message.Kind}|{message.Seq}|{message.RenderSeq}|{message.Time}|{message.Text}|{message.Detail}|"
            + $"{message.ResultText}|{message.HasResult}|{message.IsToolError}|{message.ToolName}|{message.ArgumentText}|"
            + $"{message.IsExpanded}|{message.IsDiffExpanded}|{message.HasDiff}|{message.Feedback}|{message.IsStreaming}|"
            + $"{message.IsSubagentTool}|{message.SubagentLabel}"),
        .. viewModel.TraceItems.Select(trace => $"trace|{trace.Seq}|{trace.Kind}|{trace.Title}|{trace.Detail}|{trace.Message?.Seq}"),
        $"tokens|{viewModel.TokenStats.Totals}|{viewModel.TokenStats.ContextText}|{viewModel.TokenStats.Rounds}|{viewModel.TokenStats.Cache}",
        .. viewModel.Deliverables.Items.Select(item => $"file|{item.Path}|{item.Description}"),
        $"busy|{viewModel.IsBusy}",
    ];
}

