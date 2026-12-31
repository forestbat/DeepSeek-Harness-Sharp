using Dsh.Core;
using Dsh.GitInspect;
using Dsh.RemoteHost;

namespace Dsh.Workspace;

/** Typed agent capability; the connection owner controls its lifetime. */
public interface IWorkspaceAgents
{
    Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken = default);
    Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken = default);
    Task PromptAgentAsync(string sessionId, string text, CancellationToken cancellationToken = default);
    Task PromptAgentAsync(string sessionId, string text, string? messageId, CancellationToken cancellationToken = default)
        => PromptAgentAsync(sessionId, text, cancellationToken);
    Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken = default);
    Task StopAgentAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken = default);
}

/** Typed files capability; the connection owner controls its lifetime. */
public interface IWorkspaceFiles
{
    Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken = default);
    Task WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);
    Task<RemoteDirectoryListing> ListDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task<RemoteFileStat> StatAsync(string path, CancellationToken cancellationToken = default);
    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task RenameAsync(string from, string to, bool overwrite = false, CancellationToken cancellationToken = default);
    Task DeleteAsync(string path, bool recursive = false, CancellationToken cancellationToken = default);
    Task<RemoteUploadRef> BeginUploadAsync(string path, bool overwrite = true, CancellationToken cancellationToken = default);
    Task<long> UploadChunkAsync(string uploadId, long offset, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default);
    Task<RemoteFileStat> CommitUploadAsync(string uploadId, long? size = null, CancellationToken cancellationToken = default);
    Task AbortUploadAsync(string uploadId, CancellationToken cancellationToken = default);
    Task<RemoteFileChunk> DownloadChunkAsync(string path, long offset, int? length = null, CancellationToken cancellationToken = default);
    Task<RemoteFileStat> UploadFileAsync(string path, Stream source, bool overwrite = true, CancellationToken cancellationToken = default);
    Task<long> DownloadFileAsync(string path, Stream destination, CancellationToken cancellationToken = default);
}

/** Typed git capability; the connection owner controls its lifetime. */
public interface IWorkspaceGit
{
    Task<GitStatus> GitStatusAsync(string projectPath, CancellationToken cancellationToken = default);
    Task<GitDiff> GitDiffAsync(RemoteGitDiffRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitCommitSummary>> GitLogAsync(RemoteGitLogRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitWorktree>> ListWorktreesAsync(string projectPath, CancellationToken cancellationToken = default);
    Task<GitWorktree> AddWorktreeAsync(RemoteGitWorktreeAdd request, CancellationToken cancellationToken = default);
    Task RemoveWorktreeAsync(RemoteGitWorktreeRemove request, CancellationToken cancellationToken = default);
}

/** Typed notifications capability; the connection owner controls its lifetime. */
public interface IWorkspaceNotifications
{
    Task<RemoteNotifyPage> ListNotificationsAsync(RemoteNotifyQuery? query = null, CancellationToken cancellationToken = default);
    Task<int> MarkNotificationsReadAsync(RemoteNotifyMarkRead request, CancellationToken cancellationToken = default);
    IAsyncEnumerable<RemoteNotificationChange> NotificationChangesAsync(CancellationToken cancellationToken = default);
}

/** Typed sessionediting capability; the connection owner controls its lifetime. */
public interface IWorkspaceSessionEditing
{
    Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken = default);
    Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken = default);
    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken = default);

    /** 会话的用户消息时间线: GUI 的时间轴据此覆盖整段会话, 不依赖已渲染多少。 */
    Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(string sessionId, CancellationToken cancellationToken = default);

    /** 会话全文检索: 索引与库都在宿主那边, 客户端只拿命中。 */
    Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken = default);

    Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken = default);
    Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken = default);
    Task<RemoteSessionSummary> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn = null, bool? manualUnread = null, CancellationToken cancellationToken = default);
}

/** 会话库修复: 导入/导出由宿主执行(它持有库), 客户端只是触发器。 */
public interface IWorkspaceRepair
{
    Task<RemoteRepairResult> ImportAsync(string? directory = null, CancellationToken cancellationToken = default);
    Task<RemoteRepairResult> ExportAsync(string sessionId, string? directory = null, CancellationToken cancellationToken = default);
}

/** Typed plugins capability; the connection owner controls its lifetime. */
public interface IWorkspacePlugins
{    Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken = default);
    Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken = default);
}

/** Typed network capability; the connection owner controls its lifetime. */
public interface IWorkspaceNetwork
{
    Task<RemoteOutboundProxyState> GetOutboundAsync(CancellationToken cancellationToken = default);
    Task<RemoteOutboundProxyState> SetOutboundAsync(RemoteOutboundProxySetRequest request, CancellationToken cancellationToken = default);
    Task<RemoteOutboundProxyProbeResult> ProbeOutboundAsync(RemoteOutboundProxyProbeRequest request, CancellationToken cancellationToken = default);
    Task ReloadAsync(CancellationToken cancellationToken = default);
}

/** Typed pty capability; the connection owner controls its lifetime. */
public interface IWorkspaceTerminals
{
    Task<string> StartPtyAsync(RemotePtyStartRequest request, CancellationToken cancellationToken = default);
    Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken = default);
    Task StopPtyAsync(string ptyId, CancellationToken cancellationToken = default);
    Task ResizePtyAsync(string ptyId, int columns, int rows, CancellationToken cancellationToken = default);
}

/** Typed software capability; the connection owner controls its lifetime. */
public interface IWorkspaceSoftware
{
    Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest = false, CancellationToken cancellationToken = default);
    Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default);
    Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force = false, Action<RemoteSoftwareEvent>? onEvent = null, string? planId = null, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default);
    Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default);
}

/**
 * 窗格目录: 窗格只在 UI 进程里, 而 pane_* 工具跑在宿主里, 于是 UI 把目录发布上去、宿主把输入排队回来。
 * 宿主不支持该能力时(错误窗格工具的老宿主)调用方按"无人认领"处理。
 */
public interface IWorkspacePanes
{
    Task PublishPanesAsync(RemotePaneWindow window, CancellationToken cancellationToken = default);
    Task RetractPanesAsync(string windowId, CancellationToken cancellationToken = default);

    /** 取走宿主排队的窗格输入; 没有就阻塞到有、超时或取消(取消按空结果处理)。 */
    Task<IReadOnlyList<RemotePaneInput>> PollPaneInputsAsync(string windowId, CancellationToken cancellationToken = default);
}

/**
 * 历史回读: 末尾 N 条或从某条起的一段, 由宿主按字节预算裁剪后再返回。
 * 老宿主没有这个能力时 GetCapability 返回 null, 调用方自己给一句可执行的提示。
 */
public interface IWorkspaceSessionHistory
{
    Task<RemoteSessionSnapshot> GetTailAsync(string sessionId, int tailCount, int maxBytes, CancellationToken cancellationToken = default);
    Task<long> TotalEventCountAsync(string sessionId, CancellationToken cancellationToken = default);
}

/** Host-owned sessions and decisions, independent of the transport used to reach them. */
public interface IWorkspaceHost
{
    HostHelloResponse Hello { get; }
    bool Supports(string capability);
    Task<long> PingAsync(CancellationToken cancellationToken = default);
    Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default);

    /** 请求宿主按正常收尾退出(重启宿主的第一步); 宿主不支持该动作时返回 false。 */
    Task<bool> ShutdownAsync(CancellationToken cancellationToken = default);
    IWorkspaceAgents Agent { get; }
    /** Optional typed extensions are owned by their domain module and advertised by the connected Host. */
    T? GetCapability<T>() where T : class;
    IWorkspaceFiles Files { get; }
    IWorkspaceGit Git { get; }
    IWorkspaceNotifications Notifications { get; }
    IWorkspaceSessionEditing SessionEditing { get; }
    IWorkspacePlugins Plugins { get; }
    IWorkspaceNetwork Network { get; }
    IWorkspaceTerminals Pty { get; }
    IWorkspaceSoftware Software { get; }
    Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default);
    /** Route/Provider 是可选的: 给了就按客户端的模型选择与端点建会话, 远端自己的配置只作兜底。 */
    Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null);
    Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken = default)
        => CreateSessionAsync(request.Cwd, cancellationToken, request.Route, request.Provider);
    Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null);
    Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default);
    IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default);
    Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default);
    Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, string? messageId, CancellationToken cancellationToken = default)
        => SendMessageAsync(sessionId, text, images, cancellationToken);
    Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default);
    IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default);
    Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false);
    Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null);
    Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default);

    /** 子代理树的变化; 老宿主没有这条推送时该流一直空着, 调用方自己退化到定时看护。 */
    IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default);

    Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken = default)
        => SessionEditing.EditQueuedMessageAsync(sessionId, messageId, text, cancellationToken);

    Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken = default)
        => SessionEditing.CancelQueuedMessageAsync(sessionId, messageId, cancellationToken);

    Task<RemoteSessionSummary> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn = null, bool? manualUnread = null, CancellationToken cancellationToken = default)
        => SessionEditing.SetSessionReadStateAsync(sessionId, acknowledgeThroughTurn, manualUnread, cancellationToken);
}

/** Optional 0.5.0 agent mesh capability (agents, rooms, channels). */
public interface IWorkspaceMesh
{
    Task<IReadOnlyList<AgentProfile>> ListAgentsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentDiscoveryEntry>> DiscoverAgentsAsync(AgentDiscoveryQuery? query = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<AgentDiscoveryEntry>>([]);
    Task<AgentExecutionSnapshot> DispatchAgentAsync(RemoteMeshDispatchRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("agent dispatch is not supported by this workspace host");
    Task<AgentOutputSnapshot> ReadAgentOutputAsync(RemoteMeshReadRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("agent output reading is not supported by this workspace host");
    Task<AgentExecutionSnapshot> WaitAgentAsync(RemoteMeshWaitRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("agent waiting is not supported by this workspace host");
    Task<bool> CancelAgentAsync(string targetId, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
    Task<HostBoardSnapshot> ReadBoardAsync(HostBoardReadRequest? request = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new HostBoardSnapshot("default", [], [], 0, false));
    Task<HostBoardMessageInfo> PostBoardAsync(HostBoardPostRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("board posting is not supported by this workspace host");
    Task<IReadOnlyList<LanPeerBeacon>> ListLanPeersAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<LanPeerBeacon>>([]);
    Task<AgentProfile> CreateAgentAsync(AgentProfileRegistration request, CancellationToken cancellationToken = default);
    Task<AgentProfile> WakeAgentAsync(string agentId, CancellationToken cancellationToken = default);
    Task<bool> SuspendAgentAsync(string agentId, CancellationToken cancellationToken = default);
    Task<AgentDeliveryResult> SendToAgentAsync(RemoteMeshSendRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CollaborationRoom>> ListRoomsAsync(CancellationToken cancellationToken = default);
    Task<CollaborationRoom> CreateRoomAsync(string name, RoomPolicy? policy = null, string? spaceId = null, CancellationToken cancellationToken = default);
    Task<CollaborationRoom> AddAgentToRoomAsync(string roomId, string agentId, string? displayName = null, CancellationToken cancellationToken = default);
    Task<CollaborationRoom> SetRoomParticipantRoleAsync(string roomId, string principalId, RoomRole role, string? displayName = null, CancellationToken cancellationToken = default);
    Task<RemoteRoomParticipantRemoval> RemoveRoomParticipantAsync(string roomId, string principalId, CancellationToken cancellationToken = default);
    Task<RoomMessage> PostRoomMessageAsync(string roomId, string body, string? targetAgentId = null, string? replyToMessageId = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RoomMessage>> ReadRoomMessagesAsync(string roomId, long afterSeq = 0, int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ChannelBinding>> ListChannelsAsync(CancellationToken cancellationToken = default);
    Task<ChannelBinding> BindChannelAsync(ChannelBinding binding, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AutomationTriggerRule>> ListTriggersAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<RemoteMeshChange> MeshChangesAsync(CancellationToken cancellationToken = default);
}
