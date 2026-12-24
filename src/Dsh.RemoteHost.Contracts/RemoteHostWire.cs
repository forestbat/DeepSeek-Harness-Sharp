using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Llm;
using Dsh.Notifications;
using Dsh.Transport;
using System.Text.Json;


namespace Dsh.RemoteHost;


/**
 * One host stream item: the authoritative session event, a reset marker before a full replay,
 * or a truncation marker that only carries how many events survive (§D: revert is incremental).
 */
public sealed record RemoteSessionEvent(
    string SessionId,
    SessionEvent? Event = null,
    bool Reset = false);


/** 每个读者有独立订阅标识，历史和实时事件均由 Host 提供。 */
public sealed record RemoteSubscribeRequest(string SessionId, long FromSeq, string SubscriptionId);

public sealed record RemoteSubscriptionRef(string SubscriptionId);

public readonly record struct RemoteEventFrame(string SubscriptionId, RemoteSessionEvent Event);


/**
 * 会话历史分页请求: 从 FromEvent 起返回装得进 MaxBytes 的一段; 响应里的 TotalEventCount 让客户端接着取下一页。
 * MaxEvents 是可选条数上限(0 表示不限条数): 手机只要一屏十几条,
 * 只靠字节预算的话一页能装上千条, 传回来的绝大部分立刻被丢掉。
 * MaxBytes 与 MaxEvents 都为 0 时宿主按日志自己的帧边界给一页(未落盘的尾巴整段给), 不会把剩余事件无限地一次交出去。
 * 协议里因此没有"一页多大"这个数 —— 它是这次搬运的参数, 不是协议常量。
 */
public sealed record RemoteSessionSnapshotRequest(string SessionId, long FromEvent = 0, int MaxBytes = 0, int MaxEvents = 0);

/**
 * 会话历史的一页; TotalEventCount 是整段历史的条数, 客户端据此取完剩余各页。
 *
 * LogLength / LogRevision 是这份日志的**修订标识**(已落盘字节数 + 文件的长度/时间戳戳记),
 * 客户端据此判定自己手里的投影缓存还对不对得上: 日志只追加, 长度不会变小; 回退会把日志截短,
 * 于是长度变小或戳记变化都让缓存自然失效。旧宿主不给这两个字段(0 / 空), 客户端就永远不命中。
 *
 * InheritedEventCount 是日志开头那段**继承自父会话**的事件条数(fork / 续接出来的子会话):
 * 只读的子会话视图据此跳过父会话历史, 不然子会话转录里会混进父会话的内容。旧宿主给 0, 即"整段都是自有"。
 */
public sealed record RemoteSessionSnapshot(
    SessionHeader Header,
    IReadOnlyList<SessionEvent> Events,
    long TotalEventCount,
    string? ApprovalPolicy = null,
    long LogLength = 0,
    string LogRevision = "",
    long InheritedEventCount = 0);

/**
 * 日志字节切片请求: 从 FromEvent 起最多 MaxEvents 条事件的**压缩字节**。
 *
 * 与快照请求同形, 区别只在响应载荷: 快照是事件对象(宿主物化 + JSON), 切片是日志里那几帧原样字节。
 * 传字节让线缆体积等于日志压缩体积 —— 七十多万条事件的会话也就十几 MB。
 */
public sealed record RemoteLogSliceRequest(string SessionId, long FromEvent = 0, int MaxEvents = 0);

/**
 * 一段日志字节切片: Bytes 是头帧 + 覆盖 [FromSeq, FromSeq + EventCount) 的事件帧原样字节。
 *
 * 客户端用读日志的同一套代码解压解析(SessionLogSliceParser), 因此投影实现只有一份。
 * EventCount 可能大于请求的条数(帧边界只落在行边界上, 一帧可能多带几条), 客户端按序号自行裁剪。
 */
public sealed record RemoteLogSlice(
    byte[] Bytes,
    SessionHeader Header,
    long FromSeq,
    int EventCount,
    long TotalEventCount,
    string? ApprovalPolicy = null,
    string ContentHash = "");

/**
 * 日志字节**区间**请求: 从 FromByte 起最多 MaxBytes 字节。MaxBytes 为 0 表示到日志末尾。
 *
 * 段的大小由调用方按"日志总字节 / 并行度"算出(见 HostProtocol.LogChunkCapability), 协议里没有页大小常量。
 */
public sealed record RemoteLogChunkRequest(string SessionId, long FromByte, int MaxBytes, string? ChannelName = null);

/**
 * 一段日志字节区间: 起点**吸附到帧边界**, 于是相邻两段可能重叠几个字节。
 *
 * Bytes 是头帧 + 从覆盖 FromByte 的那一帧起、装到 MaxBytes 为止的连续帧字节(原样, 不解压)。
 * FromByte 是这段字节在日志里的真实起点(请求落在帧中间时它会小于请求值); NextByte 是它的结束偏移,
 * 下一段从这里开始。客户端按 FromSeq 与 EventCount 去重拼接(不按字节偏移), 用 ContentHash 校验整段。
 */
public sealed record RemoteLogChunk(
    byte[] Bytes,
    SessionHeader Header,
    long FromByte,
    long NextByte,
    long TotalBytes,
    long FromSeq,
    int EventCount,
    long TotalEventCount,
    string ContentHash,
    string? ApprovalPolicy = null,
    /** 走二进制通道时字节不在这条消息里: 客户端按这个名字接受通道并读到流末。 */
    string? ChannelName = null,
    /** 通道上实际要发送的字节数(未知/旧宿主为 0): 接收端据此把通道流控窗口设成一次传输的大小。 */
    int ByteCount = 0);


/** 远端发起的审批/问答: 需本地决策, 用 RequestId 回填。 */
public sealed record RemoteApprovalRequest(string RequestId, string SessionId, string Tool, string? Arguments, string? Reason, string? Impact = null, RemoteApprovalAvailability? Availability = null);

/** Per-request choices that the provider can represent without changing the user's requested scope. */
public readonly record struct RemoteApprovalAvailability(bool AllowOnce, bool AllowForSession, bool Reject);

public sealed record RemoteQuestionOption(string Label, string? Description, string? Value = null, bool Disabled = false, bool Default = false);

public sealed record RemoteQuestionItem(
    string Id,
    string Question,
    string? Detail,
    string? Header,
    IReadOnlyList<RemoteQuestionOption> Options,
    bool MultiSelect,
    bool AllowCustom = true);

public sealed record RemoteQuestionRequest(string RequestId, string SessionId, IReadOnlyList<RemoteQuestionItem> Questions);

public sealed record RemoteQuestionAnswerItem(string Id, IReadOnlyList<string> Selected, string? Custom);

public sealed record RemoteQuestionResponse(string RequestId, IReadOnlyList<RemoteQuestionAnswerItem> Answers, string Status = "answered", string? Reason = null);

/**
 * 客户端当前的模型选择: 远端会话的 provider/model/推理强度一律以客户端为准, 宿主自己的 settings.yaml 只作兜底。
 * 缺省(或 provider/model 为空)表示沿用宿主配置。
 */
public sealed record RemoteModelRoute(string Provider, string Model, string? ReasoningEffort = null, RemoteModelMetadata? Metadata = null);

/**
 * 客户端解析出的模型元数据(推理档位/上下文窗口/输出上限)。
 * 远端宿主可能没有同名模型的目录快照或探测缓存, 那时它会认为模型"不支持推理强度", 由客户端补齐即可。
 */
public sealed record RemoteModelMetadata(
    IReadOnlyList<string>? ReasoningEfforts = null,
    string? DefaultReasoningEffort = null,
    int? ContextWindow = null,
    int? MaxOutputTokens = null);

/** 客户端声明的一条模型覆盖信息(显示名/系统提示/上下文窗口/输出上限)。 */
public sealed record RemoteProviderModel(
    string Id,
    string? Name = null,
    string? SystemPromptUpdate = null,
    int? ContextWindow = null,
    int? MaxOutputTokens = null);

/**
 * 客户端 settings.yaml 里的 provider 定义。远端宿主可能根本没有这条配置(甚至连 settings.yaml 都没有),
 * 由客户端随请求带上, 宿主据此在会话上按需注册适配器 —— 同一个宿主可以被多个用不同 key 的客户端同时使用。
 *
 * AuthToken 是账号登录换来的平台令牌(走 x-dsh-auth-token): 宿主自己没有登录态, 而远端落盘等于把这台机器上
 * 任何能读 home 的进程都变成"已登录", 所以它只随请求进来、只活在该会话的适配器内存里, 绝不持久化。
 */
public sealed record RemoteProviderSpec(
    string Id,
    string? Type = null,
    string? BaseUrl = null,
    string? ApiKey = null,
    string? ApiKeyEnv = null,
    string? AuthToken = null,
    JsonElement? RequestBody = null,
    bool? ModelsOnly = null,
    IReadOnlyList<RemoteProviderModel>? Models = null);

public sealed record RemoteSessionCreateRequest(
    string Cwd,
    RemoteModelRoute? Route = null,
    RemoteProviderSpec? Provider = null,
    int? DelegationDepth = null);

public sealed record RemoteSessionRef(string SessionId, RemoteModelRoute? Route = null, RemoteProviderSpec? Provider = null);

public sealed record RemoteMessageRequest(
    string SessionId,
    string Text,
    IReadOnlyList<RemoteImageBlock>? Images = null,
    string? MessageId = null);

/** 远端消息里的一张图片: 字节经 base64 传输, 由远端落进附件库后作为 ImageBlock 发给会话。 */
public sealed record RemoteImageBlock(string MediaType, int Width, int Height, string? Name, string Base64);

public sealed record RemoteApprovalResponse(
    string RequestId,
    bool Allow,
    string? Reason,
    bool RememberForSession = false,
    bool Cancelled = false,
    /** 答复者自己所在的会话(agent 代答时带上, 事后能追到是谁): 可选, 旧宿主忽略。 */
    string? ActorSessionId = null);


/** 全部未决的审批与问答(host.pending.list), 也是新连接补发的内容。 */
public sealed record RemotePendingList(IReadOnlyList<RemoteApprovalRequest> Approvals, IReadOnlyList<RemoteQuestionRequest> Questions);

/** 完整权威待决投影; Resolution 仅携带本次结局的审计信息。 */
public sealed record RemotePendingChange(RemotePendingList Pending, RemotePendingResolved? Resolution = null);

/** 未决请求的结局: Kind 见 PendingKinds, Resolution 见 PendingResolutions; 由 host 取消时 ResolvedBy 为 "host"、ResolvedByConnection 为空。 */
public sealed record RemotePendingResolved(
    string RequestId,
    string Kind,
    string SessionId,
    string Resolution,
    string ResolvedBy,
    string? ResolvedByConnection,
    /** 答复者是谁(见 PendingActorKinds); 旧宿主不给, 客户端按 owner 处理。 */
    string? ResolvedByKind = null,
    /** 代答的 agent 所在的会话; 人直接点的时候为空。 */
    string? ResolvedBySession = null);

public static class PendingActorKinds
{
    public const string Owner = "owner";
    public const string Peer = "peer";
}

public static class PendingKinds
{
    public const string Approval = "approval";
    public const string Question = "question";
}

public static class PendingResolutions
{
    public const string Allowed = "allowed";
    public const string Rejected = "rejected";
    public const string Answered = "answered";
    public const string Dismissed = "dismissed";

    /** 会话被中断、结束或 host 退出, 请求不再有人等待。 */
    public const string Cancelled = "cancelled";
}

/** Registry stream starts with a complete snapshot, followed by per-session changes. */
public sealed record RemoteSessionChange(IReadOnlyList<RemoteSessionSummary>? Snapshot = null, RemoteSessionSummary? Session = null);

public static class HostSessionKinds
{
    public const string Harness = "harness";
    public const string External = "external";
    public const string Acp = "acp";
    public const string Terminal = "terminal";
}

/** agentKind 取值: 会话里跑的是哪种 Agent; 外部 Agent 的取值由各自的适配器登记。 */
public static class HostAgentKinds
{
    /** 本项目自己的 Agent(harness 会话)。 */
    public const string Dsharp = "dsharp";
}

/** 只反映进程与交互状态, 不判断任务是否完成。 */
public static class HostSessionStatuses
{
    public const string Running = "Running";
    public const string WaitingForUser = "WaitingForUser";
    public const string Idle = "Idle";
    public const string Exited = "Exited";
}


/** How an external agent runs: its full-screen TUI inside a PTY, or its ACP channel over stdio. */
public static class RemoteAgentModes
{
    public const string Terminal = "terminal";
    public const string Acp = "acp";
}

/**
 * One startable agent kind on this host (host.agent.catalog).
 * AgentKind is what host.agent.start takes; SessionKind is the kind the started session is registered under in the default mode.
 * RequiresCommand marks the user-defined kinds (raw terminal, generic ACP) that need RemoteAgentStartRequest.Command.
 */
public sealed record RemoteAgentCatalogEntry(
    string AgentKind,
    string DisplayName,
    string SessionKind,
    bool Available,
    bool SupportsTerminal,
    bool SupportsAcp,
    bool SupportsResume,
    bool RequiresCommand,
    string? InteractivePath = null,
    string? AcpPath = null,
    string? Version = null,
    string? SoftwareItemId = null);

/** Executable plus arguments for a user-defined agent; an argument equal to "{prompt}" is replaced by the initial prompt. */
public sealed record RemoteAgentCommand(string Executable, IReadOnlyList<string> Arguments);

/**
 * Optional git worktree for a new session: an existing worktree of the project's repository at Path is reused, otherwise one is added there.
 * NewBranch and StartPoint follow `git worktree add -b <NewBranch> <Path> <StartPoint>`.
 */
public sealed record RemoteWorktreeChoice(string Path, string? NewBranch = null, string? StartPoint = null);

/**
 * host.agent.start: one entry point for every session kind.
 * AgentKind "dsharp" starts a harness session (Selection/Provider as in host.session.create); built-in adapter kinds start that CLI;
 * "terminal" and "acp" run Command. Mode defaults to acp for "acp" and terminal otherwise.
 * Environment is added to the agent process only; terminal status reflects process lifecycle only.
 */
public sealed record RemoteAgentStartRequest(
    string AgentKind,
    string ProjectPath,
    string? InitialPrompt = null,
    string? Mode = null,
    RemoteAgentCommand? Command = null,
    RemoteWorktreeChoice? Worktree = null,
    string? Title = null,
    int? Columns = null,
    int? Rows = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    /** 只有 dsharp(harness) 会话用得到: 客户端的模型选择与 provider 定义, 含义与 host.session.create 一致。 */
    RemoteModelRoute? Route = null,
    RemoteProviderSpec? Provider = null,
    int? DelegationDepth = null);

/** host.agent.prompt: one user turn for an ACP or harness session. */
public sealed record RemoteAgentPrompt(string SessionId, string Text, string? MessageId = null);


/** host.fs.stat: Exists is false (and the rest empty) for a missing path; times are Unix milliseconds. */
public sealed record RemoteFileStat(
    string Path,
    bool Exists,
    bool IsDirectory = false,
    bool IsSymbolicLink = false,
    long Size = 0,
    long ModifiedAt = 0);

public sealed record RemoteFsRename(string From, string To, bool Overwrite = false);

/** Deleting a non-empty directory needs Recursive. */
public sealed record RemoteFsDelete(string Path, bool Recursive = false);

/** host.fs.upload.begin: bytes go to a temporary file next to Path and replace Path atomically on commit. */
public sealed record RemoteUploadBegin(string Path, bool Overwrite = true);

/** ChunkBytes is the largest chunk the host accepts. */
public sealed record RemoteUploadRef(string UploadId, int ChunkBytes = 0);

/** Offset must equal the number of bytes received so far, so a retried chunk is rejected instead of written twice. */
public sealed record RemoteUploadChunk(string UploadId, long Offset, string Base64);

/** Size, when given, must match the received byte count. */
public sealed record RemoteUploadCommit(string UploadId, long? Size = null);

/** host.fs.download: Length is capped at the host's chunk size and defaults to it. */
public sealed record RemoteDownloadRequest(string Path, long Offset, int? Length = null);

public sealed record RemoteFileChunk(string Path, long Offset, string Base64, long TotalSize, bool Eof);

public sealed record RemoteFilePath(string Path);

/** A file or directory entry; timestamps are Unix milliseconds. */
public sealed record RemoteDirectoryEntry(string Name, string Path, bool IsDirectory, long? Size = null, long? ModifiedAt = null);

/** One directory listing, including its parent when present. */
public sealed record RemoteDirectoryListing(string Path, string? Parent, IReadOnlyList<RemoteDirectoryEntry> Entries);

public sealed record RemoteFileContent(string Path, string Base64);



/** host.git.status / host.git.worktree.list: ProjectPath is any directory inside the repository. */
public sealed record RemoteGitRequest(string ProjectPath);

public sealed record RemoteGitDiffRequest(
    string ProjectPath,
    GitDiffTarget Target,
    IReadOnlyList<string>? Paths = null,
    GitDiffLimits? Limits = null);

public sealed record RemoteGitLogRequest(string ProjectPath, int? MaxCount = null, string? Revision = null);

public sealed record RemoteGitWorktreeAdd(string ProjectPath, string Path, string? NewBranch = null, string? StartPoint = null);

public sealed record RemoteGitWorktreeRemove(string ProjectPath, string Path, bool Force = false);


public sealed record RemoteOutboundProxySettings(string? Url = null, IReadOnlyList<string>? Bypass = null, string? ProbeUrl = null);

public sealed record RemoteOutboundProxyState(string OwnerId, string HostHome, string Revision, RemoteOutboundProxySettings Settings);

public sealed record RemoteOutboundProxySetRequest(string ExpectedRevision, RemoteOutboundProxySettings Settings);

public sealed record RemoteOutboundProxyProbeRequest(RemoteOutboundProxySettings? Draft = null, string? ProbeUrl = null, Guid? OperationId = null);

public sealed record RemoteOutboundProxyProbeCancelRequest(Guid OperationId);

public readonly record struct RemoteOutboundProxyProbeResult(bool Reachable, string Message, string? Stage, int? HttpStatus, string? HostHome);



/** host.notify.list: newest first; Kinds empty or null matches every kind. */
public sealed record RemoteNotifyQuery(
    string? SessionId = null,
    bool UnreadOnly = false,
    IReadOnlyList<NotificationKind>? Kinds = null,
    int Offset = 0,
    int? Limit = null);

/** Total counts the matching notifications before paging; UnreadCount is over the whole history. */
public sealed record RemoteNotifyPage(IReadOnlyList<NotificationRecord> Items, int Total, int UnreadCount);

/** host.notify.markRead: All marks every unread notification (of SessionId when given); otherwise Ids. */
public sealed record RemoteNotifyMarkRead(IReadOnlyList<string>? Ids = null, bool All = false, string? SessionId = null);

/** Authoritative notification projection with optional audit information for the triggering change. */
public sealed record RemoteNotificationChange(RemoteNotifyPage Page, NotificationRecord? Added = null, IReadOnlyList<string>? ReadIds = null);


public sealed record RemotePluginInfo(string Package, string Description, bool Enabled, bool ReadAllowed, bool WriteAllowed, bool NetworkAllowed, string? Execution);

public sealed record RemotePluginPermissionRequest(string Package, string Permission, bool Allowed);



public sealed record RemotePtyAttachRequest(string PtyId, string SubscriptionId);

public readonly record struct RemotePtyFrame(string SubscriptionId, RemotePtyOutput Output);

/** 起 PTY: Cwd/Title 为空时取远端工作区目录与命令行; 尺寸为空时用 daemon 默认值; Unlisted 为临时命令 PTY, 不登记为会话。 */
public sealed record RemotePtyStartRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? Cwd = null,
    int? Columns = null,
    int? Rows = null,
    string? Title = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    bool Unlisted = false);

public sealed record RemotePtyResize(string PtyId, int Columns, int Rows);

public sealed record RemotePtyRef(string PtyId);

public sealed record RemotePtyInput(string PtyId, string Base64);

public sealed record RemotePtyOutput(string PtyId, string Base64, bool Eof);

/** 一个 UI 窗口的窗格全量快照: 目录字段 + 每个窗格的尾行, 宿主据此回答 pane_list/pane_read。 */
public sealed record RemotePaneWindow(string WindowId, string? SessionId, IReadOnlyList<RemotePane> Panes);

/**
 * 一个窗格: Kind 是 chat/subagent/shell; Lines 是尾行(UI 侧已截断), 为 null 表示这次不发布内容。
 * 同一个 window 内 Id 唯一; 跨 window 会重复, 所以工具按 (WindowId, Id) 定位。
 */
public sealed record RemotePane(
    int Id,
    string Kind,
    string Title,
    bool Focused,
    string? SessionId = null,
    string? PtyId = null,
    string? Command = null,
    bool Exited = false,
    IReadOnlyList<string>? Lines = null);

/** 定位一个 UI 窗口(poll 与 retract 用)。 */
public sealed record RemotePaneRef(string WindowId);

/** 宿主下发给 UI 的一条窗格输入: kind 为 text/key/focus, payload 为文本或原始按键。 */
public sealed record RemotePaneInput(int PaneId, string Kind, string Payload);


public sealed record RemoteCommandRequest(string SessionId, string Line);

public sealed record RemoteCommandResult(bool Known, string? Text, string? FollowupPrompt, bool Success = false);

public sealed record RemoteCommandDescriptor(string Name, string Description);

public sealed record RemoteSessionRenameRequest(string SessionId, string Title);

public sealed record RemoteSessionPolicyRequest(string SessionId, string Policy);

public sealed record RemoteTimelineEntry(long Seq, long Time, string Preview);

public sealed record RemoteSubagentInfo(string SessionId, string? Parent, int Depth, string Mode, string? Label, bool HasChildren, bool IsLive, long CreatedAt);

/**
 * 子代理树的一次变化: 哪个父会话下面的哪个子会话开跑/收尾。
 *
 * 只带身份不带内容 —— 客户端要的是"该刷新了", 具体列表仍按整份子树去问宿主。
 */
public sealed record RemoteSubagentChange(string ParentSession, string ChildSession, bool Live);

/** 会话全文检索的一次请求: 宿主在自己的索引上查, 客户端不必打开会话库。 */
public sealed record RemoteSessionSearchRequest(string Query, int Limit);

public sealed record RemoteSessionSearchHit(string SessionId, long Seq, string Type, string Snippet);

public sealed record RemoteInboxEditRequest(string SessionId, string MessageId, string Text);

public sealed record RemoteInboxCancelRequest(string SessionId, string MessageId);

public sealed record RemoteInboxMutationResult(bool Changed, string? Status = null);

public sealed record RemoteSessionReadStateRequest(string SessionId, int? AcknowledgeThroughTurn = null, bool? ManualUnread = null);

/** 修复动作的入参: 目录缺省时用存储根下的默认位置, SessionId 只对导出有意义。 */
public sealed record RemoteRepairRequest(string? SessionId = null, string? Directory = null);

/** 修复动作的结果: Count 是导入/导出的份数, Detail 是给人看的一句话(路径、跳过原因)。 */
public sealed record RemoteRepairResult(int Count, string Detail);



public enum SessionUnreadState
{
    None,
    Success,
    Failure,
}

/** The single host-side session summary: authoritative header plus execution/registry state. */
public sealed record RemoteSessionSummary
{
    [System.Text.Json.Serialization.JsonConstructor]
    public RemoteSessionSummary()
    {
    }

    public SessionHeader Header { get; init; } = null!;
    public string Status { get; init; } = "";
    public long UpdatedAt { get; init; }
    public long LastActivityAt { get; init; }
    public string? Kind { get; init; }
    public string? AgentKind { get; init; }
    public int PendingCount { get; init; }
    public int? ExitCode { get; init; }
    public bool Deleted { get; init; }
    public string? Summary { get; init; }
    public int CompletedTurn { get; init; }
    public bool LastCompletionFailed { get; init; }
    public int ReadTurn { get; init; }
    public bool ManualUnread { get; init; }
    public long ReadStateVersion { get; init; }
    public string? ReadStateEpoch { get; init; }

    public bool IsUnread(bool isFocusedSession = false)
        => ManualUnread || (!isFocusedSession && CompletedTurn > ReadTurn);

    public bool IsUnreadFailure(bool isFocusedSession = false)
        => IsUnread(isFocusedSession) && LastCompletionFailed;

    public SessionUnreadState UnreadState(bool isFocusedSession = false)
        => !IsUnread(isFocusedSession)
            ? SessionUnreadState.None
            : LastCompletionFailed ? SessionUnreadState.Failure : SessionUnreadState.Success;

    public string Id => Header.Id.Value;
    public string SessionId => Header.Id.Value;
    public string Cwd => Header.Cwd ?? "";
    public string? ProjectPath => Header.Cwd;
    public string? Title => Header.Title;
    public long StartedAt => Header.CreatedAt;
    public long CreatedAt => Header.CreatedAt;

    public RemoteSessionSummary(
        SessionHeader header,
        string status,
        long updatedAt,
        long lastActivityAt,
        string? kind = null,
        string? agentKind = null,
        int pendingCount = 0,
        int? exitCode = null,
        bool deleted = false,
        string? summary = null)
    {
        Header = header;
        Status = status;
        UpdatedAt = updatedAt;
        LastActivityAt = lastActivityAt;
        Kind = kind;
        AgentKind = agentKind;
        PendingCount = pendingCount;
        ExitCode = exitCode;
        Deleted = deleted;
        Summary = summary;
    }

    /** Compatibility shape for the former RemoteSessionSummary. */
    public RemoteSessionSummary(string id, string cwd, string status, long startedAt, string? title, string? summary, long updatedAt)
        : this(
            new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = new SessionId(id),
                CreatedAt = startedAt,
                Cwd = cwd,
                Title = title,
                IsSeeded = false,
            },
            status,
            updatedAt,
            updatedAt,
            null,
            null,
            0,
            null,
            false,
            summary)
    {
    }

    /** Compatibility shape for the former RemoteSessionSummary registry entry. */
    public RemoteSessionSummary(
        string sessionId,
        string kind,
        string? agentKind,
        string? projectPath,
        string? title,
        string status,
        long createdAt,
        long lastActivityAt,
        int pendingCount,
        int? exitCode,
        bool deleted = false)
        : this(
            new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = new SessionId(sessionId),
                CreatedAt = createdAt,
                Cwd = projectPath,
                Title = title,
                IsSeeded = false,
            },
            status,
            lastActivityAt,
            lastActivityAt,
            kind,
            agentKind,
            pendingCount,
            exitCode,
            deleted)
    {
    }
}


/**
 * 远端宿主的端点约定(与 Pty daemon 同款: DSH_HOME/run 下的 Unix socket / Windows 端口文件)。
 * stdio-over-SSH 不需要端点; loopback socket 供端口转发或本机连接使用(§14 §4)。
 */
public static class RemoteHostEndpoint
{
    /** 与 PTY daemon 同一个根(含 .storage-root 重定向), 两处共用 LocalEndpointRoot。 */
    public static string DefaultRoot() => LocalEndpointRoot.Resolve();

    public static string RunDirectory(string? root = null) => Path.Combine(root ?? DefaultRoot(), "run");

    public static string SocketPath(string? root = null) => Path.Combine(RunDirectory(root), "host.sock");

    public static string PortFile(string? root = null) => Path.Combine(RunDirectory(root), "host.port");

    /** The file that announces the endpoint on this platform (socket or port file); the daemon's LocalEndpointToken sits next to it. */
    public static string EndpointFile(string? root = null) => OperatingSystem.IsWindows() ? PortFile(root) : SocketPath(root);
}

/** An acquired backend reader. Dispose its owner even when cancellation prevents the first enumeration. */
public sealed class RemoteHostStream<T>(IAsyncEnumerable<T> stream, Func<ValueTask>? release = null) : IAsyncEnumerable<T>, IAsyncDisposable
{
    private Func<ValueTask>? _release = release;

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        => stream.GetAsyncEnumerator(cancellationToken);

    public ValueTask DisposeAsync()
        => Interlocked.Exchange(ref _release, null)?.Invoke() ?? ValueTask.CompletedTask;
}

public sealed record RemoteSoftwareStatusRequest(bool RefreshLatest = false);

public sealed record RemoteSoftwareItem(
    string Id,
    string Kind,
    string Category,
    string Label,
    bool Present,
    string? Version = null,
    string? Ownership = null,
    string? Path = null,
    string? Via = null,
    string? Scope = null,
    string? Latest = null,
    string? Reason = null,
    string? LastError = null,
    string? Description = null,
    IReadOnlyList<string>? Bundles = null,
    bool IsRecommended = false,
    bool HasUpdate = false);

public sealed record RemoteSoftwareSnapshot(
    bool Available,
    bool PlatformSupported,
    string? Version,
    IReadOnlyList<RemoteSoftwareItem> Items);

public sealed record RemoteSoftwarePlanRequest(string Operation, IReadOnlyList<string> Items);

public sealed record RemoteSoftwarePlanStep(string Label, string? Command = null);

public sealed record RemoteSoftwarePlanUnit(
    string Id,
    string Kind,
    string Action,
    string Via,
    string Scope,
    IReadOnlyList<RemoteSoftwarePlanStep> Steps,
    IReadOnlyList<string> Dependencies,
    string Reason,
    string? EntryKey = null,
    string? RouteId = null);

public sealed record RemoteSoftwareSkippedItem(string Id, string Reason);

public sealed record RemoteSoftwareLowSpace(string Directory, ulong FreeBytes);

public sealed record RemoteSoftwarePlan(
    IReadOnlyList<RemoteSoftwarePlanUnit> Units,
    IReadOnlyList<RemoteSoftwareSkippedItem> Skipped,
    string? PlanId = null,
    IReadOnlyList<RemoteSoftwareLowSpace>? LowSpace = null);

public sealed record RemoteSoftwareRunRequest(string RunId, string Operation, IReadOnlyList<string> Items, bool Force = false, string? PlanId = null);

public sealed record RemoteSoftwareRunResult(string RunId, bool Succeeded, int Ok, int Total, int Failed);

public sealed record RemoteSoftwareEvent(
    string RunId,
    string Event,
    int? Index = null,
    string? Id = null,
    string? Action = null,
    string? Via = null,
    string? Scope = null,
    string? Line = null,
    string? Outcome = null,
    string? Version = null,
    string? Error = null,
    string? Needs = null,
    double? Seconds = null,
    string? Message = null,
    string? Code = null,
    int? Ok = null,
    int? Total = null);

public sealed record RemoteSoftwareCancelRequest(string RunId);

public sealed record RemoteSoftwareExplainRequest(string ItemId);

public sealed record RemoteSoftwareExplain(
    RemoteSoftwareItem Item,
    string? Description = null,
    string? DetectCommand = null,
    int? DetectExitCode = null,
    string? DetectOutput = null,
    RemoteSoftwarePlan? Plan = null);

