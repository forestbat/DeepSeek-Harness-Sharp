using System.Security.Cryptography;
using System.Text.Json;
using Dsh.Core;

namespace Dsh.Gui.Services;

/**
 * 投影结果的客户端磁盘缓存: 每台机器的每个会话一个目录, 内含清单、按已完成回合追加的不可变块、
 * 活跃尾部与 UI 状态旁车。命中时还原消息与轨迹, 只补缓存之后的日志增量; 版本/条数/连续性/锚点
 * 任一不符都当作未命中回退整段重放。
 *
 * 保存按会话键串行: 新请求合并为最新待写项并取消在途编码; 块只追加新回合, 尾部与 UI 旁车只有变化才写。
 */
public sealed class ProjectionCache(string root)
{
    /** 与远端会话日志目录区分开: 这是客户端派生数据, 换机器就不用再算一遍重放。 */
    public const string DirectoryName = "projection-cache";
    private const string ManifestFileName = "manifest.json";
    private const string TailFileName = "tail.bin";
    private const string UiFileName = "ui.bin";
    private const string BlocksDirectoryName = "blocks";

    private readonly Dictionary<string, SaveSlot> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _fileGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _pendingDrops = new(StringComparer.Ordinal);
    private readonly Lock _slotSync = new();

    public string Root { get; } = root;

    public static ProjectionCache ForHome(string homeRoot)
        => new(Path.Combine(homeRoot, "cache", DirectoryName));

    /** 只读清单里已覆盖到的序号(无有效缓存或待删除返回 null), 用于把表头探针与锚点探针合并成一次往返。 */
    public long? PeekNextSeq(string machine, string sessionId, string variant = "")
    {
        var directory = PathFor(machine, sessionId, variant);
        if (HasPendingDrop(directory))
            return null;
        try
        {
            return ReadManifest(directory) is { Contiguous: true, NextSeq: >= 0 } manifest ? manifest.NextSeq : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /** 读一份可能命中的缓存: 清单、块、尾部与 UI 旁车任一处损坏, 或者它记的东西已经超出日志(条数不符)都返回 null。 */
    public ProjectionSnapshot? TryLoad(string machine, string sessionId, long totalEvents, string variant = "")
    {
        var directory = PathFor(machine, sessionId, variant);
        if (HasPendingDrop(directory))
            return null;
        try
        {
            if (!File.Exists(Path.Combine(directory, ManifestFileName)))
                return null;
            return ReadSnapshot(directory, totalEvents);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException
            or InvalidOperationException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /**
     * 锚点校验: 缓存写下的最后一条事件, 现在还是不是同一条?
     * 调用方把当前日志里 `NextSeq - 1` 那条事件取来比对; 对不上就当作没命中。
     */
    public static bool AnchorMatches(ProjectionSnapshot snapshot, SessionEvent? anchor)
    {
        if (snapshot.NextSeq == 0)
            return true;
        if (anchor is null || anchor.Seq != snapshot.NextSeq - 1)
            return false;
        if (snapshot.LastEventTime is { } time && anchor.Time != time)
            return false;
        return snapshot.LastEventType is not { Length: > 0 } type || string.Equals(anchor.Type, type, StringComparison.Ordinal);
    }

    /** 提交一次增量保存: 同会话的并发请求由协调器合并, 只有最新修订能结束本轮写入。 */
    public Task<ProjectionSaveResult> SaveAsync(
        string machine, string sessionId, ProjectionSaveRequest request, CancellationToken cancellationToken = default, string variant = "")
    {
        ArgumentNullException.ThrowIfNull(request);
        var directory = PathFor(machine, sessionId, variant);
        SaveSlot slot;
        lock (_slotSync)
        {
            if (!_slots.TryGetValue(directory, out slot!))
            {
                slot = new SaveSlot(this, directory);
                _slots[directory] = slot;
            }
        }
        return slot.Enqueue(request, cancellationToken);
    }

    /** 日志被回退/重写或投影失效时取消在途保存并异步删掉整个会话缓存目录; 调用线程只等待取消与标记登记。 */
    public void Drop(string machine, string sessionId, string variant = "")
    {
        var directory = PathFor(machine, sessionId, variant);
        var gate = GateFor(directory);
        SaveSlot? slot;
        Task cleanup;
        lock (_slotSync)
        {
            _slots.Remove(directory, out slot);
            _pendingDrops.TryGetValue(directory, out var previous);
            slot?.Cancel();
            cleanup = Task.Run(() =>
            {
                if (previous is not null)
                {
                    try
                    {
                        previous.GetAwaiter().GetResult();
                    }
                    catch (Exception)
                    {
                    }
                }
                gate.Wait();
                try
                {
                    DeleteDirectory(directory);
                }
                finally
                {
                    gate.Release();
                }
            });
            _pendingDrops[directory] = cleanup;
        }
        _ = cleanup.ContinueWith(_ =>
        {
            lock (_slotSync)
            {
                if (_pendingDrops.TryGetValue(directory, out var latest) && ReferenceEquals(latest, cleanup))
                    _pendingDrops.Remove(directory);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private bool HasPendingDrop(string directory)
    {
        lock (_slotSync)
            return _pendingDrops.TryGetValue(directory, out var pending) && !pending.IsCompleted;
    }

    private void WaitForPendingDrop(string directory)
    {
        Task? pending;
        lock (_slotSync)
            _pendingDrops.TryGetValue(directory, out pending);
        if (pending is not null)
        {
            try
            {
                pending.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }
        }
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            var oldFile = $"{directory}.projection";
            if (File.Exists(oldFile))
                File.Delete(oldFile);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    /** 每个会话缓存目录一把提交闸: 不同会话的写盘与删除互不等待。 */
    private SemaphoreSlim GateFor(string directory)
    {
        lock (_slotSync)
        {
            if (!_fileGates.TryGetValue(directory, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _fileGates[directory] = gate;
            }
            return gate;
        }
    }

    public string PathFor(string machine, string sessionId, string variant = "")
        => Path.Combine(Root, SafeSegment(machine), SafeSegment(variant.Length == 0 ? sessionId : $"{sessionId}.{variant}"));

    /**
     * 清单里的字节数只是"取增量时从哪个字节往后读"的提示, 不是新鲜度判据。
     *
     * 宿主会合并碎帧重写整份日志的字节布局(见 DatabaseSessionPersistence 的后台收拾): 事件一条不多一条不少,
     * 字节数却会变小 —— 拿它判"日志变短就是回退了"会把一份完好的缓存判死在活跃会话上(每次重开整段重放)。
     * 前缀还作不作数由事件总数与末事件锚点决定(见 AnchorMatches); 字节对不上时增量退回按序号取。
     */
    private ProjectionSnapshot? ReadSnapshot(string directory, long totalEvents)
    {
        var manifest = ReadManifest(directory);
        if (manifest is null || manifest.FormatVersion != ProjectionChunkCodec.ManifestVersion)
            return null;
        if (!manifest.Contiguous || manifest.NextSeq < 0 || manifest.NextSeq > totalEvents
            || manifest.TotalEvents < 0 || manifest.TotalEvents > totalEvents
            || manifest.LogLength < 0
            || manifest.BlocksEndSeq < 0 || manifest.BlocksEndSeq > manifest.NextSeq)
            return null;
        var messages = new List<MessageSnapshot>();
        var trace = new List<TraceSnapshot>();
        var diffs = new List<DiffCardSnapshot>();
        var deliverables = new List<DeliverablePresentationSnapshot>();
        var cursor = 0L;
        foreach (var entry in manifest.Blocks)
        {
            if (entry.FirstSeq != cursor || entry.EndSeq <= entry.FirstSeq || entry.EndSeq > manifest.BlocksEndSeq)
                return null;
            cursor = entry.EndSeq;
        }
        if (cursor != manifest.BlocksEndSeq)
            return null;
        var decodedBlocks = new ProjectionBlock?[manifest.Blocks.Count];
        var failed = new int[1];
        void DecodeBlockAt(int index)
        {
            var entry = manifest.Blocks[index];
            try
            {
                if (ReadVerified(Path.Combine(directory, BlocksDirectoryName, BlockFileName(entry.FirstSeq, entry.EndSeq)),
                        entry.Bytes, entry.Sha256) is not { } blockBytes)
                {
                    Interlocked.Exchange(ref failed[0], 1);
                    return;
                }
                if (ProjectionChunkCodec.DecodeBlock(blockBytes) is not { } block
                    || block.FirstSeq != entry.FirstSeq || block.EndSeq != entry.EndSeq
                    || block.Messages.Count != entry.MessageCount)
                {
                    Interlocked.Exchange(ref failed[0], 1);
                    return;
                }
                decodedBlocks[index] = block;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Interlocked.Exchange(ref failed[0], 1);
            }
        }
        if (manifest.Blocks.Count > 1)
        {
            Parallel.For(0, manifest.Blocks.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, manifest.Blocks.Count) },
                DecodeBlockAt);
        }
        else if (manifest.Blocks.Count == 1)
        {
            DecodeBlockAt(0);
        }
        if (Volatile.Read(ref failed[0]) != 0)
            return null;
        foreach (var block in decodedBlocks)
        {
            if (block is null || !AppendBlock(block, messages, trace, diffs, deliverables))
                return null;
        }
        if (ReadVerified(Path.Combine(directory, TailFileName), manifest.TailBytes, manifest.TailSha256) is not { } tailBytes
            || ProjectionChunkCodec.DecodeTail(tailBytes) is not { } tail || tail.NextSeq != manifest.NextSeq)
            return null;
        if (!AppendTail(tail, messages, trace, diffs, deliverables))
            return null;
        if (trace.Any(item => item.Message is { } index && (index < 0 || index >= messages.Count)))
            return null;
        if (tail.PendingToolCalls.Any(pending => pending.Message < 0 || pending.Message >= messages.Count))
            return null;
        if (ReadVerified(Path.Combine(directory, UiFileName), manifest.UiBytes, manifest.UiSha256) is not { } uiBytes
            || ProjectionChunkCodec.DecodeUi(uiBytes) is not { } ui)
            return null;
        if (!ApplyUiState(ui, messages))
            return null;
        return new ProjectionSnapshot
        {
            FormatVersion = ProjectionSnapshot.CurrentFormatVersion,
            NextSeq = manifest.NextSeq,
            BlocksEndSeq = manifest.BlocksEndSeq,
            Contiguous = manifest.Contiguous,
            TotalEvents = manifest.TotalEvents,
            LogLength = manifest.LogLength,
            LastEventTime = manifest.LastEventTime,
            LastEventType = manifest.LastEventType,
            RenderedAny = tail.RenderedAny,
            IsBusy = tail.IsBusy,
            CompactionBusy = tail.CompactionBusy,
            RequestHeader = tail.RequestHeader,
            Messages = messages,
            Trace = trace,
            LastUserMessageSeqs = tail.LastUserMessageSeqs,
            PendingToolCalls = tail.PendingToolCalls,
            Tokens = tail.Tokens,
            Deliverables = deliverables,
            Diffs = diffs,
            DisplayTurn = tail.DisplayTurn,
            CurrentDisplayTurn = tail.CurrentDisplayTurn,
            Queued = tail.Queued,
        };
    }

    private static bool AppendBlock(
        ProjectionBlock block,
        List<MessageSnapshot> messages,
        List<TraceSnapshot> trace,
        List<DiffCardSnapshot> diffs,
        List<DeliverablePresentationSnapshot> deliverables)
    {
        var diffBase = diffs.Count;
        foreach (var message in block.Messages)
        {
            if (message.Diff is { } diff && (diff < 0 || diff >= block.Diffs.Count))
                return false;
            var normalized = message.Diff is { } index ? message with { Diff = diffBase + index } : message;
            if ((normalized.Seq ?? normalized.RenderSeq) < block.FirstSeq || (normalized.Seq ?? normalized.RenderSeq) >= block.EndSeq)
                return false;
            messages.Add(normalized);
        }
        diffs.AddRange(block.Diffs);
        trace.AddRange(block.Trace);
        deliverables.AddRange(block.Deliverables);
        return true;
    }

    private static bool AppendTail(
        ProjectionTail tail,
        List<MessageSnapshot> messages,
        List<TraceSnapshot> trace,
        List<DiffCardSnapshot> diffs,
        List<DeliverablePresentationSnapshot> deliverables)
    {
        var diffBase = diffs.Count;
        foreach (var message in tail.Messages)
        {
            if (message.Diff is { } diff && (diff < 0 || diff >= tail.Diffs.Count))
                return false;
            var normalized = message.Diff is { } index ? message with { Diff = diffBase + index } : message;
            messages.Add(normalized);
        }
        diffs.AddRange(tail.Diffs);
        trace.AddRange(tail.Trace);
        deliverables.AddRange(tail.Deliverables);
        return true;
    }

    private static bool ApplyUiState(ProjectionUiState ui, List<MessageSnapshot> messages)
    {
        foreach (var state in ui.States)
        {
            if (state.Index < 0 || state.Index >= messages.Count)
                return false;
            messages[state.Index] = messages[state.Index] with
            {
                IsExpanded = state.IsExpanded,
                IsDiffExpanded = state.IsDiffExpanded,
                Feedback = state.Feedback,
            };
        }
        return true;
    }

    private static byte[]? ReadVerified(string path, long expectedBytes, string expectedSha256)
    {
        if (!File.Exists(path))
            return null;
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != expectedBytes || !string.Equals(Hash(bytes), expectedSha256, StringComparison.OrdinalIgnoreCase))
            return null;
        return bytes;
    }

    private ProjectionManifest? ReadManifest(string directory)
    {
        var path = Path.Combine(directory, ManifestFileName);
        if (!File.Exists(path))
            return null;
        try
        {
            return ProjectionChunkCodec.DecodeManifest(File.ReadAllBytes(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private ProjectionSaveResult SaveCore(string directory, ProjectionSaveRequest request, CancellationToken cancellationToken)
    {
        WaitForPendingDrop(directory);
        cancellationToken.ThrowIfCancellationRequested();
        var existing = ReadManifest(directory);
        if (!request.Contiguous)
            return new ProjectionSaveResult(existing?.BlocksEndSeq ?? 0);
        if (existing is null && request.NewBlock is { FirstSeq: not 0 })
            return new ProjectionSaveResult(0);
        if (existing is null && request.NewBlock is null && request.BlocksEndSeq != 0)
            return new ProjectionSaveResult(0);
        var existingBlocksEnd = existing?.BlocksEndSeq ?? 0;
        if (existing is not null && request.NextSeq < existing.NextSeq)
            return new ProjectionSaveResult(existing.BlocksEndSeq);
        ProjectionBlock? newBlock = request.NewBlock;
        var kept = existing?.Blocks.ToList() ?? [];
        if (newBlock is not null)
        {
            // 新块与已存区间重叠时只取它新的那一段(客户端重发整块时, 已存的部分不重写)。
            var trimmed = TrimBlock(newBlock, existingBlocksEnd);
            if (trimmed is null)
                newBlock = null;
            else if (kept.Count == 0 || kept[^1].EndSeq == trimmed.FirstSeq)
                newBlock = trimmed;
            else
                return new ProjectionSaveResult(existing?.BlocksEndSeq ?? 0);
        }
        if (existing is not null && newBlock is null && request.BlocksEndSeq > existingBlocksEnd)
            return new ProjectionSaveResult(existing.BlocksEndSeq);
        var blocksEnd = existingBlocksEnd;
        if (newBlock is not null)
            blocksEnd = newBlock.EndSeq;
        else if (kept.Count > 0)
            blocksEnd = kept[^1].EndSeq;
        if (blocksEnd > request.NextSeq)
            return new ProjectionSaveResult(existing?.BlocksEndSeq ?? 0);
        var tail = TrimTail(request.Tail, blocksEnd);
        if (tail.NextSeq != request.NextSeq)
            return new ProjectionSaveResult(existing?.BlocksEndSeq ?? 0);
        // 清单里的消息条数必须与界面状态一一对应(界面状态是按消息下标存的): 对不上就不写,
        // 写下去就是一份永远命不中的缓存 —— 每次打开都整段重放, 界面上一直"落后 N 条"。
        var captured = kept.Sum(entry => (long)entry.MessageCount) + (newBlock?.Messages.Count ?? 0) + tail.Messages.Count;
        if (captured != request.UiState.States.Count && request.NewBlock is { FirstSeq: 0 } recapture)
        {
            // 已存的块与这一次投影对不上(同一段折成了别的消息条数, 或者多了一条落在已存区间里的消息):
            // 旧块整段作废, 用这一次的整块重铺 —— 只追加的话, 这个差会一直留在清单里。
            kept = [];
            newBlock = recapture;
            blocksEnd = recapture.EndSeq;
            tail = TrimTail(request.Tail, blocksEnd);
            if (blocksEnd > request.NextSeq || tail.NextSeq != request.NextSeq)
                return new ProjectionSaveResult(existing?.BlocksEndSeq ?? 0);
            captured = recapture.Messages.Count + tail.Messages.Count;
        }
        if (captured != request.UiState.States.Count)
            return new ProjectionSaveResult(existing?.BlocksEndSeq ?? 0);
        cancellationToken.ThrowIfCancellationRequested();
        var blockBytes = newBlock is null ? null : ProjectionChunkCodec.EncodeBlock(newBlock, cancellationToken);
        var tailBytes = ProjectionChunkCodec.EncodeTail(tail, cancellationToken);
        var uiBytes = ProjectionChunkCodec.EncodeUi(request.UiState, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var blockHash = blockBytes is null ? null : Hash(blockBytes);
        var tailHash = Hash(tailBytes);
        var uiHash = Hash(uiBytes);
        var gate = GateFor(directory);
        gate.Wait();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var blocks = kept;
            if (newBlock is not null && blockBytes is not null && blockHash is not null)
                blocks.Add(new ProjectionBlockEntry(newBlock.FirstSeq, newBlock.EndSeq, newBlock.Messages.Count, blockBytes.Length, blockHash));
            var tailSame = existing is not null && existing.TailBytes == tailBytes.Length
                && string.Equals(existing.TailSha256, tailHash, StringComparison.Ordinal);
            var uiSame = existing is not null && existing.UiBytes == uiBytes.Length
                && string.Equals(existing.UiSha256, uiHash, StringComparison.Ordinal);
            var revisionSame = existing is not null && existing.NextSeq == request.NextSeq
                && existing.Contiguous == request.Contiguous && existing.TotalEvents == request.TotalEvents
                && existing.LogLength == request.LogLength && existing.LastEventTime == request.LastEventTime
                && string.Equals(existing.LastEventType, request.LastEventType, StringComparison.Ordinal)
                && existing.BlocksEndSeq == blocksEnd;
            if (existing is not null && newBlock is null && tailSame && uiSame && revisionSame)
                return new ProjectionSaveResult(existing.BlocksEndSeq);
            if (newBlock is not null && blockBytes is not null)
                WriteAtomic(Path.Combine(directory, BlocksDirectoryName, BlockFileName(newBlock.FirstSeq, newBlock.EndSeq)), blockBytes);
            if (!tailSame)
                WriteAtomic(Path.Combine(directory, TailFileName), tailBytes);
            if (!uiSame)
                WriteAtomic(Path.Combine(directory, UiFileName), uiBytes);
            var manifest = new ProjectionManifest
            {
                FormatVersion = ProjectionChunkCodec.ManifestVersion,
                NextSeq = request.NextSeq,
                Contiguous = request.Contiguous,
                TotalEvents = request.TotalEvents,
                LogLength = request.LogLength,
                LastEventTime = request.LastEventTime,
                LastEventType = request.LastEventType,
                BlocksEndSeq = blocksEnd,
                Blocks = blocks,
                TailBytes = tailBytes.Length,
                TailSha256 = tailHash,
                UiBytes = uiBytes.Length,
                UiSha256 = uiHash,
            };
            WriteAtomic(Path.Combine(directory, ManifestFileName), ProjectionChunkCodec.EncodeManifest(manifest));
            PruneBlocks(directory, blocks);
            return new ProjectionSaveResult(blocksEnd);
        }
        finally
        {
            gate.Release();
        }
    }

    /** 块被换掉的旧文件不再有用(清单里没有它): 留着只会让缓存目录一直变大。 */
    private static void PruneBlocks(string directory, IReadOnlyList<ProjectionBlockEntry> blocks)
    {
        var blocksDirectory = Path.Combine(directory, BlocksDirectoryName);
        if (!Directory.Exists(blocksDirectory))
            return;
        var alive = blocks.Select(entry => BlockFileName(entry.FirstSeq, entry.EndSeq)).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(blocksDirectory, "*.bin"))
        {
            if (alive.Contains(Path.GetFileName(file)))
                continue;
            try
            {
                File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /** 已有块之后的这一段: 新块与已存区间重叠时, 只留下还没存过的那部分。 */
    private static ProjectionBlock? TrimBlock(ProjectionBlock block, long keepFromSeq)
    {
        if (block.EndSeq <= keepFromSeq)
            return null;
        if (block.FirstSeq >= keepFromSeq)
            return block;
        var diffs = new List<DiffCardSnapshot>();
        var messages = new List<MessageSnapshot>();
        foreach (var message in block.Messages)
        {
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < keepFromSeq || seq >= block.EndSeq)
                continue;
            var diff = message.Diff;
            if (diff is { } index)
            {
                diff = null;
                if (index >= 0 && index < block.Diffs.Count)
                {
                    diff = diffs.Count;
                    diffs.Add(block.Diffs[index]);
                }
            }
            messages.Add(message with { Diff = diff });
        }
        return block with
        {
            FirstSeq = keepFromSeq,
            Messages = messages,
            Trace = [.. block.Trace.Where(item => item.Seq >= keepFromSeq && item.Seq < block.EndSeq)],
            Diffs = diffs,
            Deliverables = [.. block.Deliverables.Where(item => item.Seq >= keepFromSeq && item.Seq < block.EndSeq)],
        };
    }

    private static ProjectionTail TrimTail(ProjectionTail tail, long keepFromSeq)
    {
        var diffs = new List<DiffCardSnapshot>();
        var messages = new List<MessageSnapshot>();
        foreach (var message in tail.Messages)
        {
            var seq = message.Seq ?? message.RenderSeq;
            if (seq < keepFromSeq || seq >= tail.NextSeq)
                continue;
            var diff = message.Diff;
            if (diff is { } index)
            {
                diff = null;
                if (index >= 0 && index < tail.Diffs.Count)
                {
                    diff = diffs.Count;
                    diffs.Add(tail.Diffs[index]);
                }
            }
            messages.Add(message with { Diff = diff });
        }
        return tail with
        {
            Messages = messages,
            Trace = [.. tail.Trace.Where(item => item.Seq >= keepFromSeq && item.Seq < tail.NextSeq)],
            Diffs = diffs,
            Deliverables = [.. tail.Deliverables.Where(item => item.Seq >= keepFromSeq && item.Seq < tail.NextSeq)],
        };
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    private static string BlockFileName(long firstSeq, long endSeq) => $"{firstSeq}-{endSeq}.bin";

    private static string BlockFileName(ProjectionBlock block) => BlockFileName(block.FirstSeq, block.EndSeq);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string SafeSegment(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
            builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_');
        return builder.ToString();
    }

    private sealed class SaveSlot(ProjectionCache owner, string directory)
    {
        private readonly Lock _sync = new();
        private readonly List<Waiter> _waiters = [];
        private PendingRequest? _pending;
        private CancellationTokenSource? _activeEncode;
        private long _nextSeq;
        private bool _running;
        private bool _canceled;

        public Task<ProjectionSaveResult> Enqueue(ProjectionSaveRequest request, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<ProjectionSaveResult>(cancellationToken);
            var completion = new TaskCompletionSource<ProjectionSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                if (_canceled)
                    return Task.FromResult(new ProjectionSaveResult(0));
                var seq = ++_nextSeq;
                _waiters.Add(new Waiter(seq, completion, cancellationToken));
                _pending = new PendingRequest(seq, request, cancellationToken);
                _activeEncode?.Cancel();
                if (!_running)
                {
                    _running = true;
                    _ = Task.Run(WorkerLoop);
                }
            }
            return completion.Task;
        }

        public void Cancel()
        {
            lock (_sync)
            {
                _canceled = true;
                _pending = null;
                _activeEncode?.Cancel();
                foreach (var waiter in _waiters)
                    Complete(waiter, new ProjectionSaveResult(0), null, canceled: false);
                _waiters.Clear();
            }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                PendingRequest pending;
                CancellationTokenSource encode;
                lock (_sync)
                {
                    if (_pending is null)
                    {
                        _running = false;
                        return;
                    }
                    pending = _pending;
                    _pending = null;
                    encode = CancellationTokenSource.CreateLinkedTokenSource(pending.CancellationToken);
                    _activeEncode = encode;
                }
                ProjectionSaveResult result = default;
                Exception? failure = null;
                var canceled = false;
                try
                {
                    result = owner.SaveCore(directory, pending.Request, encode.Token);
                }
                catch (OperationCanceledException error)
                {
                    canceled = !pending.CancellationToken.IsCancellationRequested;
                    if (!canceled)
                        failure = error;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                    or InvalidOperationException or FormatException)
                {
                    // 缓存是派生数据: 写不进去只是下次慢一次, 不影响会话本身。
                    result = new ProjectionSaveResult(0);
                }
                catch (Exception error)
                {
                    failure = error;
                }
                lock (_sync)
                {
                    if (ReferenceEquals(_activeEncode, encode))
                        _activeEncode = null;
                    if (_canceled)
                    {
                        // Drop 已经结束了等待者, 这里只需退出。
                        encode.Dispose();
                        return;
                    }
                    if (canceled && _pending is not null)
                    {
                        // 被更新的请求取代: 等待者由后续请求完成。
                        encode.Dispose();
                        continue;
                    }
                    if (!canceled)
                        CompleteWaitersLocked(pending.Seq, failure is null ? result : null, failure);
                    else
                        CompleteWaitersLocked(pending.Seq, null, new OperationCanceledException(pending.CancellationToken), canceled: true);
                }
                encode.Dispose();
            }
        }

        private void CompleteWaitersLocked(long upToSeq, ProjectionSaveResult? result, Exception? failure, bool canceled = false)
        {
            for (var index = _waiters.Count - 1; index >= 0; index -= 1)
            {
                var waiter = _waiters[index];
                if (waiter.Seq > upToSeq)
                    continue;
                _waiters.RemoveAt(index);
                Complete(waiter, result, failure, canceled);
            }
        }

        private static void Complete(Waiter waiter, ProjectionSaveResult? result, Exception? failure, bool canceled)
        {
            if (waiter.CancellationToken.IsCancellationRequested)
                waiter.Completion.TrySetCanceled(waiter.CancellationToken);
            else if (failure is not null)
                waiter.Completion.TrySetException(failure);
            else if (canceled)
                waiter.Completion.TrySetCanceled();
            else
                waiter.Completion.TrySetResult(result ?? new ProjectionSaveResult(0));
        }

        private sealed record PendingRequest(long Seq, ProjectionSaveRequest Request, CancellationToken CancellationToken);

        private sealed record Waiter(long Seq, TaskCompletionSource<ProjectionSaveResult> Completion, CancellationToken CancellationToken);
    }
}
