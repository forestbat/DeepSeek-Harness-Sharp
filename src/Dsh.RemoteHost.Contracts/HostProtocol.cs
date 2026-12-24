using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Notifications;
using System.Reflection;
using System.Text.Json.Serialization;


namespace Dsh.RemoteHost;

/**
 * 远端工作区协议: 本地 GUI/CLI 与远端 `dsharp host --serve` 之间的握手、能力与推送方法名。
 * 帧格式由 Dsh.Transport(JsonRpcPeer) 提供; 这里只定义方法名与 DTO。
 */
public static class HostProtocol
{
    private const char CommitSeparator = '+';

    /**
     * 线协议版本: 只在帧格式/握手/既有方法的语义发生不兼容变化时递增, 不匹配时握手显式拒绝。
     * 新增的方法、推送与可选字段不改版本, 由握手响应与 host.info 里的 capabilities 声明(见 HostProtocolCatalog)。
     */
    public const int Version = 3;

    /** Release identity shared by the host, client, Fleet and GUI; the build appends "+commit". */
    public static string ReleaseVersion { get; } = ReleaseVersionOf(typeof(HostProtocol).Assembly);

    public const string PendingBroadcastCapability = "pending.broadcast";
    public const string SessionRegistryCapability = "sessions.registry";
    public const string MessageCorrelationCapability = "sessions.messageId";
    public const string SessionOptionsCapability = "sessions.createOptions";

    /** 宿主能被客户端请求退出(重启宿主用): 客户端据此决定要不要显示"重启宿主"。 */
    public const string LifecycleCapability = "host.lifecycle";

    /**
     * 会话历史能否按**日志字节**取: 宿主只切压缩字节, 客户端自己解压解析。
     *
     * 线缆体积因此等于日志压缩后的体积(几十万条事件也就十几 MB), 宿主也不必把事件物化再序列化。
     * 客户端复用读日志的同一套解析代码, 投影实现仍然只有一份。
     */
    public const string LogSliceCapability = "sessions.logslice";

    /**
     * 会话历史能否按**日志字节区间**取: 宿主按帧索引切一段连续字节, 客户端按字节偏移并发取 K 段。
     *
     * 与 LogSliceCapability 的区别只在"谁来定一段有多大": 前者按事件条数分页(客户端得先知道一页多少条),
     * 这里由字节偏移定界, 段数由客户端按本机核数与日志总字节算出, 协议里不再有页大小。
     */
    public const string LogChunkCapability = "sessions.logchunk";

    /**
     * 日志字节能不能走**二进制通道**而不是 JSON 文本: 只有两端都立在多路复用流上(见 MultiplexedRpcLink)才有。
     *
     * 走过浏览器中继的连接不宣告这个能力 —— 中继转的是 JSON-RPC 文本帧, 没有通道可言, 那里继续走 base64。
     */
    public const string LogChunkChannelCapability = "sessions.logchunk.channel";

    /*
     * 历史一段多大, 由**日志总字节数**与**客户端并行度**算出: 客户端取整段时用 ceil(总字节 / 核数) 当一段,
     * 段边界再吸附到帧起点(帧边界只落在行边界上)。协议与宿主都不再有页条数、页字节数这类常量:
     * 一页该多大是"这次搬运有多少字节、能开几路"的函数, 不是常量。
     * 事件快照那条老路(不支持按字节取的老宿主)同理: 没给条数/字节上限时按日志的帧边界给一页,
     * 客户端再按已到的序号续取。
     */

    public const string MethodHello = "host.hello";
    public const string MethodPing = "host.ping";
    public const string MethodInfo = "host.info";
    public const string MethodShutdown = "host.shutdown";
    public const string MethodSessionList = "host.session.list";
    public const string MethodSessionCreate = "host.session.create";
    public const string MethodSessionResume = "host.session.resume";
    public const string MethodSessionSubscribe = "host.session.subscribe";
    public const string MethodSessionUnsubscribe = "host.session.unsubscribe";
    public const string MethodSessionMessage = "host.session.message";
    public const string MethodSessionInterrupt = "host.session.interrupt";
    public const string MethodSessionSnapshot = "host.session.snapshot";

    /** 日志字节切片: 与快照同形, 但载荷是压缩后的日志字节而不是事件对象。 */
    public const string MethodSessionLogSlice = "host.session.logslice";

    /** 日志字节**区间**: 按字节偏移取一段从帧边界开始的连续字节(见 LogChunkCapability)。 */
    public const string MethodSessionLogChunk = "host.session.logchunk";

    public const string MethodToolsList = "host.tools.list";
    public const string MethodApprovalRespond = "host.approval.respond";
    public const string MethodQuestionRespond = "host.question.respond";


    public const string MethodPendingList = "host.pending.list";
    public const string MethodSessionsList = "host.sessions.list";


    /** 服务端 -> 客户端 推送。 */
    public const string NotificationEvent = "host.event";
    public const string NotificationPendingChanged = "host.pending.changed";
    public const string NotificationSessionsChanged = "host.sessions.changed";

    /** 子代理树变了(某个子会话开跑或收尾): 客户端据此刷新子树, 不必轮询。旧宿主不发这条, 客户端退回定时看护。 */
    public const string NotificationSubagentsChanged = "host.subagents.changed";

    private static string ReleaseVersionOf(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var cut = informational.IndexOf(CommitSeparator);
        var version = cut >= 0 ? informational[..cut] : informational;
        return version.Length > 0 ? version : "0.0.0";
    }
}


/** Peer authorization proof carried on Hello when connecting under a scoped HostShare lease. */
public sealed record HostShareHelloAuth(
    string PeerNodeId,
    string SpaceId,
    long TimestampUnixMs,
    string Nonce,
    string SignatureHex,
    string? InviteToken = null);

/** 握手请求: 客户端声明的协议版本与 token; ClientName 是客户端自报的显示名(如 "gui@laptop"), 用于标注由谁回答了审批。 */
public sealed record HostHelloRequest(string? Token, int ProtocolVersion, string? ClientName = null, HostShareHelloAuth? ShareAuth = null);

/** 握手响应: 服务端版本; Mismatch 非空即拒绝(附原因); ConnectionId 是本连接在 host 内的唯一标识。 */
public sealed record HostHelloResponse(
    bool Ok,
    int ProtocolVersion,
    string HostVersion,
    string? Mismatch,
    IReadOnlyList<string>? Capabilities = null,
    string? ConnectionId = null,
    /**
     * 本连接是否以 share 租约身份接入: 只有对端真的按空间作用域授权时才为 true。
     * 客户端带 ShareAuth 而这里为 false, 说明对端忽略了该字段(旧版本), 此时绝不能按租约继续用。
     */
    bool ShareScoped = false);

/** 服务端信息。 */
public sealed record HostInfo(int ProtocolVersion, string HostVersion, string Platform, string HomeRoot, IReadOnlyList<string>? Capabilities = null);

/** 源生成的 JSON 上下文(AOT/裁剪安全)。 */
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(HostHelloRequest))]
[JsonSerializable(typeof(HostShareHelloAuth))]
// 中继与错误数据里会直接出现原始 JSON; StreamJsonRpc 的 JSON-RPC 外壳也按这两种类型序列化。
[JsonSerializable(typeof(System.Text.Json.JsonElement))]
[JsonSerializable(typeof(StreamJsonRpc.Protocol.CommonErrorData))]
[JsonSerializable(typeof(HostHelloResponse))]
[JsonSerializable(typeof(HostInfo))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(RemoteSessionSummary))]
[JsonSerializable(typeof(RemoteSessionEvent))]
[JsonSerializable(typeof(SessionHeader))]
[JsonSerializable(typeof(SessionEvent))]
[JsonSerializable(typeof(RemoteSessionSnapshot))]
[JsonSerializable(typeof(RemoteSessionSnapshotRequest))]
[JsonSerializable(typeof(RemoteLogSlice))]
[JsonSerializable(typeof(RemoteLogSliceRequest))]
[JsonSerializable(typeof(RemoteLogChunk))]
[JsonSerializable(typeof(RemoteLogChunkRequest))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(RemoteApprovalRequest))]
[JsonSerializable(typeof(RemoteApprovalResponse))]
[JsonSerializable(typeof(RemoteQuestionRequest))]
[JsonSerializable(typeof(RemoteQuestionItem))]
[JsonSerializable(typeof(RemoteQuestionOption))]
[JsonSerializable(typeof(RemoteQuestionResponse))]
[JsonSerializable(typeof(RemoteQuestionAnswerItem))]
[JsonSerializable(typeof(IReadOnlyList<RemoteQuestionItem>))]
[JsonSerializable(typeof(IReadOnlyList<RemoteQuestionAnswerItem>))]
[JsonSerializable(typeof(IReadOnlyList<RemoteQuestionOption>))]
[JsonSerializable(typeof(RemoteSessionCreateRequest))]
[JsonSerializable(typeof(RemoteSessionRef))]
[JsonSerializable(typeof(RemoteProviderSpec))]
[JsonSerializable(typeof(RemoteProviderModel))]
[JsonSerializable(typeof(RemoteModelRoute))]
[JsonSerializable(typeof(RemoteModelMetadata))]
[JsonSerializable(typeof(RemoteSubscribeRequest))]
[JsonSerializable(typeof(RemoteSubscriptionRef))]
[JsonSerializable(typeof(RemoteEventFrame))]
[JsonSerializable(typeof(RemoteMessageRequest))]
[JsonSerializable(typeof(RemoteImageBlock))]
[JsonSerializable(typeof(IReadOnlyList<RemoteImageBlock>))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSessionSummary>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(RemotePendingList))]
[JsonSerializable(typeof(RemotePendingResolved))]
[JsonSerializable(typeof(RemotePendingChange))]
[JsonSerializable(typeof(RemoteSessionSummary))]
[JsonSerializable(typeof(RemoteSessionChange))]
[JsonSerializable(typeof(RemoteSubagentChange))][JsonSerializable(typeof(IReadOnlyList<RemoteSessionSummary>))]
[JsonSerializable(typeof(IReadOnlyList<RemoteApprovalRequest>))]
[JsonSerializable(typeof(IReadOnlyList<RemoteQuestionRequest>))]
public partial class HostProtocolJsonContext : JsonSerializerContext;




/** Optional Agent wire contract; method and capability values are stable. */
public static class AgentProtocol
{
    public const string Capability = "agent.sessions";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodAgentCatalog, MethodAgentStart, MethodAgentPrompt, MethodAgentCancel, MethodAgentStop, MethodAgentResume]);

    public const string MethodAgentCatalog = "host.agent.catalog";
    public const string MethodAgentStart = "host.agent.start";
    public const string MethodAgentPrompt = "host.agent.prompt";
    public const string MethodAgentCancel = "host.agent.cancel";
    public const string MethodAgentStop = "host.agent.stop";
    public const string MethodAgentResume = "host.agent.resume";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteAgentCatalogEntry))]
[JsonSerializable(typeof(IReadOnlyList<RemoteAgentCatalogEntry>))]
[JsonSerializable(typeof(RemoteAgentStartRequest))]
[JsonSerializable(typeof(RemoteAgentPrompt))]
[JsonSerializable(typeof(RemoteSessionSummary))]
[JsonSerializable(typeof(RemoteSessionRef))]
[JsonSerializable(typeof(bool))]
public partial class AgentProtocolJsonContext : JsonSerializerContext;




/** Optional Files wire contract; method and capability values are stable. */
public static class FilesProtocol
{
    public const string Capability = "fs.transfer";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodFileRead, MethodFileWrite, MethodFileList, MethodFsStat, MethodFsMkdir, MethodFsRename, MethodFsDelete,
            MethodFsUploadBegin, MethodFsUploadChunk, MethodFsUploadCommit, MethodFsUploadAbort, MethodFsDownload]);

    public const string MethodFileRead = "host.file.read";
    public const string MethodFileWrite = "host.file.write";
    public const string MethodFileList = "host.file.list";
    public const string MethodFsStat = "host.fs.stat";
    public const string MethodFsMkdir = "host.fs.mkdir";
    public const string MethodFsRename = "host.fs.rename";
    public const string MethodFsDelete = "host.fs.delete";
    public const string MethodFsUploadBegin = "host.fs.upload.begin";
    public const string MethodFsUploadChunk = "host.fs.upload.chunk";
    public const string MethodFsUploadCommit = "host.fs.upload.commit";
    public const string MethodFsUploadAbort = "host.fs.upload.abort";
    public const string MethodFsDownload = "host.fs.download";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteFilePath))]
[JsonSerializable(typeof(RemoteFileContent))]
[JsonSerializable(typeof(RemoteDirectoryEntry))]
[JsonSerializable(typeof(RemoteDirectoryListing))]
[JsonSerializable(typeof(IReadOnlyList<RemoteDirectoryEntry>))]
[JsonSerializable(typeof(RemoteFileStat))]
[JsonSerializable(typeof(RemoteFsRename))]
[JsonSerializable(typeof(RemoteFsDelete))]
[JsonSerializable(typeof(RemoteUploadBegin))]
[JsonSerializable(typeof(RemoteUploadRef))]
[JsonSerializable(typeof(RemoteUploadChunk))]
[JsonSerializable(typeof(RemoteUploadCommit))]
[JsonSerializable(typeof(RemoteDownloadRequest))]
[JsonSerializable(typeof(RemoteFileChunk))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(long))]
public partial class FilesProtocolJsonContext : JsonSerializerContext;



/** Optional Git wire contract; method and capability values are stable. */
public static class GitProtocol
{
    public const string Capability = "git.inspect";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodGitStatus, MethodGitDiff, MethodGitLog, MethodGitWorktreeList, MethodGitWorktreeAdd, MethodGitWorktreeRemove]);

    public const string MethodGitStatus = "host.git.status";
    public const string MethodGitDiff = "host.git.diff";
    public const string MethodGitLog = "host.git.log";
    public const string MethodGitWorktreeList = "host.git.worktree.list";
    public const string MethodGitWorktreeAdd = "host.git.worktree.add";
    public const string MethodGitWorktreeRemove = "host.git.worktree.remove";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteGitRequest))]
[JsonSerializable(typeof(RemoteGitDiffRequest))]
[JsonSerializable(typeof(RemoteGitLogRequest))]
[JsonSerializable(typeof(RemoteGitWorktreeAdd))]
[JsonSerializable(typeof(RemoteGitWorktreeRemove))]
[JsonSerializable(typeof(GitStatus))]
[JsonSerializable(typeof(GitDiff))]
[JsonSerializable(typeof(IReadOnlyList<GitCommitSummary>))]
[JsonSerializable(typeof(GitWorktree))]
[JsonSerializable(typeof(IReadOnlyList<GitWorktree>))]
[JsonSerializable(typeof(bool))]
public partial class GitProtocolJsonContext : JsonSerializerContext;



/** Optional target-host outbound network configuration contract. */
public static class NetworkProtocol
{
    public const string Capability = "network.outbound";
    public const string CancellableProbeCapability = "network.outbound.probe.cancel";
    public const string ReloadCapability = "network.reload";
    public const string MethodReload = "host.network.reload";
    public const int RevisionConflict = -32009;
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodOutboundGet, MethodOutboundSet, MethodOutboundProbe, MethodOutboundProbeCancel]);

    public const string MethodOutboundGet = "host.network.outbound.get";
    public const string MethodOutboundSet = "host.network.outbound.set";
    public const string MethodOutboundProbe = "host.network.outbound.probe";
    public const string MethodOutboundProbeCancel = "host.network.outbound.probe.cancel";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(RemoteOutboundProxySettings))]
[JsonSerializable(typeof(RemoteOutboundProxyState))]
[JsonSerializable(typeof(RemoteOutboundProxySetRequest))]
[JsonSerializable(typeof(RemoteOutboundProxyProbeRequest))]
[JsonSerializable(typeof(RemoteOutboundProxyProbeCancelRequest))]
[JsonSerializable(typeof(RemoteOutboundProxyProbeResult))]
public partial class NetworkProtocolJsonContext : JsonSerializerContext;



/** Optional Notifications wire contract; method and capability values are stable. */
public static class NotificationsProtocol
{
    public const string Capability = "notify.history";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodNotifyList, MethodNotifyMarkRead]);

    public const string MethodNotifyList = "host.notify.list";
    public const string MethodNotifyMarkRead = "host.notify.markRead";
    public const string NotificationNotifyChanged = "host.notify.changed";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteNotifyQuery))]
[JsonSerializable(typeof(RemoteNotifyPage))]
[JsonSerializable(typeof(RemoteNotifyMarkRead))]
[JsonSerializable(typeof(RemoteNotificationChange))]
[JsonSerializable(typeof(NotificationRecord))]
[JsonSerializable(typeof(int))]
public partial class NotificationsProtocolJsonContext : JsonSerializerContext;



/** Optional Plugins wire contract; method and capability values are stable. */
public static class PluginsProtocol
{
    public const string Capability = "plugins.manage";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodPluginsList, MethodPluginPermission]);

    public const string MethodPluginsList = "host.plugins.list";
    public const string MethodPluginPermission = "host.plugins.permission";
}

/**
 * 会话库修复域: 导入/导出必须由持有库的那个进程执行, 客户端只发命令。
 * 对应 `plans/会话库与宿主拓扑-2026-12-08.md` §6.2。
 */
public static class RepairProtocol
{
    public const string Capability = "host.repair";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodRepairImport, MethodRepairExport]);

    /** 从 jsonl 目录补导进会话库(目录缺省 = 存储根的 sessions)。 */
    public const string MethodRepairImport = "host.repair.import";

    /** 把会话库里的一份会话导出成 jsonl(目录缺省 = 存储根的 exports)。 */
    public const string MethodRepairExport = "host.repair.export";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteRepairRequest))]
[JsonSerializable(typeof(RemoteRepairResult))]
public partial class RepairProtocolJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemotePluginInfo))]
[JsonSerializable(typeof(IReadOnlyList<RemotePluginInfo>))]
[JsonSerializable(typeof(RemotePluginPermissionRequest))]
[JsonSerializable(typeof(string))]
public partial class PluginsProtocolJsonContext : JsonSerializerContext;



/** Optional Pty wire contract; method and capability values are stable. */
public static class PtyProtocol
{
    public const string Capability = "pty.daemon";
    public const string ResizeCapability = "pty.resize";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodPtyStart, MethodPtyWrite, MethodPtyStop, MethodPtyAttach, MethodPtyDetach, MethodPtyResize]);

    public const string MethodPtyStart = "host.pty.start";
    public const string MethodPtyWrite = "host.pty.write";
    public const string MethodPtyStop = "host.pty.stop";
    public const string MethodPtyAttach = "host.pty.attach";
    public const string MethodPtyDetach = "host.pty.detach";
    public const string MethodPtyResize = "host.pty.resize";
    public const string NotificationPtyOutput = "host.pty.output";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemotePtyStartRequest))]
[JsonSerializable(typeof(RemotePtyRef))]
[JsonSerializable(typeof(RemotePtyInput))]
[JsonSerializable(typeof(RemotePtyOutput))]
[JsonSerializable(typeof(RemotePtyResize))]
[JsonSerializable(typeof(RemotePtyAttachRequest))]
[JsonSerializable(typeof(RemotePtyFrame))]
[JsonSerializable(typeof(RemoteSubscriptionRef))]
[JsonSerializable(typeof(bool))]
public partial class PtyProtocolJsonContext : JsonSerializerContext;



/**
 * 窗格域: 窗格只存在于 UI 进程里, 而 pane_list/pane_read/pane_send 工具跑在宿主里。
 * 两个方向各一条: UI 把窗格目录与尾行发布上来(宿主据此回答读取), 宿主把要应用的输入排队等 UI 取走。
 */
public static class PaneProtocol
{
    public const string Capability = "pane.registry";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodPanePublish, MethodPaneRetract, MethodPanePoll]);

    public const string MethodPanePublish = "host.pane.publish";
    public const string MethodPaneRetract = "host.pane.retract";
    /** 长轮询: 有下发输入就立刻返回, 没有就等到超时或连接断开。 */
    public const string MethodPanePoll = "host.pane.poll";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemotePaneWindow))]
[JsonSerializable(typeof(RemotePane))]
[JsonSerializable(typeof(IReadOnlyList<RemotePane>))]
[JsonSerializable(typeof(RemotePaneRef))]
[JsonSerializable(typeof(RemotePaneInput))]
[JsonSerializable(typeof(IReadOnlyList<RemotePaneInput>))]
[JsonSerializable(typeof(bool))]
public partial class PaneProtocolJsonContext : JsonSerializerContext;

/** Optional SessionEditing wire contract; method and capability values are stable. */
public static class SessionEditingProtocol
{
    public const string Capability = "session.editing";
    public const string InboxCapability = "session.inbox";
    public const string ReadStateCapability = "session.readState";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodSessionCommand, MethodSessionCommands, MethodSessionRename, MethodSessionDelete, MethodSessionApprovalPolicy, MethodSessionSubagents, MethodSessionTimeline, MethodSessionSearch,
         MethodSessionInboxEdit, MethodSessionInboxCancel, MethodSessionReadState]);

    public const string MethodSessionCommand = "host.session.command";
    public const string MethodSessionCommands = "host.session.commands";
    public const string MethodSessionRename = "host.session.rename";
    public const string MethodSessionDelete = "host.session.delete";
    public const string MethodSessionApprovalPolicy = "host.session.approvalPolicy";
    public const string MethodSessionSubagents = "host.session.subagents";
    public const string MethodSessionTimeline = "host.session.timeline";
    public const string MethodSessionSearch = "host.session.search";
    public const string MethodSessionInboxEdit = "host.session.inbox.edit";
    public const string MethodSessionInboxCancel = "host.session.inbox.cancel";
    public const string MethodSessionReadState = "host.session.readState";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteCommandRequest))]
[JsonSerializable(typeof(RemoteCommandResult))]
[JsonSerializable(typeof(RemoteCommandDescriptor))]
[JsonSerializable(typeof(IReadOnlyList<RemoteCommandDescriptor>))]
[JsonSerializable(typeof(RemoteSessionRenameRequest))]
[JsonSerializable(typeof(RemoteSessionPolicyRequest))]
[JsonSerializable(typeof(RemoteSubagentInfo))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSubagentInfo>))]
[JsonSerializable(typeof(RemoteTimelineEntry))]
[JsonSerializable(typeof(IReadOnlyList<RemoteTimelineEntry>))]
[JsonSerializable(typeof(RemoteSessionSearchRequest))]
[JsonSerializable(typeof(RemoteSessionSearchHit))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSessionSearchHit>))]
[JsonSerializable(typeof(RemoteInboxEditRequest))]
[JsonSerializable(typeof(RemoteInboxCancelRequest))]
[JsonSerializable(typeof(RemoteInboxMutationResult))]
[JsonSerializable(typeof(RemoteSessionReadStateRequest))]
[JsonSerializable(typeof(RemoteSessionSummary))]
[JsonSerializable(typeof(RemoteSessionRef))]
[JsonSerializable(typeof(bool))]
public partial class SessionEditingProtocolJsonContext : JsonSerializerContext;


/** Optional Software management wire contract; method and capability values are stable. */
public static class SoftwareProtocol
{
    public const string Capability = "software.manage";
    public const string RecommendedBundleId = "dsh-recommended";
    public static IReadOnlyList<string> Methods { get; } = Array.AsReadOnly<string>(
        [MethodStatus, MethodPlan, MethodRun, MethodCancel, MethodExplain]);

    public const string MethodStatus = "host.software.status";
    public const string MethodPlan = "host.software.plan";
    public const string MethodRun = "host.software.run";
    public const string MethodCancel = "host.software.cancel";
    public const string MethodExplain = "host.software.explain";
    public const string NotificationEvent = "host.software.event";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(RemoteSoftwareStatusRequest))]
[JsonSerializable(typeof(RemoteSoftwareItem))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSoftwareItem>))]
[JsonSerializable(typeof(RemoteSoftwareSnapshot))]
[JsonSerializable(typeof(RemoteSoftwarePlanRequest))]
[JsonSerializable(typeof(RemoteSoftwarePlanStep))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSoftwarePlanStep>))]
[JsonSerializable(typeof(RemoteSoftwarePlanUnit))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSoftwarePlanUnit>))]
[JsonSerializable(typeof(RemoteSoftwareSkippedItem))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSoftwareSkippedItem>))]
[JsonSerializable(typeof(RemoteSoftwareLowSpace))]
[JsonSerializable(typeof(IReadOnlyList<RemoteSoftwareLowSpace>))]
[JsonSerializable(typeof(RemoteSoftwarePlan))]
[JsonSerializable(typeof(RemoteSoftwareRunRequest))]
[JsonSerializable(typeof(RemoteSoftwareRunResult))]
[JsonSerializable(typeof(RemoteSoftwareEvent))]
[JsonSerializable(typeof(RemoteSoftwareCancelRequest))]
[JsonSerializable(typeof(RemoteSoftwareExplainRequest))]
[JsonSerializable(typeof(RemoteSoftwareExplain))]
[JsonSerializable(typeof(bool))]
public partial class SoftwareProtocolJsonContext : JsonSerializerContext;


/** Semantic names for all known wire capabilities; a host advertises only its installed domains. */
public static class HostProtocolCatalog
{
    public static IReadOnlyDictionary<string, string> KnownCapabilities { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PendingBroadcast"] = HostProtocol.PendingBroadcastCapability,
            ["DecisionCancellation"] = DecisionProtocol.Capability,
            ["SessionRegistry"] = HostProtocol.SessionRegistryCapability,
            ["SessionMessageCorrelation"] = HostProtocol.MessageCorrelationCapability,
            ["SessionCreateOptions"] = HostProtocol.SessionOptionsCapability,
            ["Pty"] = PtyProtocol.Capability,
            ["PtyResize"] = PtyProtocol.ResizeCapability,
            ["AgentSessions"] = AgentProtocol.Capability,
            ["GitInspect"] = GitProtocol.Capability,
            ["FsTransfer"] = FilesProtocol.Capability,
            ["NotifyHistory"] = NotificationsProtocol.Capability,
            ["SessionEditing"] = SessionEditingProtocol.Capability,
            ["SessionInbox"] = SessionEditingProtocol.InboxCapability,
            ["SessionReadState"] = SessionEditingProtocol.ReadStateCapability,
            ["PluginManagement"] = PluginsProtocol.Capability,
            ["NetworkOutbound"] = NetworkProtocol.Capability,
            ["NetworkProbeCancellation"] = NetworkProtocol.CancellableProbeCapability,
            ["NetworkReload"] = NetworkProtocol.ReloadCapability,
            ["SoftwareManage"] = SoftwareProtocol.Capability,
            ["AgentMesh"] = MeshProtocol.CapabilityMesh,
            ["CollabRooms"] = MeshProtocol.CapabilityRooms,
            ["ChannelsIngress"] = MeshProtocol.CapabilityChannels,
            ["LogSlice"] = HostProtocol.LogSliceCapability,
            ["LogChunk"] = HostProtocol.LogChunkCapability,
        });
}

