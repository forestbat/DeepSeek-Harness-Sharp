using StreamJsonRpc;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Dsh.Core;
using Dsh.Ide;
using Dsh.Ide.Bridge;
using Dsh.Persistence;
using Dsh.RemoteHost.Rpc;
using Dsh.Transport;

namespace Dsh.RemoteHost;

/**
 * 本地侧连接远端 host: 先握手(版本/token), 然后实现 RemoteHost 客户端。
 * 契约方法由 StreamJsonRpc 生成代理直接调用; 服务端推送落到本类实现的 IHostPush 上, 再转成本端的异步流。
 */
public sealed class RemoteHostClient : IAsyncDisposable, IWorkspaceHost, IWorkspaceSessionHistory, IHostPush
{
    private readonly JsonRpcChannel _channel;
    private readonly MultiplexedRpcLink? _link;
    private readonly IHostRpc _rpc;
    private readonly RemotePtyClient _pty;
    private readonly RemoteNotificationsClient _notifications;
    private readonly ConcurrentDictionary<string, Channel<RemoteSessionEvent>> _eventStreams = new(StringComparer.Ordinal);
    private readonly Channel<RemotePendingChange> _pendingChanges = Channel.CreateUnbounded<RemotePendingChange>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<RemoteSessionChange> _sessionChanges = Channel.CreateUnbounded<RemoteSessionChange>(new UnboundedChannelOptions { SingleReader = true });

    /** 子代理树的变化: 与会话列表分开成流, 消费方只关心自己要刷新的那一类。 */
    private readonly Channel<RemoteSubagentChange> _subagentChanges = Channel.CreateUnbounded<RemoteSubagentChange>(new UnboundedChannelOptions { SingleReader = true });

    /** 推送目标在握手之前就挂上: host 在 hello 应答之后立即补发未决请求, 晚挂会漏掉它们。 */
    private RemoteHostClient(MultiplexedRpcLink link)
    {
        _link = link;
        _channel = link.Channel;
        _rpc = _channel.AttachGenerated<IHostRpc>();
        Agent = new RemoteAgentClient(this, _channel.AttachGenerated<IAgentRpc>());
        _pty = new RemotePtyClient(this, _channel.AttachGenerated<IPtyRpc>());
        Files = new RemoteFilesClient(this, _channel.AttachGenerated<IFilesRpc>());
        Git = new RemoteGitClient(this, _channel.AttachGenerated<IGitRpc>());
        _notifications = new RemoteNotificationsClient(this, _channel.AttachGenerated<INotificationsRpc>());
        SessionEditing = new RemoteSessionEditingClient(this, _channel.AttachGenerated<ISessionEditingRpc>());
        Plugins = new RemotePluginsClient(this, _channel.AttachGenerated<IPluginsRpc>());
        Network = new RemoteNetworkClient(this, _channel.AttachGenerated<INetworkRpc>());
        Software = new RemoteSoftwareClient(this, _channel.AttachGenerated<ISoftwareRpc>());
        Editor = new RemoteEditorClient(this, _channel);
        Share = _channel.AttachGenerated<IHostShareRpc>();
        Mesh = new RemoteMeshClient(this, _channel.AttachGenerated<IMeshRpc>());
        _ = ObserveClosedAsync(_channel.Completion);
    }

    public HostHelloResponse Hello { get; private set; } = new(false, HostProtocol.Version, "", null);
    public event Action<HostHelloResponse>? CapabilitiesChanged;
    public RemoteAgentClient Agent { get; }
    public RemotePtyClient Pty => _pty;
    public RemoteFilesClient Files { get; }
    public RemoteGitClient Git { get; }
    public RemoteNotificationsClient Notifications => _notifications;
    public RemoteSessionEditingClient SessionEditing { get; }
    public RemotePluginsClient Plugins { get; }
    public RemoteNetworkClient Network { get; }
    public RemoteSoftwareClient Software { get; }
    public RemoteEditorClient Editor { get; }
    public IHostShareRpc Share { get; }
    public RemoteMeshClient Mesh { get; }
    IWorkspaceAgents IWorkspaceHost.Agent => Agent;
    public T? GetCapability<T>() where T : class
    {
        if (typeof(T) == typeof(IWorkspaceMesh) || typeof(T) == typeof(RemoteMeshClient))
        {
            var hasMesh = Supports(MeshProtocol.CapabilityMesh)
                || Supports(MeshProtocol.CapabilityRooms)
                || Supports(MeshProtocol.CapabilityChannels);
            return hasMesh ? Mesh as T : null;
        }
        if (typeof(T) == typeof(IWorkspaceRepair))
            return Supports(RepairProtocol.Capability) ? new RemoteRepairClient(_channel.AttachGenerated<IRepairRpc>()) as T : null;
        if (typeof(T) == typeof(IWorkspacePanes))
            return Supports(PaneProtocol.Capability) ? new RemotePaneClient(_channel.AttachGenerated<IPaneRpc>()) as T : null;
        if (typeof(T) == typeof(IWorkspaceSessionHistory))
            return this as T;
        return Supports(EditorProtocol.Capability) ? Editor as T : null;
    }

    Task<RemoteSessionSnapshot> IWorkspaceSessionHistory.GetTailAsync(string sessionId, int tailCount, int maxBytes, CancellationToken cancellationToken)
        => GetSessionSnapshotAsync(sessionId, tailCount, maxBytes, cancellationToken);
    IWorkspaceFiles IWorkspaceHost.Files => Files;
    IWorkspaceGit IWorkspaceHost.Git => Git;
    IWorkspaceNotifications IWorkspaceHost.Notifications => Notifications;
    IWorkspaceSessionEditing IWorkspaceHost.SessionEditing => SessionEditing;
    IWorkspacePlugins IWorkspaceHost.Plugins => Plugins;
    IWorkspaceNetwork IWorkspaceHost.Network => Network;
    IWorkspaceSoftware IWorkspaceHost.Software => Software;
    IWorkspaceTerminals IWorkspaceHost.Pty => Pty;

    internal bool IsClosed => _closed.Task.IsCompleted;

    /** Whether the host advertises a capability from HostProtocolCatalog. */
    public bool Supports(string capability) => Hello.Capabilities?.Contains(capability) == true;

    public Task WhenClosed => _closed.Task;

    /**
     * 浏览器中继专用: 浏览器按方法名调用, 这里原样转给 host。
     * 契约方法一律走强类型代理, 这里只做"字符串方法名 -> 强类型实现"的翻译, 不做参数校验。
     */
    public Task<JsonElement> ForwardAsync(string method, JsonElement? parameters, CancellationToken cancellationToken = default)
    {
        RequireDecisionCancellationIfCancelling(method, parameters);
        return _channel.InvokeAsync(method, parameters, cancellationToken);
    }

    public static Task<RemoteHostClient> ConnectAsync(
        Stream duplex,
        string? token = null,
        CancellationToken cancellationToken = default)
        => ConnectAsync(duplex, token, clientName: null, cancellationToken);

    /** ClientName 是本客户端的显示名(如 "gui@laptop"), host 用它标注由谁回答了审批/问答。 */
    public static Task<RemoteHostClient> ConnectAsync(
        Stream duplex,
        string? token,
        string? clientName,
        CancellationToken cancellationToken)
        => ConnectAsync(duplex, token, clientName, shareAuth: null, cancellationToken);

    /** Connects and optionally authenticates under a scoped HostShare peer proof instead of a full host owner token. */
    public static async Task<RemoteHostClient> ConnectAsync(
        Stream duplex,
        string? token,
        string? clientName,
        HostShareHelloAuth? shareAuth,
        CancellationToken cancellationToken)
    {
        RemoteHostClient? client = null;
        var target = new ClientTarget();
        var link = await MultiplexedRpcLink.DialAsync(duplex, HostRpcFormatter.CreateJson(EditorProtocolJsonContext.Default),
            contracts: [new(RpcTargetMetadata.FromShape<IHostPush>(), target)], methods: target.Methods(), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            client = new RemoteHostClient(link);
            target.Client = client;
            // 对端只 accept 不回包时, StreamJsonRpc 的取消不一定会结束挂起的握手; 在这里显式封顶,
// 让每个调用方传进来的 token 都真正有效(否则本地/SSH 客户端会永久卡住)。
            var hello = await client._rpc.HelloAsync(
                new HostHelloRequest(token, HostProtocol.Version, clientName, shareAuth),
                cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!hello.Ok)
            {
                if (hello.ProtocolVersion != HostProtocol.Version)
                    throw new HostProtocolMismatchException(HostProtocol.Version, hello.ProtocolVersion, hello.Mismatch);
                throw new IOException($"host handshake rejected: {hello.Mismatch}");
            }
            if (hello.ProtocolVersion != HostProtocol.Version)
                throw new HostProtocolMismatchException(HostProtocol.Version, hello.ProtocolVersion);
            // 带租约却被告知"不是 scoped": 对端忽略了 ShareAuth(旧版本), 这条连接其实是全权的, 不能当租约用。
            if (shareAuth is not null && !hello.ShareScoped)
                throw new UnauthorizedAccessException("the peer host did not accept the share lease (its version ignores share authentication); upgrade the host before sharing");
            client.Hello = hello;
            return client;
        }
        catch
        {
            if (client is null)
                await link.DisposeAsync().ConfigureAwait(false);
            else
                await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<long> PingAsync(CancellationToken cancellationToken = default)
        => _rpc.PingAsync(cancellationToken);

    public async Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default)
    {
        var info = await _rpc.InfoAsync(cancellationToken).ConfigureAwait(false);
        if (info.Capabilities is { } capabilities)
        {
            var previous = Hello.Capabilities;
            var updated = Hello with { Capabilities = capabilities };
            Hello = updated;
            if (previous is null || !previous.SequenceEqual(capabilities, StringComparer.Ordinal))
                CapabilitiesChanged?.Invoke(updated);
        }
        return info;
    }

    /** 请求宿主按正常收尾退出; 宿主没通告 `host.lifecycle` 时返回 false。 */
    public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default)
        => Supports(HostProtocol.LifecycleCapability) ? _rpc.ShutdownAsync(cancellationToken) : Task.FromResult(false);

    public Task<IReadOnlyList<HostShareSpaceDto>> ListShareSpacesAsync(CancellationToken cancellationToken = default)
        => Share.ListSpacesAsync(cancellationToken);

    public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default)
        => _rpc.ListSessionsAsync(cancellationToken);

    public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null)
        => _rpc.CreateSessionAsync(new RemoteSessionCreateRequest(cwd, route, provider), cancellationToken);

    public Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken = default)
        => _rpc.CreateSessionAsync(request, cancellationToken);

    public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null)
        => _rpc.ResumeSessionAsync(new RemoteSessionRef(sessionId, route, provider), cancellationToken);

    /** 整段历史从第一条开始取; 一页装不下由调用方按 TotalEventCount 续取。 */
    public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        => GetSessionSnapshotAsync(sessionId, tailCount: 0, cancellationToken);

    /**
     * tailCount > 0 时只要末尾这么多条。
     * 先发一个越界请求只为了拿到总条数, 再从 total - tailCount 起取, 于是手机只下载尾部这一截。
     */
    public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, int tailCount, CancellationToken cancellationToken = default)
    {
        var from = 0L;
        if (tailCount > 0)
        {
            var total = await TotalEventCountAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (total > tailCount)
                from = total - tailCount;
        }
        return await FetchToEndAsync(sessionId, from, cancellationToken).ConfigureAwait(false);
    }

    /**
     * 从 fromEvent 起取到末尾: 宿主一页可能只是日志的一帧, 按已到的序号一页页续到 TotalEventCount。
     * 只取一页的入口是 `GetSessionSnapshotFromAsync` / `GetSessionSnapshotRangeAsync`, 需要自己续页的调用方用它们。
     */
    private async Task<RemoteSessionSnapshot> FetchToEndAsync(string sessionId, long fromEvent, CancellationToken cancellationToken)
    {
        var page = await FetchSnapshotPageAsync(sessionId, fromEvent, 0, cancellationToken).ConfigureAwait(false);
        var total = page.TotalEventCount;
        if (page.Events.Count == 0)
            return page;
        var events = new List<SessionEvent>(page.Events);
        var next = events[^1].Seq + 1;
        while (next < total)
        {
            var more = await FetchSnapshotPageAsync(sessionId, next, 0, cancellationToken).ConfigureAwait(false);
            total = more.TotalEventCount;
            if (more.Events.Count == 0)
                break;
            var applied = 0;
            foreach (var sessionEvent in more.Events)
            {
                if (sessionEvent.Seq < next)
                    continue;
                events.Add(sessionEvent);
                next = sessionEvent.Seq + 1;
                applied += 1;
            }
            if (applied == 0)
                break;
        }
        return page with { Events = events, TotalEventCount = total };
    }

    /**
     * 尾部 tailCount 条, 且单页最多 maxBytes 字节。
     * 手机端要的是一屏, 拿满 12 MB 一页再裁掉既慢又会让窗口内容超出预期。
     */
    public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, int tailCount, int maxBytes, CancellationToken cancellationToken = default)
    {
        var from = 0L;
        if (tailCount > 0)
        {
            var total = await TotalEventCountAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (total > tailCount)
                from = total - tailCount;
        }
        return await GetSessionSnapshotFromAsync(sessionId, from, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    /**
     * 从 fromEvent 起取一段(受单页字节预算约束, 需要更多时调用方自己续取)。
     * 手机按消息序号定位时用这个: 想看的消息在哪儿就从哪儿开始, 不必把前面的历史也拖下来。
     */
    public Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default)
        => FetchSnapshotPageAsync(sessionId, fromEvent, 0, cancellationToken);

    /**
     * 从 fromEvent 起最多取 maxBytes 字节; 0 表示不按字节限, 由宿主的预算切片。
     * 手机只要一屏: 拿满一页再在本地裁掉, 等于白下载白渲染 —— 这也是"上滑取更早"要等很久却看不出变化的原因。
     */
    public Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, int maxBytes, CancellationToken cancellationToken = default)
        => FetchSnapshotPageAsync(sessionId, fromEvent, maxBytes, cancellationToken);

    /**
     * 从 fromEvent 起最多取 maxEvents 条(同时受宿主字节预算约束); maxEvents <= 0 表示"到这里到末尾"。
     * 按条数要, 而不是按字节: 手机只要一屏, 字节预算会塞进上千条, 传回来立刻被丢掉。
     */
    public Task<RemoteSessionSnapshot> GetSessionSnapshotRangeAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken = default)
        => _rpc.GetSessionSnapshotAsync(new RemoteSessionSnapshotRequest(sessionId, fromEvent, 0, Math.Max(0, maxEvents)), cancellationToken);

    /**
     * 一段**日志字节**: 宿主只按帧切磁盘上的字节, 不解压不序列化。
     *
     * 客户端拿回去自己解析(与读日志同一套代码), 于是线缆体积等于日志压缩体积,
     * 宿主也不必为每个读者物化一遍事件。MaxEvents 只决定一段带多少条, 是往返单价。
     */
    public Task<RemoteLogSlice> GetSessionLogSliceAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken = default)
        => _rpc.GetSessionLogSliceAsync(new RemoteLogSliceRequest(sessionId, fromEvent, maxEvents), cancellationToken);

    /**
     * 一段**日志字节区间**: 起点吸附到帧边界, maxBytes <= 0 表示到末尾。
     *
     * 段的大小由调用方按总字节与并行度算(见 `RemoteHistoryLoader`), 协议里没有页大小常量。
     */
    public async Task<RemoteLogChunk> GetSessionLogChunkAsync(string sessionId, long fromByte, int maxBytes, CancellationToken cancellationToken = default)
    {
        if (_link is null || !Supports(HostProtocol.LogChunkChannelCapability))
            return await _rpc.GetSessionLogChunkAsync(new RemoteLogChunkRequest(sessionId, fromByte, maxBytes), cancellationToken).ConfigureAwait(false);
        // 字节不走 JSON 文本: 请求只带通道名, 宿主在同名通道上把字节推过来。
        var name = $"chunk-{Guid.NewGuid():N}";
        var chunk = await _rpc.GetSessionLogChunkAsync(new RemoteLogChunkRequest(sessionId, fromByte, maxBytes, name), cancellationToken).ConfigureAwait(false);
        var bytes = await ReadChannelAsync(name, chunk.ByteCount, cancellationToken).ConfigureAwait(false);
        return chunk with { Bytes = bytes };
    }

    /** 读到通道写端结束为止: 走 PipeReader 的读循环, 不拿 AsStream() 包一层(它会把"暂时没数据"读成流末)。 */
    private async Task<byte[]> ReadChannelAsync(string name, int byteCount, CancellationToken cancellationToken)
    {
        using var channel = await _link!.AcceptDataChannelAsync(name, cancellationToken, byteCount).ConfigureAwait(false);
        using var buffer = new MemoryStream(byteCount > 0 ? byteCount : 0);
        while (true)
        {
            var result = await channel.Input.ReadAsync(cancellationToken).ConfigureAwait(false);
            foreach (var segment in result.Buffer)
                buffer.Write(segment.Span);
            channel.Input.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
                return buffer.ToArray();
        }
    }

    /// <summary>Reads a bounded history window, preferring the host's existing compressed log slices.</summary>
    public async Task<RemoteSessionSnapshot> GetSessionHistoryRangeAsync(
        string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(fromEvent);
        ArgumentOutOfRangeException.ThrowIfNegative(maxEvents);
        // maxEvents == 0 表示"到这里到末尾": 一段装多少由宿主的字节预算自然切, 客户端按已到的序号续取。
        var wanted = maxEvents > 0 ? maxEvents : int.MaxValue;
        if (Supports(HostProtocol.LogSliceCapability)
            && await TryReadHistorySliceAsync(sessionId, fromEvent, maxEvents, cancellationToken).ConfigureAwait(false) is { } slice)
            return slice;

        var page = await GetSessionSnapshotRangeAsync(sessionId, fromEvent, wanted == int.MaxValue ? 0 : wanted, cancellationToken).ConfigureAwait(false);
        var events = new List<SessionEvent>();
        while (page.Events.Count > 0)
        {
            foreach (var sessionEvent in page.Events)
            {
                if (sessionEvent.Seq != fromEvent + events.Count)
                    throw new InvalidDataException($"Session history is missing event #{fromEvent + events.Count}.");
                events.Add(sessionEvent);
                if (events.Count == wanted)
                    break;
            }
            var next = fromEvent + events.Count;
            if (events.Count >= wanted || next >= page.TotalEventCount)
                break;
            var left = wanted == int.MaxValue ? 0 : wanted - events.Count;
            page = await GetSessionSnapshotRangeAsync(sessionId, next, left, cancellationToken).ConfigureAwait(false);
        }
        if (events.Count < wanted && fromEvent + events.Count < page.TotalEventCount)
            throw new InvalidDataException($"Session history is missing event #{fromEvent + events.Count}.");
        return page with { Events = events };
    }

    /**
     * 按日志字节取 [fromEvent, fromEvent + maxEvents) 这一段(0 = 到末尾)。
     * 只要有一段不满足"起点不打折、条数够、哈希对"就返回 null, 调用方退回事件快照。
     */
    private async Task<RemoteSessionSnapshot?> TryReadHistorySliceAsync(
        string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
    {
        try
        {
            var slice = await GetSessionLogSliceAsync(sessionId, fromEvent, maxEvents, cancellationToken).ConfigureAwait(false);
            if (slice.FromSeq > fromEvent
                || (maxEvents > 0 && slice.FromSeq + slice.EventCount - fromEvent < maxEvents)
                || (slice.ContentHash.Length > 0 && SessionLogSlice.HashOf(slice.Bytes) != slice.ContentHash))
                return null;

            var events = new List<SessionEvent>((int)Math.Min(Math.Max(slice.EventCount, 1), Array.MaxLength));
            foreach (var batch in SessionLogSliceParser.ParseBatches(slice.Bytes, slice.FromSeq))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var sessionEvent in batch)
                {
                    if (sessionEvent.Seq < fromEvent || (maxEvents > 0 && sessionEvent.Seq - fromEvent >= maxEvents))
                        continue;
                    if (sessionEvent.Seq != fromEvent + events.Count)
                        return null;
                    events.Add(sessionEvent);
                }
            }
            var complete = maxEvents > 0
                ? events.Count == maxEvents
                : fromEvent + events.Count >= slice.TotalEventCount;
            return complete
                ? new RemoteSessionSnapshot(slice.Header, events, slice.TotalEventCount, slice.ApprovalPolicy)
                : null;
        }
        catch (Exception error) when (error is RemoteInvocationException or FormatException)
        {
            return null;
        }
    }

    /** 整段历史有多少条; 用一个越界请求问, 服务端只回总数不回事件。 */
    public async Task<long> TotalEventCountAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var probe = await FetchSnapshotPageAsync(sessionId, long.MaxValue, 0, cancellationToken).ConfigureAwait(false);
        return probe.TotalEventCount;
    }

    private Task<RemoteSessionSnapshot> FetchSnapshotPageAsync(string sessionId, long fromEvent, int maxBytes, CancellationToken cancellationToken)
        => _rpc.GetSessionSnapshotAsync(new RemoteSessionSnapshotRequest(sessionId, fromEvent, maxBytes), cancellationToken);

    public async IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var subscriptionId = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<RemoteSessionEvent>(new UnboundedChannelOptions { SingleReader = true });
        _eventStreams[subscriptionId] = channel;
        try
        {
            await _rpc.SubscribeAsync(new RemoteSubscribeRequest(sessionId, fromSeq, subscriptionId), cancellationToken).ConfigureAwait(false);
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return item;
        }
        finally
        {
            _eventStreams.TryRemove(subscriptionId, out _);
            await StopStreamAsync(subscriptionId).ConfigureAwait(false);
        }
    }

    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default)
        => _rpc.SendMessageAsync(new RemoteMessageRequest(sessionId, text, images), cancellationToken);

    public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, string? messageId, CancellationToken cancellationToken = default)
        => _rpc.SendMessageAsync(new RemoteMessageRequest(sessionId, text, images, messageId), cancellationToken);

    public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default)
        => _rpc.InterruptAsync(new RemoteSessionRef(sessionId), cancellationToken);

    public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default)
        => _rpc.ListToolsAsync(new RemoteSessionRef(sessionId), cancellationToken);

    public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default)
        => _pendingChanges.Reader.ReadAllAsync(cancellationToken);

    public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false)
    {
        if (cancelled)
            RequireDecisionCancellation();
        return _rpc.RespondApprovalAsync(new RemoteApprovalResponse(requestId, allow, reason, rememberForSession, cancelled), cancellationToken);
    }

    public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null)
    {
        if (status == "dismissed")
            RequireDecisionCancellation();
        return _rpc.RespondQuestionAsync(new RemoteQuestionResponse(requestId, answers, status, reason), cancellationToken);
    }

    /** 撤回类结果只有声明了决策取消能力的 host 才认得; 提前拒掉, 别把在途决策弄成半截。 */
    private void RequireDecisionCancellationIfCancelling(string method, JsonElement? parameters)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } value)
            return;
        var cancelling = (method == HostProtocol.MethodApprovalRespond
                && value.TryGetProperty(nameof(RemoteApprovalResponse.Cancelled), out var cancelled)
                && cancelled.ValueKind == JsonValueKind.True)
            || (method == HostProtocol.MethodQuestionRespond
                && value.TryGetProperty(nameof(RemoteQuestionResponse.Status), out var status)
                && status.ValueKind == JsonValueKind.String && status.ValueEquals("dismissed"));
        if (cancelling)
            RequireDecisionCancellation();
    }

    private void RequireDecisionCancellation()
    {
        if (!Supports(DecisionProtocol.Capability))
            throw new NotSupportedException($"Unsupported: host does not support {DecisionProtocol.Capability}; the request is still pending. Upgrade the host to cancel it.");
    }

    public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default)
        => _rpc.ListPendingAsync(cancellationToken);

    public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default)
        => _rpc.ListRegistryAsync(cancellationToken);

    public Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken = default)
        => SessionEditing.EditQueuedMessageAsync(sessionId, messageId, text, cancellationToken);

    public Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken = default)
        => SessionEditing.CancelQueuedMessageAsync(sessionId, messageId, cancellationToken);

    public Task<RemoteSessionSummary> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn = null, bool? manualUnread = null, CancellationToken cancellationToken = default)
        => SessionEditing.SetSessionReadStateAsync(sessionId, acknowledgeThroughTurn, manualUnread, cancellationToken);

    public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default)
        => _sessionChanges.Reader.ReadAllAsync(cancellationToken);

    public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default)
        => _subagentChanges.Reader.ReadAllAsync(cancellationToken);

    private async Task StopStreamAsync(string subscriptionId)
    {
        if (IsClosed)
            return;
        try
        {
            await _rpc.UnsubscribeAsync(new RemoteSubscriptionRef(subscriptionId), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or ConnectionLostException)
        {
        }
    }

    /** 服务端推送: 会话事件交给订阅流, 审批/会话变化交给各自的通道。 */
    public Task EventAsync(RemoteEventFrame frame, CancellationToken cancellationToken = default)
    {
        if (_eventStreams.TryGetValue(frame.SubscriptionId, out var events))
            events.Writer.TryWrite(frame.Event);
        return Task.CompletedTask;
    }

    public Task PendingChangedAsync(RemotePendingChange change, CancellationToken cancellationToken = default)
    {
        _pendingChanges.Writer.TryWrite(change);
        return Task.CompletedTask;
    }

    public Task SessionsChangedAsync(RemoteSessionChange change, CancellationToken cancellationToken = default)
    {
        _sessionChanges.Writer.TryWrite(change);
        return Task.CompletedTask;
    }

    public Task SubagentsChangedAsync(RemoteSubagentChange change, CancellationToken cancellationToken = default)
    {
        _subagentChanges.Writer.TryWrite(change);
        return Task.CompletedTask;
    }

    public Task NotifyChangedAsync(RemoteNotificationChange change, CancellationToken cancellationToken = default)
        => _notifications.OnChangedAsync(change);

    public Task PtyOutputAsync(RemotePtyFrame frame, CancellationToken cancellationToken = default)
        => _pty.OnOutputAsync(frame);

    public Task SoftwareEventAsync(RemoteSoftwareEvent frame, CancellationToken cancellationToken = default)
        => Software.OnEventAsync(frame);

    public Task MeshChangedAsync(RemoteMeshChange change, CancellationToken cancellationToken = default)
        => Mesh.OnChangedAsync(change);

    /** 反向调用: host 请本端打开/取消编辑器。 */
    public Task<EditorResult> ClientOpenAsync(RemoteEditorOpen request, CancellationToken cancellationToken = default)
        => Editor.ClientOpenAsync(request, cancellationToken);

    public Task<bool> ClientCancelAsync(RemoteEditorCancel request, CancellationToken cancellationToken = default)
        => Editor.ClientCancelAsync(request, cancellationToken);

    private async Task ObserveClosedAsync(Task completion)
    {
        Exception? failure = null;
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }
        OnClosed(failure);
    }

    /** 下游一律按 IOException 认断线: StreamJsonRpc 断线抛的是 ConnectionLostException, 在这里统一成 IOException 交给各个流。 */
    private void OnClosed(Exception? error)
    {
        var failure = error switch
        {
            null => new IOException("host connection closed"),
            ConnectionLostException => new IOException(error.Message, error),
            _ => error,
        };
        _pty.OnClosed(failure);
        _notifications.OnClosed(failure);
        Mesh.OnClosed(failure);
        _ = Editor.DisposeAsync();
        foreach (var stream in _eventStreams.Values)
            stream.Writer.TryComplete(failure);
        _pendingChanges.Writer.TryComplete(failure);
        _sessionChanges.Writer.TryComplete(failure);
        _subagentChanges.Writer.TryComplete(failure);
        _closed.TrySetResult();
    }

    /** 逐次请求的分段耗时; 只用于诊断, 平时为 null。 */
    public static Action<string>? HandshakeTrace { get; set; }

    public async ValueTask DisposeAsync()
    {
        if (_link is { } link)
            await link.DisposeAsync().ConfigureAwait(false);
        else
            _channel.Dispose();
        await Editor.DisposeAsync().ConfigureAwait(false);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /** 连接建立时客户端还不存在, 推送目标要延迟到握手之后才能取。 */
    private sealed class ClientTarget : IHostPush
    {
        private readonly TaskCompletionSource<RemoteHostClient> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /** 握手前后到达的推送都要落地: 没就绪就等, 不能丢。 */
        public RemoteHostClient? Client
        {
            set
            {
                if (value is not null)
                    _ready.TrySetResult(value);
            }
        }

        private async Task<RemoteHostClient> OwnerAsync() => await _ready.Task.ConfigureAwait(false);

        public async Task EventAsync(RemoteEventFrame frame, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).EventAsync(frame, cancellationToken).ConfigureAwait(false);

        public async Task PendingChangedAsync(RemotePendingChange change, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).PendingChangedAsync(change, cancellationToken).ConfigureAwait(false);

        public async Task SessionsChangedAsync(RemoteSessionChange change, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).SessionsChangedAsync(change, cancellationToken).ConfigureAwait(false);

        public async Task SubagentsChangedAsync(RemoteSubagentChange change, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).SubagentsChangedAsync(change, cancellationToken).ConfigureAwait(false);

        public async Task NotifyChangedAsync(RemoteNotificationChange change, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).NotifyChangedAsync(change, cancellationToken).ConfigureAwait(false);

        public async Task PtyOutputAsync(RemotePtyFrame frame, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).PtyOutputAsync(frame, cancellationToken).ConfigureAwait(false);

        public async Task SoftwareEventAsync(RemoteSoftwareEvent frame, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).SoftwareEventAsync(frame, cancellationToken).ConfigureAwait(false);

        public async Task MeshChangedAsync(RemoteMeshChange change, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).MeshChangedAsync(change, cancellationToken).ConfigureAwait(false);

        /** client.ide.* 两条反向方法按线协议名登记。 */
        public (string Method, Delegate Handler)[] Methods() =>
        [
            (EditorProtocol.MethodClientOpen, (Func<RemoteEditorOpen, CancellationToken, Task<EditorResult>>)ClientOpenAsync),
            (EditorProtocol.MethodClientCancel, (Func<RemoteEditorCancel, CancellationToken, Task<bool>>)ClientCancelAsync),
        ];

        public async Task<EditorResult> ClientOpenAsync(RemoteEditorOpen request, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).ClientOpenAsync(request, cancellationToken).ConfigureAwait(false);

        public async Task<bool> ClientCancelAsync(RemoteEditorCancel request, CancellationToken cancellationToken = default)
            => await (await OwnerAsync().ConfigureAwait(false)).ClientCancelAsync(request, cancellationToken).ConfigureAwait(false);
    }
}

