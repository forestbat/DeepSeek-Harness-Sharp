using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Llm;

namespace Dsh.Core;

/**
 * 一条事件的负载从哪里按需取回。
 *
 * 全量打开时事件只留信封, 负载留到真正访问 `Data` 时才解 —— 而"解出来的那一条"得有个来源:
 * 最常见的是手里就攥着记录原文(`_rawRecord`), 但把整份明文的切片发给一百万条事件, 等于让 546MB
 * 明文被它们一直吊着。于是默认来源改成"按序号去日志里取那一条": 内存里只剩事件对象本身,
 * 取一条的代价是解压它所在的那一帧(几毫秒), 而真正会被访问的只有视口里那几十条。
 */
public interface ISessionEventSource
{
    /** 按序号取回一条事件的负载; 日志里取不到就抛(不伪造内容)。 */
    SessionEventPayload ReadPayload(long seq);
}

[JsonConverter(typeof(SessionEventJsonConverter))]
public sealed record SessionEvent
{
    private SessionEventPayload? _data;
    private ReadOnlyMemory<byte> _rawRecord;
    private string? _type;
    private long? _time;
    /**
     * 只读信封时"剩下的一切"从哪里来: 要么是一个按需解出整条事件的委托(窗口读/分页),
     * 要么是一个按序号取回负载的来源(全量打开)。两者互斥, 所以共用一个字段 ——
     * 事件对象有上百万个, 每个多一个空字段就是白占的几 MB。
     */
    private object? _lazy;
    private SessionEvent? _resolved;

    public SessionEvent()
    {
    }

    /**
     * 惰性负载的构造入口: 只给信封, `data` 留到真正访问 Data 时再从原始记录里解出来。
     * 原始记录指向"解码时那一帧的明文数组", 一帧的记录共用同一个数组, 所以每条事件不额外分配。
     */
    [SetsRequiredMembers]
#pragma warning disable CS8618 // Data 由 getter 从原始记录物化, 构造时有意不填
    internal SessionEvent(string type, long seq, long time, bool ignorable, SurfaceOp? surfaceOp,
        IReadOnlyList<long>? sourceEventSeqs, ReadOnlyMemory<byte> rawRecord)
#pragma warning restore CS8618
    {
        Type = type;
        Seq = seq;
        Time = time;
        Ignorable = ignorable;
        SurfaceOp = surfaceOp;
        SourceEventSeqs = sourceEventSeqs;
        _rawRecord = rawRecord;
    }

    /**
     * **不持有明文**的信封: 序号/类型/时刻现成, 负载等真正访问时由 `source` 按序号取回。
     *
     * 全量打开走这条: 一百万条事件因此不把整份解压后的明文一起留在内存里(明文占常驻内存的大头),
     * 代价是访问一条老事件的负载要解压它所在的那一帧 —— 而打开会话时会被访问的只有视口里几十条。
     */
    [SetsRequiredMembers]
#pragma warning disable CS8618 // Data 由 getter 从 source 取回
    internal SessionEvent(string type, long seq, long time, bool ignorable, SurfaceOp? surfaceOp,
        IReadOnlyList<long>? sourceEventSeqs, ISessionEventSource source)
#pragma warning restore CS8618
    {
        Type = type;
        Seq = seq;
        Time = time;
        Ignorable = ignorable;
        SurfaceOp = surfaceOp;
        SourceEventSeqs = sourceEventSeqs;
        _lazy = source;
    }

    /**
     * **只读信封**的构造入口: 序号立刻可用(索引里就有), 类型/时刻/负载留到第一次真正用到时才解。
     *
     * 用于"百万条事件从头扫到尾"这类动作: 扫的时候只取序号, 一条负载都不解, 于是耗时从"整段解码"
     * 降到"查表"; 只有视口里真正要渲染的那几条才会解出负载。解出来的负载由 `resolve` 自己缓存。
     */
[SetsRequiredMembers]
#pragma warning disable CS8618 // Type/Time/Data 由延迟来源提供
    internal SessionEvent(long seq, Func<SessionEvent> resolve)
#pragma warning restore CS8618
    {
        Seq = seq;
        _lazy = resolve;
    }

    /**
     * **只读信封**的构造入口: 序号/类型/时刻马上可用(它们就在索引里), 负载仍等真正访问时才解。
     *
     * 类型与时刻也从信封填进来, 于是"按类型筛一遍历史"这种动作不必为每条事件解一帧 ——
     * 否则每问一次 `Type` 都是解压 + 解码那一帧。
     */
    [SetsRequiredMembers]
#pragma warning disable CS8618 // Data 由延迟来源提供
    internal SessionEvent(long seq, string type, long time, Func<SessionEvent> resolve)
#pragma warning restore CS8618
    {
        Seq = seq;
        _type = type;
        _time = time;
        _lazy = resolve;
    }

    private SessionEvent Resolved => _resolved ??= ((Func<SessionEvent>)_lazy!)();

    /** 只读信封事件的构造入口: 序号立刻可用, 类型/时刻/负载第一次用到时才由 `resolve` 解出。 */
    public static SessionEvent Deferred(long seq, Func<SessionEvent> resolve) => new(seq, resolve);

    /** 带信封信息的只读事件: 序号/类型/时刻立即可用, 只有负载要等 `resolve`。 */
    public static SessionEvent Deferred(long seq, string type, long time, Func<SessionEvent> resolve)
        => new(seq, type, time, resolve);

    /** 事件类型。只读信封时由延迟来源解出(第一次访问才解)。 */
    public required string Type
    {
        get => _type ?? Resolved.Type;
        init => _type = value;
    }

    /** 序号: 索引里直接就有, 不触发任何解码。 */
    public required long Seq { get; init; }

    /** 时刻(Unix 毫秒)。只读信封时由延迟来源解出。 */
    public required long Time
    {
        get => _time ?? Resolved.Time;
        init => _time = value;
    }

    /**
     * 负载。打开会话时它是惰性的: 切窗与折叠只用得到信封, 把百万条事件的 payload 全物化是白花的。
     */
    public required SessionEventPayload Data
    {
        get
        {
            if (_data is { } cached)
                return cached;
            // 延迟信封解出来的是**整条事件**: 留住它, 类型与时刻也在这里面。
            // 只取走负载就把 `_lazy` 置空, 之后读 `Time`/`Type` 会拿到一个已经清空的来源(空引用)。
            if (_lazy is Func<SessionEvent>)
                return _data = Resolved.Data;
            var payload = ResolvePayload();
            // 解出来就不再压着原始记录: 否则整帧数组会被单条消息一直吊着。
            _rawRecord = default;
            _lazy = null;
            return _data = payload;
        }
        init => _data = value;
    }

    private SessionEventPayload ResolvePayload()
    {
        if (_lazy is Func<SessionEvent> resolve)
            return resolve().Data;
        if (_lazy is ISessionEventSource source)
            return source.ReadPayload(Seq);
        // 信封在构造这条事件时已经解过了(见 ChunkRows.ParseEnvelope), 这里缺的只有 data:
        // 再走一遍完整反序列化会把同一份记录的信封重扫一遍、还白建一个丢掉就没人用的 SessionEvent ——
        // 百万条事件就是白付一倍。
        return SessionEventCodec.DecodeDataOnly(_rawRecord, Type);
    }

    public bool Ignorable { get; init; }
    public SurfaceOp? SurfaceOp { get; init; }
    public IReadOnlyList<long>? SourceEventSeqs { get; init; }

    /** 这条事件引用的原始记录字节数; 不持有明文时为 0。页缓存按它估占用。 */
    internal int RecordLength => _rawRecord.Length;

    /**
     * 这条事件的负载从哪儿来(供测试与诊断): `materialized` = 已经解出来了,
     * `readback` = 按序号回读(不占明文), `record` = 持有记录切片(占明文), `deferred` = 按需解整条事件。
     */
    internal string PayloadSourceKind => _data is not null
        ? "materialized"
        : _lazy switch
        {
            ISessionEventSource => "readback",
            Func<SessionEvent> => "deferred",
            _ => _rawRecord.IsEmpty ? "none" : "record",
        };

    public bool IsSurfaceEligible => SessionEventTypes.SurfaceEligible.Contains(Type);

    /**
     * 这条事件的负载是不是 `T`: **先比 `Type` 再取 `Data`**。
     *
     * 负载惰性回读时, `sessionEvent.Data is TPayload` 会为每条事件解一次压+解一次码;
     * 真实语料里九成以上是 `safety/decision`, 沿百万条扫一遍就是几十秒(打开会话因此慢几十秒)。
     * 用这个判据的调用方不必自己记住"先看类型"这件事。
     */
    public bool Is<T>(out T payload) where T : SessionEventPayload
    {
        payload = null!;
        if (SessionEventCodec.TypeNameOf<T>() is { } name && Type != name)
            return false;
        if (Data is not T typed)
            return false;
        payload = typed;
        return true;
    }

    /** `Is<T>` 的丢弃式写法: 只关心是不是。 */
    public bool Is<T>() where T : SessionEventPayload => Is<T>(out _);

    /**
     * 记录生成的相等性会比较所有字段, 包括惰性负载的缓存状态 —— 那样"同一条记录, 一条已物化一条没有"就不相等了。
     * 相等性只认信封与已解出的负载。
     */
    public bool Equals(SessionEvent? other)
        => other is not null
            && Type == other.Type
            && Seq == other.Seq
            && Time == other.Time
            && Ignorable == other.Ignorable
            && Equals(SurfaceOp, other.SurfaceOp)
            && (SourceEventSeqs ?? []).SequenceEqual(other.SourceEventSeqs ?? [])
            && Equals(Data, other.Data);

    public override int GetHashCode() => HashCode.Combine(Type, Seq, Time, Ignorable);
}

public static class SessionEventCodec
{
    private readonly record struct Registration(
        Func<JsonElement, JsonSerializerOptions, SessionEventPayload> Reader,
        Action<SessionEventPayload, Utf8JsonWriter, JsonSerializerOptions> Writer,
        bool Ignorable);

    private static readonly ConcurrentDictionary<string, Registration> Registrations = new(StringComparer.Ordinal);

    /** 负载类型 -> 事件类型名: 让"这条事件的负载是不是 T"能先比 Type 再取 Data(见 `SessionEvent.Is`)。 */
    private static readonly ConcurrentDictionary<Type, string> _typeByPayload = new();

    /** ref struct 不能作为泛型实参, 所以这里用专门的委托类型而不是 Action<...>。 */
    private delegate SessionEventPayload PayloadReader(ref Utf8JsonReader reader, JsonSerializerOptions options);

    /**
     * 类型 -> 直接从 reader 读 payload 的分支。
     * data 的结构由 type 决定, 所以只能先读到 type; 而"读完 type 再把 data 建成 JsonElement 再去反序列化"
     * 等于把同一段数据解析两遍 —— 这条表让常见类型只解析一遍。
     * 注册表之外的(含插件自定义与旧版本未知类型)仍走 JsonElement 路径。
     */
    private static readonly ConcurrentDictionary<string, PayloadReader> Readers = new(StringComparer.Ordinal);

    /** 注册表里每个类型标签的 UTF-8 字节与规范实例: 逐行判断类型、逐条取类型名都不必分配。 */
    private readonly record struct TypeTag(byte[] Utf8, string Text);

    private static volatile TypeTag[] _tags = [];

    static SessionEventCodec()
    {
        Register<TurnStartPayload>(SessionEventTypes.TurnStart);
        Register<TurnEndPayload>(SessionEventTypes.TurnEnd);
        Register<StepStartPayload>(SessionEventTypes.StepStart);
        Register<StepEndPayload>(SessionEventTypes.StepEnd);
        Register<AssistantChunkPayload>(SessionEventTypes.AssistantChunk);
        Register<AssistantAttemptPayload>(SessionEventTypes.AssistantAttempt, ignorable: true);
        Register<AssistantMessagePayload>(SessionEventTypes.AssistantMessage);
        Register<SessionLogDeliveryAcceptedPayload>(SessionEventTypes.SessionLogDeliveryAccepted, ignorable: true);
        Register<ToolCallPayload>(SessionEventTypes.ToolCall);
        Register<ToolResultPayload>(SessionEventTypes.ToolResult);
        // 未知该类型的旧版本跳过它即可(不隐藏任何工具), 所以可以标注 ignorable。
        Register<ToolDisclosedPayload>(SessionEventTypes.ToolDisclosed, ignorable: true);
        Register<FileChangedPayload>(SessionEventTypes.FileChanged, ignorable: true);
        Register<SettingsMutationAuditPayload>(SettingsMutationAuditPayload.EventType);
        Register<SafetyDecisionAuditPayload>(SafetyDecisionAuditPayload.EventType, ignorable: true);
        Register<RequestHeaderPayload>(SessionEventTypes.RequestHeader);
        Register<SystemMessagePayload>(SessionEventTypes.SystemMessage);
        Register<DeveloperMessagePayload>(SessionEventTypes.DeveloperMessage);
        Register<RequestContextPayload>(SessionEventTypes.RequestContext);
        Register<SessionEndSeedPayload>(SessionEventTypes.SessionEndSeed);
        // 回退不进 ignorable: 旧版本跳过它就会把已经回退的内容继续当上下文发给模型。
        Register<SessionRevertPayload>(SessionEventTypes.SessionRevert);
        Register<ImageOffloadPayload>(SessionEventTypes.ImageOffload);
        Register<InboxSplicePayload>(SessionEventTypes.AgentInboxSpliced);
        Register<AgentEnvelopePayload>(SessionEventTypes.AgentEnvelope, ignorable: true);
        Register<WorkingDirectoryChangedPayload>(SessionEventTypes.WorkingDirectoryChange);
        Register<UserMessagePayload>(SessionEventTypes.UserMessage,
            (element, options) => new UserMessagePayload(
                DshJson.Deserialize<UserMessage>(element)
                ?? throw new JsonException("user/message payload is not a user message")),
            (payload, writer, options) => DshJson.Serialize(writer, payload.Message));
    }

    /** 常见 payload 既能从 reader 直接读, 也保留 JsonElement 路径给未知/插件类型。 */
    public static void Register<T>(string type, bool ignorable = false) where T : SessionEventPayload
    {
        Register<T>(type,
            (element, options) => DshJson.Deserialize<T>(element)
                ?? throw new JsonException($"invalid \"{type}\" payload"),
            static (payload, writer, options) => DshJson.Serialize(writer, payload),
            ignorable);
        // payload 类型由 DshJson 的全局解析器提供; 传入的 options 只覆盖会话外壳那几个类型。
        Readers[type] = static (ref Utf8JsonReader reader, JsonSerializerOptions _) =>
            JsonSerializer.Deserialize(ref reader, DshJson.Info<T>())
                ?? throw new JsonException("invalid session payload");
        RefreshTags();
    }

    /**
     * ignorable: 该类型的事件写盘时带 `ignorable:true`, 不认识该类型的版本读到时跳过它而不是拒开整份日志。
     * 只适用于不进入模型上下文、不改变折叠语义的事件; surface 事件被跳过会让旧版本拼出不同的上下文, 因此不允许。
     */
    public static void Register<T>(
        string type,
        Func<JsonElement, JsonSerializerOptions, T> reader,
        Action<T, Utf8JsonWriter, JsonSerializerOptions> writer,
        bool ignorable = false) where T : SessionEventPayload
    {
        if (ignorable && SessionEventTypes.SurfaceEligible.Contains(type))
            throw new ArgumentException($"surface event type \"{type}\" cannot be registered as ignorable", nameof(ignorable));
        Registrations[type] = new Registration(
            reader,
            (payload, w, options) => writer((T)payload, w, options),
            ignorable);
        _typeByPayload[typeof(T)] = type;
        RefreshTags();
    }

    private static void RefreshTags()
        => _tags = [.. Registrations.Keys.Select(type => new TypeTag(Encoding.UTF8.GetBytes(type), type))];

    public static bool IsRegistered(string type) => Registrations.ContainsKey(type);

    /** 已知类型判定不分配: 逐行解析时每行都会问一次, 为它解码一个 string 是纯开销。 */
    public static bool IsRegisteredUtf8(ReadOnlySpan<byte> utf8Type)
    {
        foreach (var tag in _tags)
            if (utf8Type.SequenceEqual(tag.Utf8))
                return true;
        // 快照里没有: 可能是真的不认识的类型, 也可能只是刚注册还没进快照, 退回按 string 查。
        return Registrations.ContainsKey(Encoding.UTF8.GetString(utf8Type));
    }

    /**
     * 已知类型的规范实例: 逐条记录都带着 type, 为它解出一个新 string 会让百万条日志多出百万份同样的字符串。
     * 注册表之外的(插件自定义与未知类型)照旧为新类型解一个 string。
     */
    public static string TypeNameOf(ReadOnlySpan<byte> utf8Type)
    {
        foreach (var tag in _tags)
            if (utf8Type.SequenceEqual(tag.Utf8))
                return tag.Text;
        return Encoding.UTF8.GetString(utf8Type);
    }

    public static bool IsIgnorable(string type) => Registrations.TryGetValue(type, out var registration) && registration.Ignorable;

    /**
     * 负载类型对应的规范事件类型名(注册表反查)。
     *
     * 用来把"这条事件的负载是不是 T"写成**先比 Type、再取 Data**: 负载是惰性回读的,
     * 对一条 `safety/decision` 取 `Data` 就是解一次压+解一次码, 沿百万条事件扫一遍要几十秒。
     */
    public static string? TypeNameOf<T>() where T : SessionEventPayload
        => _typeByPayload.GetValueOrDefault(typeof(T));

    /**
     * 直接从 reader 读 data。返回 false 表示这个类型没有直读分支(插件自定义类型等), 调用方需退回 JsonElement 路径。
     * reader 必须正停在 data 的值起始处。
     */
    public static bool TryReadDirectly(string type, ref Utf8JsonReader reader, JsonSerializerOptions options, out SessionEventPayload payload)
    {
        if (Readers.TryGetValue(type, out var read))
        {
            payload = read(ref reader, options);
            return true;
        }
        payload = null!;
        return false;
    }

    /**
     * 只解一条记录里的 `data`, 信封字段一个都不碰(调用方刚解过、不需要再来一遍)。
     *
     * 注册表里的类型走直读分支; 未知类型退回"建 JsonElement 再按不透明记录收下"。
     */
    internal static SessionEventPayload DecodeDataOnly(ReadOnlyMemory<byte> record, string type)
    {
        if (record.IsEmpty)
            throw new JsonException("session event has no payload source");
        var reader = new Utf8JsonReader(record.Span);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("session event must be an object");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (!reader.ValueTextEquals("data"))
            {
                reader.Read();
                reader.Skip();
                continue;
            }
            reader.Read();
            if (TryReadDirectly(type, ref reader, DshJson.Options, out var direct))
                return direct;
            return ReadPayload(type, JsonElement.ParseValue(ref reader), false, DshJson.Options);
        }
        throw new JsonException("session event has no data");
    }

    public static SessionEventPayload ReadPayload(string type, JsonElement data, bool ignorable, JsonSerializerOptions options)
    {
        if (Registrations.TryGetValue(type, out var registration))
            return registration.Reader(data, options);
        // 本 harness 不认识的类型一律按**不透明记录**保留, 不再按 ignorable 标记决定读不读得下来:
        // 丢掉它们会逼着读侧重排序号, 而序号一重排, sourceEventSeqs 与 surfaceOp.start 指向的节点就全错位
        // (会让尾窗一路退到文件开头, resume 慢一个数量级)。原样保留则序号与指向关系都成立。
        _ = ignorable;
        return new UnknownSessionEventPayload(type, data.Clone());
    }

    public static void WritePayload(SessionEventPayload payload, Utf8JsonWriter writer, JsonSerializerOptions options)
    {
        if (payload is UnknownSessionEventPayload unknown)
        {
            unknown.Raw.WriteTo(writer);
            return;
        }
        if (!Registrations.TryGetValue(payload.Type, out var registration))
            throw new JsonException($"no session payload writer registered for \"{payload.Type}\"");
        registration.Writer(payload, writer, options);
    }
}

public sealed class SessionEventJsonConverter : JsonConverter<SessionEvent>
{
    public override SessionEvent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("session event must be an object");
        string? type = null;
        long seq = -1;
        long time = 0;
        var ignorable = false;
        JsonElement data = default;
        var hasData = false;
        SessionEventPayload? payload = null;
        var hasPayload = false;
        SurfaceOp? surfaceOp = null;
        IReadOnlyList<long>? sourceEventSeqs = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("session event has an invalid event envelope");
            if (reader.ValueTextEquals("type"))
            {
                reader.Read();
                type = reader.GetString();
                continue;
            }
            if (reader.ValueTextEquals("seq"))
            {
                reader.Read();
                seq = reader.GetInt64();
                continue;
            }
            if (reader.ValueTextEquals("time"))
            {
                reader.Read();
                time = reader.GetInt64();
                continue;
            }
            if (reader.ValueTextEquals("ignorable"))
            {
                reader.Read();
                ignorable = reader.GetBoolean();
                continue;
            }
            if (reader.ValueTextEquals("surfaceOp"))
            {
                reader.Read();
                surfaceOp = DshJson.Deserialize<SurfaceOp>(JsonElement.ParseValue(ref reader));
                continue;
            }
            if (reader.ValueTextEquals("sourceEventSeqs"))
            {
                reader.Read();
                // 存盘形态是区间编码([start,end] 或数字), 不是裸数组: 在这里就地展开,
                // 于是带来源列表的记录也不必先建成 JsonNode 再反序列化一遍。
                sourceEventSeqs = SeqRanges.Decode(ref reader, seq >= 0 ? seq : long.MaxValue);
                continue;
            }
            if (reader.ValueTextEquals("data"))
            {
                reader.Read();
                // type 已在前就直读, 免掉"建 JsonElement 再反序列化"的第二遍解析;
                // data 排在 type 之前(旧日志或手写 JSON 都可能这样)时无法分派, 只能先留住。
                if (type is not null && SessionEventCodec.TryReadDirectly(type, ref reader, options, out var direct))
                {
                    payload = direct;
                    hasPayload = true;
                }
                else
                {
                    data = JsonElement.ParseValue(ref reader);
                    hasData = true;
                }
                continue;
            }
            throw new JsonException("session event has an invalid event envelope");
        }
        if (type is null)
            throw new JsonException("session event missing type");
        if (type == "request/header-delta")
            throw new JsonException("session event uses unsupported legacy request/header-delta format");
        if (seq < 0 || (!hasPayload && !hasData))
            throw new JsonException("session event has an invalid event envelope");
        payload ??= SessionEventCodec.ReadPayload(type, data, ignorable, options);
        if (type == SessionEventTypes.RequestHeader
            && payload is RequestHeaderPayload { Reason: "fallback" })
        {
            throw new JsonException("session event uses unsupported legacy request/header reason \"fallback\"");
        }
        return new SessionEvent
        {
            Type = type,
            Seq = seq,
            Time = time,
            Data = payload,
            Ignorable = ignorable,
            SurfaceOp = surfaceOp,
            SourceEventSeqs = sourceEventSeqs,
        };
    }

    public override void Write(Utf8JsonWriter writer, SessionEvent value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("type", value.Type);
        writer.WriteNumber("seq", value.Seq);
        writer.WriteNumber("time", value.Time);
        writer.WritePropertyName("data");
        SessionEventCodec.WritePayload(value.Data, writer, options);
        if (value.Ignorable)
            writer.WriteBoolean("ignorable", true);
        if (value.SurfaceOp is { } surfaceOp)
        {
            writer.WritePropertyName("surfaceOp");
            DshJson.Serialize(writer, surfaceOp);
        }
        if (value.SourceEventSeqs is { } sourceEventSeqs)
        {
            writer.WritePropertyName("sourceEventSeqs");
            DshJson.Serialize(writer, sourceEventSeqs);
        }
        writer.WriteEndObject();
    }
}
