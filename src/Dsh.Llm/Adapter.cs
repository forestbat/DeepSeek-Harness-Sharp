using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Dsh.Llm;

public sealed record ToolSchema(string Name, string Description, JsonObject Parameters, bool? DeferLoading = null)
{
    /** Compares tool schemas structurally across checkpoint-restored and live runtime instances. */
    public static bool StructurallyEquals(ToolSchema a, ToolSchema b)
        => ReferenceEquals(a, b)
            || (a.Name == b.Name
                && a.Description == b.Description
                && a.DeferLoading == b.DeferLoading
                && JsonNode.DeepEquals(a.Parameters, b.Parameters));

    /** Computes a live content fingerprint across all fields and mutable JSON parameters. */
    public ulong StructuralHash()
    {
        var hash = Mix64((ulong)HashCode.Combine(Name, Description, DeferLoading));
        return unchecked(hash ^ HashJsonNode(Parameters));
    }

    private static ulong HashJsonNode(JsonNode? node) => node switch
    {
        null => 0x517CC1B727220A95UL,
        JsonObject obj => HashJsonObject(obj),
        JsonArray arr => HashJsonArray(arr),
        JsonValue val => HashJsonValue(val),
        _ => Mix64((ulong)StringComparer.Ordinal.GetHashCode(node.ToJsonString())),
    };

    private static ulong HashJsonObject(JsonObject obj)
    {
        var sum = unchecked(0x6C62272E07BB0142UL + (ulong)obj.Count * 0x9E3779B97F4A7C15UL);
        foreach (var (key, value) in obj)
        {
            var k = Mix64((ulong)StringComparer.Ordinal.GetHashCode(key));
            var v = HashJsonNode(value);
            sum = unchecked(sum + Mix64(unchecked((k * 0xBF58476D1CE4E5B9UL) ^ (v + 0x9E3779B97F4A7C15UL))));
        }
        return sum;
    }

    private static ulong HashJsonArray(JsonArray arr)
    {
        var hash = unchecked(0x2545F4914F6CDD1DUL + (ulong)arr.Count * 0x94D049BB133111EBUL);
        foreach (var item in arr)
            hash = Mix64(unchecked(hash * 0x100000001B3UL ^ HashJsonNode(item)));
        return hash;
    }

    private static ulong HashJsonValue(JsonValue val) => val.GetValueKind() switch
    {
        JsonValueKind.Null => 0x517CC1B727220A95UL,
        JsonValueKind.True => 0x2222222222222222UL,
        JsonValueKind.False => 0x3333333333333333UL,
        JsonValueKind.String when val.TryGetValue<string>(out var s)
            => Mix64((ulong)StringComparer.Ordinal.GetHashCode(s)) ^ 0x1111111111111111UL,
        JsonValueKind.Number => HashJsonNumber(val),
        _ => Mix64((ulong)StringComparer.Ordinal.GetHashCode(val.ToJsonString())),
    };

    private static ulong HashJsonNumber(JsonValue val) => val.GetValue<object>() switch
    {
        int i => HashDecimal(i),
        uint u => HashDecimal(u),
        long l => HashDecimal(l),
        ulong ul => HashDecimal(ul),
        short s => HashDecimal(s),
        ushort us => HashDecimal(us),
        byte b => HashDecimal(b),
        sbyte sb => HashDecimal(sb),
        decimal dec => HashDecimal(dec),
        double d => HashFloatText(d == 0.0 ? 0.0 : d),
        float f => HashFloatText(f == 0.0f ? 0.0f : f),
        JsonElement el => el.TryGetDecimal(out var ed) && (ed != 0m || (el.TryGetDouble(out var dz) && dz == 0.0))
            ? HashDecimal(ed)
            : el.TryGetDouble(out var d)
                ? HashFloatText(d)
                : Mix64((ulong)string.GetHashCode(el.GetRawText(), StringComparison.Ordinal)) ^ 0x4444444444444444UL,
        _ => Mix64((ulong)string.GetHashCode(val.ToJsonString(), StringComparison.Ordinal)) ^ 0x4444444444444444UL,
    };

    private static ulong HashFloatText(double value)
    {
        Span<char> buffer = stackalloc char[64];
        return !double.IsNaN(value) && !double.IsInfinity(value) && value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture)
            ? HashFormattedNumber(buffer[..written], value == 0.0)
            : Mix64((ulong)BitConverter.DoubleToInt64Bits(value)) ^ 0x4444444444444444UL;
    }

    private static ulong HashFloatText(float value)
    {
        Span<char> buffer = stackalloc char[32];
        return !float.IsNaN(value) && !float.IsInfinity(value) && value.TryFormat(buffer, out var written, provider: CultureInfo.InvariantCulture)
            ? HashFormattedNumber(buffer[..written], value == 0.0f)
            : HashFloatText((double)value);
    }

    private static ulong HashFormattedNumber(ReadOnlySpan<char> text, bool isZero)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec) && (dec != 0m || isZero)
            ? HashDecimal(dec)
            : Mix64((ulong)string.GetHashCode(text, StringComparison.Ordinal)) ^ 0x4444444444444444UL;

    private static ulong HashDecimal(decimal value) => Mix64((ulong)(value == 0m ? 0m : value).GetHashCode()) ^ 0x4444444444444444UL;

    private static ulong Mix64(ulong z)
    {
        z = unchecked((z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL);
        z = unchecked((z ^ (z >> 27)) * 0x94D049BB133111EBUL);
        return z ^ (z >> 31);
    }
}

public sealed record ToolHistoryUpdate(
    MessageId MessageId,
    IReadOnlyList<ToolSchema> Additions,
    IReadOnlyList<string> Removals)
{
    public IReadOnlyList<string> Removals { get; init => field = value ?? []; } = Removals ?? [];
}

public sealed record ToolHistory(
    IReadOnlyList<ToolSchema> Tools,
    IReadOnlyList<ToolHistoryUpdate> Updates,
    [property: JsonIgnore] bool IsComplete = true);

public sealed record LlmCallConfig(
    string Provider,
    string Model,
    ReasoningEffortId? ReasoningEffort = null,
    double? Temperature = null,
    int? MaxTokens = null,
    IReadOnlyList<string>? Stop = null)
{
    public bool Equals(LlmCallConfig? other)
    {
        if (other is null)
            return false;
        if (Provider != other.Provider
            || Model != other.Model
            || ReasoningEffort != other.ReasoningEffort
            || !Temperature.Equals(other.Temperature)
            || MaxTokens != other.MaxTokens)
            return false;
        if (Stop is null || other.Stop is null)
            return Stop is null == other.Stop is null;
        return Stop.SequenceEqual(other.Stop);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Provider);
        hash.Add(Model);
        hash.Add(ReasoningEffort);
        hash.Add(Temperature);
        hash.Add(MaxTokens);
        if (Stop is not null)
        {
            hash.Add(Stop.Count);
            foreach (var stop in Stop)
                hash.Add(stop);
        }
        return hash.ToHashCode();
    }
}

public class GenerateOptions
{
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public ReasoningEffortId? ReasoningEffort { get; init; }
    public required IReadOnlyList<Message> Messages { get; init; }
    public string? System { get; init; }
    public IReadOnlyList<ToolSchema>? Tools { get; init; }
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public IReadOnlyList<string>? Stop { get; init; }
    public SessionId? SessionId { get; init; }
    public GeneratePurpose? Purpose { get; init; }
    public CancellationToken Cancellation { get; init; }

    /** 请求期注入的附件字节: ImageAttachmentRef.AttachmentId -> 字节。适配器据此把 ImageBlock 序列化为真实图片。 */
    public IReadOnlyDictionary<string, byte[]>? Attachments { get; init; }

    /** Capability-independent baseline tools and developer-message addition definitions for this series. */
    public ToolHistory? ToolHistory { get; init; }

    /** 复制请求并替换取消令牌(看门狗需要用一个可自己取消的令牌驱动适配器)。 */
    public GenerateOptions WithCancellation(CancellationToken cancellationToken) => Copy(Messages, Tools, cancellationToken);

    /** Copies the request with request-time messages, such as a projection for the target model. */
    public GenerateOptions WithMessages(IReadOnlyList<Message> messages) => Copy(messages, Tools, Cancellation);

    public GenerateOptions WithProjection(IReadOnlyList<Message> messages, IReadOnlyList<ToolSchema>? tools)
        => Copy(messages, tools, Cancellation);

    private GenerateOptions Copy(IReadOnlyList<Message> messages, IReadOnlyList<ToolSchema>? tools, CancellationToken cancellationToken)
    {
        var copy = new GenerateOptions
        {
            Provider = Provider,
            Model = Model,
            ReasoningEffort = ReasoningEffort,
            Messages = messages,
            System = System,
            Tools = tools,
            Temperature = Temperature,
            MaxTokens = MaxTokens,
            Stop = Stop,
            SessionId = SessionId,
            Purpose = Purpose,
            Cancellation = cancellationToken,
            Attachments = Attachments,
            ToolHistory = ToolHistory,
        };
        return AgentLoopRequestMarker.IsMarked(this) ? AgentLoopRequestMarker.Mark(copy) : copy;
    }
}

public enum GeneratePurpose
{
    Compaction,
    SessionTitle,
    Memory,
}

public sealed record LlmProviderInfo(string Id, string Name);

public sealed record LlmModelInfo(
    string Provider,
    string Id,
    string Name,
    string? Description = null,
    IReadOnlyList<string>? InputModalities = null);

public sealed record LlmResolvedModelInfo(
    string Provider,
    string Id,
    string Name,
    string? Description = null,
    IReadOnlyList<string>? InputModalities = null,
    int? ContextWindow = null,
    int? DefaultMaxTokens = null,
    LlmModelReasoningInfo? Reasoning = null,
    string? SystemPromptUpdate = null,
    string? ToolUpdate = null);

public static class SystemPromptUpdateModes
{
    /** 变化后的系统提示叠在历史尾部(供应商接受对话中途的 system 消息), 前缀逐字节不变, 缓存可延续; 未声明时为原地改写。 */
    public const string InHistory = "in-history";
}

public static class ToolUpdateModes
{
    public const string AdditionOnly = "addition-only";
    public const string InHistory = "in-history";
}

public sealed record LlmModelReasoningInfo(IReadOnlyList<LlmReasoningEffortInfo> Efforts, ReasoningEffortId? DefaultEffort = null)
{
    /** 由档位 id 清单构造: 显示名取首字母大写, 默认档位按 medium → high → 第一个。 */
    public static LlmModelReasoningInfo FromIds(IReadOnlyList<string> ids)
    {
        List<LlmReasoningEffortInfo> efforts = [.. ids.Select(id => new LlmReasoningEffortInfo(ReasoningEffortId.Create(id), $"{char.ToUpperInvariant(id[0])}{id[1..]}"))];
        var defaultEffort = efforts.FirstOrDefault(effort => effort.Id == ReasoningEffortId.Create("medium"))?.Id
            ?? efforts.FirstOrDefault(effort => effort.Id == ReasoningEffortId.Create("high"))?.Id
            ?? efforts[0].Id;
        return new LlmModelReasoningInfo(efforts, defaultEffort);
    }
}

public sealed record LlmReasoningEffortInfo(ReasoningEffortId Id, string Name, string? Description = null);

public abstract class LlmAdapter
{
    public abstract LlmProviderInfo ProviderInfo { get; }

    public abstract ResolvedRetryPolicy ProviderRetryPolicy { get; }

    public abstract IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken);

    public virtual IReadOnlyList<LlmModelInfo> ListModels() => [];

    public virtual LlmResolvedModelInfo? ResolveModel(string model) => null;

    /**
     * 端点自报的上下文窗口: 目录(models.dev)没有这个模型时的兜底(自建中转站的模型都没有目录条目)。
     * 默认不支持; 实现方负责缓存与超时, 失败返回 null 即可。
     */
    public virtual Task<int?> ProbeContextWindowAsync(string model, CancellationToken cancellationToken)
        => Task.FromResult<int?>(null);

    public virtual PreparedAdapterCall PrepareCall(string model, CancellationToken cancellationToken)
        => new(model, Stream);
}

public delegate IAsyncEnumerable<StreamChunk> AdapterStreamDelegate(GenerateOptions options, CancellationToken cancellationToken);

public sealed record PreparedAdapterCall(string Model, AdapterStreamDelegate Stream);

/** 标记"由 agent 循环发起"的请求;标记随请求对象一起回收,不随进程累积。 */
public static class AgentLoopRequestMarker
{
    private static readonly ConditionalWeakTable<GenerateOptions, object> Marked = [];
    private static readonly object Flag = new();

    public static T Mark<T>(T request) where T : GenerateOptions
    {
        Marked.AddOrUpdate(request, Flag);
        return request;
    }

    public static bool IsMarked(GenerateOptions request) => Marked.TryGetValue(request, out _);
}
