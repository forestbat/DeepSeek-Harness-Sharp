using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Fleet;

/**
 * 让 agent 跨机器办事: 看别的机器上有哪些会话, 读某个会话在做什么, 再把一句话发给其中某个会话。
 * 连接与会话页用的是同一批机器(fleet 的 ssh/tcp 通道), 首次调用才建连, 插件卸载时一并释放。
 * machine 接受机器名或 local/self(本机); 指向自己所在会话时按读/写/停分级, 见 ReadAsync/SendAsync。
 */
public sealed class FleetSessionTools : IDisposable
{
    public const string SessionsTool = "machine_sessions";
    public const string SessionReadTool = "machine_session_read";
    public const string PendingTool = "machine_pending";
    public const string RespondTool = "machine_respond";
    public const string InterruptTool = "machine_interrupt";
    public const string CliTool = "machine_cli";
    public const string SendTool = "machine_send_message";

    /** 一页快照的字节预算: 读尾部时宿主按这个上限裁剪, 与整页 12MB 的历史读取区分开。 */
    private const int ReadPageBytes = 2 * 1024 * 1024;
    private const int DefaultTail = 20;
    private const int MaxTail = 200;
    private const int DefaultMaxChars = 8000;
    private const int MaxWaitSeconds = 120;
    private const int ToolArgumentPreview = 200;
    private const int DefaultCommandSeconds = 120;
    private const int MaxCommandSeconds = 1800;
    private const int MaxCommandOutputChars = 20_000;
    /** 输出尾部留这么长: 出错信息都在尾部, 头部多为进度噪音。 */
    private const int CommandTailChars = 6_000;

    private readonly Func<IWorkspaceClient> _connect;
    private readonly SessionToolSettings _settings;
    private readonly HarnessHome _home;
    private readonly IInferenceCredentials? _credentials;
    private readonly IReadOnlyList<string> _configured;
    private readonly IReadOnlyList<IDisposable> _registrations;
    private readonly Lock _gate = new();
    private IWorkspaceClient? _client;
    private bool _disposed;

    public FleetSessionTools(Context ctx, SessionToolSettings settings, HarnessHome home, MachineStore store, Func<IWorkspaceClient> connect)
    {
        _connect = connect;
        _settings = settings;
        _home = home;
        _credentials = ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false);
        _configured = [MachineSpec.LocalName, .. store.Load().Machines.Select(machine => machine.Name)];
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)
            ?? throw new InvalidOperationException("tool runtime is not available");
        // fleet 的 ssh 通道要外挂 ssh 程序; Android 上没有, 别把用不了的工具摆给模型看。
        if (!SshAvailable())
        {
            ctx.LoggerFor("fleet").Info("skip session tools: no ssh executable on PATH");
            _registrations = [];
            return;
        }
        _registrations =
        [
            RegisterPrompt(ctx),
            RegisterRoster(ctx),
            tools.Register(Tool(SessionsTool,
                "列出各机器上已有的会话(含本机 local); 省略 machine 时列出所有机器及其会话。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("可省略"),
                    },
                },
                (args, context) => SessionsAsync(Text(args, "machine"), context))),
            tools.Register(Tool(SessionReadTool,
                "读某个会话尾部的对话与工具调用: 看它在做什么、跑到哪、错在哪; 会话用 machine_sessions 里的序号或 id 指定。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("machine", "session"),
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("必填"),
                        ["session"] = new JsonObject { ["type"] = "string", ["description"] = SessionParameter },
                        ["tail"] = new JsonObject { ["type"] = "integer", ["description"] = $"读最后几条事件，默认 {DefaultTail}，最多 {MaxTail}" },
                        ["wait_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = $"没有新事件时最多等几秒（默认 0 表示只读一次）；出现新事件就提前返回" },
                        ["max_chars"] = new JsonObject { ["type"] = "integer", ["description"] = $"结果文本的字符上限，默认 {DefaultMaxChars}" },
                    },
                },
                (args, context) => ReadAsync(Text(args, "machine"), Text(args, "session"),
                    Number(args, "tail", DefaultTail), Number(args, "wait_seconds", 0),
                    Number(args, "max_chars", DefaultMaxChars), context))),
            tools.Register(Tool(PendingTool,
                "看哪些会话正在等回答: 每行给 request_id、所属会话、工具或问题原话; 拿到 request_id 后用 machine_respond。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("可省略"),
                    },
                },
                (args, context) => PendingAsync(Text(args, "machine"), context))),
            tools.Register(Tool(RespondTool,
                "回答远端会话的等待: 审批用 allow/allow_for_session/reject, 提问用 answer 并在 answers 里给选项, cancel 表示撤掉这次请求。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("machine", "request_id", "action"),
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("必填"),
                        ["request_id"] = new JsonObject { ["type"] = "string", ["description"] = "machine_pending 里给出的 request_id" },
                        ["action"] = new JsonObject { ["type"] = "string", ["description"] = "allow | allow_for_session | reject | answer | cancel" },
                        ["answers"] = new JsonObject { ["type"] = "string", ["description"] = "提问时的答案: 多个候选用逗号分隔, 多个问题用分号分隔, 自填文本写 custom:内容" },
                        ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "拒绝或撤掉的理由，可省略" },
                    },
                },
                (args, context) => RespondAsync(Text(args, "machine"), Text(args, "request_id"), Text(args, "action"),
                    Text(args, "answers"), Text(args, "reason"), context))),
            tools.Register(Tool(InterruptTool,
                "叫停某台机器上某个会话正在跑的这一轮; 会话与它的记录都保留, 之后还能继续发消息。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("machine", "session"),
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("必填"),
                        ["session"] = new JsonObject { ["type"] = "string", ["description"] = SessionParameter },
                    },
                },
                (args, context) => InterruptAsync(Text(args, "machine"), Text(args, "session"), context))),
            tools.Register(Tool(CliTool,
                "在那台机器上执行一条命令(走已建好的连接, 不用再登一次): 返回退出码与输出; 需要 shell 语法时把整条命令写进来。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("machine", "command"),
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("必填"),
                        ["command"] = new JsonObject { ["type"] = "string", ["description"] = "要执行的命令; 由那台机器的 shell 解释" },
                        ["cwd"] = new JsonObject { ["type"] = "string", ["description"] = "工作目录，省略时用那台机器的 home" },
                        ["timeout_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = $"超时秒数，默认 {DefaultCommandSeconds}，最多 {MaxCommandSeconds}" },
                    },
                },
                (args, context) => CliAsync(Text(args, "machine"), Text(args, "command"), Text(args, "cwd"),
                    Number(args, "timeout_seconds", DefaultCommandSeconds), context))),
            tools.Register(Tool(SendTool,
                "把一句话发给某台机器上的某个会话; 不填 session 时在那台机器上新开一个会话再发(带上本会话正在用的模型与凭据)。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("machine", "text"),
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = MachineParameter("必填"),
                        ["session"] = new JsonObject { ["type"] = "string", ["description"] = $"{SessionParameter}；可省略" },
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "要发送的消息" },
                        ["cwd"] = new JsonObject { ["type"] = "string", ["description"] = "新会话的工作目录，省略时用那台机器的 home" },
                        ["wait_seconds"] = new JsonObject { ["type"] = "integer", ["description"] = "发完最多等几秒再看它跑到哪（默认 0 只投递）；等到了就把尾部对话带回来" },
                    },
                },
                (args, context) => SendAsync(Text(args, "machine"), Text(args, "session"), Text(args, "text") ?? "", Text(args, "cwd"),
                    Number(args, "wait_seconds", 0), context))),
        ];
    }

    private const string SessionParameter = "会话 id、machine_sessions 列表里的序号(1、2、3)或标题片段";

    /** 工具描述进 tools 数组, 几乎零成本; 这段只写"什么时候用哪边", 不列禁用清单。 */
    private const string Guidance =
        "Sessions on the fleet machines (including this one, machine name `local`) are driven with the machine_* tools — "
        + "not with ssh: those tools return session state, output and pending approvals, while ssh only returns a shell.\n"
        + "Use ssh only for one-off shell or file work that no machine_* tool covers.";

    /** 只在工具真正注册上时挂提示段; 没有 ssh 的环境(手机)不会出现"没有工具却有使用规范"的悬空段。 */
    private IDisposable RegisterPrompt(Context ctx)
        => ctx.Get<SystemPrompt>(SystemPrompt.ServiceName, false)
            ?.Section(PromptSection.Literal("tool:fleet", Guidance,
                ToolNames: [SessionsTool, SessionReadTool, SendTool, PendingTool, RespondTool, InterruptTool, CliTool]))
            ?? NoRegistration.Instance;

    /** 每回合的机器花名册: 名字就是 machine_* 的参数值, 连接状态来自内存投影(零 RPC)。 */
    private IDisposable RegisterRoster(Context ctx)
        => ctx.Get<SystemPrompt>(SystemPrompt.ServiceName, false)
            ?.Context(new PromptContext("fleet:machines", _ => Roster()))
            ?? NoRegistration.Instance;

    private string Roster()
    {
        var client = _client;
        if (client is null)
            return $"Fleet machines (the `machine` argument of machine_*): {string.Join(", ", _configured)}";
        return "Fleet machines (the `machine` argument of machine_*): " + string.Join(", ", client.Machines.Select(machine =>
        {
            // 只报连接状态, 不带会话数: 会话数每一步都可能变, 会让整份运行期上下文快照被反复注入历史。
            var state = machine.State switch
            {
                MachineConnectionState.Connected => "connected",
                MachineConnectionState.Offline => "offline",
                _ => "connecting",
            };
            return $"{machine.Machine.Name} ({state})";
        }));
    }

    private sealed class NoRegistration : IDisposable
    {
        public static NoRegistration Instance { get; } = new();
        public void Dispose()
        {
        }
    }

    private static JsonObject MachineParameter(string required) => new()
    {
        ["type"] = "string",
        ["description"] = $"机器名(fleet.machines 里的名字, IP 或主机名), 或 local/self 表示本机; {required}",
    };

    /** 逐机并行: 一台机器连不上只花它自己的超时, 不把别的机器一起拖住; 输出仍按配置顺序拼。 */
    private async Task<ToolAnswer> SessionsAsync(string? machine, ToolRunContext context)
    {
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var targets = machine is { Length: > 0 }
            ? [FindMachine(client, machine)]
            : client.Machines;
        var ownSessionId = OwnSessionId(context);
        var blocks = await Task.WhenAll(targets.Select(target => DescribeMachineAsync(target, ownSessionId, context.Signal))).ConfigureAwait(false);
        return ToolAnswer.Success(string.Join('\n', blocks.SelectMany(lines => lines)));
    }

    private async Task<List<string>> DescribeMachineAsync(IWorkspaceMachine target, string? ownSessionId, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var name = target.Machine.Name;
        try
        {
            var lease = await LeaseAsync(target, cancellationToken).ConfigureAwait(false);
            if (lease is not { } connected)
            {
                lines.Add($"{name} · 不可用 · {Status(target)}");
                return lines;
            }
            var sessions = target.Sessions.Count > 0
                ? target.Sessions
                : await connected.Client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
            var waiting = target.Pending.Approvals.Count + target.Pending.Questions.Count;
            lines.Add(sessions.Count == 0
                ? $"{name} · 已连接 · 没有会话"
                : $"{name} · 已连接 · {sessions.Count} 个会话{(waiting > 0 ? $" · 待处理 {waiting}" : "")}");
            lines.AddRange(sessions
                .OrderByDescending(session => session.LastActivityAt)
                .Take(_settings.ListLimit)
                .Select((session, index) => $"  {index + 1}. {session.SessionId} · {session.Title ?? session.Cwd} · {session.Status}{PendingMark(session)}{SelfMark(target, session.SessionId, ownSessionId)}"));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            lines.Add($"{name} · 不可用 · {error.Message}");
        }
        return lines;
    }

    private static string PendingMark(RemoteSessionSummary session)
        => session.PendingCount > 0 ? $" · 待批 {session.PendingCount}" : "";

    /** 未决列表来自连接维持的投影, 零 RPC: 机器离线时自然没有待处理。 */
    private async Task<ToolAnswer> PendingAsync(string? machine, ToolRunContext context)
    {
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var targets = machine is { Length: > 0 } ? [FindMachine(client, machine)] : client.Machines;
        var ownSessionId = OwnSessionId(context);
        var lines = new List<string>();
        foreach (var target in targets)
        {
            if (target.State == MachineConnectionState.Offline)
            {
                lines.Add($"{target.Machine.Name} · 不可用 · {Status(target)}");
                continue;
            }
            var pending = target.Pending;
            var total = pending.Approvals.Count + pending.Questions.Count;
            lines.Add(total == 0 ? $"{target.Machine.Name} · 没有待处理" : $"{target.Machine.Name} · 待处理 {total}");
            lines.AddRange(pending.Approvals.Select(approval =>
                $"  approval {approval.RequestId} · {approval.SessionId}{SelfMark(target, approval.SessionId, ownSessionId)} · 工具 {approval.Tool}"
                + $"{(approval.Reason is { Length: > 0 } reason ? $" · 理由: {reason}" : "")} · 可 允许/本会话允许/拒绝"));
            lines.AddRange(pending.Questions.Select(question =>
                $"  question {question.RequestId} · {question.SessionId}{SelfMark(target, question.SessionId, ownSessionId)}"
                + $" · \"{question.Questions.FirstOrDefault()?.Question ?? ""}\""
                + $"{(question.Questions.FirstOrDefault() is { Options.Count: > 0 } first ? $" · 选项: {string.Join(" / ", first.Options.Select(option => option.Label))}" : "")}"));
        }
        return ToolAnswer.Success(string.Join('\n', lines));
    }

    /**
     * 回答等待。审批指向自己所在会话时一律拒绝: 审批的语义是"人给的许可"。
     * 答复会带上发起者的会话 id, 宿主据此在 pending 的结局投影里留下"是谁答的"。
     */
    private async Task<ToolAnswer> RespondAsync(string? machine, string? requestId, string? action, string? answers, string? reason, ToolRunContext context)
    {
        if (machine is not { Length: > 0 })
            return ToolAnswer.Failure("需要 machine 参数; 本机写 local");
        if (requestId is not { Length: > 0 })
            return ToolAnswer.Failure($"需要 request_id; 先用 {PendingTool} 看一遍");
        if (action is not { Length: > 0 })
            return ToolAnswer.Failure("需要 action: allow | allow_for_session | reject | answer | cancel");
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var target = FindMachine(client, machine);
        var lease = await LeaseAsync(target, context.Signal).ConfigureAwait(false);
        if (lease is not { } connected)
            return ToolAnswer.Failure($"{target.Machine.Name} 未连接: {Status(target)}");
        var pending = target.Pending;
        if (pending.Approvals.FirstOrDefault(item => string.Equals(item.RequestId, requestId, StringComparison.Ordinal)) is { } approval)
        {
            if (IsSelf(target, approval.SessionId, context))
                return ToolAnswer.Failure("这个审批属于本会话自己: 审批要由人给许可, 换一条会话或让用户来答");
            var allow = action is "allow" or "allow_for_session";
            var cancelled = action is "cancel";
            if (!allow && !cancelled && action != "reject")
                return ToolAnswer.Failure($"审批只接受 allow / allow_for_session / reject / cancel, 收到 \"{action}\"");
            var answered = await connected.Client
                .RespondApprovalAsync(requestId, allow, reason, context.Signal, rememberForSession: action == "allow_for_session", cancelled: cancelled)
                .ConfigureAwait(false);
            return answered
                ? ToolAnswer.Success($"{target.Machine.Name}/{approval.SessionId} 的审批已{(cancelled ? "撤掉" : allow ? "允许" : "拒绝")}")
                : ToolAnswer.Failure("这条审批已经不在等待了(可能已由别处答过)");
        }
        if (pending.Questions.FirstOrDefault(item => string.Equals(item.RequestId, requestId, StringComparison.Ordinal)) is { } question)
        {
            var dismissed = action is "cancel";
            if (!dismissed && action != "answer")
                return ToolAnswer.Failure($"提问只接受 answer / cancel, 收到 \"{action}\"");
            var items = dismissed ? [] : ParseAnswers(question, answers);
            if (!dismissed && items.Count != question.Questions.Count)
                return ToolAnswer.Failure($"这个提问有 {question.Questions.Count} 个问题, 给了 {items.Count} 个答案; 用分号分隔多个问题, 分号内用逗号分隔多个选项");
            var answered = await connected.Client
                .RespondQuestionAsync(requestId, items, context.Signal, dismissed ? "dismissed" : "answered", reason)
                .ConfigureAwait(false);
            return answered
                ? ToolAnswer.Success($"{target.Machine.Name}/{question.SessionId} 的提问已{(dismissed ? "撤掉" : "回答")}")
                : ToolAnswer.Failure("这条提问已经不在等待了(可能已由别处答过)");
        }
        return ToolAnswer.Failure($"{target.Machine.Name} 上没有 {requestId} 这条待处理; 先用 {PendingTool} 看一遍");
    }

    /** 答案串: 问题之间用分号, 选项之间用逗号, 自填文本写 custom:内容; 省略问题 id 时按提问里的顺序对应。 */
    private static IReadOnlyList<RemoteQuestionAnswerItem> ParseAnswers(RemoteQuestionRequest request, string? answers)
    {
        var items = new List<RemoteQuestionAnswerItem>();
        var segments = (answers ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < segments.Length && index < request.Questions.Count; index++)
        {
            var question = request.Questions[index];
            var segment = segments[index];
            var separator = segment.IndexOf('=');
            var payload = separator > 0 && question.Id.Length > 0 && segment[..separator] == question.Id ? segment[(separator + 1)..] : segment;
            var selected = new List<string>();
            string? custom = null;
            foreach (var value in payload.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (value.StartsWith("custom:", StringComparison.Ordinal))
                    custom = value["custom:".Length..];
                else
                    selected.Add(value);
            }
            items.Add(new RemoteQuestionAnswerItem(question.Id, selected, custom));
        }
        return items;
    }

    /** 叫停自己所在会话也允许: 等价于"这一轮我干完了", 结果里如实注明。 */
    private async Task<ToolAnswer> InterruptAsync(string? machine, string? session, ToolRunContext context)
    {
        if (machine is not { Length: > 0 })
            return ToolAnswer.Failure("需要 machine 参数; 本机写 local");
        if (session is not { Length: > 0 })
            return ToolAnswer.Failure($"需要 session 参数({SessionParameter})");
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var target = FindMachine(client, machine);
        var lease = await LeaseAsync(target, context.Signal).ConfigureAwait(false);
        if (lease is not { } connected)
            return ToolAnswer.Failure($"{target.Machine.Name} 未连接: {Status(target)}");
        var (sessionId, candidates) = ResolveSession(target, session);
        if (sessionId is null)
            return ToolAnswer.Failure(CandidateMessage(target, session, candidates));
        await connected.Client.InterruptAsync(sessionId, context.Signal).ConfigureAwait(false);
        return ToolAnswer.Success(IsSelf(target, sessionId, context)
            ? $"已叫停本会话({target.Machine.Name}/{sessionId})的这一轮"
            : $"已叫停 {target.Machine.Name}/{sessionId} 的这一轮");
    }

    /**
     * 读会话尾部。指向自己所在会话也允许: 无副作用, 而且能自查上下文。
     * wait_seconds > 0 时先订阅一条新事件(到点按"没有变化"返回), 再重读一次尾部。
     */
    private async Task<ToolAnswer> ReadAsync(string? machine, string? session, int tail, int waitSeconds, int maxChars, ToolRunContext context)
    {
        if (machine is not { Length: > 0 })
            return ToolAnswer.Failure("需要 machine 参数; 读本机写 local");
        if (session is not { Length: > 0 })
            return ToolAnswer.Failure($"需要 session 参数({SessionParameter})");
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var target = FindMachine(client, machine);
        var lease = await LeaseAsync(target, context.Signal).ConfigureAwait(false);
        if (lease is not { } connected)
            return ToolAnswer.Failure($"{target.Machine.Name} 未连接: {Status(target)}");
        var (sessionId, candidates) = ResolveSession(target, session);
        if (sessionId is null)
            return ToolAnswer.Failure(CandidateMessage(target, session, candidates));
        var (snapshot, note) = await ReadTailAsync(
            target, connected.Client, sessionId,
            Math.Clamp(tail, 1, MaxTail), Math.Clamp(waitSeconds, 0, MaxWaitSeconds), context.Signal).ConfigureAwait(false);
        if (snapshot is null)
            return ToolAnswer.Failure($"{target.Machine.Name} 的宿主版本不支持历史回读, 先升级那台机器上的 dsharp");
        var isSelf = IsSelf(target, sessionId, context);
        return ToolAnswer.Success(Render(target, sessionId, snapshot, Math.Clamp(maxChars, 200, 200_000), isSelf) + note);
    }

    /**
     * 尾部一页; waitSeconds > 0 时先订阅一条新事件(到点按"没有变化"返回), 再重读一次。
     * 宿主没有历史回读能力时返回 null —— 调用方给一句可执行的提示。
     */
    private static async Task<(RemoteSessionSnapshot? Snapshot, string Note)> ReadTailAsync(
        IWorkspaceMachine target, IWorkspaceHost host, string sessionId, int tail, int waitSeconds, CancellationToken cancellationToken)
    {
        if (host.GetCapability<IWorkspaceSessionHistory>() is not { } history)
            return (null, string.Empty);
        var snapshot = await history.GetTailAsync(sessionId, tail, ReadPageBytes, cancellationToken).ConfigureAwait(false);
        if (waitSeconds <= 0)
            return (snapshot, string.Empty);
        var lastSeq = snapshot.Events.Count == 0 ? 0 : snapshot.Events[^1].Seq;
        var note = await WaitForNextEventAsync(target, sessionId, lastSeq, waitSeconds, cancellationToken).ConfigureAwait(false);
        return (await history.GetTailAsync(sessionId, tail, ReadPageBytes, cancellationToken).ConfigureAwait(false), note);
    }

    private static async Task<string> WaitForNextEventAsync(IWorkspaceMachine target, string sessionId, long lastSeq, int waitSeconds, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(waitSeconds));
        try
        {
            await foreach (var _ in target.SubscribeAsync(sessionId, lastSeq + 1, deadline.Token).ConfigureAwait(false))
                return $"\n(等到新事件, {waitSeconds}s 上限内)";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
        return $"\n({waitSeconds}s 内没有新事件)";
    }

    /**
     * 在那台机器上跑一条命令: 复用已建好的连接开一个终端, 写命令、读到结束标记、把终端关掉。
     * 终端的输出首帧是当前屏快照, 所以这里只取标记之后或之间的文本, 不做流式猜测。
     */
    private async Task<ToolAnswer> CliAsync(string? machine, string? command, string? cwd, int timeoutSeconds, ToolRunContext context)
    {
        if (machine is not { Length: > 0 })
            return ToolAnswer.Failure("需要 machine 参数; 本机写 local");
        if (command is not { Length: > 0 })
            return ToolAnswer.Failure("需要 command");
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var target = FindMachine(client, machine);
        var lease = await LeaseAsync(target, context.Signal).ConfigureAwait(false);
        if (lease is not { } connected)
            return ToolAnswer.Failure($"{target.Machine.Name} 未连接: {Status(target)}");
        var windows = target.Info?.Platform.Contains("windows", StringComparison.OrdinalIgnoreCase) == true;
        var shell = windows ? "cmd.exe" : "/bin/sh";
        var marker = $"__dsh_done_{Guid.NewGuid():N}__";
        var begin = $"__dsh_begin_{Guid.NewGuid():N}__";
        var directory = cwd is { Length: > 0 } ? cwd : target.Info?.HomeRoot ?? "";
        string pty;
        try
        {
            pty = await connected.Client.Pty
                .StartPtyAsync(new RemotePtyStartRequest(shell, [], directory, Columns: 200, Rows: 50, Title: "machine_cli"), context.Signal)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return ToolAnswer.Failure($"在那台机器上开终端失败: {error.Message}");
        }

        using var output = new MemoryStream();
        // 输入必须是"活的"流: MemoryStream 读到末尾立刻返回 0, 泵会在写命令之前就退出。
        var input = new System.IO.Pipelines.Pipe();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.Signal);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, MaxCommandSeconds)));
        var attach = Task.Run(
            () => connected.Client.Pty.AttachPtyAsync(pty, input.Reader.AsStream(), output, deadline.Token),
            CancellationToken.None);
        // 起止标记各一行: 起始标记之后才是命令自己的输出, 结束标记那行给出退出码。
        var tail = windows
            ? $"echo {begin} & {command} & echo {marker} %ERRORLEVEL%"
            : $"printf '\\n{begin}\\n'; {command}; printf '\\n{marker} %s\\n' \"$?\"";
        try
        {
            await WriteAsync(input.Writer.AsStream(), $"{tail}{Environment.NewLine}", context.Signal).ConfigureAwait(false);
            await WaitForMarkerAsync(output, marker, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!context.Signal.IsCancellationRequested)
        {
            await StopQuietlyAsync(connected.Client, pty).ConfigureAwait(false);
            var (_, partial) = ParseCommandOutput(output, begin, marker);
            var tailText = partial.Length == 0 ? "(还没有输出)" : partial;
            return new ToolAnswer(false, $"{target.Machine.Name} · 超过 {timeoutSeconds}s 未结束, 已发停止请求\n{tailText}");
        }
        finally
        {
            await StopQuietlyAsync(connected.Client, pty).ConfigureAwait(false);
            try
            {
                await attach.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException)
            {
            }
        }
        var (exit, body) = ParseCommandOutput(output, begin, marker);
        var text = body.Length == 0 ? "(没有输出)" : body;
        return new ToolAnswer(exit is null or 0, $"{target.Machine.Name} · 退出码 {exit?.ToString() ?? "未知"}\n{text}");
    }

    private static async Task WriteAsync(Stream stream, string text, CancellationToken cancellationToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /** 轮询输出, 直到出现"只有标记和退出码"的那一行; 命令行回显里也含标记, 所以必须按行匹配。 */
    private static async Task WaitForMarkerAsync(MemoryStream output, string marker, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ResultLineOf(ReadOutput(output), marker) >= 0)
                return;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ReadOutput(MemoryStream output)
    {
        lock (output)
            return System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    /** 结束标记那一行形如 `__dsh_done_x__ 0`; 命令行回显里同一串后面还跟着别的字符, 不算。 */
    private static int ResultLineOf(string raw, string marker)
    {
        var lines = LinesOf(raw);
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            var trimmed = lines[index].Trim();
            if (!trimmed.StartsWith(marker, StringComparison.Ordinal))
                continue;
            var rest = trimmed[marker.Length..].Trim();
            if (rest.Length > 0 && int.TryParse(rest, out _))
                return index;
        }
        return -1;
    }

    private static string[] LinesOf(string raw)
        => StripAnsi(raw).Replace("\r", "", StringComparison.Ordinal).Split('\n');

    private static async Task StopQuietlyAsync(IWorkspaceHost host, string ptyId)
    {
        try
        {
            await host.Pty.StopPtyAsync(ptyId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    /**
     * 把终端里收到的字节收成"退出码 + 输出"。
     * 终端连输入一起回显, 屏幕上依次是: 屏快照(提示符)、整行命令的回显(含两个标记)、
     * `begin` 那一行、命令输出、`marker 退出码`。取最后一处"只有 begin"与"只有 marker+退出码"两行, 中间就是命令输出。
     */
    private static (int? ExitCode, string Output) ParseCommandOutput(MemoryStream output, string begin, string marker)
    {
        var lines = LinesOf(ReadOutput(output));
        var resultLine = ResultLineOf(ReadOutput(output), marker);
        var beginLine = lines.Length == 0 ? -1 : Array.FindLastIndex(lines, lines.Length - 1, line => line.Trim() == begin);
        if (resultLine < 0)
        {
            // 还没跑完: 只给 begin 之后已经产生的输出, 不要把终端快照(整屏空格)当成结果。
            var partial = beginLine >= 0 && beginLine + 1 < lines.Length ? lines[(beginLine + 1)..] : [];
            return (null, ClipLines(string.Join('\n', partial).Trim(), CommandTailChars));
        }
        var codeText = lines[resultLine].Trim()[marker.Length..].Trim();
        var exit = int.TryParse(codeText, out var code) ? code : (int?)null;
        var body = beginLine >= 0 && beginLine < resultLine ? lines[(beginLine + 1)..resultLine] : [];
        return (exit, ClipLines(string.Join('\n', body).Trim(), MaxCommandOutputChars));
    }

    /** 保留换行的截断: 超长时留尾部(报错都在尾部), 并注明丢了多少行。 */
    private static string ClipLines(string text, int limit)
    {
        if (text.Length <= limit)
            return text;
        var tail = text[^limit..];
        var firstBreak = tail.IndexOf('\n');
        var kept = firstBreak < 0 ? tail : tail[(firstBreak + 1)..];
        return $"(前面 {text.Length - kept.Length} 字符未显示)\n{kept}";
    }

    private static string StripAnsi(string value)
        => System.Text.RegularExpressions.Regex.Replace(value, "\u001b\\[[0-9;?]*[A-Za-z]|\u001b\\][^\u0007]*\u0007", "");

    /**
     * 发消息。新会话按本会话正在用的模型与凭据创建; 已有会话先 resume 一次再发 ——
     * 活会话上的 resume 只重绑适配器(不折叠日志), 宿主没见过的会话则借此带上凭据激活,
     * 这样"别处建的会话没有适配器"与"宿主还没打开过这个会话"两条路都不会再报 no adapter。
     */
    private async Task<ToolAnswer> SendAsync(string? machine, string? sessionId, string text, string? cwd, int waitSeconds, ToolRunContext context)
    {
        if (machine is not { Length: > 0 })
            return ToolAnswer.Failure("需要 machine 参数; 发给本机写 local");
        if (text.Length == 0)
            return ToolAnswer.Failure("需要要发送的 text");
        var client = await ClientAsync(context.Signal).ConfigureAwait(false);
        var target = FindMachine(client, machine);
        var lease = await LeaseAsync(target, context.Signal).ConfigureAwait(false);
        if (lease is not { } connected)
            return ToolAnswer.Failure($"{target.Machine.Name} 未连接: {Status(target)}");
        var model = ModelFor(context);
        string id;
        var created = false;
        if (sessionId is { Length: > 0 })
        {
            var (resolved, candidates) = ResolveSession(target, sessionId);
            if (resolved is null)
                return ToolAnswer.Failure(CandidateMessage(target, sessionId, candidates));
            id = resolved;
            await connected.Client.ResumeSessionAsync(id, context.Signal, model.Route, model.Provider).ConfigureAwait(false);
        }
        else
        {
            var createdSession = await connected.Client
                .CreateSessionAsync(cwd is { Length: > 0 } ? cwd : target.Info?.HomeRoot ?? "", context.Signal, model.Route, model.Provider)
                .ConfigureAwait(false);
            id = createdSession.SessionId;
            created = true;
        }
        await connected.Client.SendMessageAsync(id, text, [], context.Signal).ConfigureAwait(false);
        var headline = IsSelf(target, id, context)
            ? $"已投递到本会话({target.Machine.Name}/{id})的下一回合"
            : $"已发送到 {target.Machine.Name}/{id}{(created ? "(新会话)" : "")}";
        if (waitSeconds <= 0)
            return ToolAnswer.Success(headline);
        var (snapshot, note) = await ReadTailAsync(target, connected.Client, id, DefaultTail, waitSeconds, context.Signal).ConfigureAwait(false);
        return snapshot is null
            ? ToolAnswer.Success($"{headline}\n(宿主不支持回读, 无法确认它跑到哪)")
            : ToolAnswer.Success($"{headline}\n{Render(target, id, snapshot, DefaultMaxChars, IsSelf(target, id, context))}{note}");
    }

    /** 本会话正在用的模型与凭据; 会话还没有请求头或没有 provider/model 时返回 None。 */
    private LocalModelProfile ModelFor(ToolRunContext context)
    {
        var config = context.Agent?.Session.RequestHeader()?.Config;
        if (config?.Provider is not { Length: > 0 } provider || config.Model is not { Length: > 0 } model)
            return LocalModelProfile.None;
        return LocalModelProfile.For(_home, $"{provider}/{model}", config.ReasoningEffort?.Value, authToken: AccountToken);
    }

    /** 账号登录的 provider 没有 apiKey, 凭据是本地登录态里的平台令牌; 远端宿主上没有登录态, 必须随请求带过去。 */
    private string? AccountToken(string provider, string? baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var destination)
            ? _credentials?.TryGetToken(destination)
            : null;

    private static IWorkspaceMachine FindMachine(IWorkspaceClient client, string machine)
    {
        var name = string.Equals(machine, "self", StringComparison.OrdinalIgnoreCase)
            || string.Equals(machine, "local", StringComparison.OrdinalIgnoreCase)
            ? MachineSpec.LocalName
            : machine;
        return client.Find(name)
            ?? throw new InvalidOperationException($"没有这台机器: {machine}; 先用 {SessionsTool} 看看有哪些机器");
    }

    /** 会话可以用完整 id、列表序号(与 machine_sessions 的输出同序)或标题片段指定; 多义时返回候选而不是猜。 */
    private (string? Id, IReadOnlyList<RemoteSessionSummary> Candidates) ResolveSession(IWorkspaceMachine machine, string spec)
    {
        var sessions = machine.Sessions;
        var exact = sessions.FirstOrDefault(session => string.Equals(session.SessionId, spec, StringComparison.Ordinal));
        if (exact is not null)
            return (exact.SessionId, []);
        var listed = sessions
            .OrderByDescending(session => session.LastActivityAt)
            .Take(_settings.ListLimit)
            .ToList();
        if (int.TryParse(spec, out var index) && index >= 1 && index <= listed.Count)
            return (listed[index - 1].SessionId, []);
        var prefixed = listed.Where(session => session.SessionId.StartsWith(spec, StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefixed.Count == 1)
            return (prefixed[0].SessionId, []);
        if (prefixed.Count > 1)
            return (null, prefixed);
        var titled = listed
            .Where(session => session.Title is { Length: > 0 } title && title.Contains(spec, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return titled.Count == 1 ? (titled[0].SessionId, []) : (null, titled);
    }

    private static string CandidateMessage(IWorkspaceMachine machine, string spec, IReadOnlyList<RemoteSessionSummary> candidates)
        => candidates.Count == 0
            ? $"{machine.Machine.Name} 上没有匹配 \"{spec}\" 的会话; 先用 {SessionsTool} 看一遍"
            : $"{machine.Machine.Name} 上有 {candidates.Count} 个会话匹配 \"{spec}\", 用 id 或序号再指一次:\n"
                + string.Join('\n', candidates.Select(session => $"  {session.SessionId} · {session.Title ?? session.Cwd} · {session.Status}"));

    /** 把快照压平成对话: 只保留人能读的几类事件, 尾部优先, 超出字符上限时丢最早的。 */
    private static string Render(IWorkspaceMachine target, string sessionId, RemoteSessionSnapshot snapshot, int maxChars, bool isSelf)
    {
        var status = target.Sessions.FirstOrDefault(session => string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))?.Status;
        var first = snapshot.Events.Count == 0 ? 0 : snapshot.Events[0].Seq;
        var last = snapshot.Events.Count == 0 ? 0 : snapshot.Events[^1].Seq;
        var header = $"{target.Machine.Name}/{sessionId}{(isSelf ? "(本会话)" : "")}"
            + $" · {status?.ToString() ?? "未知状态"} · 共 {snapshot.TotalEventCount} 条 · seq {first}-{last}";
        var lines = snapshot.Events.Select(Describe).Where(line => line.Length > 0).ToList();
        var kept = new List<string>();
        var used = header.Length;
        for (var index = lines.Count - 1; index >= 0; index--)
        {
            if (used + lines[index].Length + 1 > maxChars)
                break;
            kept.Add(lines[index]);
            used += lines[index].Length + 1;
        }
        kept.Reverse();
        var builder = new StringBuilder(header);
        if (kept.Count < lines.Count)
            builder.Append($"\n(更早的 {lines.Count - kept.Count} 条未显示, 加 tail 或缩小 max_chars 之外的范围再读)");
        foreach (var line in kept)
            builder.Append('\n').Append(line);
        return builder.ToString();
    }

    private static string Describe(SessionEvent sessionEvent) => sessionEvent.Data switch
    {
        UserMessagePayload user => $"用户: {Content(user.Message.Content)}",
        AssistantMessagePayload assistant => $"助手: {Content(assistant.Message.Content)}",
        ToolCallPayload call => $"工具 {call.Name}({Clip(call.Arguments, ToolArgumentPreview)})",
        ToolResultPayload result => $"结果: {Clip(Content(result.Message.Content).ReplaceLineEndings(" "), ToolArgumentPreview)}"
            + (result.Error is { } error ? $" · 错误 {error.Code}" : ""),
        _ => "",
    };

    private static string Content(IReadOnlyList<ContentBlock> blocks)
    {
        var builder = new StringBuilder();
        foreach (var block in blocks)
        {
            if (block is TextBlock text)
            {
                if (builder.Length > 0) builder.Append(' ');
                builder.Append(text.Text);
            }
            else if (block is ImageBlock)
            {
                builder.Append("[图片]");
            }
        }
        return builder.ToString().Trim();
    }

    private static string Clip(string value, int limit)
    {
        var single = value.ReplaceLineEndings(" ").Trim();
        return single.Length <= limit ? single : $"{single[..limit]}…";
    }

    private static string? OwnSessionId(ToolRunContext context) => context.Agent?.Session.Header.Id.Value;

    private static bool IsSelf(IWorkspaceMachine target, string sessionId, ToolRunContext context)
        => target.Machine.Kind == MachineKinds.Local && string.Equals(OwnSessionId(context), sessionId, StringComparison.Ordinal);

    private static string SelfMark(IWorkspaceMachine target, string sessionId, string? ownSessionId)
        => target.Machine.Kind == MachineKinds.Local && string.Equals(ownSessionId, sessionId, StringComparison.Ordinal) ? " · 本会话" : "";

    /**
     * 已经停下重试的机器直接按状态报告, 别再替它放行一轮重连; 正在连的机器也只等一个上限。
     * 否则一次列会话会被一台连不上的机器挂到调用方取消为止。
     */
    private async Task<WorkspaceHostLease?> LeaseAsync(IWorkspaceMachine target, CancellationToken cancellationToken)
    {
        if (target.State == MachineConnectionState.Offline)
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_settings.ConnectWait);
        try
        {
            return await target.WaitConnectedAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string Status(IWorkspaceMachine target)
    {
        var state = target.State switch
        {
            MachineConnectionState.Offline => "离线",
            MachineConnectionState.Connecting => "连接中",
            MachineConnectionState.Reconnecting => "重连中",
            MachineConnectionState.Deploying => "部署中",
            _ => target.State.ToString(),
        };
        // 一条机器一行: 底层错误自带换行, 直接拼进去会把列表截断成几行。
        return target.Detail is { Length: > 0 } detail
            ? $"{state} · {string.Join(' ', detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}"
            : state;
    }

    private async Task<IWorkspaceClient> ClientAsync(CancellationToken cancellationToken)
    {
        IWorkspaceClient client;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            client = _client ??= Start();
        }
        await SettleAsync(client, cancellationToken).ConfigureAwait(false);
        return client;
    }

    /** 首轮建连只等一个上限: 一台连不上的机器不该让所有机器陪它一起等; 到点就按各机当前状态报告。 */
    private async Task SettleAsync(IWorkspaceClient client, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_settings.ConnectWait);
        try
        {
            await client.WaitSettledAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private IWorkspaceClient Start()
    {
        var client = _connect();
        client.Start();
        return client;
    }

    private static ToolDefinition Tool(string name, string description, JsonObject parameters, Func<JsonElement, ToolRunContext, Task<ToolAnswer>> run)
        => new()
        {
            Name = name,
            Description = description,
            Parameters = parameters,
            Output = new ToolOutputDefinition(
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("ok", "text"),
                    ["properties"] = new JsonObject
                    {
                        ["ok"] = new JsonObject { ["type"] = "boolean", ["description"] = "调用是否成功" },
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "给模型看的结果文本" },
                    },
                },
                (_, value) => [new TextBlock(value.GetProperty("text").GetString() ?? "")]),
            Execute = async (args, context) =>
            {
                ToolAnswer answer;
                try
                {
                    answer = await run(args, context).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    answer = ToolAnswer.Failure(error.Message);
                }
                return new JsonObject { ["ok"] = answer.Succeeded, ["text"] = answer.Text };
            },
        };

    private static string? Text(JsonElement args, string name)
        => args.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static int Number(JsonElement args, string name, int fallback)
        => args.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : fallback;

    /** fleet 的 ssh 通道是外挂 OpenSSH 客户端进程; Android 上从来没有这个程序, 手机侧的同一能力由 App 自己的链路提供。 */
    private static bool SshAvailable()
    {
        if (OperatingSystem.IsAndroid())
            return false;
        var executable = OperatingSystem.IsWindows() ? "ssh.exe" : "ssh";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, executable)));
    }

    public void Dispose()
    {
        IWorkspaceClient? client;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            client = _client;
            _client = null;
        }
        foreach (var registration in _registrations)
            registration.Dispose();
        if (client is not null)
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed record ToolAnswer(bool Succeeded, string Text)
    {
        public static ToolAnswer Success(string text) => new(true, text);
        public static ToolAnswer Failure(string text) => new(false, text);
    }
}
