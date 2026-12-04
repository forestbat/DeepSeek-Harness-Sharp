using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Fleet;

/**
 * 让 agent 跨机器办事: 看别的机器上有哪些会话, 再把一句话发给其中某个会话。
 * 连接与会话页用的是同一批机器(fleet 的 ssh/tcp 通道), 首次调用才建连, 插件卸载时一并释放。
 */
public sealed class FleetSessionTools : IDisposable
{
    public const string SessionsTool = "machine_sessions";
    public const string SendTool = "machine_send_message";

    private readonly Func<IWorkspaceClient> _connect;
    private readonly SessionToolSettings _settings;
    private readonly IReadOnlyList<IDisposable> _registrations;
    private readonly Lock _gate = new();
    private IWorkspaceClient? _client;
    private bool _disposed;

    public FleetSessionTools(Context ctx, SessionToolSettings settings, Func<IWorkspaceClient> connect)
    {
        _connect = connect;
        _settings = settings;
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
            tools.Register(Tool(SessionsTool,
                "列出别的机器上已有的会话; 省略 machine 时列出所有机器及其会话。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "机器名，可省略" },
                    },
                },
                (args, cancellationToken) => SessionsAsync(Text(args, "machine"), cancellationToken))),
            tools.Register(Tool(SendTool,
                "把一句话发给某台机器上的某个会话; 不填 session 时在那台机器上新开一个会话再发。",
                new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("machine", "text"),
                    ["properties"] = new JsonObject
                    {
                        ["machine"] = new JsonObject { ["type"] = "string", ["description"] = "机器名" },
                        ["session"] = new JsonObject { ["type"] = "string", ["description"] = "会话 id，可省略" },
                        ["text"] = new JsonObject { ["type"] = "string", ["description"] = "要发送的消息" },
                        ["cwd"] = new JsonObject { ["type"] = "string", ["description"] = "新会话的工作目录，省略时用那台机器的 home" },
                    },
                },
                (args, cancellationToken) => SendAsync(Text(args, "machine"), Text(args, "session"), Text(args, "text") ?? "", Text(args, "cwd"), cancellationToken))),
        ];
    }

    private async Task<ToolAnswer> SessionsAsync(string? machine, CancellationToken cancellationToken)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var targets = machine is { Length: > 0 }
            ? [Find(client, machine)]
            : client.Machines;
        var lines = new List<string>();
        foreach (var target in targets)
        {
            var name = target.Machine.Name;
            try
            {
                var lease = await LeaseAsync(target, cancellationToken).ConfigureAwait(false);
                if (lease is not { } connected)
                {
                    lines.Add($"{name} · 不可用 · {Status(target)}");
                    continue;
                }
                var sessions = await connected.Client.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
                lines.Add(sessions.Count == 0
                    ? $"{name} · 已连接 · 没有会话"
                    : $"{name} · 已连接 · {sessions.Count} 个会话");
                lines.AddRange(sessions
                    .OrderByDescending(session => session.LastActivityAt)
                    .Take(_settings.ListLimit)
                    .Select(session => $"  {session.SessionId} · {session.Title ?? session.Cwd} · {session.Status}"));
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                lines.Add($"{name} · 不可用 · {error.Message}");
            }
        }
        return ToolAnswer.Success(string.Join('\n', lines));
    }

    private async Task<ToolAnswer> SendAsync(string? machine, string? sessionId, string text, string? cwd, CancellationToken cancellationToken)
    {
        if (machine is not { Length: > 0 })
            return ToolAnswer.Failure("需要 machine 参数");
        if (text.Length == 0)
            return ToolAnswer.Failure("需要要发送的 text");
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var target = Find(client, machine);
        var lease = await LeaseAsync(target, cancellationToken).ConfigureAwait(false);
        if (lease is not { } connected)
            return ToolAnswer.Failure($"{target.Machine.Name} 未连接: {Status(target)}");
        var session = sessionId is { Length: > 0 }
            ? sessionId
            : (await connected.Client.CreateSessionAsync(cwd is { Length: > 0 } ? cwd : target.Info?.HomeRoot ?? "", cancellationToken).ConfigureAwait(false)).SessionId;
        await connected.Client.SendMessageAsync(session, text, [], cancellationToken).ConfigureAwait(false);
        return ToolAnswer.Success($"已发送到 {target.Machine.Name}/{session}");
    }

    private static IWorkspaceMachine Find(IWorkspaceClient client, string machine)
        => client.Find(machine) ?? throw new InvalidOperationException($"没有这台机器: {machine}; 先用 {SessionsTool} 看看有哪些机器");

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

    private static ToolDefinition Tool(string name, string description, JsonObject parameters, Func<JsonElement, CancellationToken, Task<ToolAnswer>> run)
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
                    answer = await run(args, context.Signal).ConfigureAwait(false);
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
