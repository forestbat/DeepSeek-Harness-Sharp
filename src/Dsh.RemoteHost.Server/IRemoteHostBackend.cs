using Dsh.Core;
using Dsh.Ide;
using Dsh.Llm;

namespace Dsh.RemoteHost;

/** A host composes its required session/decision/registry services and explicitly supplies optional domains. */
public interface IRemoteHostBackend
{
    HostPendingDecisions Pending { get; }
    HostSessionRegistry Sessions { get; }
    IRemoteSessionBackend Session { get; }
    Task<HostInfo> InfoAsync(CancellationToken cancellationToken);

    IRemoteAgentBackend? Agent { get; }
    IRemotePtyBackend? Pty { get; }
    HostFileSystem? Files { get; }
    HostGitService? Git { get; }
    HostNotificationCenter? Notifications { get; }
    IRemoteSessionEditingBackend? SessionEditing { get; }
    IRemotePluginsBackend? Plugins { get; }

    /** 会话库修复(导入/导出): 只有持有库的宿主提供。 */
    IRepairBackend? Repair => null;

    IRemoteNetworkBackend? Network { get; }
    IRemoteEditorBackend? Editor => null;

    /** 窗格目录: UI 发布上来, 宿主据此回答 pane_* 工具; 没有窗格工具的宿主不提供。 */
    IRemotePaneBackend? Panes => null;

    /** 分享范围(单点授权): 未开启 HostShare 的宿主不提供。 */
    IRemoteShareBackend? Share => null;
    IRemoteSoftwareBackend? Software => null;
    IRemoteMeshBackend? Mesh => null;
}

public sealed record HostMeshCaller(
    string ConnectionId,
    string PrincipalId,
    string? ClientName,
    RoomRole? Role,
    string? SpaceId = null,
    Func<string?, bool>? IsPathAllowed = null)
{
    public bool IsScoped => SpaceId is not null;
}

public interface IRemoteMeshBackend
{
    bool SupportsMesh { get; }
    bool SupportsDiscovery => false;
    bool SupportsRooms { get; }
    bool SupportsChannels { get; }

    Task<HostSubscription> SubscribeAsync(HostMeshCaller caller, CancellationToken cancellationToken);

    Task<bool> CanAccessSessionAsync(HostMeshCaller caller, string sessionId, string requiredRoomAction, CancellationToken cancellationToken)
        => Task.FromResult(!caller.IsScoped);

    Task<RoomRole?> ResolveSessionRoleAsync(HostMeshCaller caller, string sessionId, string requiredRoomAction, CancellationToken cancellationToken)
        => Task.FromResult<RoomRole?>(caller.IsScoped ? null : RoomRole.Owner);

    Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(HostMeshCaller caller, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentDiscoveryEntry>> DiscoverAgentsAsync(AgentDiscoveryQuery query, HostMeshCaller caller, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AgentDiscoveryEntry>>([]);
    Task<AgentExecutionSnapshot> DispatchAgentAsync(RemoteMeshDispatchRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => throw new NotSupportedException("agent dispatch is not implemented by this backend");
    Task<AgentOutputSnapshot> ReadAgentOutputAsync(RemoteMeshReadRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => throw new NotSupportedException("agent output read is not implemented by this backend");
    Task<AgentExecutionSnapshot> WaitAgentAsync(RemoteMeshWaitRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => throw new NotSupportedException("agent wait is not implemented by this backend");
    Task<bool> CancelAgentAsync(string targetId, HostMeshCaller caller, CancellationToken cancellationToken)
        => Task.FromResult(false);
    Task<HostBoardSnapshot> ReadBoardAsync(HostBoardReadRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => Task.FromResult(new HostBoardSnapshot("default", [], [], 0, false));
    Task<HostBoardMessageInfo> PostBoardAsync(HostBoardPostRequest request, HostMeshCaller caller, CancellationToken cancellationToken)
        => throw new NotSupportedException("board posting is not implemented by this backend");
    Task<IReadOnlyList<LanPeerBeacon>> ListLanPeersAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<LanPeerBeacon>>([]);
    Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<AgentProfile> WakeAgentAsync(string agentId, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<bool> SuspendAgentAsync(string agentId, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, HostMeshCaller caller, CancellationToken cancellationToken);

    Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(HostMeshCaller caller, CancellationToken cancellationToken);
    Task<CollaborationRoom> CreateRoomAsync(RemoteRoomCreateRequest request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<CollaborationRoom> AddAgentToRoomAsync(RemoteRoomAddAgentRequest request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<CollaborationRoom> SetRoomParticipantRoleAsync(RemoteRoomSetRoleRequest request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<RemoteRoomParticipantRemoval> RemoveRoomParticipantAsync(RemoteRoomRemoveParticipantRequest request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<RoomMessage> PostRoomMessageAsync(RemoteRoomPostRequest request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(RemoteRoomMessagesRequest request, HostMeshCaller caller, CancellationToken cancellationToken);

    Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken);
    Task<ChannelBinding> BindChannelAsync(ChannelBinding request, HostMeshCaller caller, CancellationToken cancellationToken);
    Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken);
}

/**
 * 窗格目录与下发的输入: 窗格活在 UI 进程里, 这里只是它发布上来的投影与回程队列。
 * 发布是覆盖式的(整窗快照), 输入是队列式的(UI 每轮 poll 取走当前积压)。
 */
public interface IRemotePaneBackend
{
    void PublishPanes(RemotePaneWindow window);
    void RetractPanes(string windowId);

    /** 长轮询: 有积压输入立刻返回, 没有就等到超时或取消; 窗口不存在同样返回空。 */
    Task<IReadOnlyList<RemotePaneInput>> PollPaneInputsAsync(string windowId, CancellationToken cancellationToken);

    /** 下发一条输入到拥有该窗格的 UI 窗口; 返回窗口 id, 没有窗口发布过这个窗格时返回 null。 */
    string? QueuePaneInput(int paneId, string kind, string payload);
}

/** Required session execution and event stream. Subscribe installs its live listener before returning. */
public interface IRemoteSessionBackend
{
    Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken);

    /** Route/Provider 来自客户端: 远端会话的模型选择以客户端为准, 宿主自身配置只作兜底。 */
    Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken);
    Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken);
    /**
     * 一段历史: 从 fromEvent(绝对序号)起, 最多 maxEvents 条(0 表示由实现决定一页多大)。
     * 传范围而不是"整段历史再由服务端切": 百万级事件的会话每次翻页都整份物化一遍, 峰值内存与耗时都随历史长度走。
     */
    Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken);
    Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken);
    Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, MessageAttribution? attribution, CancellationToken cancellationToken)
        => SendMessageAsync(sessionId, text, images, cancellationToken);
    /** Override and set SupportsMessageCorrelation to true when persisting messageId onto UserMessage.Id. */
    Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, MessageAttribution? attribution, string? messageId, CancellationToken cancellationToken)
        => SendMessageAsync(sessionId, text, images, attribution, cancellationToken);
    Task InterruptAsync(string sessionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken);
    Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken);

    /** Implementations returning true must override CreateSessionAsync(RemoteSessionCreateRequest, CancellationToken), and must also override CreateSessionForClientAsync(RemoteSessionCreateRequest, string?, CancellationToken) when tracking clientName. */
    bool SupportsSessionOptions => false;

    /** Implementations returning true must persist messageId in SendMessageAsync(..., string? messageId, ...) or SendMessageForClientAsync(..., string? messageId, ...). */
    bool SupportsMessageCorrelation => false;

    Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken)
        => CreateSessionAsync(request.Cwd, request.Route, request.Provider, cancellationToken);

    Task<RemoteSessionSummary> CreateSessionForClientAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, string? clientName, CancellationToken cancellationToken)
        => CreateSessionAsync(cwd, route, provider, cancellationToken);

    Task<RemoteSessionSummary> CreateSessionForClientAsync(RemoteSessionCreateRequest request, string? clientName, CancellationToken cancellationToken)
        => SupportsSessionOptions
            ? CreateSessionAsync(request, cancellationToken)
            : CreateSessionForClientAsync(request.Cwd, request.Route, request.Provider, clientName, cancellationToken);

    Task<RemoteSessionSummary> ResumeSessionForClientAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, string? clientName, CancellationToken cancellationToken)
        => ResumeSessionAsync(sessionId, route, provider, cancellationToken);

    Task SendMessageForClientAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, MessageAttribution? attribution, string? clientName, CancellationToken cancellationToken)
        => SendMessageForClientAsync(sessionId, text, images, attribution, clientName, messageId: null, cancellationToken);

    Task SendMessageForClientAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, MessageAttribution? attribution, string? clientName, string? messageId, CancellationToken cancellationToken)
        => SendMessageAsync(sessionId, text, images, attribution, messageId, cancellationToken);
}

public interface IRemoteSessionEditingBackend
{
    Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken);
    Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken);
    Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken);
    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken);
    Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken);
    Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken);

    /** 会话的用户消息时间线(整段), 供客户端画时间轴。 */
    Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken cancellationToken);

    /** 会话全文检索: 查的是宿主自己的索引(活会话 + 库里的历史)。 */
    Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken);

    Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken);
    Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken);
    Task<RemoteSessionSummary> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn, bool? manualUnread, CancellationToken cancellationToken);
}

/**
 * 会话库修复: 只有持有库的宿主能做。
 * 目录参数缺省时用存储根下的默认位置(sessions / exports)。
 */
public interface IRepairBackend
{
    Task<RemoteRepairResult> RepairImportAsync(string? directory, CancellationToken cancellationToken);

    Task<RemoteRepairResult> RepairExportAsync(string? sessionId, string? directory, CancellationToken cancellationToken);
}

public interface IRemoteAgentBackend
{    Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken);
    Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken);
    Task PromptAgentAsync(string sessionId, string text, MessageAttribution? attribution, CancellationToken cancellationToken);
    Task PromptAgentAsync(string sessionId, string text, MessageAttribution? attribution, string? messageId, CancellationToken cancellationToken)
        => PromptAgentAsync(sessionId, text, attribution, cancellationToken);
    Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken);
    Task StopAgentAsync(string sessionId, CancellationToken cancellationToken);
    Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken);

    Task<RemoteSessionSummary> StartAgentForClientAsync(RemoteAgentStartRequest request, string? clientName, CancellationToken cancellationToken)
        => StartAgentAsync(request, cancellationToken);

    Task PromptAgentForClientAsync(string sessionId, string text, MessageAttribution? attribution, string? clientName, CancellationToken cancellationToken)
        => PromptAgentForClientAsync(sessionId, text, attribution, clientName, messageId: null, cancellationToken);

    Task PromptAgentForClientAsync(string sessionId, string text, MessageAttribution? attribution, string? clientName, string? messageId, CancellationToken cancellationToken)
        => PromptAgentAsync(sessionId, text, attribution, messageId, cancellationToken);

    Task<RemoteSessionSummary> ResumeAgentForClientAsync(string sessionId, string? clientName, CancellationToken cancellationToken)
        => ResumeAgentAsync(sessionId, cancellationToken);
}

public interface IRemotePtyBackend
{
    Task<string> StartPtyAsync(RemotePtyStartRequest request, CancellationToken cancellationToken);
    Task<string> StartScopedPtyAsync(
        RemotePtyStartRequest request,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken)
        => StartPtyAsync(request with { Cwd = workingDirectory }, cancellationToken);
    Task WritePtyAsync(string ptyId, byte[] data, CancellationToken cancellationToken);
    Task ResizePtyAsync(string ptyId, int columns, int rows, CancellationToken cancellationToken);
    Task StopPtyAsync(string ptyId, CancellationToken cancellationToken);
    Task<RemoteHostStream<RemotePtyOutput>> AttachPtyAsync(string ptyId, CancellationToken cancellationToken);
}

public interface IRemotePluginsBackend
{
    Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken);
    Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken);
}

public interface IRemoteNetworkBackend
{
    Task<RemoteOutboundProxyState> GetOutboundAsync(CancellationToken cancellationToken);
    Task<RemoteOutboundProxyState> SetOutboundAsync(RemoteOutboundProxySetRequest request, CancellationToken cancellationToken);
    Task<RemoteOutboundProxyProbeResult> ProbeOutboundAsync(RemoteOutboundProxyProbeRequest request, CancellationToken cancellationToken);
}

public interface IRemoteNetworkReloadBackend
{
    Task ReloadAsync(CancellationToken cancellationToken);
}

/**
 * 会话历史能以**日志字节**交付的后端: 头帧 + 覆盖 [fromEvent, fromEvent + maxEvents) 的帧原样字节。
 *
 * 支持就通告 `HostProtocol.LogSliceCapability`, 客户端于是自己解压解析(与读日志同一套代码);
 * 不支持则仍旧走事件快照。这套"能力按后端可选"的写法与 IRemoteNetworkReloadBackend 一致。
 */
public interface IRemoteLogSliceBackend
{
    Task<RemoteLogSlice> GetSessionLogSliceAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken);
}

/**
 * 会话历史能以**字节区间**交付的后端: 一次给一段从帧边界开始的连续日志字节。
 *
 * 支持就通告 `HostProtocol.LogChunkCapability`, 客户端于是按"总字节 ÷ 并行度"自己切段并发取 ——
 * 线协议里因此没有"一页多少条/多少字节"这类常量。不支持则退回按事件序号切片(IRemoteLogSliceBackend)。
 */
public interface IRemoteLogChunkBackend
{
    Task<RemoteLogChunk> GetSessionLogChunkAsync(string sessionId, long fromByte, int maxBytes, CancellationToken cancellationToken);
}

public interface IRemoteEditorBackend
{
    IEditorService Service { get; }
    Dsh.Ide.Bridge.EditorClientDispatcher? Clients { get; }
    HostPathPolicy? Paths => null;
}

public interface IRemoteShareBackend
{
    Task<HostShareStatusDto> StatusAsync(CancellationToken cancellationToken);
    Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest request, CancellationToken cancellationToken);
    Task<HostShareStatusDto> DisableAsync(CancellationToken cancellationToken);
    Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken cancellationToken);
    Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest request, CancellationToken cancellationToken);
    Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken cancellationToken);
    Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest request, CancellationToken cancellationToken);
    Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest request, CancellationToken cancellationToken);
    Share.HostShareControl? Control => null;
    Dsh.Runtime.PermissionRules? ReadPermissionRules() => null;
}

public interface IRemoteSoftwareBackend
{
    Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken);
    Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken);
    Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force, Action<RemoteSoftwareEvent>? onEvent, string? planId = null, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(string runId, CancellationToken cancellationToken);
    Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken);
}


