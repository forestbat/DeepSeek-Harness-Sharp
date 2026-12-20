using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Persistence;

namespace Dsh.Gui.Services;

/** 已完成回合的不可变投影块: 只含本回合范围新产生的消息、轨迹、diff 预览与交付物。 */
public sealed record ProjectionBlock
{
    public required long FirstSeq { get; init; }

    public required long EndSeq { get; init; }

    public required IReadOnlyList<MessageSnapshot> Messages { get; init; }

    public required IReadOnlyList<TraceSnapshot> Trace { get; init; }

    public required IReadOnlyList<DiffCardSnapshot> Diffs { get; init; }

    public required IReadOnlyList<DeliverablePresentationSnapshot> Deliverables { get; init; }
}

/** 活跃尾部: 覆盖 `[BlocksEndSeq, NextSeq)` 的未完成回合内容与全部当下状态。 */
public sealed record ProjectionTail
{
    public required long NextSeq { get; init; }

    public required bool RenderedAny { get; init; }

    public required bool IsBusy { get; init; }

    public required bool CompactionBusy { get; init; }

    public LlmHeaderSnapshot? RequestHeader { get; init; }

    public required IReadOnlyList<MessageSnapshot> Messages { get; init; }

    public required IReadOnlyList<TraceSnapshot> Trace { get; init; }

    public required IReadOnlyList<long> LastUserMessageSeqs { get; init; }

    public required IReadOnlyList<PendingToolSnapshot> PendingToolCalls { get; init; }

    public required TokenStatsSnapshot Tokens { get; init; }

    public required IReadOnlyList<DeliverablePresentationSnapshot> Deliverables { get; init; }

    public required IReadOnlyList<DiffCardSnapshot> Diffs { get; init; }

    public int DisplayTurn { get; init; }

    public int CurrentDisplayTurn { get; init; }

    public IReadOnlyList<QueuedUserSnapshot> Queued { get; init; } = [];
}

/** 一条消息的可变界面状态; 索引是投影消息列表里的全局序号。 */
public sealed record MessageUiState(int Index, bool IsExpanded, bool IsDiffExpanded, int Feedback);

/** 与投影正文分开保存的小型界面状态旁车。 */
public sealed record ProjectionUiState
{
    public required IReadOnlyList<MessageUiState> States { get; init; }
}

/** 一次增量保存: 已完成回合新增块(可为空) + 覆盖新尾部与全局状态 + 全部消息的界面状态。 */
public sealed record ProjectionSaveRequest
{
    public required long NextSeq { get; init; }

    public required bool Contiguous { get; init; }

    public required long TotalEvents { get; init; }

    public required long LogLength { get; init; }

    public long? LastEventTime { get; init; }

    public string? LastEventType { get; init; }

    /** 本次保存完成后的块覆盖边界, 也是尾部消息的起点。 */
    public required long BlocksEndSeq { get; init; }

    public ProjectionBlock? NewBlock { get; init; }

    public required ProjectionTail Tail { get; init; }

    public required ProjectionUiState UiState { get; init; }
}

public readonly record struct ProjectionSaveResult(long BlocksEndSeq);

internal sealed record ProjectionBlockEntry(long FirstSeq, long EndSeq, int MessageCount, long Bytes, string Sha256);

internal sealed record ProjectionManifest
{
    public required int FormatVersion { get; init; }

    public required long NextSeq { get; init; }

    public required bool Contiguous { get; init; }

    public required long TotalEvents { get; init; }

    public required long LogLength { get; init; }

    public long? LastEventTime { get; init; }

    public string? LastEventType { get; init; }

    public required long BlocksEndSeq { get; init; }

    public required IReadOnlyList<ProjectionBlockEntry> Blocks { get; init; }

    public required long TailBytes { get; init; }

    public required string TailSha256 { get; init; }

    public required long UiBytes { get; init; }

    public required string UiSha256 { get; init; }
}

/** 分块文件的编解码: 块、尾部与 UI 旁车各用自己的魔数和版本, 清单用独立 JSON。 */
internal static class ProjectionChunkCodec
{
    public const int ManifestVersion = 1;
    private const int ChunkVersion = 1;
    private const int HeaderBytes = 8 + sizeof(int);
    private static readonly byte[] BlockMagic = "DSHPROJB"u8.ToArray();
    private static readonly byte[] TailMagic = "DSHPROJT"u8.ToArray();
    private static readonly byte[] UiMagic = "DSHPROJU"u8.ToArray();
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private static readonly JsonSerializerOptions ManifestOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static byte[] EncodeManifest(ProjectionManifest manifest)
        => JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestOptions);

    public static ProjectionManifest? DecodeManifest(byte[] bytes)
        => JsonSerializer.Deserialize<ProjectionManifest>(bytes, ManifestOptions) is { } manifest
            && manifest.FormatVersion == ManifestVersion ? manifest : null;

    public static byte[] EncodeBlock(ProjectionBlock block, CancellationToken cancellationToken)
        => Encode(BlockMagic, block, cancellationToken);

    public static ProjectionBlock? DecodeBlock(byte[] bytes)
        => Decode<ProjectionBlock>(bytes, BlockMagic);

    public static byte[] EncodeTail(ProjectionTail tail, CancellationToken cancellationToken)
        => Encode(TailMagic, tail, cancellationToken);

    public static ProjectionTail? DecodeTail(byte[] bytes)
        => Decode<ProjectionTail>(bytes, TailMagic);

    public static byte[] EncodeUi(ProjectionUiState ui, CancellationToken cancellationToken)
        => Encode(UiMagic, ui, cancellationToken);

    public static ProjectionUiState? DecodeUi(byte[] bytes)
        => Decode<ProjectionUiState>(bytes, UiMagic);

    private static byte[] Encode<T>(byte[] magic, T value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] json;
        using (var stream = new CancellationCheckStream(cancellationToken))
        {
            JsonSerializer.Serialize(stream, value, Options);
            json = stream.ToArray();
        }
        cancellationToken.ThrowIfCancellationRequested();
        var payload = ZstdFrames.CompressFrame(json, cancellationToken);
        var header = new byte[HeaderBytes];
        magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(magic.Length), ChunkVersion);
        return [.. header, .. payload];
    }

    /** 序列化遇到此流时每写一块检查取消, 大块编码被新请求取代时能提前停下。 */
    private sealed class CancellationCheckStream(CancellationToken cancellationToken) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            cancellationToken.ThrowIfCancellationRequested();
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            base.Write(buffer, offset, count);
        }
    }

    private static T? Decode<T>(byte[] bytes, byte[] magic) where T : class
    {
        if (bytes.Length <= HeaderBytes || !bytes.AsSpan(0, magic.Length).SequenceEqual(magic))
            return null;
        if (BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(magic.Length)) != ChunkVersion)
            return null;
        try
        {
            var json = ZstdFrames.DecompressFrame(bytes, HeaderBytes, bytes.Length - HeaderBytes, HeaderBytes);
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (Exception error) when (error is JsonException or FormatException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
