using System.Collections.Frozen;
using System.Text.Json;
using Dsh.Llm;

namespace Dsh.Core;

public sealed record SurfaceFoldReplacement(long Seq, long Start, long End, IReadOnlyList<long> ShadowedSeqs);

/**
 * 表面节点与替换代数的一份**一致**快照(见 `Session.TakeSurfaceSnapshot`)。
 *
 * 节点表本身是活的: 追加与替换会在别的线程上发生。任何"按顺序扫一遍表面"的判断(工具配对余额、
 * 计量、选区)都必须基于这样一份快照, 否则读到的是错位的序号序列。
 */
public readonly record struct SurfaceSnapshot(IReadOnlyList<long> Nodes, int ReplaceGeneration);

public sealed record SurfaceFoldResult(IReadOnlyList<long> Nodes, IReadOnlyList<SurfaceFoldReplacement> Replacements,
    /** 折叠时发现但**没有**让整份会话失败的问题(例如某次 replace 的来源清单缺节点): 便于诊断, 不拦加载。 */
    IReadOnlyList<string>? Damage = null);

public static class Surface
{
    public static bool IsSurfaceEligibleType(string type) => SessionEventTypes.SurfaceEligible.Contains(type);

    public static bool IsSurfaceEvent(SessionEvent sessionEvent)
        => IsSurfaceEligibleType(sessionEvent.Type) && sessionEvent.SurfaceOp is not null;

    public static bool IsReplacementSurfaceEvent(SessionEvent sessionEvent)
        => IsSurfaceEvent(sessionEvent) && sessionEvent.SurfaceOp is SurfaceOp.Replace;

    public static Message? DeriveEventMessage(SessionEvent sessionEvent) => sessionEvent.Data switch
    {
        UserMessagePayload userMessage => userMessage.Message,
        DeveloperMessagePayload { Message.Content.Count: > 0 } devMessage => devMessage.Message,
        DeveloperMessagePayload => null,
        SystemMessagePayload { Message.Content.Count: > 0 } systemMessage => systemMessage.Message,
        SystemMessagePayload => null,
        AssistantMessagePayload { Message.Content.Count: > 0 } assistantMessage => assistantMessage.Message,
        AssistantMessagePayload => null,
        ToolResultPayload toolResult => toolResult.Message,
        _ => null,
    };

    public static Message? DeriveEventMessage(SessionEvent sessionEvent, IReadOnlyList<int>? offloadedImageIndexes)
    {
        var message = DeriveEventMessage(sessionEvent);
        if (message is null || offloadedImageIndexes is null || offloadedImageIndexes.Count == 0)
            return message;
        return OffloadMessageImages(message, offloadedImageIndexes);
    }

    public static Message OffloadMessageImages(Message message, IReadOnlyList<int> imageIndexes)
    {
        AssertStrictIncreasingIndexes(imageIndexes);
        var imageIndex = 0;
        var selected = 0;
        IReadOnlyList<ContentBlock> RewriteBlocks(IReadOnlyList<ContentBlock> blocks)
        {
            List<ContentBlock>? next = null;
            for (var index = 0; index < blocks.Count; index++)
            {
                var block = blocks[index];
                var projected = block;
                if (block is ImageBlock image)
                {
                    if (selected < imageIndexes.Count && imageIndex == imageIndexes[selected])
                    {
                        if (image.Offloaded)
                            throw new InvalidOperationException($"image/offload: image index {imageIndex} is already offloaded");
                        projected = image with { Offloaded = true };
                        selected += 1;
                    }
                    imageIndex += 1;
                }
                else if (block is ToolResultBlock result && ToolResultImages.Any(result.Content))
                {
                    var updatedInner = RewriteBlocks(result.Content);
                    if (!ReferenceEquals(updatedInner, result.Content))
                        projected = result with { Content = updatedInner };
                }
                if (!ReferenceEquals(projected, block))
                    next ??= [.. blocks.Take(index)];
                next?.Add(projected);
            }
            return next ?? blocks;
        }
        var content = RewriteBlocks(message.Content);
        if (selected != imageIndexes.Count)
            throw new InvalidOperationException($"image/offload: image index {imageIndexes[selected]} does not exist");
        return message with { Content = content };
    }

    private static void AssertStrictIncreasingIndexes(IReadOnlyList<int> imageIndexes)
    {
        if (imageIndexes.Count == 0)
            throw new InvalidOperationException("image/offload: imageIndexes must not be empty");
        var previous = -1;
        foreach (var index in imageIndexes)
        {
            if (index <= previous)
                throw new InvalidOperationException("image/offload: imageIndexes must be strictly increasing non-negative integers");
            previous = index;
        }
    }

    private static int CountImages(IReadOnlyList<ContentBlock> blocks)
    {
        var count = 0;
        foreach (var block in blocks)
        {
            if (block is ImageBlock)
                count += 1;
            else if (block is ToolResultBlock result)
                count += CountImages(result.Content);
        }
        return count;
    }

    private static void AssertSystemMessage(SessionEvent sessionEvent)
    {
        if (sessionEvent.Type != SessionEventTypes.SystemMessage || sessionEvent.Data is not SystemMessagePayload payload)
            return;
        if (payload.Message.Role != MessageRole.System)
            throw new InvalidOperationException("system/message payload must carry a system-role message");
        if (payload.Message.Source is not PluginMessageSource)
            throw new InvalidOperationException("system/message payload must carry a plugin-sourced message");
    }

    private static void AssertMessageRoleAndTools(SessionEvent sessionEvent, Func<long, SessionEvent?> eventAt)
    {
        var message = DeriveEventMessage(sessionEvent);
        var isDeveloperEvent = sessionEvent.Type == SessionEventTypes.DeveloperMessage;
        if (message is not null)
        {
            var isDeveloperRole = message.Role == MessageRole.Developer;
            if (isDeveloperEvent != isDeveloperRole)
                throw new InvalidOperationException("developer/message and developer role must occur together");

            if (!isDeveloperEvent)
            {
                if (ContainsToolChangeBlock(message.Content))
                    throw new InvalidOperationException($"session event \"{sessionEvent.Type}\" cannot carry tool change blocks");
                return;
            }
        }

        if (!isDeveloperEvent || sessionEvent.Data is not DeveloperMessagePayload devPayload)
            return;

        if (devPayload.Message.Role != MessageRole.Developer)
            throw new InvalidOperationException("developer/message payload must carry a developer-role message");

        var devContent = devPayload.Message.Content;
        var hasAddition = false;
        for (var i = 0; i < devContent.Count; i++)
        {
            switch (devContent[i])
            {
                case ToolAdditionBlock:
                    hasAddition = true;
                    break;
                case ToolRemovalBlock removal when string.IsNullOrWhiteSpace(removal.ToolName):
                    throw new InvalidOperationException("tool-removal requires a nonempty toolName");
                // Removal-only updates may omit HeaderSeq; unknown names are safely ignored when folding history.
                case ToolResultBlock nested when ContainsToolChangeBlock(nested.Content):
                    throw new InvalidOperationException("developer/message tool-result cannot nest tool change blocks");
            }
        }
        if (!hasAddition)
            return;

        if (devPayload.HeaderSeq is not { } headerSeq || headerSeq < 0)
            throw new InvalidOperationException("developer/message tool-addition requires headerSeq referencing an earlier request/header");
        if (headerSeq >= sessionEvent.Seq)
            throw new InvalidOperationException("developer/message headerSeq must reference an earlier request/header");

        if (eventAt(headerSeq) is not { } headerEvent)
            return;
        if (headerEvent.Type != SessionEventTypes.RequestHeader || headerEvent.Data is not RequestHeaderPayload headerPayload)
            throw new InvalidOperationException("developer/message headerSeq must reference a request/header event");

        var tools = headerPayload.Header.Tools ?? [];
        for (var i = 0; i < devContent.Count; i++)
        {
            if (devContent[i] is not ToolAdditionBlock addition)
                continue;
            if (string.IsNullOrWhiteSpace(addition.ToolName))
                throw new InvalidOperationException("tool-addition requires a nonempty toolName");
            if (CountToolMatches(tools, addition.ToolName) != 1)
                throw new InvalidOperationException(
                    $"developer/message tool-addition \"{addition.ToolName}\" must name exactly one tool in headerSeq {headerSeq}");
        }
    }

    private static bool ContainsToolChangeBlock(IReadOnlyList<ContentBlock> content)
    {
        for (var i = 0; i < content.Count; i++)
        {
            if (content[i] is ToolAdditionBlock or ToolRemovalBlock)
                return true;
            if (content[i] is ToolResultBlock nested && ContainsToolChangeBlock(nested.Content))
                return true;
        }
        return false;
    }

    private static int CountToolMatches(IReadOnlyList<ToolSchema> tools, string toolName)
    {
        var matches = 0;
        for (var i = 0; i < tools.Count; i++)
        {
            if (tools[i].Name == toolName)
                matches += 1;
        }
        return matches;
    }

    private static void AssertSystemHeadRewrite(
        SessionEvent sessionEvent, FoldState state, int startIdx, int endIdx, Func<long, SessionEvent?> eventAt)
    {
        if (startIdx != 0 || state.Nodes.Count == 0)
            return;
        // 回退是用户明确要"回到那之前": 连表面第一个节点一起收掉是它的正常形态。
        if (sessionEvent.Data is SessionRevertPayload)
            return;
        if (eventAt(state.Nodes[0])?.Type != SessionEventTypes.SystemMessage)
            return;
        if (sessionEvent.Type == SessionEventTypes.SystemMessage && endIdx == 0)
            return;
        throw new InvalidOperationException("surface replace: only a system/message event may replace surface node 0, exactly");
    }

    private static void AssertProvenance(FoldState state, SessionEvent sessionEvent, IReadOnlyList<long> shadowedSeqs)
    {
        var sources = new HashSet<long>();
        if (sessionEvent.SourceEventSeqs is { } raw)
        {
            if (raw.Count == 0 && sessionEvent.Type != SessionEventTypes.AssistantMessage)
                throw new InvalidOperationException("sourceEventSeqs must not be empty except on assistant/message");
            long? nonEarlierSource = null;
            foreach (var source in raw)
            {
                if (source < 0)
                    throw new InvalidOperationException($"session event \"{sessionEvent.Type}\" sourceEventSeqs must densely contain non-negative safe integers");
                sources.Add(source);
                if (nonEarlierSource is null && source >= sessionEvent.Seq)
                    nonEarlierSource = source;
            }
            if (sources.Count != raw.Count)
                throw new InvalidOperationException("sourceEventSeqs must not contain duplicates");
            if (nonEarlierSource is not null)
                throw new InvalidOperationException($"sourceEventSeqs must reference earlier events: {nonEarlierSource} >= current seq {sessionEvent.Seq}");
        }
        var missing = shadowedSeqs.Where(seq => !sources.Contains(seq)).ToList();
        if (missing.Count == 0)
            return;
        state.Damage.Add($"surface replace #{sessionEvent.Seq} 的来源清单缺 {missing.Count} 个节点"
            + $"({string.Join(", ", missing.Take(8))}{(missing.Count > 8 ? ", …" : "")}); 已按当前表面应用这次替换");
    }

    private static void AssertToolResultRewrite(
    SessionEvent sessionEvent, long start, long end, IReadOnlyList<long> shadowedSeqs, Func<long, SessionEvent?> eventAt)
    {
        if (sessionEvent.Type != SessionEventTypes.ToolResult || sessionEvent.Data is not ToolResultPayload replacement)
            return;
        // 窗口会话里被替换的节点可能整个落在尾窗之前: 它仍然是"恰好一个"节点, 只是不在本地表上。
        // 用按页取回的原文核对内容; 取不回原文时放行 —— 为了核对内容而拒绝打开整份会话代价更大。
        if (shadowedSeqs.Count == 0 && start == end)
        {
            if (eventAt(start)?.Data is ToolResultPayload outside)
                AssertOnlyContentChanged(outside, replacement);
            return;
        }
        if (shadowedSeqs.Count != 1)
            throw new InvalidOperationException("tool/result surface replacement must rewrite exactly one current node");
        if (eventAt(shadowedSeqs[0])?.Data is not ToolResultPayload original)
            throw new InvalidOperationException("tool/result surface replacement must target a current tool/result");
        AssertOnlyContentChanged(original, replacement);
    }

    private static void AssertOnlyContentChanged(ToolResultPayload original, ToolResultPayload replacement)
    {
        var originalMessage = original.Message;
        var replacementMessage = replacement.Message;
        if (originalMessage.ToolSource.CallId != replacementMessage.ToolSource.CallId
            || original.Turn != replacement.Turn
            || original.Step != replacement.Step
            || !ErrorEquals(original.Error, replacement.Error)
            || !MetaEquals(original.Meta, replacement.Meta))
            throw new InvalidOperationException("tool/result surface replacement may change only content");
    }

    private static bool ErrorEquals(ToolResultErrorInfo? a, ToolResultErrorInfo? b)
        => (a is null && b is null) || (a is not null && b is not null && a.Name == b.Name && a.Code == b.Code);

    private static bool MetaEquals(JsonElement? a, JsonElement? b)
        => (a is null && b is null) || (a is { } av && b is { } bv && JsonElement.DeepEquals(av, bv));

    private abstract record Plan
    {
        public sealed record Append(long Seq) : Plan;

        public sealed record Replace(long Seq, long Start, long End, int StartIdx, int EndIdx, IReadOnlyList<long> ShadowedSeqs) : Plan;

        /** 回退: 收掉的区间**不留节点**(与摘要不同, 回退要的结果是那一段不存在)。 */
        public sealed record Revert(long Seq, long TargetSeq, long Start, long End, int StartIdx, int EndIdx, IReadOnlyList<long> ShadowedSeqs) : Plan;

        public sealed record ImageOffload(long Seq, IReadOnlyList<ImageOffloadTarget> Targets) : Plan;

        /**
         * 要替换的区间整个不在本地表面上(已经被更早的一次替换收掉): 表面上什么都不用改。
         *
         * 这里**不能**像"区间起点在本窗口之前"那样把新节点插到表头: 那条规则是给摘要用的
         * (摘要节点要站在被它收掉的那一段的位置上)。一次 tool/result 的原地重写(见 ToolResultPruner)
         * 落到这里时那条结果本来就不在表上了, 再插到表头就是一条"没有对应工具调用"的结果 ——
         * 表面从此配不平, 下一次压缩会直接报
         * `tool-pairing balance: tool/result ... has no matching tool-call (corrupt surface)`。
         */
        public sealed record None(long Seq) : Plan;
    }

    private sealed class FoldState
    {
        public List<long> Nodes = [];
        /** 折叠时降级处理过的问题(读路径): 不阻断加载, 但要留痕。 */
        public List<string> Damage = [];

        public Dictionary<long, List<(long SourceSeq, int ImageIndex)>> OffloadedImages = [];

        public int ReplaceGeneration;
    }

    /**
     * 这条事件要怎么改表面。
     *
     * **先按类型判, 只有真会改表面的才取负载**: 负载是惰性的(打开时只解信封), 在这里无条件取一次
     * 等于把整份日志的负载全物化回来 —— 而绝大多数事件(chunk、审计、回合边界)对表面没有任何作用。
     */
    private static Plan? PlanSurfaceEvent(
        FoldState state, SessionEvent sessionEvent, long expectedSeq, Func<long, SessionEvent?> eventAt)
    {
        if (sessionEvent.Seq != expectedSeq)
            throw new InvalidOperationException($"session event seq {sessionEvent.Seq} is not contiguous; expected {expectedSeq}");
        var surfaceOp = sessionEvent.SurfaceOp;
        if (sessionEvent.Type == SessionEventTypes.SessionRevert && sessionEvent.Data is SessionRevertPayload revert)
            return PlanRevert(state, sessionEvent, revert, surfaceOp);
        if (sessionEvent.Type == SessionEventTypes.ImageOffload)
        {
            if (surfaceOp is not null)
                throw new InvalidOperationException("session event \"image/offload\" is not surface-eligible and cannot carry surfaceOp");
            if (sessionEvent.SourceEventSeqs is not null)
                throw new InvalidOperationException("session event \"image/offload\" is not surface-eligible and cannot carry sourceEventSeqs");
            if (sessionEvent.Data is not ImageOffloadPayload offload)
                throw new InvalidOperationException("image/offload event missing targets payload");
            return PlanImageOffload(state, sessionEvent, offload, eventAt);
        }
        if (!IsSurfaceEligibleType(sessionEvent.Type))
        {
            if (surfaceOp is not null)
                throw new InvalidOperationException($"session event \"{sessionEvent.Type}\" is not surface-eligible and cannot carry surfaceOp");
            if (sessionEvent.SourceEventSeqs is not null)
                throw new InvalidOperationException($"session event \"{sessionEvent.Type}\" is not surface-eligible and cannot carry sourceEventSeqs");
            return null;
        }
        if (surfaceOp is null)
            throw new InvalidOperationException($"session event \"{sessionEvent.Type}\" is surface-eligible and requires a surfaceOp marker");
        if (surfaceOp is SurfaceOp.Append)
        {
            AssertProvenance(state, sessionEvent, []);
            AssertSystemMessage(sessionEvent);
            AssertMessageRoleAndTools(sessionEvent, eventAt);
            return new Plan.Append(sessionEvent.Seq);
        }
        var replace = (SurfaceOp.Replace)surfaceOp;
        var startIdx = state.Nodes.IndexOf(replace.Start);
        var endIdx = state.Nodes.IndexOf(replace.End);
        // 窗口化会话的 surface 天然只是局部一段: 跨边界 replace 的起点可能在窗口之前, 那样它本来就不在表上。
        // 此时"本地要收掉的"就是表头到终点那一段(终点也不在表上就是空), 摘要节点插到表头。
        // 事件自带的 sourceEventSeqs 是**全集**, 而 provenance 校验要求"阴影 ⊆ 来源", 所以子集成立。
        if (startIdx == -1)
        {
            var shadowedHere = endIdx < 0 ? [] : state.Nodes.GetRange(0, endIdx + 1);
            if (endIdx >= 0)
                AssertSystemHeadRewrite(sessionEvent, state, 0, endIdx, eventAt);
            AssertProvenance(state, sessionEvent, shadowedHere);
            AssertToolResultRewrite(sessionEvent, replace.Start, replace.End, shadowedHere, eventAt);
            AssertSystemMessage(sessionEvent);
            AssertMessageRoleAndTools(sessionEvent, eventAt);
            // 起点与终点都不在本地表面上: 这段已经被更早的替换收掉了, 表面上什么都不该改(见 Plan.None)。
            if (endIdx < 0)
                return new Plan.None(sessionEvent.Seq);
            return new Plan.Replace(sessionEvent.Seq, replace.Start, replace.End, 0, endIdx, shadowedHere);
        }
        if (endIdx == -1)
            throw new InvalidOperationException($"surface replace: end seq {replace.End} not found in surface");
        if (startIdx > endIdx)
            throw new InvalidOperationException($"surface replace: start seq {replace.Start} (index {startIdx}) is after end seq {replace.End} (index {endIdx})");
        AssertSystemHeadRewrite(sessionEvent, state, startIdx, endIdx, eventAt);
        AssertSystemMessage(sessionEvent);
        AssertMessageRoleAndTools(sessionEvent, eventAt);
        var shadowed = state.Nodes.GetRange(startIdx, endIdx - startIdx + 1);
        AssertProvenance(state, sessionEvent, shadowed);
        AssertToolResultRewrite(sessionEvent, replace.Start, replace.End, shadowed, eventAt);
        return new Plan.Replace(sessionEvent.Seq, replace.Start, replace.End, startIdx, endIdx, shadowed);
    }

    private static SurfaceFoldReplacement? ApplyPlan(FoldState state, Plan? plan)
    {
        switch (plan)
        {
            case Plan.Append append:
                state.Nodes.Add(append.Seq);
                return null;
            case Plan.Replace replace:
                state.Nodes.RemoveRange(replace.StartIdx, replace.EndIdx - replace.StartIdx + 1);
                state.Nodes.Insert(replace.StartIdx, replace.Seq);
                foreach (var seq in replace.ShadowedSeqs)
                    state.OffloadedImages.Remove(seq);
                state.ReplaceGeneration += 1;
                return new SurfaceFoldReplacement(replace.Seq, replace.Start, replace.End, replace.ShadowedSeqs);
            case Plan.Revert revert:
                if (revert.StartIdx >= 0)
                    state.Nodes.RemoveRange(revert.StartIdx, revert.EndIdx - revert.StartIdx + 1);
                foreach (var seq in revert.ShadowedSeqs)
                    state.OffloadedImages.Remove(seq);
                var removedOffloads = RemoveRevertedOffloads(state, revert.TargetSeq, revert.Seq);
                if (revert.StartIdx >= 0 || removedOffloads)
                    state.ReplaceGeneration += 1;
                return revert.StartIdx >= 0
                    ? new SurfaceFoldReplacement(revert.Seq, revert.Start, revert.End, revert.ShadowedSeqs)
                    : null;
            case Plan.ImageOffload offload:
                foreach (var target in offload.Targets)
                    RecordOffloadedIndexes(state, target.Seq, offload.Seq, target.ImageIndexes);
                state.ReplaceGeneration += 1;
                return null;
            case Plan.None none:
                // 表面上没有它要改的东西, 但这次替换确实发生过: 记下来供诊断, 不动节点表。
                state.ReplaceGeneration += 1;
                return new SurfaceFoldReplacement(none.Seq, 0, 0, []);
            default:
                return null;
        }
    }

    /**
     * 回退的计划: 收掉表面上所有 `>= TargetSeq` 的节点, 且**不留替换节点**。
     *
     * 校验按"日志自描述"来: 事件里写的 `SurfaceOp.Replace(start, end)` 必须正好覆盖被收掉的那一段
     * (start = 第一个被收掉的节点, end = 当时表面最后一个节点), `SourceEventSeqs` 必须给出同一批节点
     * (见 AssertProvenance)。这样别的读者折到同一条事件时会算出同一个结果, 而不是各信各的意图。
     * 表面上没有东西可收时不留 surfaceOp: 这条回退只记录"意图"。
     */
    private static Plan? PlanRevert(FoldState state, SessionEvent sessionEvent, SessionRevertPayload revert, SurfaceOp? surfaceOp)
    {
        var firstIdx = -1;
        for (var index = 0; index < state.Nodes.Count; index += 1)
        {
            if (state.Nodes[index] < revert.TargetSeq)
                continue;
            firstIdx = index;
            break;
        }
        if (firstIdx < 0)
        {
            if (surfaceOp is not null)
                throw new InvalidOperationException($"session/revert at seq {sessionEvent.Seq} carries a surfaceOp but there is nothing at or after seq {revert.TargetSeq} to drop");
            return state.OffloadedImages.Count == 0
                ? null
                : new Plan.Revert(sessionEvent.Seq, revert.TargetSeq, 0, -1, -1, -1, []);
        }
        if (surfaceOp is not SurfaceOp.Replace replace)
            throw new InvalidOperationException($"session/revert at seq {sessionEvent.Seq} must carry a surfaceOp replace covering the dropped range");
        var shadowed = state.Nodes.GetRange(firstIdx, state.Nodes.Count - firstIdx);
        // 窗口会话的本地表面只是整段的一段: replace.Start 可能落在本地之前(那一段本来就不在表上, 与 replace 的既有约定一致)。
        if (replace.Start > shadowed[0] || replace.End != shadowed[^1])
            throw new InvalidOperationException(
                $"session/revert at seq {sessionEvent.Seq} must cover [{replace.Start}, {replace.End}] back from seq {revert.TargetSeq}, local surface ends at {shadowed[^1]}");
        AssertProvenance(state, sessionEvent, shadowed);
        return new Plan.Revert(sessionEvent.Seq, revert.TargetSeq, replace.Start, replace.End, firstIdx, state.Nodes.Count - 1, shadowed);
    }

    private static Plan.ImageOffload PlanImageOffload(
        FoldState state,
        SessionEvent sessionEvent,
        ImageOffloadPayload payload,
        Func<long, SessionEvent?> eventAt)
    {
        if (payload.Targets is not { Count: > 0 })
            throw new InvalidOperationException("image/offload: data must contain a nonempty targets array");

        var seenSeqs = new HashSet<long>();
        var nodes = new HashSet<long>(state.Nodes);
        foreach (var target in payload.Targets)
        {
            if (target.Seq < 0)
                throw new InvalidOperationException("image/offload: target seq must be non-negative");
            if (!seenSeqs.Add(target.Seq))
                throw new InvalidOperationException($"image/offload: duplicate target seq {target.Seq}");
            if (!nodes.Contains(target.Seq))
                throw new InvalidOperationException($"image/offload: target seq {target.Seq} is not a current surface node");
            if (target.ImageIndexes is not { Count: > 0 })
                throw new InvalidOperationException("image/offload: each target must contain nonempty imageIndexes");
            var existing = state.OffloadedImages.GetValueOrDefault(target.Seq);
            SessionEvent? source;
            try
            {
                source = eventAt(target.Seq);
            }
            catch (SessionEventUnavailableException)
            {
                source = null;
            }
            if (source is not null)
            {
                if (source.Type is not (SessionEventTypes.UserMessage or SessionEventTypes.ToolResult))
                    throw new InvalidOperationException($"image/offload: target seq {target.Seq} must be user/message or tool/result");
                var baseMessage = DeriveEventMessage(source)
                    ?? throw new InvalidOperationException($"image/offload: target seq {target.Seq} produced no message");
                List<int>? existingIndexes = existing is { Count: > 0 } ? [.. existing.Select(entry => entry.ImageIndex)] : null;
                var projected = existingIndexes is not null ? OffloadMessageImages(baseMessage, existingIndexes) : baseMessage;
                _ = OffloadMessageImages(projected, target.ImageIndexes);
            }
            else
            {
                AssertStrictIncreasingIndexes(target.ImageIndexes);
                if (existing is not null)
                {
                    foreach (var index in target.ImageIndexes)
                    {
                        if (existing.Any(entry => entry.ImageIndex == index))
                            throw new InvalidOperationException($"image/offload: image index {index} at seq {target.Seq} is already offloaded");
                    }
                }
            }
        }
        return new Plan.ImageOffload(sessionEvent.Seq, payload.Targets);
    }

    private static bool RemoveRevertedOffloads(FoldState state, long fromInclusive, long toExclusive)
    {
        if (state.OffloadedImages.Count == 0)
            return false;
        var changed = false;
        List<long>? emptied = null;
        foreach (var (targetSeq, entries) in state.OffloadedImages)
        {
            if (entries.RemoveAll(entry => entry.SourceSeq >= fromInclusive && entry.SourceSeq < toExclusive) > 0)
            {
                changed = true;
                if (entries.Count == 0)
                    (emptied ??= []).Add(targetSeq);
            }
        }
        if (emptied is not null)
        {
            foreach (var key in emptied)
                state.OffloadedImages.Remove(key);
        }
        return changed;
    }

    private static void RecordOffloadedIndexes(FoldState state, long targetSeq, long sourceSeq, IReadOnlyList<int> imageIndexes)
    {
        if (!state.OffloadedImages.TryGetValue(targetSeq, out var list))
        {
            list = [];
            state.OffloadedImages[targetSeq] = list;
        }
        foreach (var index in imageIndexes)
        {
            if (!list.Any(entry => entry.ImageIndex == index))
                list.Add((sourceSeq, index));
        }
        if (list.Count > 1)
            list.Sort(static (left, right) => left.ImageIndex.CompareTo(right.ImageIndex));
    }

    public static SurfaceFoldResult Fold(IReadOnlyList<SessionEvent> events)
    {
        var state = new FoldState();
        var replacements = new List<SurfaceFoldReplacement>();
        for (var index = 0; index < events.Count; index++)
        {
            var replacement = ApplyPlan(state, PlanSurfaceEvent(state, events[index], index, seq => events[(int)seq]));
            if (replacement is not null)
                replacements.Add(replacement);
        }
        return new SurfaceFoldResult([.. state.Nodes], replacements, [.. state.Damage]);
    }

    /**
     * 折叠状态机。
     *
     * 日志按**绝对 seq** 取事件: baseSeq 是本次折叠的起点(fork 前缀之后, 或窗口会话的尾窗起点)。
     * 前缀不在内存里的窗口会话因此只折尾窗, 而不必把整份历史重新展开。
     */
    public sealed class Manager
    {
        private readonly Func<IReadOnlyList<SessionEvent>> _logProvider;
        /** 常驻窗口之外的事件按需取(窗口化会话); null 表示"全部在内存里"。 */
        private readonly Func<long, SessionEvent?>? _outsideWindow;
        private readonly Action<long>? _clearUnavailableGap;
        /** 常驻窗口起点: 0 表示整份日志都在内存里, 追加前的校验因此不必等前缀折叠。 */
        private readonly long _residentFrom;
        private readonly TimeProvider _clock;
        private readonly PrefixOffloadRetryPolicy _offloadRetryPolicy;
        private readonly FoldState _state;
        private readonly List<SurfaceFoldReplacement> _replacements = [];
        private readonly List<(long FromInclusive, long ToExclusive)> _tailRevertedOffloadRanges = [];
        private long _lastProcessedSeq;
        private readonly long _adoptedTotalEvents;
        private long _offloadSyncCursor;
        private bool _offloadSynced;
        private bool _deferOffloadSync;
        private long _offloadSyncEpoch;
        private int _offloadGapFailCount;
        private long _offloadGapRetryAfterMs;
        private TaskCompletionSource<bool>? _activeOffloadSync;
        private HashSet<long>? _unverifiedAdoptedOffloads;
        private (SessionEvent Event, long ExpectedSeq, Plan? Plan)? _pendingPlan;
        private FrozenDictionary<long, IReadOnlyList<int>>? _offloadedSnapshot;

        public Manager(Func<IReadOnlyList<SessionEvent>> logProvider, long baseSeq = 0,
            Func<long, SessionEvent?>? outsideWindow = null, long residentFrom = 0,
            SurfaceFoldSnapshot? adopted = null, bool deferOffloadSync = false, TimeProvider? clock = null,
            Action<long>? clearUnavailableGap = null, PrefixOffloadRetryPolicy? offloadRetryPolicy = null)
        {
            _logProvider = logProvider;
            _outsideWindow = outsideWindow;
            _clearUnavailableGap = clearUnavailableGap;
            _residentFrom = residentFrom;
            _clock = clock ?? TimeProvider.System;
            _offloadRetryPolicy = offloadRetryPolicy ?? PrefixOffloadRetryPolicy.Default;
            _state = new FoldState();
            _lastProcessedSeq = baseSeq == 0 ? -1 : baseSeq - 1;
            if (adopted is not { } fold)
            {
                Volatile.Write(ref _offloadSynced, true);
                return;
            }
            // 派生缓存命中: 折叠结果直接用, 只需从 total 之后接着折(日志只追加)。
            // 节点为空也是有效状态(整条历史被 rewind 撤销到起点): 关键是"折到第几条", 不记它下次就得把前缀重折一遍。
            _state.Nodes.AddRange(fold.Nodes);
            _state.ReplaceGeneration = fold.ReplaceGeneration;
            _adoptedTotalEvents = fold.TotalEvents;
            var offloadSynced = fold.OffloadTracked || fold.TotalEvents == 0;
            Volatile.Write(ref _offloadSynced, offloadSynced);
            Volatile.Write(ref _deferOffloadSync, !offloadSynced && deferOffloadSync);
            if (offloadSynced && fold.OffloadedImages is { Count: > 0 } offloaded)
            {
                var nodeSet = _state.Nodes.ToHashSet();
                foreach (var target in offloaded)
                {
                    if (target is null
                        || target.Seq < 0
                        || target.ImageIndexes is not { Count: > 0 }
                        || !nodeSet.Contains(target.Seq))
                    {
                        continue;
                    }
                    if (target.SourceSeq is not { } src || src < 0 || src <= target.Seq || src >= fold.TotalEvents)
                        continue;
                    var sanitized = SanitizeFoldOffloadIndexes(target.ImageIndexes);
                    if (sanitized.Count == 0)
                        continue;
                    (_unverifiedAdoptedOffloads ??= []).Add(target.Seq);
                    RecordOffloadedIndexes(_state, target.Seq, src, sanitized);
                }
            }
            PublishOffloadedSnapshotLocked();
            Volatile.Write(ref _lastProcessedSeq, fold.TotalEvents - 1);
        }

        private static List<int> SanitizeFoldOffloadIndexes(IReadOnlyList<int> rawIndexes)
        {
            var valid = new List<int>(rawIndexes.Count);
            foreach (var index in rawIndexes)
            {
                if (index >= 0)
                    valid.Add(index);
            }
            if (valid.Count > 1)
                valid.Sort();
            var deduped = new List<int>(valid.Count);
            foreach (var index in valid)
            {
                if (deduped.Count == 0 || deduped[^1] != index)
                    deduped.Add(index);
            }
            return deduped;
        }

        private static List<int> FilterValidIndexes(SessionEvent source, List<int> indexes)
        {
            if (source.Type is not (SessionEventTypes.UserMessage or SessionEventTypes.ToolResult)
                || DeriveEventMessage(source) is not { } message)
            {
                return [];
            }
            var imageCount = CountImages(message.Content);
            if (imageCount <= 0)
                return [];
            if (indexes[^1] < imageCount)
                return indexes;
            return [.. indexes.Where(index => index < imageCount)];
        }

        private void PublishOffloadedSnapshotLocked()
        {
            if (_state.OffloadedImages.Count == 0)
            {
                Volatile.Write(ref _offloadedSnapshot, null);
                return;
            }
            var dict = new Dictionary<long, IReadOnlyList<int>>(_state.OffloadedImages.Count);
            foreach (var (seq, entries) in _state.OffloadedImages)
            {
                if (entries.Count > 0)
                    dict[seq] = Array.AsReadOnly([.. entries.Select(entry => entry.ImageIndex)]);
            }
            Volatile.Write(ref _offloadedSnapshot, dict.Count == 0 ? null : dict.ToFrozenDictionary());
        }

        public bool IsOffloadSynced => Volatile.Read(ref _offloadSynced);

        public PrefixOffloadRetryPolicy OffloadRetryPolicy => _offloadRetryPolicy;

        public TimeSpan NextOffloadRetryDelay()
        {
            var retryAfter = Volatile.Read(ref _offloadGapRetryAfterMs);
            if (retryAfter <= 0)
                return TimeSpan.Zero;
            var remaining = retryAfter - NowMs;
            return remaining > 0 ? TimeSpan.FromMilliseconds(remaining) : TimeSpan.Zero;
        }

        private long NowMs => _clock.GetUtcNow().ToUnixTimeMilliseconds();

        private bool ShouldPausePrefixOffloadSync()
        {
            if (Volatile.Read(ref _deferOffloadSync))
                return true;
            var retryAfter = Volatile.Read(ref _offloadGapRetryAfterMs);
            return retryAfter > 0 && NowMs < retryAfter;
        }

        private void WaitActiveOffloadSyncIfNotPaused()
        {
            while (true)
            {
                Task<bool>? pending;
                lock (_gate)
                {
                    pending = !Volatile.Read(ref _offloadSynced) && !ShouldPausePrefixOffloadSync()
                        ? _activeOffloadSync?.Task
                        : null;
                }
                if (pending is null)
                    return;
                pending.GetAwaiter().GetResult();
            }
        }

        public IReadOnlyList<int>? OffloadedIndexesFor(long seq)
        {
            var log = _logProvider();
            if ((Volatile.Read(ref _offloadSynced) || ShouldPausePrefixOffloadSync())
                && Volatile.Read(ref _unverifiedAdoptedOffloads) is null
                && TailSeq(log) <= Volatile.Read(ref _lastProcessedSeq))
            {
                var snapshot = Volatile.Read(ref _offloadedSnapshot);
                return snapshot is null ? null : snapshot.GetValueOrDefault(seq);
            }
            WaitActiveOffloadSyncIfNotPaused();
            lock (_gate)
            {
                log = _logProvider();
                EnsureProcessedLocked(log);
                if (_unverifiedAdoptedOffloads is { } unverified && unverified.Contains(seq))
                {
                    SessionEvent? source;
                    try
                    {
                        source = Accessor(log)(seq);
                    }
                    catch (SessionEventUnavailableException)
                    {
                        source = null;
                    }
                    VerifyAdoptedTargetLocked(seq, source);
                }
                var snapshot = Volatile.Read(ref _offloadedSnapshot);
                return snapshot is null ? null : snapshot.GetValueOrDefault(seq);
            }
        }

        public IReadOnlyList<int>? OffloadedIndexesFor(SessionEvent sessionEvent)
        {
            if (Volatile.Read(ref _unverifiedAdoptedOffloads) is null)
                return OffloadedIndexesFor(sessionEvent.Seq);
            WaitActiveOffloadSyncIfNotPaused();
            var seq = sessionEvent.Seq;
            lock (_gate)
            {
                EnsureProcessedLocked(_logProvider());
                VerifyAdoptedTargetLocked(seq, sessionEvent);
                return Volatile.Read(ref _offloadedSnapshot)?.GetValueOrDefault(seq);
            }
        }

        private void VerifyAdoptedTargetLocked(long seq, SessionEvent? source)
        {
            if (_unverifiedAdoptedOffloads is null || source is null || !_unverifiedAdoptedOffloads.Remove(seq))
                return;
            if (_unverifiedAdoptedOffloads.Count == 0)
                Volatile.Write(ref _unverifiedAdoptedOffloads, null);
            if (_state.OffloadedImages.TryGetValue(seq, out var entries))
            {
                var current = entries.Select(entry => entry.ImageIndex).ToList();
                var valid = FilterValidIndexes(source, current);
                if (valid.Count != current.Count)
                {
                    var validSet = valid.ToHashSet();
                    entries.RemoveAll(entry => !validSet.Contains(entry.ImageIndex));
                    if (entries.Count == 0)
                        _state.OffloadedImages.Remove(seq);
                    _state.Damage.Add($"adopted offload checkpoint at seq {seq} contained out-of-range image indexes and was sanitized");
                    _state.ReplaceGeneration += 1;
                    PublishOffloadedSnapshotLocked();
                }
            }
        }

        private IReadOnlyList<ImageOffloadTarget>? SnapshotOffloadedImagesLocked()
        {
            if (_state.OffloadedImages.Count == 0)
                return null;
            var targets = new List<ImageOffloadTarget>();
            foreach (var (targetSeq, entries) in _state.OffloadedImages.OrderBy(pair => pair.Key))
            {
                if (entries.Count == 0)
                    continue;
                foreach (var group in entries.GroupBy(entry => entry.SourceSeq).OrderBy(group => group.Key))
                    targets.Add(new ImageOffloadTarget(targetSeq, [.. group.Select(entry => entry.ImageIndex).Order()], group.Key));
            }
            return targets.Count == 0 ? null : targets;
        }

        /** 已经折到的事件序号(含): -1 表示还没有折过。派生缓存据此判断"要不要先折一遍"。 */
        public long FoldedThrough => Volatile.Read(ref _lastProcessedSeq);

        public void ValidateNext(SessionEvent sessionEvent)
        {
            var log = _logProvider();
            var expectedSeq = log.Count;
            // 检查点已经把这一条折过了: 窗口重放与检查点覆盖的区间是**重叠**的
            // (检查点折到日志末尾, 尾窗也常驻同一批事件)。再折一次不是在原处重折, 而是把一条早期事件
            // 折到"已经长到末尾"的表面上 —— 一条早期的 session/revert 会因此对不上当时覆盖的区间,
            // 恢复整份会话就以 "must cover [...] back from seq ..." 失败(用户看到的是会话打不开)。
            if (sessionEvent.Seq <= _lastProcessedSeq)
                return;
            // 窗口会话的前缀还没折过(状态停在常驻窗口之前)时, 立刻补折等于恢复大会话时先把整段历史读一遍。
            // 这里先不做即时校验; 折叠会在第一次真正需要表面时发生, ProcessDelta 用同一套规则逐条校验。
            // 非窗口会话的 residentFrom 是 0, 这条分支永远不成立, 追加时的校验强度不变。
            if (_lastProcessedSeq + 1 < _residentFrom)
                return;
            EnsureProcessed(log);
            // 来源清单不全**不再拒绝写入**: 那是一次"哪些事件构成了这条消息"的记账问题, 不是"日志要坏掉了"。
            // 拒绝写入的代价是把整条会话冻住(读得了、写不了) —— 一条早期格式的日志就是这样被彻底放弃的。
            // 结构性问题(序号不连续、replace 的终点不在表面上)仍然是致命的, 那些真的没法安全折叠。
            _pendingPlan = (sessionEvent, expectedSeq,
                PlanSurfaceEvent(_state, sessionEvent, expectedSeq, Accessor(log)));
        }

        public int ReplaceGeneration
        {
            get
            {
                EnsureProcessed();
                return _state.ReplaceGeneration;
            }
        }

        public IReadOnlyList<long> Nodes
        {
            get
            {
                EnsureProcessed();
                return _state.Nodes;
            }
        }

        /** 迄今折叠过的全部 replace, 按日志顺序; 与 Fold 的 Replacements 一致。 */
        public IReadOnlyList<SurfaceFoldReplacement> Replacements
        {
            get
            {
                EnsureProcessed();
                return _replacements;
            }
        }

        /** Captures already-folded surface nodes, cursor, replace generation, and offloaded image targets without running delta folding or disk I/O under the session write lock. */
        public (IReadOnlyList<long> Nodes, long FoldedThrough, int ReplaceGeneration, IReadOnlyList<ImageOffloadTarget>? OffloadedImages, bool OffloadTracked) TakeFoldSnapshot()
        {
            lock (_gate)
            {
                var synced = Volatile.Read(ref _offloadSynced);
                return (
                    [.. _state.Nodes],
                    _lastProcessedSeq,
                    _state.ReplaceGeneration,
                    synced ? SnapshotOffloadedImagesLocked() : null,
                    synced);
            }
        }

        /** 折叠时降级处理过的问题(不阻断加载, 只留痕)。 */
        public IReadOnlyList<string> Damage
        {
            get
            {
                EnsureProcessed();
                return _state.Damage;
            }
        }

        /** 日志末条事件的绝对 seq; 空日志返回 baseSeq - 1。 */
        private long TailSeq(IReadOnlyList<SessionEvent> log) => log.Count - 1;

        /**
         * 折叠状态只允许一个线程推进。
         *
         * 读方(`Nodes`/`ReplaceGeneration`/`FoldedThrough`)会在任意线程上触发"把新事件折进来",
         * 写方追加时也在折; 两边同时进 `ProcessDelta` 会把同一条节点追加两次 —— 表面上于是出现
         * 一个重复的序号, 余额扫描就会把它读成"有工具结果、前面却没有对应调用", 压缩直接报
         * `tool-pairing balance ... (corrupt surface)`。
         */
        private readonly Lock _gate = new();

        private void EnsureProcessed()
        {
            var log = _logProvider();
            EnsureProcessed(log);
        }

        private void EnsureProcessed(IReadOnlyList<SessionEvent> log)
        {
            WaitActiveOffloadSyncIfNotPaused();
            lock (_gate)
                EnsureProcessedLocked(log);
        }

        public bool SyncPrefixOffloads()
        {
            (Task<bool>? Pending, TaskCompletionSource<bool>? Owner, IReadOnlyList<SessionEvent> Log, long Cursor, long Limit, long Epoch, bool RetryingGap) plan;
            lock (_gate)
                plan = PrepareExplicitOffloadSyncLocked();
            if (plan.Pending is { } pending)
                return pending.GetAwaiter().GetResult();
            if (plan.Owner is not { } owner)
                return Volatile.Read(ref _offloadSynced);
            return CompleteExplicitOffloadSync(owner, plan.Log, plan.Cursor, plan.Limit, plan.Epoch, plan.RetryingGap);
        }

        private (Task<bool>? Pending, TaskCompletionSource<bool>? Owner, IReadOnlyList<SessionEvent> Log, long Cursor, long Limit, long Epoch, bool RetryingGap) PrepareExplicitOffloadSyncLocked()
        {
            if (Volatile.Read(ref _offloadSynced))
                return default;
            if (_activeOffloadSync is { } active)
                return (active.Task, null, [], 0, 0, 0, false);
            var retryAfter = Volatile.Read(ref _offloadGapRetryAfterMs);
            if (retryAfter > 0 && NowMs < retryAfter)
                return default;
            var owner = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeOffloadSync = owner;
            var log = _logProvider();
            return (null, owner, log, _offloadSyncCursor, Math.Min(_adoptedTotalEvents, TailSeq(log) + 1), _offloadSyncEpoch, _offloadGapFailCount > 0);
        }

        private bool CompleteExplicitOffloadSync(
            TaskCompletionSource<bool> owner,
            IReadOnlyList<SessionEvent> log,
            long cursor,
            long limit,
            long epoch,
            bool retryingGap)
        {
            try
            {
                if (retryingGap)
                    _clearUnavailableGap?.Invoke(cursor);
                var (events, scannedThrough, hitGap) = ReadPrefixOffloadEvents(cursor, limit, Accessor(log));
                bool synced;
                lock (_gate)
                {
                    if (Volatile.Read(ref _offloadSynced))
                    {
                        synced = true;
                    }
                    else
                    {
                        var currentLog = _logProvider();
                        if (_lastProcessedSeq < TailSeq(currentLog))
                            ProcessDelta(currentLog);
                        synced = _offloadSyncEpoch == epoch
                            ? ApplyPrefixOffloadEventsLocked(events, scannedThrough, hitGap, limit)
                            : Volatile.Read(ref _offloadSynced);
                    }
                    if (ReferenceEquals(_activeOffloadSync, owner))
                        _activeOffloadSync = null;
                }
                owner.TrySetResult(synced);
                return synced;
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_activeOffloadSync, owner))
                        _activeOffloadSync = null;
                }
                owner.TrySetException(error);
                throw;
            }
        }

        private void EnsureProcessedLocked(IReadOnlyList<SessionEvent> log)
        {
            if (_lastProcessedSeq < TailSeq(log))
                ProcessDelta(log);
            EnsureOffloadSyncedLocked(log);
        }

        private void EnsureOffloadSyncedLocked(IReadOnlyList<SessionEvent> log)
        {
            if (Volatile.Read(ref _offloadSynced) || ShouldPausePrefixOffloadSync() || _activeOffloadSync is not null)
                return;
            if (_offloadGapFailCount > 0)
                _clearUnavailableGap?.Invoke(_offloadSyncCursor);
            var limit = Math.Min(_adoptedTotalEvents, TailSeq(log) + 1);
            var (events, scannedThrough, hitGap) = ReadPrefixOffloadEvents(_offloadSyncCursor, limit, Accessor(log));
            ApplyPrefixOffloadEventsLocked(events, scannedThrough, hitGap, limit);
        }

        private static (List<SessionEvent> Events, long ScannedThrough, bool HitGap) ReadPrefixOffloadEvents(
            long fromSeq,
            long limit,
            Func<long, SessionEvent?> accessor)
        {
            var events = new List<SessionEvent>();
            var scannedThrough = fromSeq;
            for (var seq = fromSeq; seq < limit; seq++)
            {
                SessionEvent? sessionEvent;
                try
                {
                    sessionEvent = accessor(seq);
                }
                catch (SessionEventUnavailableException)
                {
                    return (events, scannedThrough, true);
                }
                if (sessionEvent is null)
                    return (events, scannedThrough, true);
                if (sessionEvent.Type is SessionEventTypes.ImageOffload or SessionEventTypes.SessionRevert)
                    events.Add(sessionEvent);
                scannedThrough = seq + 1;
            }
            return (events, scannedThrough, false);
        }

        private bool ApplyPrefixOffloadEventsLocked(
            IReadOnlyList<SessionEvent> events,
            long scannedThrough,
            bool hitGap,
            long limit)
        {
            var nodeSet = _state.Nodes.ToHashSet();
            var changed = false;
            foreach (var sessionEvent in events)
            {
                if (sessionEvent.Seq < _offloadSyncCursor)
                    continue;
                if (sessionEvent.Type == SessionEventTypes.ImageOffload
                    && sessionEvent.Data is ImageOffloadPayload offload
                    && !IsRevertedByTailLocked(sessionEvent.Seq))
                {
                    foreach (var target in offload.Targets)
                    {
                        if (target is null || target.Seq < 0 || !nodeSet.Contains(target.Seq) || target.ImageIndexes is not { Count: > 0 })
                            continue;
                        var sanitized = SanitizeFoldOffloadIndexes(target.ImageIndexes);
                        if (sanitized.Count > 0)
                        {
                            RecordOffloadedIndexes(_state, target.Seq, sessionEvent.Seq, sanitized);
                            changed = true;
                        }
                    }
                }
                else if (sessionEvent.Type == SessionEventTypes.SessionRevert && sessionEvent.Data is SessionRevertPayload revert)
                {
                    if (RemoveRevertedOffloads(_state, revert.TargetSeq, sessionEvent.Seq))
                        changed = true;
                }
            }
            if (scannedThrough > _offloadSyncCursor)
                _offloadSyncCursor = scannedThrough;
            if (hitGap)
            {
                RecordOffloadGapFailureLocked();
                if (changed)
                    _state.ReplaceGeneration += 1;
                PublishOffloadedSnapshotLocked();
                return false;
            }
            Volatile.Write(ref _deferOffloadSync, false);
            _offloadSyncCursor = limit;
            _offloadGapFailCount = 0;
            Volatile.Write(ref _offloadGapRetryAfterMs, 0);
            _tailRevertedOffloadRanges.Clear();
            if (changed)
                _state.ReplaceGeneration += 1;
            PublishOffloadedSnapshotLocked();
            Volatile.Write(ref _offloadSynced, true);
            return true;
        }

        private bool IsRevertedByTailLocked(long sourceSeq)
        {
            foreach (var (fromInclusive, toExclusive) in _tailRevertedOffloadRanges)
            {
                if (sourceSeq >= fromInclusive && sourceSeq < toExclusive)
                    return true;
            }
            return false;
        }

        private void RecordOffloadGapFailureLocked()
        {
            _offloadGapFailCount += 1;
            var delayMs = (long)_offloadRetryPolicy.DelayForAttempt(_offloadGapFailCount).TotalMilliseconds;
            Volatile.Write(ref _offloadGapRetryAfterMs, NowMs + Math.Max(1L, delayMs));
        }

        /**
         * 按**绝对序号**取事件。窗口化会话里常驻窗口只覆盖尾部, 之前的事件走 `outsideWindow` 按页取 ——
         * 这样一次跨边界 replace 不再要求"整段历史都塞进窗口", 折叠到那个节点时按需取一条即可。
         *
         * 取不回来(那一页读不出/已释放且没有兜底)时返回 null: 折叠这一条就是"缺一条", 不能因此让整个
         * 派生视图抛异常 —— 前缀缺页不该把尾窗里的消息一起带走。
         */
        private Func<long, SessionEvent?> Accessor(IReadOnlyList<SessionEvent> log)
            => seq =>
            {
                if (seq < 0 || seq >= log.Count)
                    return _outsideWindow?.Invoke(seq);
                try
                {
                    return log[(int)seq];
                }
                catch (SessionEventUnavailableException)
                {
                    return _outsideWindow?.Invoke(seq);
                }
            };

        /**
         * 从日志重折 [from, to): 内存被重编号之后, 折叠状态必须按新号整体重算一次。
         *
         * 与 ProcessDelta 的区别是它不看"已折到哪", 而是把给定区间当作全部历史重来一遍。
         */
        public void Refold(Func<long, SessionEvent?> eventAt, long from, long to)
        {
            lock (_gate)
            {
                var lastSeq = from - 1;
                Volatile.Write(ref _lastProcessedSeq, lastSeq);
                Volatile.Write(ref _offloadedSnapshot, null);
                Volatile.Write(ref _unverifiedAdoptedOffloads, null);
                _offloadSyncCursor = 0;
                _offloadSyncEpoch += 1;
                _offloadGapFailCount = 0;
                Volatile.Write(ref _offloadGapRetryAfterMs, 0);
                _activeOffloadSync = null;
                Volatile.Write(ref _deferOffloadSync, false);
                Volatile.Write(ref _offloadSynced, false);
                _state.Nodes.Clear();
                _state.ReplaceGeneration = 0;
                _state.OffloadedImages.Clear();
                _state.Damage.Clear();
                _replacements.Clear();
                _tailRevertedOffloadRanges.Clear();
                _pendingPlan = null;
                for (var seq = from; seq < to; seq += 1)
                {
                    if (eventAt(seq) is { } sessionEvent)
                    {
                        var replacement = ApplyPlan(_state, PlanSurfaceEvent(_state, sessionEvent, seq, eventAt));
                        if (replacement is not null)
                            _replacements.Add(replacement);
                    }
                    lastSeq = seq;
                }
                PublishOffloadedSnapshotLocked();
                Volatile.Write(ref _offloadSynced, true);
                Volatile.Write(ref _lastProcessedSeq, lastSeq);
            }
        }

        private void ProcessDelta(IReadOnlyList<SessionEvent> log)
        {
            var tailSeq = TailSeq(log);
            var eventAt = Accessor(log);
            var offloadSynced = Volatile.Read(ref _offloadSynced);
            var offloadsDirty = false;
            for (var seq = _lastProcessedSeq + 1; seq <= tailSeq; seq++)
            {
                // 缺页的那一条折不出来, 但序号照旧往前走: 否则每次都从它重试, 尾窗永远折不到。
                if (eventAt(seq) is { } sessionEvent)
                {
                    var pending = _pendingPlan;
                    var plan = pending is { } cached && ReferenceEquals(cached.Event, sessionEvent) && cached.ExpectedSeq == seq
                        ? cached.Plan
                        : PlanSurfaceEvent(_state, sessionEvent, seq, eventAt);
                    var prevGen = _state.ReplaceGeneration;
                    var replacement = ApplyPlan(_state, plan);
                    if (replacement is not null)
                        _replacements.Add(replacement);
                    if (!offloadSynced
                        && sessionEvent.Type == SessionEventTypes.SessionRevert
                        && sessionEvent.Data is SessionRevertPayload revertPayload)
                    {
                        _tailRevertedOffloadRanges.Add((revertPayload.TargetSeq, sessionEvent.Seq));
                    }
                    if (replacement is not null
                        || _state.ReplaceGeneration != prevGen
                        || sessionEvent.Type is SessionEventTypes.ImageOffload or SessionEventTypes.SessionRevert)
                    {
                        offloadsDirty = true;
                    }
                    if (pending is not null && pending.Value.ExpectedSeq <= seq)
                        _pendingPlan = null;
                }
                Volatile.Write(ref _lastProcessedSeq, seq);
            }
            if (offloadsDirty)
                PublishOffloadedSnapshotLocked();
        }
    }
}

/**
 * Policy governing prefix offload gap retries during windowed recovery.
 * The default 1s initial delay coalesces synchronous derive bursts across frames before doubling up to 60s, while bounding background backfill retries to 4 attempts so permanent gaps never hold background workers indefinitely.
 */
public readonly record struct PrefixOffloadRetryPolicy
{
    public static PrefixOffloadRetryPolicy Default { get; } = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), 4);

    public PrefixOffloadRetryPolicy(TimeSpan initialDelay, TimeSpan maxDelay, int maxBackgroundRetries = 4)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initialDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDelay, initialDelay);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBackgroundRetries);
        InitialDelay = initialDelay;
        MaxDelay = maxDelay;
        MaxBackgroundRetries = maxBackgroundRetries;
    }

    public TimeSpan InitialDelay { get; }

    public TimeSpan MaxDelay { get; }

    public int MaxBackgroundRetries { get; }

    internal TimeSpan DelayForAttempt(int failureCount)
    {
        var initialMs = Math.Max(1.0, InitialDelay.TotalMilliseconds);
        var maxMs = Math.Max(initialMs, MaxDelay.TotalMilliseconds);
        var factor = Math.Pow(2, Math.Max(0, Math.Min(30, failureCount - 1)));
        return TimeSpan.FromMilliseconds(Math.Min(maxMs, initialMs * factor));
    }
}
