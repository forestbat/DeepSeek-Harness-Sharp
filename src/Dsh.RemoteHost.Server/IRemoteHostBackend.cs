using Dsh.Ide;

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
    IRemoteNetworkBackend? Network { get; }
    IRemoteEditorBackend? Editor => null;
    IRemoteShareBackend? Share => null;
    IRemoteSoftwareBackend? Software => null;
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
    Task InterruptAsync(string sessionId, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken);
    Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken);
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
}

public interface IRemoteAgentBackend
{
    Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken);
    Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken);
    Task PromptAgentAsync(string sessionId, string text, CancellationToken cancellationToken);
    Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken);
    Task StopAgentAsync(string sessionId, CancellationToken cancellationToken);
    Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken);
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

public interface IRemoteEditorBackend
{
    IEditorService Service { get; }
    Dsh.Ide.Bridge.EditorClientDispatcher? Clients { get; }
    HostPathPolicy? Paths => null;
}

<<<<<<< HEAD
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
=======
public interface IRemoteSoftwareBackend
{
    Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing, Action<string>? progress, CancellationToken cancellationToken);
    Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken);
    Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken);
    Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force, Action<RemoteSoftwareEvent>? onEvent, CancellationToken cancellationToken);
    Task<bool> CancelAsync(string runId, CancellationToken cancellationToken);
    Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken);
>>>>>>> 8691589a (feat(remotehost,host): wire software domain RPC contracts, server, client, and host backend)
}


