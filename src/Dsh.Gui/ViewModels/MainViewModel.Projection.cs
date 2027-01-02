using Dsh.Core;
using Dsh.Gui.Services;
using Dsh.Interaction;
using Dsh.Llm;

namespace Dsh.Gui.ViewModels;

/**
 * 投影的增量抓取与恢复: 已完成回合写成不可变块, 活跃尾部写小快照, 可变界面状态单独记;
 * 抓取只处理自上次缓存进度以来新增的消息/轨迹/交付物, 不再每次切换重扫整份投影。
 */
public sealed partial class MainViewModel
{
    /** 把当前投影的变化提交给会话的保存协调器; 同一会话的并发请求在缓存层合并。 */
    internal async Task SaveProjectionAsync()
    {
        if (_gaps.Count > 0 || _disposed)
            return;
        var show = _showGeneration;
        var anchor = _chat.AnchorFor(_renderedSeq);
        // 每条消息都得落在已投影的区间里: 落在外面的那一条无处可存, 存下来就是一份与界面状态对不上的缓存。
        foreach (var message in Messages)
        {
            if (message.IsQueued)
                continue;
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < 0 || seq >= anchor.NextSeq)
                return;
        }
        var latestBoundary = _lastTurnEndSeq >= 0 ? _lastTurnEndSeq + 1 : 0;
        var blocksEnd = Math.Clamp(Math.Max(_blocksEndSeq, latestBoundary), _blocksEndSeq, anchor.NextSeq);
        var request = CaptureSaveRequest(blocksEnd, anchor);
        var result = await _chat.SaveProjectionAsync(request).ConfigureAwait(true);
        if (_disposed || show != _showGeneration)
            return;
        _blocksEndSeq = Math.Max(_blocksEndSeq, result.BlocksEndSeq);
        _blocksMessageCount = Messages.Count(message =>
            !message.IsQueued && (message.Seq ?? message.RenderSeq) < _blocksEndSeq);
    }

    private ProjectionSaveRequest CaptureSaveRequest(long blocksEnd, ProjectionAnchor anchor)
    {
        var globalMessages = new List<MessageViewModel>(Messages.Count);
        var positions = new Dictionary<MessageViewModel, int>(Messages.Count, ReferenceEqualityComparer.Instance);
        foreach (var message in Messages)
        {
            if (message.IsQueued)
                continue;
            positions[message] = globalMessages.Count;
            globalMessages.Add(message);
        }
        var block = blocksEnd > _blocksEndSeq ? CaptureBlock(_blocksEndSeq, blocksEnd, positions) : null;
        var tail = CaptureTail(blocksEnd, anchor, positions);
        if (_blocksMessageCount + (block?.Messages.Count ?? 0) + tail.Messages.Count != globalMessages.Count && blocksEnd > 0)
        {
            // 已存块里的消息与现在这一份对不上(补洞回来的更早事件, 或者上一次投影把同一段折成了别的条数):
            // 从 0 重铺一份整块交给缓存层, 让它把旧块整段换掉 —— 否则清单与界面状态会一直对不上, 缓存永远命不中。
            block = CaptureBlock(0, blocksEnd, positions);
            tail = CaptureTail(blocksEnd, anchor, positions);
        }
        return new ProjectionSaveRequest
        {
            NextSeq = anchor.NextSeq,
            Contiguous = true,
            TotalEvents = anchor.TotalEvents,
            LogLength = anchor.LogLength,
            LastEventTime = anchor.LastEventTime,
            LastEventType = anchor.LastEventType,
            BlocksEndSeq = blocksEnd,
            NewBlock = block,
            Tail = tail,
            UiState = ProjectionCapture.CaptureUiState(globalMessages),
        };
    }

    private ProjectionBlock CaptureBlock(long firstSeq, long endSeq, Dictionary<MessageViewModel, int> positions)
    {
        var diffs = new List<DiffCardSnapshot>();
        var messages = new List<MessageSnapshot>();
        foreach (var message in Messages)
        {
            if (message.IsQueued)
                continue;
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < firstSeq || seq >= endSeq)
                continue;
            messages.Add(ProjectionCapture.SnapshotMessage(message, diffs));
        }
        var trace = new List<TraceSnapshot>();
        foreach (var item in TraceItems)
        {
            if (item.Seq < firstSeq || item.Seq >= endSeq)
                continue;
            trace.Add(CaptureTrace(item, positions));
        }
        var deliverables = new List<DeliverablePresentationSnapshot>();
        foreach (var presentation in Deliverables.Presentations)
        {
            if (presentation.Seq < firstSeq || presentation.Seq >= endSeq)
                continue;
            deliverables.Add(CaptureDeliverable(presentation));
        }
        return new ProjectionBlock
        {
            FirstSeq = firstSeq,
            EndSeq = endSeq,
            Messages = messages,
            Trace = trace,
            Diffs = diffs,
            Deliverables = deliverables,
        };
    }

    private ProjectionTail CaptureTail(long startSeq, ProjectionAnchor anchor, Dictionary<MessageViewModel, int> positions)
    {
        var diffs = new List<DiffCardSnapshot>();
        var messages = new List<MessageSnapshot>();
        foreach (var message in Messages)
        {
            if (message.IsQueued)
                continue;
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < startSeq || seq >= anchor.NextSeq)
                continue;
            messages.Add(ProjectionCapture.SnapshotMessage(message, diffs));
        }
        var trace = new List<TraceSnapshot>();
        foreach (var item in TraceItems)
        {
            if (item.Seq < startSeq || item.Seq >= anchor.NextSeq)
                continue;
            trace.Add(CaptureTrace(item, positions));
        }
        var deliverables = new List<DeliverablePresentationSnapshot>();
        foreach (var presentation in Deliverables.Presentations)
        {
            if (presentation.Seq < startSeq || presentation.Seq >= anchor.NextSeq)
                continue;
            deliverables.Add(CaptureDeliverable(presentation));
        }
        return new ProjectionTail
        {
            NextSeq = anchor.NextSeq,
            RenderedAny = _renderedAny,
            IsBusy = IsBusy,
            CompactionBusy = _compactionBusy,
            RequestHeader = _requestHeader is { } header
                ? new LlmHeaderSnapshot(
                    header.Provider, header.Model, header.ReasoningEffort?.Value, header.Temperature, header.MaxTokens, header.Stop)
                : null,
            Messages = messages,
            Trace = trace,
            LastUserMessageSeqs = [.. _lastUserMessages.Select(message => message.Seq ?? -1)],
            PendingToolCalls =
            [
                .. _pendingToolCalls
                    .Where(pair => positions.ContainsKey(pair.Value.Message))
                    .Select(pair => new PendingToolSnapshot(
                        pair.Key.Value, pair.Value.Name, pair.Value.Arguments, positions[pair.Value.Message])),
            ],
            Tokens = TokenStats.Capture(),
            Deliverables = deliverables,
            Diffs = diffs,
            DisplayTurn = _displayTurn,
            CurrentDisplayTurn = _currentDisplayTurn,
            Queued =
            [
                .. _queuedNextTurn.Select(entry => new QueuedUserSnapshot(InboxTargets.NextTurn, entry.Text, entry.MessageId)),
                .. _queuedNextStep.Select(entry => new QueuedUserSnapshot(InboxTargets.NextStep, entry.Text, entry.MessageId)),
            ],
        };
    }

    private static TraceSnapshot CaptureTrace(TraceItemViewModel item, Dictionary<MessageViewModel, int> positions)
        => new()
        {
            Seq = item.Seq,
            Kind = (int)item.Kind,
            Title = item.Title,
            Detail = item.Detail,
            Time = item.Time,
            Message = item.Message is { } target && positions.TryGetValue(target, out var index) ? index : null,
        };

    private static DeliverablePresentationSnapshot CaptureDeliverable((long Seq, IReadOnlyList<PresentedFile> Files) presentation)
        => new(
            presentation.Seq,
            [.. presentation.Files.Select(file => new PresentedFileSnapshot(file.Path, file.Description))]);

    /**
     * 由缓存恢复投影。调用时 Messages/TraceItems 等必须是清空后的状态(ShowSession 已经清过)。
     *
     * 恢复不触发逐条视图通知: 整段还原完通知一次, 与重放结束时的做法一致。
     */
    internal void RestoreProjection(ProjectionSnapshot snapshot)
    {
        var messages = new MessageViewModel[snapshot.Messages.Count];
        for (var index = 0; index < messages.Length; index++)
            messages[index] = RestoreMessage(snapshot, snapshot.Messages[index]);
        foreach (var message in messages)
        {
            message.Updated += _ => MessagesChanged?.Invoke();
            message.DiffPreviewExpanded += RequestDiffBody;
            Messages.Add(message);
            // 缓存里就是展开态的预览卡片: 不等用户再点一次, 直接把正文补回来。
            if (message.IsDiffExpanded)
                RequestDiffBody(message);
        }
        foreach (var item in snapshot.Trace)
        {
            TraceItems.Add(new TraceItemViewModel
            {
                Seq = item.Seq,
                Kind = (TraceKind)item.Kind,
                Title = item.Title,
                Detail = item.Detail,
                Time = item.Time,
                Message = item.Message is { } index && index < messages.Length ? messages[index] : null,
            });
        }
        RefreshTraceView();
        var bySeq = new Dictionary<long, MessageViewModel>();
        foreach (var message in messages)
        {
            if (message.Seq is { } seq)
                bySeq[seq] = message;
        }
        _lastUserMessages.Clear();
        foreach (var seq in snapshot.LastUserMessageSeqs)
        {
            if (bySeq.TryGetValue(seq, out var message))
                _lastUserMessages.Add(message);
        }
        _pendingToolCalls.Clear();
        foreach (var pending in snapshot.PendingToolCalls)
        {
            if (pending.Message >= 0 && pending.Message < messages.Length)
                _pendingToolCalls[ToolCallId.Create(pending.CallId)] = (pending.Name, pending.Arguments, messages[pending.Message]);
        }
        _renderedSeq = snapshot.NextSeq;
        _renderedAny = snapshot.RenderedAny;
        _displayTurn = snapshot.DisplayTurn;
        _currentDisplayTurn = snapshot.CurrentDisplayTurn;
        _currentSeq = snapshot.NextSeq - 1;
        IsBusy = snapshot.IsBusy;
        _compactionBusy = snapshot.CompactionBusy;
        // 还原出来的"还在流"的气泡要接回打开游标: 否则后续增量会另起一条新气泡,
        // 界面上就成了同一段回复被劈成两半(缓存恢复之后继续流式必现)。
        _openAssistant = null;
        _openReasoning = null;
        foreach (var message in messages)
        {
            switch (message)
            {
                case { IsStreaming: false }:
                    continue;
                case { Kind: MessageKind.Assistant }:
                    _openAssistant = message;
                    break;
                case { Kind: MessageKind.Reasoning }:
                    _openReasoning = message;
                    break;
            }
        }
        _requestHeader = snapshot.RequestHeader is { } header
            ? new LlmCallConfig(
                header.Provider,
                header.Model,
                header.ReasoningEffort is { Length: > 0 } effort ? ReasoningEffortId.Create(effort) : null,
                header.Temperature,
                header.MaxTokens,
                header.Stop)
            : null;
        TokenStats.Restore(snapshot.Tokens);
        Deliverables.Restore(
            [.. snapshot.Deliverables.Select(presentation => (
                presentation.Seq,
                (IReadOnlyList<PresentedFile>)[.. presentation.Files.Select(file => new PresentedFile(file.Path, file.Description))]))],
            canOpen: true);
        // 队列也要跟着缓存走: 存的是"还排着的正文", 恢复之后按它重画尾部那组"⏸ 已排队"。
        _queuedNextTurn.Clear();
        _queuedNextStep.Clear();
        foreach (var queued in snapshot.Queued)
            (queued.Target == InboxTargets.NextStep ? _queuedNextStep : _queuedNextTurn)
                .Add(new QueuedEntry(queued.MessageId ?? "", queued.Text));
        RefreshQueuedMessages();
        MessagesChanged?.Invoke();
    }

    private static MessageViewModel RestoreMessage(ProjectionSnapshot snapshot, MessageSnapshot item)
    {
        var message = new MessageViewModel(item.Role, item.Text, (MessageKind)item.Kind, item.IsStreaming)
        {
            Seq = item.Seq,
            Time = item.Time,
            ToolName = item.ToolName,
            ArgumentText = item.ArgumentText,
            RenderSeq = item.RenderSeq,
            IsSubagentTool = item.IsSubagentTool,
            SubagentLabel = item.SubagentLabel,
            SubagentSessionId = item.SubagentSessionId is { Length: > 0 } id ? SessionId.Create(id) : null,
        };
        message.Detail = item.Detail;
        message.ResultText = item.ResultText;
        message.HasResult = item.HasResult;
        message.IsToolError = item.IsToolError;
        message.Feedback = (MessageFeedback)item.Feedback;
        if (item.Diff is { } diff && diff < snapshot.Diffs.Count)
        {
            // SetDiff 会把消息展开以露出卡片标题栏, 缓存里的折叠态随后覆盖回去。
            // sourceSeq 非 null 表示快照里只有预览: 展开时按它回头取正文(见 UpgradeCachedDiffAsync)。
            message.SetDiff(snapshot.Diffs[diff].ToCard(), item.DiffResultSeq);
        }
        message.IsExpanded = item.IsExpanded;
        message.IsDiffExpanded = item.IsDiffExpanded;
        return message;
    }

    /** 预览卡片被展开(异步补正文, 不等它)。 */
    private void RequestDiffBody(MessageViewModel message) => _ = UpgradeCachedDiffAsync(message);

    /**
     * 缓存里的 diff 卡片只有预览: 展开时回头取**原始事件**, 重跑一次提取还原正文。
     *
     * 取的是"工具调用 + 工具结果"两条事件, 提取走的是重放路径同一处的 DiffCardExtractor —— 这里
     * 不另写一套 diff 生成, 否则缓存恢复出来的卡片与重放出来的会慢慢长得不一样。
     * 取不回来(远端机器、宿主不支持按区间取、那条事件已被回退)就停在预览, 卡片上标着"仅缓存前 N 行"。
     */
    private async Task UpgradeCachedDiffAsync(MessageViewModel message)
    {
        if (_disposed || message.DiffSourceSeq is not { } resultSeq || message.Seq is not { } callSeq)
            return;
        var session = _chat.Id;
        try
        {
            var events = await _chat.PeekAsync([callSeq, resultSeq]);
            if (_disposed || _chat.Id != session)
                return;
            if (events.GetValueOrDefault(callSeq)?.Data is not ToolCallPayload call
                || events.GetValueOrDefault(resultSeq)?.Data is not ToolResultPayload { Error: null } result)
                return;
            var text = ToolPresentation.FormatResult(SessionText.ContentText(result.Message.Content));
            if (DiffCardExtractor.TryExtract(call.Name, call.Arguments, result.Meta, text) is { } card)
                message.SetDiff(card);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _ctx.LoggerFor("gui").Warn($"diff body refetch #{callSeq}/#{resultSeq} failed: {error.Message}");
        }
    }
}
