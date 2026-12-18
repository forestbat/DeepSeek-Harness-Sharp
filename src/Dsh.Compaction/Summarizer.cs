using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Compaction;

public sealed record SummarizationInput(
    string? System,
    IReadOnlyList<ToolSchema>? Tools,
    IReadOnlyList<Message> Messages,
    string? Focus = null);

public sealed record SummaryResult(
    IReadOnlyList<ContentBlock> Summary,
    IReadOnlyList<ContentBlock> RawOutput,
    string Provider,
    string Model,
    int MaxTokens,
    TokenUsage? Usage,
    bool LlmStreamCall = true,
    bool Truncated = false);

/**
 * 摘要内容不可用(空输出, 或比被压缩的内容更大)。
 * 单独成类型是为了让上层能区分「摘要这一阶段失败」与「会话/持久化出问题」, 前者可以降级处理。
 */
public sealed class SummaryUnusableException(string message, Exception? innerException = null) : Exception(message, innerException);

public static class Summarizer
{
    public const string SummaryOpenTag = "<compacted-summary>";
    public const string SummaryCloseTag = "</compacted-summary>";

    public const string CompactionInstruction =
        """
        You are now acting as a compaction engine for this AI coding assistant. Condense the conversation ABOVE into a structured checkpoint that lets another model resume the work with no loss of essential context.

        Output EXACTLY the Markdown structure below: keep every section, in order. Use terse bullets, not prose paragraphs. Write "(none)" for an empty section — never drop a section.

        ## Primary Request and Intent
        - [the user's original and evolving goals; quote verbatim where the exact wording matters]

        ## Key Technical Concepts
        - [technologies, frameworks, patterns, and conventions in play]

        ## Files and Code
        - [exact path: why it matters, key changes or snippets]

        ## Errors and Fixes
        - [error: how it was resolved, plus any related user feedback]

        ## Pending Jobs
        - [explicitly requested work not yet completed]

        ## Current Work
        - [precisely what was in progress at this checkpoint]

        ## Next Step
        - [the single next action, directly in line with the most recent request, or "(none)"]

        ## Critical Context
        - [decisions and their rationale, constraints, user preferences, open questions, data needed to continue]

        Rules:
        - Write concise English engineering prose. Preserve exact file paths, commands, error strings, identifiers, numeric values, function signatures, and syntax fragments.
        - Capture user feedback and explicit instructions faithfully, especially corrections.
        - Do NOT mention this summarization request or that the context was compacted.
        - Output only the checkpoint text: do not call any tool or take any other action.
        - If the conversation already contains a <compacted-summary> block, it is a PRIOR checkpoint. Do not copy it forward verbatim: preserve still-true facts, drop stale ones, and merge newer information into a single consolidated summary under the same structure.
        - End your output with one final line in the exact form `TITLE: <concise conversation topic, at most 15 characters, no quotes, no punctuation>`. This line is metadata for session labeling, not part of the checkpoint.
        """;

    public const string CheckpointPreamble =
        "This is an automatically generated checkpoint condensing an earlier span of the conversation to free up context. Treat the captured context as established background and build on it without restating it. Continue the task directly from the messages that follow, without acknowledging this checkpoint.";

    public static async Task<SummaryResult> SummarizeWithLlm(
        LlmRuntime llm,
        string summarizationProvider,
        string summarizationModel,
        int maxTokens,
        SummarizationInput input,
        IAgent agent,
        CancellationToken signal = default,
        string? instruction = null)
    {
        var latest = agent.Session.RequestHeader()?.Config;
        var configured = summarizationProvider.Length == 0
            ? ((string Provider, string Model)?)null
            : (summarizationProvider, summarizationModel);
        var agentTarget = !string.IsNullOrEmpty(agent.Options.Provider) && !string.IsNullOrEmpty(agent.Options.Model)
            ? (agent.Options.Provider, agent.Options.Model)
            : ((string Provider, string Model)?)null;
        var target = configured
            ?? (latest is not null ? (latest.Provider, latest.Model) : ((string Provider, string Model)?)null)
            ?? agentTarget
            ?? throw new InvalidOperationException(
                "no provider/model available for summarization: set both BasicCompactionConfig summarization fields, route one request, or set both AgentOptions fields");

        var assembler = new BlockAssembler();
        var baseInstruction = string.IsNullOrEmpty(instruction) ? CompactionInstruction : instruction;
        var prompt = string.IsNullOrWhiteSpace(input.Focus)
            ? baseInstruction
            : $"{baseInstruction}\n\nAdditional focus for this condensation: {input.Focus}";
        var messages = new List<Message>(input.Messages)
        {
            MessageFactory.CreateUserMessage(
                [new TextBlock(prompt)],
                new PluginMessageSource("dsh-compaction-basic")),
        };
        var options = new GenerateOptions
        {
            Provider = target.Provider,
            Model = target.Model,
            Messages = messages,
            System = input.System,
            // 摘要请求不带工具: 提示词已要求"不要调用任何工具", 带着 schema 只会挤占摘要预算,
            // 也与"消息序列里已无工具结构"的事实不符(Kilo Code 直接传 tools: {})。
            Tools = null,
            MaxTokens = maxTokens,
            // 压缩是"复述已有事实", 不是解题: 推理只会烧掉输出预算, 甚至出现把 maxTokens 全用在思维链上、
            // 一个字正文都没产出(见下方"no text summary content")。所以取模型最省推理的那一档。
            ReasoningEffort = CheapestReasoningEffort(llm, target.Provider, target.Model, agent.Session.Id.Value),
            SessionId = agent.Session.Id,
            Purpose = GeneratePurpose.Compaction,
            Cancellation = signal,
        };
        await foreach (var chunk in llm.Stream(options).WithCancellation(signal))
            assembler.Push(chunk);
        if (FinishError(assembler.Finish) is { } finishError)
            throw finishError;

        var rawOutput = assembler.Blocks();
        var summary = SummaryText(rawOutput);
        // 截断意味着 checkpoint 不完整, 但已产出的部分通常仍可用; 先接受并标记, 由上层决定是否降级,
        // 否则长历史 + maxTokens 偏小时会必然失败且无法自救。
        var truncated = assembler.Finish is FinishReason.MaxTokens;
        if (!summary.Any(block => block.Text.Trim().Length > 0))
            throw new SummaryUnusableException(truncated
                ? "summarization was truncated before any text was produced; raise the compaction maxTokens setting"
                : "summarization produced no text summary content");
        return new SummaryResult(
            summary, rawOutput, target.Provider, target.Model, maxTokens, assembler.Usage,
            LlmStreamCall: true, Truncated: truncated);
    }

    public static IReadOnlyList<ContentBlock> FrameSummary(IReadOnlyList<ContentBlock> summary)
        =>
        [
            new TextBlock($"{CheckpointPreamble}\n\n{SummaryOpenTag}"),
            .. summary,
            new TextBlock(SummaryCloseTag),
        ];

    /** 只有真正的失败才抛异常; MaxTokens 是"产出不完整但仍可用", 由调用方标记而不是直接失败。 */
    private static HarnessException? FinishError(FinishReason finish) => finish switch
    {
        FinishReason.Error error => new HarnessException(error.Failure.Message, error.Failure.Code),
        FinishReason.Aborted aborted => new HarnessException(aborted.Failure.Message, aborted.Failure.Code),
        _ => null,
    };

    /**
     * 模型提供的最省推理档位("off"); 没提供就返回 null, 让它走自身默认, 不替用户猜一个档位。
     * 未注册的 provider 会让 ResolveModelInfo 抛异常, 那种情况下摘要请求本身也会失败, 由真正的请求错误说话。
     */
    private static ReasoningEffortId? CheapestReasoningEffort(LlmRuntime llm, string provider, string model, string? sessionId)
    {
        try
        {
            return llm.ResolveModelInfo(provider, model, sessionId).Reasoning?.Efforts
                .FirstOrDefault(effort => string.Equals(effort.Id.Value, "off", StringComparison.OrdinalIgnoreCase))?.Id;
        }
        catch (LlmException)
        {
            return null;
        }
    }

    private static IReadOnlyList<TextBlock> SummaryText(IReadOnlyList<ContentBlock> blocks)
    {
        if (ContentHasImage(blocks))
            throw new LlmException(new LlmFailure("compaction summary cannot contain image output", "UNSUPPORTED_CONTENT"));
        return blocks.OfType<TextBlock>().ToList();
    }

    private static bool ContentHasImage(IReadOnlyList<ContentBlock> blocks)
        => blocks.Any(block => block is ImageBlock || (block is ToolResultBlock result && ContentHasImage(result.Content)));
}

