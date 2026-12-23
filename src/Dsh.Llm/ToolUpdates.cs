namespace Dsh.Llm;

public sealed record ProjectedToolUpdates(IReadOnlyList<Message> Messages, IReadOnlyList<ToolSchema>? Tools);

/** Route-specific projection for mid-conversation developer tool updates and deferred declarations. */
public static class ToolUpdates
{
    public static ProjectedToolUpdates Project(
        IReadOnlyList<Message> messages,
        IReadOnlyList<ToolSchema>? tools,
        string? toolUpdate,
        ToolHistory? history)
    {
        if (string.IsNullOrEmpty(toolUpdate))
            return new ProjectedToolUpdates(WithoutDeveloperMessages(messages), StripDeferred(tools));

        if (history is null)
            return new ProjectedToolUpdates(WithoutDeveloperMessages(messages), tools);

        var updatesById = CollectDeveloperUpdates(messages);
        if (updatesById is null && history.Updates.Count == 0 && ToolSchemasMatch(tools, history.Tools))
            return new ProjectedToolUpdates(messages, tools);

        var (survivingHistory, survivingIds) = NormalizeSurvivingHistory(history, updatesById, tools);
        var allUpdateIds = survivingIds is not null || history.Updates.Count == 0
            ? survivingIds
            : CollectUpdateIds(history.Updates);

        var projectedHistory = toolUpdate == ToolUpdateModes.AdditionOnly
            ? RebaseAdditionOnlyHistory(survivingHistory, updatesById)
            : survivingHistory;
        var retainedIds = ReferenceEquals(projectedHistory, survivingHistory)
            ? allUpdateIds
            : CollectUpdateIds(projectedHistory.Updates);

        var declarations = CollectDeclarations(projectedHistory);
        var offered = CollectOffered(projectedHistory.Tools);
        var projectedMessages = ProjectMessages(messages, updatesById is not null, toolUpdate, declarations, allUpdateIds, retainedIds, offered);
        var projectedTools = ResolveProjectedTools(tools, declarations);
        return new ProjectedToolUpdates(projectedMessages, projectedTools);
    }

    private static Dictionary<MessageId, IReadOnlyList<ContentBlock>>? CollectDeveloperUpdates(IReadOnlyList<Message> messages)
    {
        Dictionary<MessageId, IReadOnlyList<ContentBlock>>? updatesById = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role == MessageRole.Developer)
            {
                updatesById ??= new Dictionary<MessageId, IReadOnlyList<ContentBlock>>();
                updatesById[message.Id] = message.Content;
            }
        }
        return updatesById;
    }

    private static IReadOnlyList<ToolSchema>? StripDeferred(IReadOnlyList<ToolSchema>? tools)
    {
        if (tools is null)
            return null;
        for (var i = 0; i < tools.Count; i++)
        {
            if (tools[i].DeferLoading == true)
            {
                var immediate = new ToolSchema[tools.Count];
                for (var j = 0; j < tools.Count; j++)
                    immediate[j] = tools[j].DeferLoading == true ? tools[j] with { DeferLoading = null } : tools[j];
                return immediate;
            }
        }
        return tools;
    }

    private static bool ToolSchemasMatch(IReadOnlyList<ToolSchema>? current, IReadOnlyList<ToolSchema> expected)
    {
        if (current is null)
            return expected.Count == 0;
        if (current.Count != expected.Count)
            return false;
        for (var i = 0; i < current.Count; i++)
        {
            if (!ToolSchema.StructurallyEquals(current[i], expected[i]))
                return false;
        }
        return true;
    }

    private static IReadOnlyList<Message> WithoutDeveloperMessages(IReadOnlyList<Message> messages)
    {
        List<Message>? filtered = null;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role == MessageRole.Developer)
            {
                if (filtered is null)
                {
                    filtered = new List<Message>(messages.Count - 1);
                    for (var j = 0; j < i; j++)
                        filtered.Add(messages[j]);
                }
                continue;
            }
            filtered?.Add(message);
        }
        return filtered ?? messages;
    }

    private static (ToolHistory History, HashSet<MessageId>? Ids) NormalizeSurvivingHistory(
        ToolHistory history,
        IReadOnlyDictionary<MessageId, IReadOnlyList<ContentBlock>>? updatesById,
        IReadOnlyList<ToolSchema>? currentTools)
    {
        var lastMissing = -1;
        for (var i = history.Updates.Count - 1; i >= 0; i--)
        {
            if (updatesById is null || !updatesById.ContainsKey(history.Updates[i].MessageId))
            {
                lastMissing = i;
                break;
            }
        }
        if (lastMissing < 0)
            return (history, null);

        var available = BuildAvailableMap(history.Tools, stripDeferred: true);
        var anyMissingRemovals = false;
        for (var i = 0; i <= lastMissing; i++)
        {
            var (resolved, _) = ApplyUpdate(available, history.Updates[i], updatesById, stripDeferred: true);
            if (!resolved)
                anyMissingRemovals = true;
        }

        var survivingCount = history.Updates.Count - lastMissing - 1;
        if (anyMissingRemovals && currentTools is not null)
            PruneEvictedRemovals(available, currentTools, history.Updates, lastMissing + 1, updatesById);

        IReadOnlyList<ToolSchema> baseline = [.. available.Values];
        if (survivingCount == 0)
            return (new ToolHistory(baseline, []), []);

        var survivingUpdates = new ToolHistoryUpdate[survivingCount];
        var survivingIds = new HashSet<MessageId>(survivingCount);
        for (var i = 0; i < survivingCount; i++)
        {
            var update = history.Updates[lastMissing + 1 + i];
            survivingUpdates[i] = update;
            survivingIds.Add(update.MessageId);
        }
        return (new ToolHistory(baseline, survivingUpdates), survivingIds);
    }

    private static void PruneEvictedRemovals(
        Dictionary<string, ToolSchema> available,
        IReadOnlyList<ToolSchema> currentTools,
        IReadOnlyList<ToolHistoryUpdate> updates,
        int startIndex,
        IReadOnlyDictionary<MessageId, IReadOnlyList<ContentBlock>>? updatesById)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < currentTools.Count; i++)
            keep.Add(currentTools[i].Name);
        for (var i = startIndex; i < updates.Count; i++)
        {
            var update = updates[i];
            if (update.Removals is { } removals)
            {
                for (var j = 0; j < removals.Count; j++)
                    keep.Add(removals[j]);
            }
            else if (updatesById is not null && updatesById.TryGetValue(update.MessageId, out var blocks))
            {
                for (var j = 0; j < blocks.Count; j++)
                {
                    if (blocks[j] is ToolRemovalBlock removal)
                        keep.Add(removal.ToolName);
                }
            }
        }
        foreach (var name in available.Keys.Where(name => !keep.Contains(name)).ToList())
            available.Remove(name);
    }

    private static HashSet<MessageId> CollectUpdateIds(IReadOnlyList<ToolHistoryUpdate> updates)
    {
        var ids = new HashSet<MessageId>(updates.Count);
        for (var i = 0; i < updates.Count; i++)
            ids.Add(updates[i].MessageId);
        return ids;
    }

    private static Dictionary<string, ToolSchema> BuildAvailableMap(IReadOnlyList<ToolSchema> tools, bool stripDeferred)
    {
        var available = new Dictionary<string, ToolSchema>(tools.Count, StringComparer.Ordinal);
        ApplyAdditions(available, tools, stripDeferred);
        return available;
    }

    private static void ApplyAdditions(Dictionary<string, ToolSchema> available, IReadOnlyList<ToolSchema> additions, bool stripDeferred)
    {
        for (var i = 0; i < additions.Count; i++)
        {
            var tool = additions[i];
            available[tool.Name] = stripDeferred && tool.DeferLoading == true ? tool with { DeferLoading = null } : tool;
        }
    }

    private static (bool Resolved, int RemovalCount) ApplyUpdate(
        Dictionary<string, ToolSchema> available,
        ToolHistoryUpdate update,
        IReadOnlyDictionary<MessageId, IReadOnlyList<ContentBlock>>? updatesById,
        bool stripDeferred)
    {
        ApplyAdditions(available, update.Additions, stripDeferred);
        if (update.Removals is { } removals)
        {
            for (var i = 0; i < removals.Count; i++)
                available.Remove(removals[i]);
            return (true, removals.Count);
        }
        if (updatesById is not null && updatesById.TryGetValue(update.MessageId, out var blocks))
        {
            var removed = 0;
            for (var i = 0; i < blocks.Count; i++)
            {
                if (blocks[i] is ToolRemovalBlock removal)
                {
                    available.Remove(removal.ToolName);
                    removed++;
                }
            }
            return (true, removed);
        }
        return (false, 0);
    }

    private static ToolHistory RebaseAdditionOnlyHistory(
        ToolHistory history,
        IReadOnlyDictionary<MessageId, IReadOnlyList<ContentBlock>>? updatesById)
    {
        if (history.Updates.Count == 0)
            return history;

        var available = BuildAvailableMap(history.Tools, stripDeferred: false);
        var baseline = history.Tools;
        var retainedFrom = 0;
        for (var index = 0; index < history.Updates.Count; index++)
        {
            var update = history.Updates[index];
            var wasEmpty = available.Count == 0 && update.Additions.Count > 0;
            var (_, removalCount) = ApplyUpdate(available, update, updatesById, stripDeferred: true);
            if (wasEmpty || removalCount > 0)
            {
                baseline = [.. available.Values];
                retainedFrom = index + 1;
            }
        }

        return retainedFrom == 0
            ? history
            : new ToolHistory(baseline, [.. history.Updates.Skip(retainedFrom)]);
    }

    private static Dictionary<string, ToolSchema> CollectDeclarations(ToolHistory history)
    {
        var declarations = new Dictionary<string, ToolSchema>(history.Tools.Count, StringComparer.Ordinal);
        for (var i = 0; i < history.Tools.Count; i++)
        {
            var tool = history.Tools[i];
            declarations[tool.Name] = tool;
        }
        for (var i = 0; i < history.Updates.Count; i++)
        {
            var additions = history.Updates[i].Additions;
            for (var j = 0; j < additions.Count; j++)
            {
                var tool = additions[j];
                if (!declarations.ContainsKey(tool.Name))
                    declarations[tool.Name] = tool.DeferLoading == true ? tool : tool with { DeferLoading = true };
            }
        }
        return declarations;
    }

    private static HashSet<string> CollectOffered(IReadOnlyList<ToolSchema> baselineTools)
    {
        var offered = new HashSet<string>(baselineTools.Count, StringComparer.Ordinal);
        for (var i = 0; i < baselineTools.Count; i++)
        {
            var tool = baselineTools[i];
            if (tool.DeferLoading != true)
                offered.Add(tool.Name);
        }
        return offered;
    }

    private static IReadOnlyList<Message> ProjectMessages(
        IReadOnlyList<Message> messages,
        bool hasDeveloper,
        string toolUpdate,
        Dictionary<string, ToolSchema> declarations,
        HashSet<MessageId>? allUpdateIds,
        HashSet<MessageId>? retainedIds,
        HashSet<string> offered)
    {
        if (!hasDeveloper)
            return messages;

        List<Message>? projected = null;
        void MaterializeBefore(int count)
        {
            if (projected is not null)
                return;
            projected = new List<Message>(messages.Count);
            for (var j = 0; j < count; j++)
                projected.Add(messages[j]);
        }

        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != MessageRole.Developer)
            {
                projected?.Add(message);
                continue;
            }
            if (allUpdateIds is null || !allUpdateIds.Contains(message.Id))
            {
                MaterializeBefore(i);
                continue;
            }

            var retainAdditions = ReferenceEquals(retainedIds, allUpdateIds)
                || (retainedIds is not null && retainedIds.Contains(message.Id));
            var content = FilterDeveloperBlocks(message.Content, toolUpdate, declarations, retainAdditions, offered);
            if (content.Count == 0)
            {
                MaterializeBefore(i);
                continue;
            }
            if (content.Count == message.Content.Count)
            {
                projected?.Add(message);
            }
            else
            {
                MaterializeBefore(i);
                projected!.Add(message with { Content = content });
            }
        }
        return projected ?? messages;
    }

    private static IReadOnlyList<ToolSchema>? ResolveProjectedTools(
        IReadOnlyList<ToolSchema>? originalTools,
        Dictionary<string, ToolSchema> declarations)
    {
        if (originalTools is not null && originalTools.Count == declarations.Count)
        {
            var matchesAll = true;
            for (var i = 0; i < originalTools.Count; i++)
            {
                var orig = originalTools[i];
                if (!declarations.TryGetValue(orig.Name, out var declared)
                    || !ToolSchema.StructurallyEquals(orig, declared))
                {
                    matchesAll = false;
                    break;
                }
            }
            if (matchesAll)
                return originalTools;
        }
        return [.. declarations.Values];
    }

    private static IReadOnlyList<ContentBlock> FilterDeveloperBlocks(
        IReadOnlyList<ContentBlock> blocks,
        string toolUpdate,
        Dictionary<string, ToolSchema> declarations,
        bool retainAdditions,
        HashSet<string> offered)
    {
        var filtered = new List<ContentBlock>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            switch (block)
            {
                case ToolAdditionBlock addition:
                    if (retainAdditions
                        && declarations.ContainsKey(addition.ToolName)
                        && offered.Add(addition.ToolName))
                    {
                        filtered.Add(block);
                    }
                    break;
                case ToolRemovalBlock removal:
                    if (toolUpdate == ToolUpdateModes.InHistory && offered.Remove(removal.ToolName))
                        filtered.Add(block);
                    break;
                default:
                    filtered.Add(block);
                    break;
            }
        }
        return filtered;
    }
}
