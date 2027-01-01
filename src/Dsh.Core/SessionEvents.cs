using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Llm;

namespace Dsh.Core;

[JsonConverter(typeof(SurfaceOpJsonConverter))]
public abstract record SurfaceOp
{
    public sealed record Append : SurfaceOp;

    public sealed record Replace(long Start, long End) : SurfaceOp;
}

public sealed class SurfaceOpJsonConverter : JsonConverter<SurfaceOp>
{
    public override SurfaceOp Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString() == "append"
                ? new SurfaceOp.Append()
                : throw new JsonException("invalid surfaceOp");
        }
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.GetProperty("op").GetString() != "replace")
            throw new JsonException("invalid replace surfaceOp");
        return new SurfaceOp.Replace(root.GetProperty("start").GetInt64(), root.GetProperty("end").GetInt64());
    }

    public override void Write(Utf8JsonWriter writer, SurfaceOp value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case SurfaceOp.Append:
                writer.WriteStringValue("append");
                break;
            case SurfaceOp.Replace replace:
                writer.WriteStartObject();
                writer.WriteString("op", "replace");
                writer.WriteNumber("start", replace.Start);
                writer.WriteNumber("end", replace.End);
                writer.WriteEndObject();
                break;
        }
    }
}

public abstract record SessionEventPayload
{
    public abstract string Type { get; }
}

public sealed record TurnStartPayload(int Turn) : SessionEventPayload
{
    public override string Type => SessionEventTypes.TurnStart;
}

public sealed record TurnEndPayload(int Turn, TurnEndReason Reason) : SessionEventPayload
{
    public override string Type => SessionEventTypes.TurnEnd;
}

public sealed record StepStartPayload(int Turn, int Step) : SessionEventPayload
{
    public override string Type => SessionEventTypes.StepStart;
}

public sealed record StepEndPayload(int Turn, int Step) : SessionEventPayload
{
    public override string Type => SessionEventTypes.StepEnd;
}

public sealed record UserMessagePayload(UserMessage Message) : SessionEventPayload
{
    public override string Type => SessionEventTypes.UserMessage;
}

public sealed record SystemMessagePayload(int Turn, int Step, Message Message) : SessionEventPayload
{
    public override string Type => SessionEventTypes.SystemMessage;
}

public sealed record AssistantChunkPayload(int Turn, int Step, StreamChunk Chunk) : SessionEventPayload
{
    public override string Type => SessionEventTypes.AssistantChunk;
}

public sealed record AssistantAttemptPayload(
    int Turn,
    int Step,
    TokenUsage? Usage = null,
    string? FailureCode = null) : SessionEventPayload
{
    public override string Type => SessionEventTypes.AssistantAttempt;
}

public sealed record AssistantMessagePayload(
    int Turn,
    int Step,
    AssistantMessage Message,
    TokenUsage? Usage = null,
    bool Interrupted = false) : SessionEventPayload
{
    public override string Type => SessionEventTypes.AssistantMessage;
}

public sealed record SessionLogDeliveryAcceptedPayload(
    string SessionId,
    int SessionFormatVersion,
    long ThroughSeq) : SessionEventPayload
{
    public override string Type => SessionEventTypes.SessionLogDeliveryAccepted;
}

public sealed record ToolCallPayload(int Turn, int Step, ToolCallId CallId, string Name, string Arguments) : SessionEventPayload
{
    public override string Type => SessionEventTypes.ToolCall;
}

public sealed record ToolResultErrorInfo(string Name, string Code);

/** 模型展开了某个工具分组(路由工具); 落盘后重启进程仍能恢复同一会话的可见工具集, 上下文不会断裂。 */
public sealed record ToolDisclosedPayload(string Group) : SessionEventPayload
{
    public override string Type => SessionEventTypes.ToolDisclosed;
}

public sealed record ToolResultPayload(
    int Turn,
    int Step,
    ToolResultMessage Message,
    ToolResultErrorInfo? Error = null,
    JsonElement? Meta = null) : SessionEventPayload
{
    public override string Type => SessionEventTypes.ToolResult;
}

/** A successful file mutation, recorded at the business boundary without file contents. */
public sealed record FileChangedPayload(string Path) : SessionEventPayload
{
    public override string Type => SessionEventTypes.FileChanged;
}

public sealed record EpochHeader(
    LlmCallConfig Config,
    LlmCallConfigAdapterDefaults? AdapterDefaults = null,
    IReadOnlyList<ToolSchema>? Tools = null);

public static class RequestHeaderReasons
{
    public const string Initial = "initial";
    public const string Resume = "resume";
    public const string Change = "change";
    public const string Series = "series";
}

public sealed record RequestHeaderPayload(EpochHeader Header, string Reason, bool StartsSeries = false) : SessionEventPayload
{
    public override string Type => SessionEventTypes.RequestHeader;
}

public sealed record RequestContextPayload(
    string Provider,
    string Model,
    int? ContextWindow = null,
    string? SystemPromptUpdate = null,
    string? ToolUpdate = null) : SessionEventPayload
{
    public override string Type => SessionEventTypes.RequestContext;
}

public sealed record DeveloperMessagePayload(
    int Turn,
    int Step,
    Message Message,
    long? HeaderSeq = null) : SessionEventPayload
{
    public override string Type => SessionEventTypes.DeveloperMessage;
}

public sealed record SessionEndSeedPayload : SessionEventPayload
{
    public override string Type => SessionEventTypes.SessionEndSeed;
}

/**
 * 回退(阶段 4a): "把 TargetSeq 及之后的内容从表面上收掉", 而**日志本身只追加** —— 被回退的事件仍在日志里,
 * 任何读者都能看到发生过什么, 正在读旧区间的读者也不会因为文件变短而拿到不一致的视图。
 *
 * 它自己不进表面(不派生消息): 与压缩摘要不同, 回退要的结果是"那一段不存在", 而不是"那一段换成一句话"。
 * 需要 SourceEventSeqs(被收掉的表面节点)与一个覆盖同样区间的 SurfaceOp.Replace, 由写侧按当时的表面算出来。
 */
public sealed record SessionRevertPayload(long TargetSeq, string? Reason = null) : SessionEventPayload
{
    public const string EventType = "session/revert";

    public override string Type => EventType;
}

public sealed record UnknownSessionEventPayload(string RawType, JsonElement Raw) : SessionEventPayload
{
    public override string Type => RawType;
}

public static class SessionEventTypes
{
    public const string TurnStart = "turn/start";
    public const string TurnEnd = "turn/end";
    public const string StepStart = "step/start";
    public const string StepEnd = "step/end";
    public const string UserMessage = "user/message";
    public const string DeveloperMessage = "developer/message";
    public const string SystemMessage = "system/message";
    public const string AssistantChunk = "assistant/chunk";
    public const string AssistantAttempt = "assistant/attempt";
    public const string AssistantMessage = "assistant/message";
    public const string SessionLogDeliveryAccepted = "session-log-deepseek/delivery-accepted";
    public const string ToolCall = "tool/call";
    public const string ToolResult = "tool/result";
    public const string ToolDisclosed = "tool/disclosed";
    public const string FileChanged = "file/changed";
    public const string RequestHeader = "request/header";
    public const string RequestContext = "request/context";
    public const string SessionEndSeed = "session/end-seed";
    public const string AgentInboxSpliced = "agent/inbox/spliced";
    public const string AgentEnvelope = "agent/envelope";
    public const string WorkingDirectoryChange = "working-directory/change";
    /** 回退: 只追加的事件, 表面上把 TargetSeq 之后的内容收掉(见 SessionRevertPayload)。 */
    public const string SessionRevert = SessionRevertPayload.EventType;
    public const string ImageOffload = "image/offload";

    /** 带可检索正文的事件(全文索引只收这三类): 其余事件(尤其流式 chunk)不必解进索引。 */
    public static bool IsSearchableText(string type)
        => type is UserMessage or AssistantMessage or ToolResult;

    /** 带可检索正文的事件类型名单(扫描器按类型挑记录时用同一份)。 */
    public static readonly string[] SearchableTextTypes = [UserMessage, AssistantMessage, ToolResult];

    public static readonly IReadOnlySet<string> SurfaceEligible = new HashSet<string>
    {
        UserMessage, DeveloperMessage, SystemMessage, AssistantMessage, ToolResult, SessionRevertPayload.EventType,
    };
}

public sealed record ImageOffloadTarget(long Seq, IReadOnlyList<int> ImageIndexes);

public sealed record ImageOffloadPayload(IReadOnlyList<ImageOffloadTarget> Targets) : SessionEventPayload
{
    public override string Type => SessionEventTypes.ImageOffload;
}

/** Producer markers carried by system messages, available to every client renderer. */
public static class SessionEventSources
{
    public const string AcpPlan = "acp-plan";
}

public sealed record InboxSplicePayload(
    string Target,
    long Start,
    long? RemovedCount,
    IReadOnlyList<UserMessage> Inserted,
    string? Outcome = null,
    IReadOnlyDictionary<string, MessageAttribution>? Attributions = null) : SessionEventPayload
{
    public override string Type => SessionEventTypes.AgentInboxSpliced;
}

public sealed record AgentEnvelopePayload(
    AgentEnvelope Envelope,
    AgentDeliveryStatus Status) : SessionEventPayload
{
    public override string Type => SessionEventTypes.AgentEnvelope;
}
