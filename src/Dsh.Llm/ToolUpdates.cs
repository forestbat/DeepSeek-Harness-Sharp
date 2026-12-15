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
        {
            var immediateTools = tools is not null && tools.Any(tool => tool.DeferLoading == true)
                ? [.. tools.Select(tool => tool with { DeferLoading = null })]
                : tools;
            return new ProjectedToolUpdates(WithoutDeveloperMessages(messages), immediateTools);
        }

        if (history is null)
            return new ProjectedToolUpdates(WithoutDeveloperMessages(messages), tools);

        var updatesById = new Dictionary<MessageId, IReadOnlyList<ContentBlock>>();
        foreach (var message in messages)
        {
            if (message.Role == MessageRole.Developer)
                updatesById[message.Id] = message.Content;
        }
        if (history.Updates.Any(update => !updatesById.ContainsKey(update.MessageId)))
            return new ProjectedToolUpdates(WithoutDeveloperMessages(messages), tools);

        var projectedHistory = toolUpdate == ToolUpdateModes.AdditionOnly
            ? RebaseAdditionOnlyHistory(history, updatesById)
            : history;
        var declarations = CollectDeclarations(projectedHistory);
        var updateIds = history.Updates.Select(update => update.MessageId).ToHashSet();
        var retainedUpdateIds = projectedHistory.Updates.Select(update => update.MessageId).ToHashSet();
        var offered = projectedHistory.Tools
            .Where(tool => tool.DeferLoading != true)
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);

        var projectedMessages = new List<Message>(messages.Count);
        var anyMessageChanged = false;
        foreach (var message in messages)
        {
            if (message.Role != MessageRole.Developer)
            {
                projectedMessages.Add(message);
                continue;
            }
            if (!updateIds.Contains(message.Id))
            {
                anyMessageChanged = true;
                continue;
            }

            var content = FilterDeveloperBlocks(
                message.Content,
                message.Id,
                toolUpdate,
                declarations,
                retainedUpdateIds,
                offered);
            if (content.Count == 0)
            {
                anyMessageChanged = true;
                continue;
            }
            if (content.Count == message.Content.Count)
            {
                projectedMessages.Add(message);
            }
            else
            {
                anyMessageChanged = true;
                projectedMessages.Add(message with { Content = content });
            }
        }

        return new ProjectedToolUpdates(
            anyMessageChanged ? projectedMessages : messages,
            [.. declarations.Values]);
    }

    private static IReadOnlyList<Message> WithoutDeveloperMessages(IReadOnlyList<Message> messages)
    {
        if (!messages.Any(static message => message.Role == MessageRole.Developer))
            return messages;
        return [.. messages.Where(static message => message.Role != MessageRole.Developer)];
    }

    private static ToolHistory RebaseAdditionOnlyHistory(
        ToolHistory history,
        IReadOnlyDictionary<MessageId, IReadOnlyList<ContentBlock>> updatesById)
    {
        var available = new Dictionary<string, ToolSchema>(StringComparer.Ordinal);
        foreach (var tool in history.Tools)
            available[tool.Name] = tool;

        var baseline = history.Tools;
        var retainedFrom = 0;
        for (var index = 0; index < history.Updates.Count; index++)
        {
            var update = history.Updates[index];
            var additions = update.Additions.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
            var reset = available.Count == 0 && additions.Count > 0;
            foreach (var block in updatesById[update.MessageId])
            {
                if (block is ToolAdditionBlock addition && additions.TryGetValue(addition.ToolName, out var schema))
                {
                    available[schema.Name] = schema with { DeferLoading = null };
                }
                else if (block is ToolRemovalBlock removal)
                {
                    reset = true;
                    available.Remove(removal.ToolName);
                }
            }
            if (reset)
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
        var declarations = new Dictionary<string, ToolSchema>(StringComparer.Ordinal);
        foreach (var tool in history.Tools)
            declarations[tool.Name] = tool;
        foreach (var update in history.Updates)
        {
            foreach (var tool in update.Additions)
            {
                if (!declarations.ContainsKey(tool.Name))
                    declarations[tool.Name] = tool with { DeferLoading = true };
            }
        }
        return declarations;
    }

    private static IReadOnlyList<ContentBlock> FilterDeveloperBlocks(
        IReadOnlyList<ContentBlock> blocks,
        MessageId messageId,
        string toolUpdate,
        Dictionary<string, ToolSchema> declarations,
        HashSet<MessageId> retainedUpdateIds,
        HashSet<string> offered)
    {
        var filtered = new List<ContentBlock>(blocks.Count);
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ToolAdditionBlock addition:
                    if (retainedUpdateIds.Contains(messageId)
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
