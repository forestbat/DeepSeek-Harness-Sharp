using Dsh.Boot;
using Dsh.Compaction;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tui;
using Dsh.Tui.Services;
using System.Text;
using Dsh.Agent;

namespace Dsh.Tests;

/** TUI 会话流渲染: 历史回放、重复渲染守卫、非流式补渲染、审批提示参数。 */
[Collection("RenderBench")] // 分隔线出图用 GL, 与其它 GL 用例串行
public sealed class ChatWindowTranscriptTests : IDisposable
{
    private readonly string _homeDir = Path.Combine(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-homes"),
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Constructor_Replays_Existing_History_Once()
    {
        var (ctx, agent, home) = await CreateAgent();
        AppendTurn(agent);

        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        // 工具调用/结果默认折叠成一个"⚙ bash"折叠头: 展开后再核对内容只出现一次。
        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);

        var frame = DrawFrame(chat);
        Assert.Equal(1, Count(frame, "你好世界"));
        Assert.Equal(1, Count(frame, "流式回答甲"));
        Assert.Equal(1, Count(frame, "⚙ bash"));
        Assert.Equal(1, Count(frame, "工具输出乙"));
    }

    [Fact]
    public async Task Resume_Switches_And_Replays_Without_Duplicates()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        AppendTurn(agent, "继续任务丙", "回答丁");
        chat.DrainUi();

        Type(chat, "/new");
        Press(chat, ConsoleKey.Enter);
        var frame = await PumpUntilAsync(chat, text => text.Contains("new session:", StringComparison.Ordinal));
        Assert.Contains("new session:", frame);
        Assert.DoesNotContain("回答丁", frame);

        Type(chat, $"/resume {agent.Id.Value}");
        Press(chat, ConsoleKey.Enter);
        frame = await PumpUntilAsync(chat, text => text.Contains("resumed:", StringComparison.Ordinal));
        Assert.Contains("resumed:", frame);
        Assert.Equal(1, Count(frame, "继续任务丙"));
        Assert.Equal(1, Count(frame, "回答丁"));
        // 工具结果在折叠头里: 展开后确认回放没有重复。
        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);
        frame = DrawFrame(chat);
        Assert.Equal(1, Count(frame, "工具输出乙"));
    }

    [Fact]
    public async Task AssistantMessage_Without_Streamed_Chunks_Renders_Final_Text()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        agent.Session.Append(
            new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock("非流式回答戊")], "p", "m")),
            new SurfaceOp.Append());
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

        chat.DrainUi();

        Assert.Equal(1, Count(DrawFrame(chat), "非流式回答戊"));
    }

    /**
     * 压缩期间必须看得见"正在压缩"。摘要要发若干次模型请求, 一次压缩可能持续数分钟;
     * 界面完全没反应时用户只会再按一次 /compact, 而那次必然被"压缩已在进行"挡回来。
     */
    [Fact]
    public async Task CompactionStart_ShowsProgressInTranscriptAndStatus()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        // 实时事件(不是重放): 只有真实开始的整理才应显示进行中。
        agent.Session.Append(new CompactionStartPayload(CompactionId.Create("cmp-1"), null, null));

        chat.DrainUi();

        var frame = DrawFrame(chat);
        Assert.Contains("正在压缩上下文", frame, StringComparison.Ordinal);
        Assert.Contains("compacting context", frame, StringComparison.Ordinal);
    }

    /** 压缩结果要渲染出摘要与统计, 且检查点消息不重复渲染一遍同样的正文。 */
    [Fact]
    public async Task CompactionSummary_RendersOnceAndHidesDuplicateCheckpointBody()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        var compactionId = CompactionId.Create("cmp-2");
        agent.Session.Append(new CompactionStartPayload(compactionId, null, null));
        agent.Session.Append(new CompactionSummaryPayload(
            compactionId,
            null,
            [new TextBlock("压缩摘要正文丁")],
            new ShadowedRange(0, 10),
            [0, 1, 2],
            1234,
            "deepseek-official",
            "deepseek-v4-flash"));
        agent.Session.Append(
            new UserMessagePayload(new UserMessage
            {
                Id = MessageFactory.NewId(),
                Content = [new TextBlock("压缩摘要正文丁")],
                Source = CompactionCheckpoint.Source(compactionId),
            }),
            new SurfaceOp.Append());
        agent.Session.Append(new CompactionEndPayload(compactionId, null, null));

        chat.DrainUi();

        var frame = DrawFrame(chat);
        Assert.Equal(1, Count(frame, "压缩摘要正文丁"));
        Assert.Contains("收起 3 条历史", frame, StringComparison.Ordinal);
    }

    /** 会话里残留未闭合的 compaction/start(上一个进程没结束)时, 重放不能把界面永久留在"压缩中"。 */
    [Fact]
    public async Task DanglingCompactionMarker_DoesNotLeaveThePaneStuckCompacting()
    {
        var (ctx, agent, home) = await CreateAgent();
        agent.Session.Append(new CompactionStartPayload(CompactionId.Create("cmp-dangling"), null, null));

        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        Assert.DoesNotContain("compacting context", DrawFrame(chat), StringComparison.Ordinal);
    }

    /** 压缩失败要显示失败原因, 并把状态位交还给"就绪"。 */
    [Fact]
    public async Task CompactionFailure_ShowsTheErrorAndClearsBusy()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        var compactionId = CompactionId.Create("cmp-3");
        agent.Session.Append(new CompactionStartPayload(compactionId, null, null));
        agent.Session.Append(new CompactionEndPayload(compactionId, null, null, "upstream exploded"));

        chat.DrainUi();

        var frame = DrawFrame(chat);
        Assert.Contains("压缩失败", frame, StringComparison.Ordinal);
        Assert.Contains("upstream exploded", frame, StringComparison.Ordinal);
        Assert.DoesNotContain("compacting context", frame, StringComparison.Ordinal);
    }

    /**
     * 命令结果属于发起它的那条会话: /compact 这类要跑几分钟, 期间同一个窗格 `/new` 切走之后,
     * 结果不能再落进新会话的界面(与 GUI 的"压缩结果串到别的会话"是同一个问题)。
     */
    [Fact]
    public async Task CommandResult_StaysOutOfThePaneSessionTheUserSwitchedAwayFrom()
    {
        var (ctx, agent, home) = await CreateAgent();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Get<CommandsService>(CommandsService.ServiceName)!.Register(new CommandDefinition
        {
            Name = "slowcommand",
            Description = "测试用的慢命令",
            Handler = async _ =>
            {
                started.TrySetResult();
                await release.Task;
                return new CommandResult.Success("慢命令结果乙");
            },
        });
        using var chat = new ChatWindow(ctx, agent, home);
        Type(chat, "/slowcommand");
        Press(chat, ConsoleKey.Enter);
        await PumpUntilAsync(chat, _ => started.Task.IsCompleted);

        Type(chat, "/new");
        Press(chat, ConsoleKey.Enter);
        var frame = await PumpUntilAsync(chat, text => text.Contains("new session:", StringComparison.Ordinal));
        Assert.Contains("new session:", frame, StringComparison.Ordinal);

        release.SetResult();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        chat.DrainUi();

        Assert.DoesNotContain("慢命令结果乙", DrawFrame(chat), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streamed_Chunks_Then_Final_Message_Not_Duplicated()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        agent.Session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "流式回答甲")));
        agent.Session.Append(
            new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock("流式回答甲")], "p", "m")),
            new SurfaceOp.Append());
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

        chat.DrainUi();

        Assert.Equal(1, Count(DrawFrame(chat), "流式回答甲"));
    }

    [Fact]
    public async Task Redelivered_Event_Is_Skipped()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        var appended = agent.Session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "唯一片段")));
        chat.DrainUi();

        ctx.Events.Emit(ctx, new SessionEventNotification(agent.Session, appended));
        chat.DrainUi();

        Assert.Equal(1, Count(DrawFrame(chat), "唯一片段"));
    }

    [Fact]
    public async Task Approval_Prompt_Shows_Primary_Argument_And_Impact()
    {
        var (ctx, agent, home) = await CreateAgent();
        var approval = ApprovalService.Register(ctx);
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        chat.DrainUi();

        var request = new ApprovalRequest(agent, "bash", ToolCallId.Create("call-1"), null, """{"command":"rm -rf ./build"}""");
        var outcomeTask = approval.Request(request, CancellationToken.None);
        chat.DrainUi();

        var frame = DrawFrame(chat);
        Assert.Contains("rm -rf ./build", frame);
        Assert.Contains("可能删除文件", frame);

        Press(chat, ConsoleKey.Y);
        Assert.Equal(ApprovalOutcome.AllowedOnce, await outcomeTask);
    }

    [Fact]
    public async Task AskUser_SingleSelect_Answers_With_Selected_Option()
    {
        var (ctx, agent, home) = await CreateAgent();
        var userQuestions = UserQuestionService.Register(ctx);
        using var chat = new ChatWindow(ctx, agent, home);
        var question = new AskUserQuestionItem(
            "q1",
            "选择策略",
            Options: [new AskUserQuestionOption("甲"), new AskUserQuestionOption("乙")]);

        var answerTask = userQuestions.Ask(new AskUserQuestionRequest([question], agent), TestContext.Current.CancellationToken);
        chat.DrainUi();
        var frame = DrawFrame(chat);
        Assert.Contains("选择策略", frame);

        Type(chat, "2");
        Press(chat, ConsoleKey.Enter);

        var item = Assert.Single((await answerTask).Answers);
        Assert.Equal("q1", item.Id);
        Assert.Equal("乙", Assert.Single(item.Selected));
        Assert.Null(item.Custom);
    }

    [Fact]
    public async Task AskUser_MultiSelect_Toggles_And_Keeps_Both()
    {
        var (ctx, agent, home) = await CreateAgent();
        var userQuestions = UserQuestionService.Register(ctx);
        using var chat = new ChatWindow(ctx, agent, home);
        var question = new AskUserQuestionItem(
            "q1",
            "选多项",
            Options: [new AskUserQuestionOption("甲"), new AskUserQuestionOption("乙"), new AskUserQuestionOption("丙")],
            MultiSelect: true);

        var answerTask = userQuestions.Ask(new AskUserQuestionRequest([question], agent), TestContext.Current.CancellationToken);
        chat.DrainUi();

        Type(chat, "1");
        Type(chat, "3");
        Press(chat, ConsoleKey.Enter);

        var item = Assert.Single((await answerTask).Answers);
        Assert.Equal(["甲", "丙"], item.Selected);
    }

    [Fact]
    public async Task AskUser_FreeText_And_MultiQuestion_Flow()
    {
        var (ctx, agent, home) = await CreateAgent();
        var userQuestions = UserQuestionService.Register(ctx);
        using var chat = new ChatWindow(ctx, agent, home);
        var first = new AskUserQuestionItem(
            "q1",
            "选一个方向",
            Options: [new AskUserQuestionOption("保守"), new AskUserQuestionOption("激进")]);
        var second = new AskUserQuestionItem("q2", "补充说明");

        var answerTask = userQuestions.Ask(new AskUserQuestionRequest([first, second], agent), TestContext.Current.CancellationToken);
        chat.DrainUi();

        Type(chat, "2");
        Press(chat, ConsoleKey.Enter);
        var frame = DrawFrame(chat);
        Assert.Contains("补充说明", frame);

        Type(chat, "按方案二来");
        Press(chat, ConsoleKey.Enter);

        var answer = await answerTask;
        Assert.Equal(2, answer.Answers.Count);
        Assert.Equal("激进", Assert.Single(answer.Answers[0].Selected));
        Assert.Equal("按方案二来", answer.Answers[1].Custom);
    }

    [Fact]
    public async Task AskUser_Escape_ReturnsDismissedWithoutSubmittingAnEmptyAnswer()
    {
        var (ctx, agent, home) = await CreateAgent();
        var userQuestions = UserQuestionService.Register(ctx);
        using var chat = new ChatWindow(ctx, agent, home);
        var question = new AskUserQuestionItem("q1", "选择策略", Options: [new AskUserQuestionOption("甲")]);

        var answerTask = userQuestions.Ask(new AskUserQuestionRequest([question], agent), TestContext.Current.CancellationToken);
        chat.DrainUi();
        Press(chat, ConsoleKey.Escape);

        var answer = await answerTask;
        Assert.Equal("dismissed", answer.Status);
        Assert.Equal("user_cancelled", answer.Reason);
        Assert.Empty(answer.Answers);
    }


    /** present 成功后的交付物事件在会话流里渲染为卡片: 绝对路径可直接复制, 并提示 /deliverables 打开; 历史回放同样出现一次。 */
    [Fact]
    public async Task DeliverablesPresented_Renders_Copyable_Paths_And_Open_Hint()
    {
        var (ctx, agent, home) = await CreateAgent();
        var report = Path.Combine(Path.GetPathRoot(_homeDir)!, "out", "report.docx");
        agent.Session.Append(new TurnStartPayload(1));
        agent.Session.Append(new DeliverablesPresentedPayload(1, ToolCallId.Create("call-present"), [new PresentedFile(report, "季度报告")]));
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        var frame = DrawFrame(chat);
        Assert.Equal(1, Count(frame, "[交付物]"));
        Assert.Equal(1, Count(frame, $"{report} - 季度报告"));
        Assert.Contains(TranscriptRenderer.DeliverablesHint, frame);
    }

    /** 工具卡片: 折叠只显示工具名, 展开后显示命令与结果; 长结果只占 20 行, 由滚轮在卡片内滚动。 */
    [Fact]
    public async Task ToolCard_FoldsToTheToolName_AndScrollsLongResults()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        var callSeq = agent.Session.Seq;
        var callId = ToolCallId.Create("call-long");
        agent.Session.Append(new ToolCallPayload(1, 1, callId, "bash", """{"command":"seq 1 45"}"""));
        agent.Session.Append(
            new ToolResultPayload(1, 1, MessageFactory.CreateToolResultMessage(
                callId,
                [new TextBlock(string.Join('\n', Enumerable.Range(1, 45).Select(index => $"page-row-{index:D2}")))],
                false)),
            new SurfaceOp.Append(),
            [callSeq]);
        chat.DrainUi();

        var collapsed = DrawFrame(chat);
        Assert.Contains("▸ bash", collapsed);
        Assert.DoesNotContain("seq 1 45", collapsed);
        Assert.DoesNotContain("page-row-01", collapsed);

        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);

        var expanded = DrawFrame(chat);
        Assert.Contains("seq 1 45", expanded);
        Assert.Contains("page-row-01", expanded);
        Assert.Contains($"第 1-{DiffCardDisplay.PageLines} 行 / 共 ", expanded);
        Assert.DoesNotContain($"page-row-{DiffCardDisplay.PageLines + 5:D2}", expanded);

        // 指针停在卡片里滚轮下滚: 卡片内容滚动, 整篇记录的滚动位置不变。
        var layout = LayoutEngine.Calculate(120, 40);
        var headerRow = RowOf(expanded, "seq 1 45");
        var offsetBefore = chat.InputPane.ScrollOffset;
        chat.HandleMouseWheel(-3, 20, headerRow + 2, layout);
        var scrolled = DrawFrame(chat);

        Assert.Equal(offsetBefore, chat.InputPane.ScrollOffset);
        Assert.DoesNotContain("page-row-01", scrolled);
        Assert.DoesNotContain("第 1-", scrolled);

        // 继续滚到末尾后, 再滚一格交给整篇记录(不会卡死在卡片上)。
        for (var step = 0; step < 20; step++)
            chat.HandleMouseWheel(-3, 20, headerRow + 2, layout);
        var tail = DrawFrame(chat);
        Assert.Contains("page-row-45", tail);
        chat.HandleMouseWheel(-3, 20, headerRow + 2, layout);
        Assert.NotEqual(offsetBefore, chat.InputPane.ScrollOffset);
    }

    /**
     * 折叠头与正文分工: 点头部切换折叠(一次点击就收起来), 点正文则开始拖动选择(正文文本必须能复制)。
     * 分页交给滚轮与 Tab+Enter, 不再由正文点击触发。
     */
    [Fact]
    public async Task FoldHeaderClick_Collapses_WhileBodyClick_SelectsInsteadOfPaging()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        var callSeq = agent.Session.Seq;
        var callId = ToolCallId.Create("call-paged");
        agent.Session.Append(new ToolCallPayload(1, 1, callId, "bash", """{"command":"seq 1 45"}"""));
        agent.Session.Append(
            new ToolResultPayload(1, 1, MessageFactory.CreateToolResultMessage(
                callId,
                [new TextBlock(string.Join('\n', Enumerable.Range(1, 45).Select(index => $"page-row-{index:D2}")))],
                false)),
            new SurfaceOp.Append(),
            [callSeq]);
        chat.DrainUi();

        var layout = LayoutEngine.Calculate(120, 40);
        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);
        var expanded = DrawRows(chat, layout);
        Assert.Contains(expanded, row => row.Contains("page-row-01", StringComparison.Ordinal));
        var headerRow = expanded.FindIndex(row => row.Contains("▾ bash", StringComparison.Ordinal));
        Assert.True(headerRow >= 0, "展开态折叠头应带 ▾\n" + string.Join('\n', expanded));

        // 点头部: 立刻收起, 不经过第二页。
        chat.HandleMouseClick(2, headerRow, layout);
        var collapsed = DrawRows(chat, layout);
        Assert.Contains(collapsed, row => row.Contains("▸ bash", StringComparison.Ordinal));
        Assert.DoesNotContain(collapsed, row => row.Contains("page-row-01", StringComparison.Ordinal));
        Assert.DoesNotContain(collapsed, row => row.Contains("第 21-", StringComparison.Ordinal));

        // 再展开, 拖正文: 选中文本(不翻页)。
        chat.HandleMouseClick(2, headerRow, layout);
        chat.DrainUi();
        var reopened = DrawRows(chat, layout);
        var reopenedHeader = reopened.FindIndex(row => row.Contains("▾ bash", StringComparison.Ordinal));
        Assert.True(reopenedHeader >= 0);
        var bodyRow = reopened.FindIndex(row => row.Contains("page-row-02", StringComparison.Ordinal));
        Assert.True(bodyRow > reopenedHeader, "展开正文应显示 page-row-02");
        chat.HandleMouseClick(0, bodyRow, layout);
        chat.HandleMouseDrag(30, bodyRow, layout);
        var selected = chat.HandleMouseRelease(30, bodyRow, layout);
        Assert.NotNull(selected);
        Assert.Contains("page-row-02", selected, StringComparison.Ordinal);
        var afterSelect = DrawRows(chat, layout);
        Assert.Contains(afterSelect, row => row.Contains("page-row-01", StringComparison.Ordinal));
        Assert.DoesNotContain(afterSelect, row => row.Contains($"第 {DiffCardDisplay.PageLines + 1}-", StringComparison.Ordinal));

        // 分页改由键盘(Tab 选中折叠 + Enter 翻页)触发。
        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);
        var paged = DrawRows(chat, layout);
        Assert.Contains(paged, row => row.Contains($"第 {DiffCardDisplay.PageLines + 1}-", StringComparison.Ordinal));
        Assert.Contains(paged, row => row.Contains($"page-row-{DiffCardDisplay.PageLines + 1:D2}", StringComparison.Ordinal));
        Assert.DoesNotContain(paged, row => row.Contains("page-row-01", StringComparison.Ordinal));
    }

    /** Shift+Enter 与 Ctrl+J 在草稿里换行: 换行不能被粘贴路径压成空格, 否则用户看到"按了没反应"。 */
    [Fact]
    public async Task ShiftEnter_And_CtrlJ_InsertLineBreaks_InTheDraft()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        Type(chat, "第一行");
        chat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, true, false, false));
        Type(chat, "第二行");
        chat.HandleKey(new ConsoleKeyInfo('\n', ConsoleKey.J, false, false, true));
        Type(chat, "第三行");

        Assert.Equal("第一行\n第二行\n第三行", chat.InputPane.Input);
        // 两次换行都没有把消息发出去(草稿还在输入区)。
        Assert.False(chat.InputPane.Busy);
        Assert.Equal(3, chat.InputPane.Input.Split('\n').Length);
    }

    /**
     * 粘贴多行文本必须是**一条**草稿: 换行留在草稿里, 不能被当回车逐行发出去(用户报的可用性 bug),
     * 也不能被压成空格(InsertText 的行为)。
     */
    [Fact]
    public async Task PastingMultiLineText_StaysOneDraft_WithLineBreaks()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        chat.HandlePaste("第一行\r\n第二行\n第三行");

        Assert.Equal("第一行\n第二行\n第三行", chat.InputPane.Input);
        Assert.False(chat.InputPane.Busy);
    }

    /**
     * Shift+Enter 的真正形状: 终端按 kitty CSI-u / xterm modifyOtherKeys 送进来的编码, 解码后必须插换行而不是发送。
     * 旧用例直接造 `Enter+Shift` 的 ConsoleKeyInfo, 跳过了"终端到底送什么"这一层。
     */
    [Theory]
    [InlineData("\u001b[13;2u")]
    [InlineData("\u001b[27;2;13~")]
    public async Task ShiftEnterEncodedByTheTerminal_InsertsLineBreak(string sequence)
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        var parser = new TerminalInputParser();
        parser.Append(Encoding.ASCII.GetBytes("A" + sequence + "B"));
        Assert.True(parser.TryParse(out var first));
        Assert.True(parser.TryParse(out var lineBreak));
        Assert.True(parser.TryParse(out var last));

        chat.HandleKey(first.Key);
        chat.HandleKey(lineBreak.Key);
        chat.HandleKey(last.Key);

        Assert.Equal("A\nB", chat.InputPane.Input);
        Assert.False(chat.InputPane.Busy);
    }

    /**
     * ↑/↓ 只在草稿开头/末尾切历史:
     * 光标停在首行中间时按 ↑ 只是想往上挪, 修改不能被历史整段替换(用户就是被这个清空过草稿)。
     */
    [Fact]
    public async Task UpArrowMidDraft_MovesTheCaret_AndKeepsTheDraft()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        // 先发一条, 让历史里有东西可切。
        Type(chat, "上一条消息");
        chat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        await PumpUntilAsync(chat, frame => frame.Contains("上一条消息", StringComparison.Ordinal));

        Type(chat, "第一行");
        chat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, true, false, false));
        Type(chat, "第二行");
        var draft = chat.InputPane.Input;
        Assert.Equal("第一行\n第二行", draft);
        // 光标停在首行中间(不是开头):
        chat.InputPane.Cursor = 2;

        Press(chat, ConsoleKey.UpArrow);

        // 首行之上没有视觉行: 这次按键什么都不做 —— 但绝不能把草稿换成历史。
        Assert.Equal(draft, chat.InputPane.Input);
        Assert.Equal(2, chat.InputPane.Cursor);
    }

    /** 光标在草稿开头时 ↑ 才切上一条; 再按 ↓ 回到**原来那份草稿**, 而不是空串。 */
    [Fact]
    public async Task HistoryRecallAtDraftStart_SwitchesAndRestoresTheDraft()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        Type(chat, "历史里的消息");
        chat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        await PumpUntilAsync(chat, frame => frame.Contains("历史里的消息", StringComparison.Ordinal));

        Type(chat, "还没发出去的草稿");
        chat.InputPane.Cursor = 0;
        Press(chat, ConsoleKey.UpArrow);
        Assert.Equal("历史里的消息", chat.InputPane.Input);

        // ↓ 越过最新一条就回到草稿本身, 连光标位置一起还原(不是回到空串)。
        Press(chat, ConsoleKey.DownArrow);
        Assert.Equal("还没发出去的草稿", chat.InputPane.Input);
        Assert.Equal(0, chat.InputPane.Cursor);
    }

    /** 软折行的单行长草稿: ↑/↓ 在视觉行之间移动, 不许顺手把草稿换成历史。 */
    [Fact]
    public async Task ArrowKeysOnASoftWrappedSingleLineDraft_MoveTheCaretOnly()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        Type(chat, "历史消息");
        chat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        await PumpUntilAsync(chat, frame => frame.Contains("历史消息", StringComparison.Ordinal));

        var longLine = new string('长', 300);
        Type(chat, longLine);
        var draft = chat.InputPane.Input;
        Assert.Equal(longLine, draft);
        // 画一帧: 按行移动要用绘制时的输入区宽度。
        DrawFrame(chat);

        Press(chat, ConsoleKey.UpArrow);
        Assert.Equal(draft, chat.InputPane.Input);
        Assert.True(chat.InputPane.Cursor < draft.Length, "↑ 应当把光标挪到上一视觉行, 而不是切历史");
        Press(chat, ConsoleKey.DownArrow);
        Assert.Equal(draft, chat.InputPane.Input);
        Assert.Equal(draft.Length, chat.InputPane.Cursor);
    }

    private static int RowOf(string frame, string needle)
    {
        var rows = frame.Split('\n');
        for (var index = 0; index < rows.Length; index++)
            if (rows[index].Contains(needle, StringComparison.Ordinal))
                return index;
        throw new InvalidOperationException($"row \"{needle}\" not found");
    }

    private async Task<(Context Ctx, AgentLoopAgent Agent, HarnessHome Home)> CreateAgent()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        // 上下文整理的进度行由插件提供的中立接缝驱动; 测试里显式装上它, 才能断言这些行。
        _ = CompactionMaintenancePresenter.Register(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        CommandsService.Register(ctx);
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-v4-flash")));
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        return (ctx, agent, HarnessHome.Resolve(_homeDir));
    }

    private static void AppendTurn(AgentLoopAgent agent, string userText = "你好世界", string assistantText = "流式回答甲")
    {
        agent.Session.Append(new TurnStartPayload(1));
        agent.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText(userText)), new SurfaceOp.Append());
        agent.Session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, assistantText)));
        agent.Session.Append(
            new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock(assistantText)], "p", "m")),
            new SurfaceOp.Append());
        var callId = ToolCallId.Create("call-1");
        var callSeq = agent.Session.Seq;
        agent.Session.Append(new ToolCallPayload(1, 1, callId, "bash", """{"command":"ls"}"""));
        agent.Session.Append(
            new ToolResultPayload(1, 1, MessageFactory.CreateToolResultMessage(callId, [new TextBlock("工具输出乙")], false)),
            new SurfaceOp.Append(),
            [callSeq]);
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
    }

    /**
     * 展开"整段内容只占一行"的折叠(行内代码围栏就是这个形状)必须照常出图。
     * 这类折叠的 End 落在它起始的那一行里, 视口重排若拿 End 所在行当下一行就会原地打转:
     * 表现为 TUI 单核 100% CPU、按键无响应, 而 agent 线程仍在跑(2026-11-18 实测卡死)。
     */
    [Fact]
    [Trait("Category", "Regression")]
    public async Task ExpandingSingleLineFold_RendersInsteadOfSpinning()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        // 行内代码围栏: 开围栏与闭围栏落在同一行里, 折叠区间因此不跨行。
        agent.Session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "前言\n```bash``` 行内代码")));
        agent.Session.Append(new AssistantChunkPayload(1, 2, new StreamChunk.TextDelta(0, "```\n后续正文")));
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        chat.DrainUi();

        var layout = LayoutEngine.Calculate(120, 40);
        var collapsed = DrawRows(chat, layout);
        var foldRow = collapsed.FindIndex(row => row.Contains("bash", StringComparison.Ordinal));
        Assert.True(foldRow >= 0, "折叠态应有 ```bash 预览行");

        chat.HandleMouseClick(2, foldRow, layout);
        var expanded = DrawRows(chat, layout);
        Assert.Contains(expanded, row => row.Contains("行内代码", StringComparison.Ordinal));
        Assert.Contains(expanded, row => row.Contains("后续正文", StringComparison.Ordinal));
    }

    /** 鼠标点击 fold 头行切换折叠, 与键盘 Tab/Enter 走同一入口(阶段 3.1)。 */
    [Fact]
    public async Task MouseClick_On_CodeFence_FoldRow_Toggles_Expansion()    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        var text = "前言\n```\n代码甲\n代码乙\n```\n后语";
        agent.Session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, text)));
        agent.Session.Append(
            new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock(text)], "p", "m")),
            new SurfaceOp.Append());
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        chat.DrainUi();

        var layout = LayoutEngine.Calculate(120, 40);
        var collapsed = DrawRows(chat, layout);
        Assert.DoesNotContain(collapsed, row => row.Contains("代码甲", StringComparison.Ordinal));
        var foldRow = collapsed.FindIndex(row => row.Contains("```", StringComparison.Ordinal));
        Assert.True(foldRow >= 0, "折叠态应有 ``` 预览行");

        chat.HandleMouseClick(2, foldRow, layout);
        var expanded = DrawRows(chat, layout);
        Assert.Contains(expanded, row => row.Contains("代码甲", StringComparison.Ordinal));

        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);
        var recollapsed = DrawRows(chat, layout);
        Assert.DoesNotContain(recollapsed, row => row.Contains("代码甲", StringComparison.Ordinal));
    }

    /** 拖动选择: 选中文本被提取并高亮(阶段 3.2)。 */
    [Fact]
    public async Task MouseDrag_SelectsTranscriptText_AndHighlightsIt()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        agent.Session.Append(new TurnStartPayload(1));
        const string text = "第一行内容\n第二行内容";
        agent.Session.Append(new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, text)));
        agent.Session.Append(
            new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock(text)], "p", "m")),
            new SurfaceOp.Append());
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        chat.DrainUi();

        var layout = LayoutEngine.Calculate(120, 40);
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        var rows = Rows(grid);
        var first = rows.FindIndex(row => row.Contains("第一行内容", StringComparison.Ordinal));
        var second = rows.FindIndex(row => row.Contains("第二行内容", StringComparison.Ordinal));
        Assert.True(first >= 0 && second > first, "两行正文都应渲染");

        chat.HandleMouseClick(0, first, layout);
        chat.HandleMouseDrag(40, second, layout);
        var highlighted = new CellGrid(120, 40);
        chat.Draw(highlighted, layout);
        Assert.Contains(
            Enumerable.Range(0, 10),
            column => (highlighted[column, second].Style & CellStyle.Reverse) != 0);

        var selected = chat.HandleMouseRelease(40, second, layout);
        Assert.Equal("第一行内容\n第二行内容", selected);
    }

    /** 工具调用/diff 卡片的展开正文也必须能拖动选择复制: 正文点击不再被翻页拦截。 */
    [Fact]
    public async Task MouseDrag_SelectsTextInsideExpandedToolDiffCard()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        var callId = ToolCallId.Create("call-copy");
        agent.Session.Append(new TurnStartPayload(1));
        var callSeq = agent.Session.Seq;
        agent.Session.Append(new ToolCallPayload(
            1, 1, callId, "str_replace_editor", """{"command":"str_replace","path":"src/sample.cs"}"""));
        using var meta = System.Text.Json.JsonDocument.Parse(
            """{"card":"diff","title":"edit src/sample.cs","diffs":[{"path":"src/sample.cs","oldText":"第一行\n第二行\n","newText":"第一行\n改过的第二行\n新增行\n"}]}""");
        agent.Session.Append(
            new ToolResultPayload(
                1,
                1,
                MessageFactory.CreateToolResultMessage(callId, [new TextBlock("applied")], false),
                null,
                meta.RootElement.Clone()),
            new SurfaceOp.Append(),
            [callSeq]);
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        chat.DrainUi();

        // diff 卡片默认折叠: 先用键盘展开, 再在正文里拖动选择。
        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);
        var layout = LayoutEngine.Calculate(120, 40);
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        var rows = Rows(grid);
        var row = rows.FindIndex(line => line.Contains("改过的第二行", StringComparison.Ordinal));
        Assert.True(row >= 0, "展开的 diff 卡片正文应渲染在屏幕上");
        var column = rows[row].IndexOf("改过的第二行", StringComparison.Ordinal);
        var endColumn = column + "改过的第二行".Length - 1;

        chat.HandleMouseClick(column, row, layout);
        chat.HandleMouseDrag(endColumn, row, layout);
        var selected = chat.HandleMouseRelease(endColumn, row, layout);

        Assert.NotNull(selected);
        Assert.Contains("改过的第二行", selected, StringComparison.Ordinal);
    }

    /** 双 Ctrl+C 退出: 键盘事件(C+Control)直投 HandleKey, 不依赖平台输入源。 */
    [Fact]
    public async Task DoubleCtrlC_RequestsExit()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();

        chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.C, false, false, true));
        Assert.False(chat.ExitRequested);

        chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.C, false, false, true));
        Assert.True(chat.ExitRequested);
    }

    /** TUI diff 卡片配色(阶段 4 补齐"红删绿增"): 增行绿底、删行红底、标题青色加粗。 */
    [Fact]
    public async Task TuiDiffCard_RendersGreenAddsRedDeletesAndTitle()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        var callId = ToolCallId.Create("call-diff");
        agent.Session.Append(new TurnStartPayload(1));
        var callSeq = agent.Session.Seq;
        agent.Session.Append(new ToolCallPayload(
            1, 1, callId, "str_replace_editor", """{"command":"str_replace","path":"src/sample.cs"}"""));
        using var meta = System.Text.Json.JsonDocument.Parse(
            """{"card":"diff","title":"edit src/sample.cs","diffs":[{"path":"src/sample.cs","oldText":"第一行\n第二行\n","newText":"第一行\n改过的第二行\n新增行\n"}]}""");
        agent.Session.Append(
            new ToolResultPayload(
                1,
                1,
                MessageFactory.CreateToolResultMessage(callId, [new TextBlock("applied")], false),
                null,
                meta.RootElement.Clone()),
            new SurfaceOp.Append(),
            [callSeq]);
        agent.Session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        chat.DrainUi();

        var layout = LayoutEngine.Calculate(120, 40);
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        var folded = Rows(grid);
        Assert.Contains(folded, row => row.Contains("edit src/sample.cs", StringComparison.Ordinal));
        Assert.DoesNotContain(folded, row => row.Contains("改过的第二行", StringComparison.Ordinal));

        // diff 卡片默认折叠: Tab 选中 + Enter 展开后再断言配色
        Press(chat, ConsoleKey.Tab);
        Press(chat, ConsoleKey.Enter);
        var expanded = new CellGrid(120, 40);
        chat.Draw(expanded, layout);
        var rows = Rows(expanded);
        var title = rows.FindIndex(row => row.Contains("edit src/sample.cs", StringComparison.Ordinal));
        var added = rows.FindIndex(row => row.Contains("改过的第二行", StringComparison.Ordinal));
        var removed = rows.FindIndex(row =>
            row.Contains("第二行", StringComparison.Ordinal) && !row.Contains("改过的", StringComparison.Ordinal));
        var inserted = rows.FindIndex(row => row.Contains("新增行", StringComparison.Ordinal));
        Assert.True(
            title >= 0 && added >= 0 && removed >= 0 && inserted >= 0,
            "diff 卡片各行都应渲染\n" + string.Join('\n', rows.Where(row => row.Trim().Length > 0)));
        Assert.Equal(AnsiColor.Green, expanded[0, added].Background);
        Assert.Equal(AnsiColor.Green, expanded[0, inserted].Background);
        Assert.Equal(AnsiColor.Red, expanded[0, removed].Background);
        Assert.Equal(AnsiColor.BrightCyan, expanded[0, title].Foreground);
        Assert.True((expanded[0, title].Style & CellStyle.Bold) != 0);
    }

    /** 鼠标拖动分隔线调整窗格比例: 分隔线跟手, 且两侧不小于最小格数。需要真实桌面渲染环境(EGL)。 */
    [Fact]
    [Trait("Category", "OnlyGpu")]
    public async Task MouseDrag_OnDivider_ResizesPanes()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        var layout = LayoutEngine.Calculate(120, 40);

        chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.X, false, false, true));
        chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.OemPlus, false, false, false));
        chat.DrainUi();
        var divider = FindPaneDividerColumn(chat, layout);
        Assert.True(divider > 0, "分屏后应有分隔线");

        chat.HandleMouseClick(divider, 1, layout);
        chat.HandleMouseDrag(divider + 6, 1, layout);
        chat.HandleMouseRelease(divider + 6, 1, layout);
        Assert.Equal(divider + 6, FindPaneDividerColumn(chat, layout));

        // 拖拽后的屏幕出图(工程自身渲染管线)
        var captured = new CellGrid(120, 40);
        chat.Draw(captured, layout);
        var screen = new char[120, 40];
        for (var y = 0; y < 40; y++)
        {
            for (var x = 0; x < 120; x++)
            {
                var character = captured[x, y].Character;
                screen[x, y] = character == '\0' ? ' ' : character;
            }
        }

        TuiScreenshot.SavePng(screen, $"tui-screen-split-{(OperatingSystem.IsWindows() ? "windows" : "linux")}.png");

        // 拖到最左: 左侧窗格至少保留 MinimumPaneExtent 格
        chat.HandleMouseClick(divider + 6, 1, layout);
        chat.HandleMouseDrag(0, 1, layout);
        chat.HandleMouseRelease(0, 1, layout);
        Assert.Equal(LayoutEngine.MinimumPaneExtent, FindPaneDividerColumn(chat, layout));
    }

    /** 在窗格区域内找竖直分隔线的屏幕列(右侧固定面板的分隔线不在 Main 内, 天然排除)。 */
    /** 侧栏宽度要跨进程沿用: 拖完写进 settings.yaml, 新起的 ChatWindow 直接量出拖出来的宽度。 */
    [Fact]
    public async Task RightPanelWidth_Persists_Across_ChatWindows()
    {
        var (ctx, agent, home) = await CreateAgent();
        var layout = LayoutEngine.Calculate(120, 40);
        var settings = new TuiSettings(home);
        settings.SidebarWidth = 30;

        using (var chat = new ChatWindow(ctx, agent, home, null, settings))
        {
            chat.DrainUi();
            var grid = new CellGrid(120, 40);
            chat.Draw(grid, layout);
            Assert.Equal('│', grid[120 - 1 - 30, 1].Character);
        }

        using (var chat = new ChatWindow(ctx, agent, home, null, settings))
        {
            chat.DrainUi();
            var divider = 120 - 1 - 30;
            chat.HandleMouseClick(divider, 1, layout);
            chat.HandleMouseDrag(divider + 8, 1, layout);
            chat.HandleMouseRelease(divider + 8, 1, layout);
        }

        Assert.Equal(22, settings.SidebarWidth);

        using (var chat = new ChatWindow(ctx, agent, home, null, new TuiSettings(home)))
        {
            chat.DrainUi();
            var grid = new CellGrid(120, 40);
            chat.Draw(grid, layout);
            Assert.Equal('│', grid[120 - 1 - 22, 1].Character);
        }
    }

    /** 输入栏上沿可用鼠标上下拖动改高度: 拖完输入行变高(含信息行), 状态行仍在最后一行。 */
    [Fact]
    public async Task MouseDrag_OnInputDivider_ResizesInputBar()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        var layout = LayoutEngine.Calculate(120, 40);
        Assert.Equal(LayoutEngine.InputHeight, layout.Input.Height);

        var dividerRow = layout.Input.Y - 1;
        chat.HandleMouseClick(10, dividerRow, layout);
        chat.HandleMouseDrag(10, dividerRow - 4, layout);
        chat.HandleMouseRelease(10, dividerRow - 4, layout);

        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        var grown = LayoutEngine.Calculate(120, 40, null, 6);
        Assert.Equal(6, grown.Input.Height);

        var rows = Rows(grid);
        // 输入行与说明行锚在输入区底部: 多出来的空行留在上方, 说明行紧贴状态行(layout.Input.Bottom - 1)。
        Assert.Contains("Enter 发送", rows[grown.Input.Bottom - 1]);
        Assert.DoesNotContain("Enter 发送", rows[grown.Input.Y + 1]);
        Assert.Equal(40, rows.Count);
    }

    [Theory]
    [InlineData("input", false)]
    [InlineData("input", true)]
    [InlineData("sidebar", false)]
    [InlineData("sidebar", true)]
    [InlineData("pane", false)]
    [InlineData("pane", true)]
    public async Task ChoicePrompt_InterruptedLayoutDrag_DoesNotResumeAfterDismissal(string divider, bool approval)
    {
        var (ctx, agent, home) = await CreateAgent();
        var settings = new TuiSettings(home) { InputHeight = 6, SidebarWidth = 30 };
        using var chat = new ChatWindow(ctx, agent, home, null, settings);
        chat.DrainUi();
        var layout = LayoutEngine.Calculate(120, 40, 30, 6);
        if (divider == "pane")
        {
            chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.X, false, false, true));
            chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.OemPlus, false, false, false));
            chat.DrainUi();
        }
        var x = divider switch
        {
            "input" => 10,
            "sidebar" => layout.RightPanel.X - 1,
            _ => FindPaneDividerColumn(chat, layout),
        };
        var y = divider == "input" ? layout.Input.Y - 1 : 1;
        Assert.True(x > 0 && y > 0);
        chat.HandleMouseClick(x, y, layout);
        var dragX = divider == "input" ? x : x + 4;
        var dragY = divider == "input" ? y - 2 : y;
        chat.HandleMouseDrag(dragX, dragY, layout);
        var pending = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pane = chat.InputPane;
        if (approval)
            pane.ShowApprovalPrompt(new(pane.Agent, "bash", ToolCallId.Create("interrupted-drag")), pending);
        else
            pane.ShowQuestionPrompt(new([new("q", "Choose", Options: [new("A")])]), pending);
        chat.Draw(new CellGrid(120, 40), layout);
        Assert.Null(chat.HandleMouseRelease(dragX, dragY, layout));
        Assert.True(pane.HasChoicePrompt);
        Assert.False(pending.Task.IsCompleted);
        Press(chat, ConsoleKey.Escape);
        Assert.False(pane.HasChoicePrompt);
        Assert.True(pending.Task.IsCompleted);
        var before = BorderRows();
        var saved = new TuiSettings(home);
        var savedSizes = (saved.InputHeight, saved.SidebarWidth);
        chat.HandleMouseClick(5, 2, layout);
        chat.HandleMouseDrag(18, 5, layout);
        chat.HandleMouseRelease(18, 5, layout);
        Assert.Equal(before, BorderRows());
        saved = new TuiSettings(home);
        Assert.Equal(savedSizes, (saved.InputHeight, saved.SidebarWidth));
        Assert.False(chat.ExitRequested);

        string[] BorderRows()
        {
            var grid = new CellGrid(120, 40);
            chat.Draw(grid, layout);
            // Find the visible sidebar boundary after any pre-prompt resize.
            var sidebarDivider = grid.Width - 1;
            while (sidebarDivider >= 0 && grid[sidebarDivider, 0].Character != '│')
                sidebarDivider--;
            Assert.InRange(sidebarDivider, 0, grid.Width - 1);
            var rows = new string[grid.Height];
            for (var row = 0; row < grid.Height; row++)
            {
                var characters = new char[grid.Width];
                var sidebarBody = grid[sidebarDivider, row].Character == '│';
                for (var column = 0; column < grid.Width; column++)
                {
                    var character = sidebarBody && column > sidebarDivider ? ' ' : grid[column, row].Character;
                    characters[column] = character is '│' or '─' or '┼' ? character : ' ';
                }
                rows[row] = new string(characters);
            }
            return rows;
        }
    }

    /** 输入栏高度要跨进程沿用: 写进 settings.yaml 后, 新起的 ChatWindow 直接量出拖出来的高度。 */
    [Fact]
    public async Task InputHeight_Persists_Across_ChatWindows()
    {
        var (ctx, agent, home) = await CreateAgent();
        var settings = new TuiSettings(home);
        settings.InputHeight = 6;

        using var chat = new ChatWindow(ctx, agent, home, null, settings);
        chat.DrainUi();
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, LayoutEngine.Calculate(120, 40));

        var grown = LayoutEngine.Calculate(120, 40, null, 6);
        Assert.Contains("Enter 发送", Rows(grid)[grown.Input.Bottom - 1]);
    }

    /** 右栏内容超屏时可用滚轮滚动(窄终端里才看得到下面的段落), 偏移从顶部起算。 */
    [Fact]
    public async Task MouseWheel_OnRightPanel_ScrollsItsContent()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        var layout = LayoutEngine.Calculate(120, 16);

        var before = new CellGrid(120, 16);
        chat.Draw(before, layout);
        Assert.Contains("上下文", string.Join('\n', Rows(before)));
        Assert.Equal(0, chat.RightPanelScrollOffset);

        for (var step = 0; step < 5; step++)
            chat.HandleMouseWheel(-3, layout.RightPanel.X + 2, 1, layout);

        var after = new CellGrid(120, 16);
        chat.Draw(after, layout);
        Assert.True(chat.RightPanelScrollOffset > 0);
        Assert.DoesNotContain("上下文", string.Join('\n', Rows(after)));
    }

    /** 右栏文字必须按面板宽折行: 长 session id / cwd 不能一路顶到窗口边缘把剩余内容截掉。 */
    [Fact]
    public async Task RightPanel_WrapsLongLines_ToPanelWidth()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        var layout = LayoutEngine.Calculate(120, 40);
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);

        // 面板宽 38 < "session: <id>"(45 列): 不折行时 id 尾部落到窗口外被裁掉, 这里就找不到完整 id。
        var panel = new StringBuilder();
        for (var y = 0; y < layout.RightPanel.Height; y++)
        {
            for (var x = layout.RightPanel.X; x < layout.RightPanel.Right; x++)
            {
                var character = grid[x, y].Character;
                if (character is not ('\0' or ' '))
                    panel.Append(character);
            }
        }

        Assert.Contains(agent.Id.ToString(), panel.ToString());

        // 并且确实是"折行": 完整 id 不可能塞进右栏任意单行(面板宽 38 < 45)。
        for (var y = 0; y < layout.RightPanel.Height; y++)
        {
            var row = new StringBuilder();
            for (var x = layout.RightPanel.X; x < layout.RightPanel.Right; x++)
                row.Append(grid[x, y].Character);
            Assert.DoesNotContain(agent.Id.ToString(), row.ToString());
        }
    }

    private static int FindPaneDividerColumn(ChatWindow chat, UiLayout layout)
    {
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        for (var y = 0; y < layout.Main.Bottom; y++)
        {
            for (var x = 1; x < layout.Main.Width; x++)
            {
                if (grid[x, y].Character == '│')
                    return x;
            }
        }
        return -1;
    }

    /** 单窗格(默认布局)的右栏分割线也要能用鼠标拖动: 拖动后竖线跟手, 且左侧正文不小于最小宽度。 */
    [Fact]
    public async Task MouseDrag_OnRightPanelDivider_ResizesSidebar()
    {
        var (ctx, agent, home) = await CreateAgent();
        using var chat = new ChatWindow(ctx, agent, home);
        chat.DrainUi();
        var layout = LayoutEngine.Calculate(120, 40);
        var divider = layout.Main.X + layout.Main.Width;

        var before = new CellGrid(120, 40);
        chat.Draw(before, layout);
        Assert.Equal('│', before[divider, 1].Character);

        chat.HandleMouseClick(divider, 1, layout);
        chat.HandleMouseDrag(divider - 10, 1, layout);
        chat.HandleMouseRelease(divider - 10, 1, layout);

        var after = new CellGrid(120, 40);
        chat.Draw(after, layout);
        Assert.Equal('│', after[divider - 10, 1].Character);
        Assert.NotEqual('│', after[divider, 1].Character);

        // 拖到最右: 右栏收缩到最小宽度 10, 分割线仍在(不会把侧栏拖没了导致再也拖不回来)。
        chat.HandleMouseClick(divider - 10, 1, layout);
        chat.HandleMouseDrag(119, 1, layout);
        chat.HandleMouseRelease(119, 1, layout);

        var clamped = new CellGrid(120, 40);
        chat.Draw(clamped, layout);
        Assert.Equal('│', clamped[120 - 1 - 10, 1].Character);
    }


    private static List<string> Rows(CellGrid grid)
    {
        var lines = new List<string>();
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return lines;
    }

    private static void Type(ChatWindow chat, string text)
    {
        foreach (var character in text)
            chat.HandleKey(new ConsoleKeyInfo(character, ConsoleKey.NoName, false, false, false));
    }

    private static void Press(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));

    private static async Task<string> PumpUntilAsync(ChatWindow chat, Func<string, bool> predicate)
    {
        var frame = "";
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            chat.DrainUi();
            frame = DrawFrame(chat);
            if (predicate(frame))
                return frame;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        return frame;
    }

    private static string DrawFrame(ChatWindow chat)
        => string.Join('\n', DrawRows(chat, LayoutEngine.Calculate(120, 40)));

    private static List<string> DrawRows(ChatWindow chat, UiLayout layout)
    {
        var grid = new CellGrid(120, 40);
        chat.Draw(grid, layout);
        return Rows(grid);
    }

    private static int Count(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    public void Dispose() => TempTree.Delete(_homeDir);
}


