using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.RemoteHost.Share;

/** Registers progressive-disclosure host_share_* agent tools backed by HostShareControl. */
public static class HostShareTools
{
    public const string ToolGroup = "host_share";
    public const string StatusToolName = "host_share_status";
    public const string FilesToolName = "host_share_files";
    public const string ExecToolName = "host_share_exec";
    public const string ShellToolName = "host_share_shell";
    public const string ProxyToolName = "host_share_proxy";
    public const string ProcessToolName = "host_share_process";
    public const string AgentToolName = "host_share_agent";
    public const string ServiceToolName = "host_share_service";

    private const string StoppedRemediation = "Enable HostShare with `dsharp host share enable` or set `host_share.enabled: true` in settings.yaml.";
    private static readonly ToolDisclosure ShareDisclosure = new(
        ToolGroup,
        "Encrypted peer-to-peer host sharing, space management, remote files, command execution, PTY shell, TCP proxy, background processes, agents, and hosted services.",
        DefaultVisible: false);

    public static IDisposable Apply(Context ctx)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
        var forwarders = new ConcurrentDictionary<string, (HostShareSession Session, HostSharePortForwarder Forwarder)>(StringComparer.Ordinal);
        HostShareControl? ResolveControl(ToolRunContext exec)
            => exec.Agent?.Ctx.GetProp(HostShareControl.PropName) as HostShareControl
                ?? ctx.GetProp(HostShareControl.PropName) as HostShareControl;

        IDisposable[] registrations =
        [
            tools.Register(StatusDefinition(ResolveControl)),
            tools.Register(FilesDefinition(ResolveControl)),
            tools.Register(ExecDefinition(ResolveControl)),
            tools.Register(ShellDefinition(ResolveControl)),
            tools.Register(ProxyDefinition(ResolveControl, forwarders)),
            tools.Register(ProcessDefinition(ResolveControl)),
            tools.Register(AgentDefinition(ResolveControl)),
            tools.Register(ServiceDefinition(ResolveControl)),
        ];
        return new ToolBundle(registrations, forwarders);
    }

    private static ToolDefinition StatusDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = StatusToolName,
        Description = "Inspect HostShare runtime status or manage Spaces, invites, peers, and revocations.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["action"] = EnumParam("status|spaces|create_space|invite|join|peers|revoke|revoke_all", "status", "spaces", "create_space", "invite", "join", "peers", "revoke", "revoke_all"),
            ["name"] = StringParam("Space name for create_space, or display name for join."),
            ["space_id"] = StringParam("Target Space ID."),
            ["capabilities"] = StringParam("Comma-separated capabilities for invite (e.g. files-read,files-write,exec,shell,proxy,process,agent,service,all)."),
            ["roots"] = StringArrayParam("Exposed filesystem roots for invite."),
            ["ttl_seconds"] = IntParam("Invitation lifetime in seconds (default 3600)."),
            ["max_uses"] = IntParam("Maximum invitation redemptions (default 1)."),
            ["invite_token"] = StringParam("Invitation token for join."),
            ["peer_node_id"] = StringParam("Target peer node ID for revoke."),
        }),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var control = resolveControl(exec);
            var action = Str(args, "action") ?? "status";
            if (control is null)
                return StoppedResult($"HostShare control is unavailable. {StoppedRemediation}");
            if (action == "status")
            {
                var diag = control.LastDiagnostics;
                var stopped = control.Current is null;
                return new JsonObject
                {
                    ["ok"] = true,
                    ["enabled"] = !stopped,
                    ["state"] = control.State,
                    ["node_id"] = control.TryGetNodeId() ?? "",
                    ["listen_scope"] = diag.ListenScope,
                    ["listen_addresses"] = ToJsonArray(diag.ListenAddresses),
                    ["spaces"] = control.Store.SpaceCount,
                    ["peers"] = control.Store.PeerCount,
                    ["active_leases"] = control.Leases.ActiveLeaseCount,
                    ["message"] = stopped ? $"HostShare is stopped or disabled. {StoppedRemediation}" : "HostShare is running.",
                };
            }
            if (action == "spaces")
                return new JsonObject { ["ok"] = true, ["spaces"] = SpacesToJson(control.Store.ListSpaces()) };
            if (action == "create_space")
            {
                var name = RequireStr(args, "name", "create_space requires name.");
                var created = control.Store.CreateSpace(control.Identity, name);
                return new JsonObject { ["ok"] = true, ["space_id"] = created.SpaceId, ["name"] = created.Name, ["generation"] = created.Generation };
            }
            if (action == "invite")
            {
                var spaceId = ResolveSpaceId(control.Store, Str(args, "space_id"));
                var caps = HostShareCapabilityParser.Parse(Str(args, "capabilities"), HostShareCapabilities.FilesRead);
                var roots = StrArray(args, "roots");
                var ttl = TimeSpan.FromSeconds(Math.Max(1, Int(args, "ttl_seconds") ?? 3600));
                var maxUses = Math.Max(1, Int(args, "max_uses") ?? 1);
                var endpoint = control.LastDiagnostics.ListenAddresses.FirstOrDefault() ?? "";
                var (inv, token) = control.Store.CreateInvitation(control.Identity, spaceId, caps, roots, ttl, maxUses, endpoint);
                return new JsonObject { ["ok"] = true, ["invite_id"] = inv.InviteId, ["space_id"] = inv.SpaceId, ["invite_token"] = token, ["expires_at_utc"] = inv.ExpiresAtUtc.ToString("O") };
            }
            if (action == "peers")
            {
                var connected = control.Current?.Transport?.ConnectedPeerIds().ToHashSet(StringComparer.Ordinal) ?? [];
                var items = new JsonArray();
                foreach (var p in control.Store.ListPeers())
                    items.Add(new JsonObject { ["node_id"] = p.NodeId, ["display_name"] = p.DisplayName, ["capabilities"] = p.Capabilities.ToString(), ["connected"] = connected.Contains(p.NodeId), ["spaces"] = ToJsonArray(p.SpaceIds) });
                return new JsonObject { ["ok"] = true, ["peers"] = items };
            }
            if (action is "revoke" or "revoke_all")
            {
                if (control.Current is { } active)
                {
                    var rev = action == "revoke"
                        ? await active.RevokePeerAsync(ResolveSpaceId(control.Store, Str(args, "space_id")), RequireStr(args, "peer_node_id", "revoke requires peer_node_id."), exec.Signal).ConfigureAwait(false)
                        : await active.RevokeAllAsync(Str(args, "space_id"), exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["revoked_spaces"] = rev.RevokedSpaces, ["cancelled_leases"] = rev.CancelledLeases, ["disconnected_sessions"] = rev.DisconnectedSessions };
                }
                if (action == "revoke")
                {
                    var spaceId = ResolveSpaceId(control.Store, Str(args, "space_id"));
                    var peerId = RequireStr(args, "peer_node_id", "revoke requires peer_node_id.");
                    var (_, removed) = control.Store.RevokePeer(control.Identity, spaceId, peerId);
                    return new JsonObject { ["ok"] = true, ["revoked_spaces"] = removed ? 1 : 0, ["cancelled_leases"] = control.Leases.RevokePeer(spaceId, peerId), ["disconnected_sessions"] = 0 };
                }
                var allChanges = control.Store.RevokeAll(control.Identity, Str(args, "space_id"));
                return new JsonObject { ["ok"] = true, ["revoked_spaces"] = allChanges.Count, ["cancelled_leases"] = control.Leases.RevokeAll(Str(args, "space_id")), ["disconnected_sessions"] = 0 };
            }
            if (action == "join")
            {
                if (control.Current is not { } runtime) return StoppedResult($"HostShare must be running to join. {StoppedRemediation}", control.State);
                var joined = await runtime.RedeemInviteAsync(RequireStr(args, "invite_token", "join requires invite_token."), Str(args, "name"), exec.Signal).ConfigureAwait(false);
                return new JsonObject { ["ok"] = true, ["space_id"] = joined.SpaceId, ["name"] = joined.Name, ["generation"] = joined.Generation };
            }
            throw new ArgumentException($"Unsupported host_share_status action \"{action}\".");
        },
    };

    private static ToolDefinition FilesDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = FilesToolName,
        Description = "Perform remote file or chunked transfer operations inside an authorized HostShare Space.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["action"] = EnumParam("list|stat|read|write|mkdir|delete|download|upload", "list", "stat", "read", "write", "mkdir", "delete", "download", "upload"),
            ["endpoint"] = StringParam("Remote peer host:port."),
            ["space_id"] = StringParam("Authorized Space ID (defaults if only one Space exists)."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["path"] = StringParam("Remote file or directory path."),
            ["local_path"] = StringParam("Local path for download/upload."),
            ["text"] = StringParam("UTF-8 file content for write."),
            ["base64"] = StringParam("Base64 binary content for write."),
            ["overwrite"] = BoolParam("Overwrite existing target on write/upload (default true for write, false for upload)."),
            ["recursive"] = BoolParam("Recursively delete directory."),
        }, "action", "endpoint", "path"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            await using var session = await ConnectAsync(runtime, Str(args, "endpoint")!, spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            var action = Str(args, "action")!;
            var remotePath = Str(args, "path")!;
            switch (action)
            {
                case "list":
                {
                    var res = await runtime.FilesListAsync(session, spaceId, remotePath, exec.Signal).ConfigureAwait(false);
                    var arr = new JsonArray();
                    foreach (var e in res.Entries ?? []) arr.Add(new JsonObject { ["name"] = e.Name, ["full_path"] = e.FullPath, ["is_directory"] = e.IsDirectory, ["size"] = e.Size });
                    return new JsonObject { ["ok"] = true, ["path"] = res.Path, ["entries"] = arr };
                }
                case "stat":
                {
                    var res = await runtime.FilesStatAsync(session, spaceId, remotePath, exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = res.Stat?.Path, ["exists"] = res.Stat?.Exists ?? false, ["is_directory"] = res.Stat?.IsDirectory ?? false, ["is_symlink"] = res.Stat?.IsSymlink ?? false, ["size"] = res.Stat?.Size ?? 0 };
                }
                case "read":
                {
                    var res = await runtime.FilesReadAsync(session, spaceId, remotePath, cancellationToken: exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = res.Path, ["text"] = res.TextContent, ["bytes"] = res.BytesWritten ?? 0 };
                }
                case "write":
                {
                    var res = await runtime.FilesWriteAsync(session, spaceId, remotePath, Str(args, "text"), Str(args, "base64"), Bool(args, "overwrite") ?? true, exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = res.Path, ["bytes_written"] = res.BytesWritten ?? 0 };
                }
                case "mkdir":
                    await runtime.FilesMkdirAsync(session, spaceId, remotePath, exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = remotePath };
                case "delete":
                    await runtime.FilesDeleteAsync(session, spaceId, remotePath, Bool(args, "recursive") ?? false, exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = remotePath };
                case "download":
                {
                    var local = RequireStr(args, "local_path", "download requires local_path.");
                    await using var fs = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
                    var res = await runtime.DownloadFileAsync(session, spaceId, remotePath, fs, cancellationToken: exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = res.Path, ["local_path"] = local, ["total_bytes"] = res.TotalBytes };
                }
                case "upload":
                {
                    var local = RequireStr(args, "local_path", "upload requires local_path.");
                    await using var fs = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
                    var res = await runtime.UploadFileAsync(session, spaceId, remotePath, fs, Bool(args, "overwrite") ?? false, cancellationToken: exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["path"] = res.Path, ["total_bytes"] = res.TotalBytes };
                }
                default:
                    throw new ArgumentException($"Unsupported host_share_files action \"{action}\".");
            }
        },
    };

    private static ToolDefinition ExecDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = ExecToolName,
        Description = "Execute a one-shot command on a remote peer inside an authorized HostShare Space.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["endpoint"] = StringParam("Remote peer host:port."),
            ["space_id"] = StringParam("Authorized Space ID."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["command"] = StringParam("Shell command to execute."),
            ["workdir"] = StringParam("Working directory within exposed Space roots."),
            ["timeout_ms"] = IntParam("Execution timeout in milliseconds (default 30000)."),
        }, "endpoint", "command"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            await using var session = await ConnectAsync(runtime, Str(args, "endpoint")!, spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            var res = await runtime.ExecAsync(session, spaceId, Str(args, "command")!, Str(args, "workdir"), Int(args, "timeout_ms"), cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject { ["ok"] = res.Ok, ["exit_code"] = res.ExitCode, ["timed_out"] = res.TimedOut, ["stdout"] = res.Stdout, ["stderr"] = res.Stderr };
        },
    };

    private static ToolDefinition ShellDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = ShellToolName,
        Description = "Open an interactive remote PTY shell, send commands/input, and collect output.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["endpoint"] = StringParam("Remote peer host:port."),
            ["space_id"] = StringParam("Authorized Space ID."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["command"] = StringParam("Optional shell executable."),
            ["input"] = StringParam("Optional stdin text to feed into the PTY."),
            ["workdir"] = StringParam("Working directory within exposed Space roots."),
            ["rows"] = IntParam("Terminal rows (default 24)."),
            ["columns"] = IntParam("Terminal columns (default 80)."),
        }, "endpoint"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            await using var session = await ConnectAsync(runtime, Str(args, "endpoint")!, spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            var req = new HostShareShellOpenRequest(Str(args, "command"), null, Str(args, "workdir"), Int(args, "columns") ?? 80, Int(args, "rows") ?? 24);
            await using var shell = await runtime.OpenShellAsync(session, spaceId, req, exec.Signal).ConfigureAwait(false);
            if (Str(args, "input") is { Length: > 0 } input)
            {
                await shell.WriteTextAsync(input, exec.Signal).ConfigureAwait(false);
                await shell.CloseInputAsync(exec.Signal).ConfigureAwait(false);
            }
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(exec.Signal);
            drainCts.CancelAfter(TimeSpan.FromSeconds(5));
            var buf = new byte[4096];
            var sb = new StringBuilder();
            try
            {
                while (sb.Length < 65536)
                {
                    var n = await shell.ReadOutputAsync(buf, drainCts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
            }
            catch (OperationCanceledException) when (!exec.Signal.IsCancellationRequested) { }
            return new JsonObject { ["ok"] = true, ["pty_id"] = shell.PtyId, ["output"] = sb.ToString() };
        },
    };

    private static ToolDefinition ProxyDefinition(Func<ToolRunContext, HostShareControl?> resolveControl, ConcurrentDictionary<string, (HostShareSession Session, HostSharePortForwarder Forwarder)> forwarders) => new()
    {
        Name = ProxyToolName,
        Description = "Manage encrypted loopback TCP port-forwarding tunnels to a peer service.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["action"] = EnumParam("start|list|stop", "start", "list", "stop"),
            ["endpoint"] = StringParam("Remote peer host:port (for start)."),
            ["space_id"] = StringParam("Authorized Space ID."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["target_host"] = StringParam("Remote target host (default 127.0.0.1)."),
            ["target_port"] = IntParam("Remote target TCP port (for start)."),
            ["listen_port"] = IntParam("Local loopback port (0 for ephemeral)."),
            ["forwarder_id"] = StringParam("Forwarder ID (for stop)."),
        }, "action"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var action = Str(args, "action")!;
            if (action == "list")
            {
                var list = new JsonArray();
                foreach (var (id, entry) in forwarders) list.Add(new JsonObject { ["id"] = id, ["listen"] = entry.Forwarder.LocalEndPoint.ToString() });
                return new JsonObject { ["ok"] = true, ["forwarders"] = list };
            }
            if (action == "stop")
            {
                var id = RequireStr(args, "forwarder_id", "stop requires forwarder_id.");
                if (!forwarders.TryRemove(id, out var entry)) throw new FileNotFoundException($"Unknown forwarder: {id}");
                await entry.Forwarder.DisposeAsync().ConfigureAwait(false);
                await entry.Session.DisposeAsync().ConfigureAwait(false);
                return new JsonObject { ["ok"] = true, ["forwarder_id"] = id, ["stopped"] = true };
            }
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            var session = await ConnectAsync(runtime, RequireStr(args, "endpoint", "start requires endpoint."), spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            try
            {
                var port = Int(args, "target_port") ?? throw new ArgumentException("start requires target_port.");
                var forwarder = runtime.StartPortForwarder(session, spaceId, Str(args, "target_host") ?? "127.0.0.1", port, Int(args, "listen_port") ?? 0);
                var fwdId = $"fwd-{Guid.NewGuid():N}"[..12];
                forwarders[fwdId] = (session, forwarder);
                return new JsonObject { ["ok"] = true, ["forwarder_id"] = fwdId, ["listen_endpoint"] = forwarder.LocalEndPoint.ToString() };
            }
            catch { await session.DisposeAsync().ConfigureAwait(false); throw; }
        },
    };

    private static ToolDefinition ProcessDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = ProcessToolName,
        Description = "Start, list, inspect logs, or stop background processes on a remote peer.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["action"] = EnumParam("start|list|logs|stop", "start", "list", "logs", "stop"),
            ["endpoint"] = StringParam("Remote peer host:port."),
            ["space_id"] = StringParam("Authorized Space ID."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["process_id"] = StringParam("Target process ID for logs/stop."),
            ["command"] = StringParam("Command for start."),
            ["workdir"] = StringParam("Working directory within exposed roots."),
            ["tail_lines"] = IntParam("Number of trailing lines for logs."),
        }, "action", "endpoint"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            await using var session = await ConnectAsync(runtime, Str(args, "endpoint")!, spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            var action = Str(args, "action")!;
            switch (action)
            {
                case "start":
                {
                    var p = await runtime.StartProcessAsync(session, spaceId, RequireStr(args, "command", "start requires command."), workdir: Str(args, "workdir"), cancellationToken: exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["process_id"] = p.ProcessId, ["status"] = p.Status };
                }
                case "list":
                {
                    var list = new JsonArray();
                    foreach (var p in await runtime.ListProcessesAsync(session, spaceId, exec.Signal).ConfigureAwait(false))
                        list.Add(new JsonObject { ["process_id"] = p.ProcessId, ["status"] = p.Status, ["command"] = p.Command, ["exit_code"] = p.ExitCode });
                    return new JsonObject { ["ok"] = true, ["processes"] = list };
                }
                case "logs":
                {
                    var logs = await runtime.GetProcessLogsAsync(session, spaceId, RequireStr(args, "process_id", "logs requires process_id."), Int(args, "tail_lines"), exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["process_id"] = logs.Process?.ProcessId, ["status"] = logs.Process?.Status, ["stdout"] = logs.Stdout, ["stderr"] = logs.Stderr };
                }
                case "stop":
                {
                    var p = await runtime.StopProcessAsync(session, spaceId, RequireStr(args, "process_id", "stop requires process_id."), exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["process_id"] = p.ProcessId, ["status"] = p.Status, ["exit_code"] = p.ExitCode };
                }
                default:
                    throw new ArgumentException($"Unsupported host_share_process action \"{action}\".");
            }
        },
    };

    private static ToolDefinition AgentDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = AgentToolName,
        Description = "Dispatch, inspect, retrieve output, or cancel remote agent tasks inside a Space.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["action"] = EnumParam("dispatch|status|output|cancel", "dispatch", "status", "output", "cancel"),
            ["endpoint"] = StringParam("Remote peer host:port."),
            ["space_id"] = StringParam("Authorized Space ID."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["task_id"] = StringParam("Agent task ID for status/output/cancel."),
            ["prompt"] = StringParam("Prompt for dispatch."),
            ["workdir"] = StringParam("Working directory within exposed roots."),
        }, "action", "endpoint"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            await using var session = await ConnectAsync(runtime, Str(args, "endpoint")!, spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            var action = Str(args, "action")!;
            var task = action switch
            {
                "dispatch" => await runtime.DispatchAgentAsync(session, spaceId, RequireStr(args, "prompt", "dispatch requires prompt."), Str(args, "workdir"), cancellationToken: exec.Signal).ConfigureAwait(false),
                "status" => await runtime.GetAgentStatusAsync(session, spaceId, RequireStr(args, "task_id", "status requires task_id."), exec.Signal).ConfigureAwait(false),
                "output" => await runtime.GetAgentOutputAsync(session, spaceId, RequireStr(args, "task_id", "output requires task_id."), exec.Signal).ConfigureAwait(false),
                "cancel" => await runtime.CancelAgentAsync(session, spaceId, RequireStr(args, "task_id", "cancel requires task_id."), exec.Signal).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unsupported host_share_agent action \"{action}\"."),
            };
            return new JsonObject { ["ok"] = true, ["task_id"] = task.TaskId, ["status"] = task.Status, ["output"] = task.Output, ["error"] = task.Error };
        },
    };

    private static ToolDefinition ServiceDefinition(Func<ToolRunContext, HostShareControl?> resolveControl) => new()
    {
        Name = ServiceToolName,
        Description = "Register, discover, or invoke hosted services inside an authorized HostShare Space.",
        Disclosure = ShareDisclosure,
        Parameters = ObjectSchema(new()
        {
            ["action"] = EnumParam("register|unregister|discover|invoke", "register", "unregister", "discover", "invoke"),
            ["endpoint"] = StringParam("Remote peer host:port."),
            ["space_id"] = StringParam("Authorized Space ID."),
            ["peer_node_id"] = StringParam("Optional expected remote peer node ID."),
            ["name"] = StringParam("Hosted service name."),
            ["description"] = StringParam("Hosted service description for register."),
            ["service_endpoint"] = StringParam("Optional endpoint URI for register."),
            ["arguments_json"] = StringParam("JSON arguments string for invoke."),
        }, "action", "endpoint"),
        Output = DefaultOutput(),
        Execute = async (args, exec) =>
        {
            var (runtime, stopped) = ResolveRunning(resolveControl(exec));
            if (runtime is null) return stopped!;
            var spaceId = ResolveSpaceId(runtime.Store, Str(args, "space_id"));
            await using var session = await ConnectAsync(runtime, Str(args, "endpoint")!, spaceId, Str(args, "peer_node_id"), exec.Signal).ConfigureAwait(false);
            var action = Str(args, "action")!;
            switch (action)
            {
                case "register":
                {
                    var s = await runtime.RegisterHostedServiceAsync(session, spaceId, RequireStr(args, "name", "register requires name."), Str(args, "description"), Str(args, "service_endpoint"), exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["name"] = s.Name, ["space_id"] = s.SpaceId, ["owner_node_id"] = s.OwnerNodeId };
                }
                case "unregister":
                {
                    var s = await runtime.UnregisterHostedServiceAsync(session, spaceId, RequireStr(args, "name", "unregister requires name."), exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["name"] = s.Name, ["unregistered"] = true };
                }
                case "discover":
                {
                    var list = new JsonArray();
                    foreach (var s in await runtime.DiscoverHostedServicesAsync(session, spaceId, exec.Signal).ConfigureAwait(false))
                        list.Add(new JsonObject { ["name"] = s.Name, ["description"] = s.Description, ["has_handler"] = s.HasHandler, ["endpoint"] = s.Endpoint });
                    return new JsonObject { ["ok"] = true, ["services"] = list };
                }
                case "invoke":
                {
                    var res = await runtime.InvokeHostedServiceAsync(session, spaceId, RequireStr(args, "name", "invoke requires name."), Str(args, "arguments_json"), exec.Signal).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = res.Ok, ["name"] = res.Service?.Name, ["result"] = res.Result };
                }
                default:
                    throw new ArgumentException($"Unsupported host_share_service action \"{action}\".");
            }
        },
    };

    private static (HostShareRuntime? Runtime, JsonObject? StoppedResult) ResolveRunning(HostShareControl? control)
        => control?.Current is { } current
            ? (current, null)
            : (null, StoppedResult($"HostShare is currently stopped or disabled. {StoppedRemediation}", control?.State ?? "Stopped"));

    private static JsonObject StoppedResult(string message, string state = "Stopped") => new()
    {
        ["ok"] = false,
        ["state"] = state,
        ["error"] = "HostShare is currently stopped or disabled.",
        ["remediation"] = message,
    };

    private static string ResolveSpaceId(HostShareStore store, string? spaceId)
    {
        if (!string.IsNullOrWhiteSpace(spaceId)) return spaceId.Trim();
        var spaces = store.ListSpaces();
        if (spaces.Count == 1) return spaces[0].SpaceId;
        throw new ArgumentException(spaces.Count == 0 ? "No HostShare spaces exist yet." : "space_id is required when multiple spaces exist.");
    }

    private static Task<HostShareSession> ConnectAsync(
        HostShareRuntime runtime, string endpointText, string spaceId, string? explicitPeerNodeId, CancellationToken ct)
    {
        if (!IPEndPoint.TryParse(endpointText.Trim(), out var endpoint))
            throw new ArgumentException($"Invalid endpoint \"{endpointText}\" (expected host:port).");
        var owner = runtime.Store.GetSpace(spaceId)?.OwnerNodeId;
        var expectedPeer = !string.IsNullOrWhiteSpace(explicitPeerNodeId) ? explicitPeerNodeId.Trim()
            : owner is not null && !string.Equals(owner, runtime.NodeId, StringComparison.Ordinal) ? owner : null;
        return runtime.ConnectAsync(endpoint, expectedPeer, ct);
    }

    private static ToolOutputDefinition DefaultOutput() => new(
        new JsonObject { ["type"] = "object" },
        (_, value) => [new TextBlock(value.TryGetProperty("remediation", out var rem) ? rem.GetString() ?? value.GetRawText()
            : value.TryGetProperty("message", out var msg) ? msg.GetString() ?? value.GetRawText()
            : value.GetRawText())]);

    private static JsonObject ObjectSchema(Dictionary<string, JsonObject> props, params string[] required)
    {
        var p = new JsonObject();
        foreach (var (k, v) in props) p[k] = v;
        var s = new JsonObject { ["type"] = "object", ["additionalProperties"] = false, ["properties"] = p };
        if (required.Length > 0) s["required"] = new JsonArray([.. required.Select(r => JsonValue.Create(r))]);
        return s;
    }

    private static JsonObject StringParam(string desc) => new() { ["type"] = "string", ["description"] = desc };
    private static JsonObject IntParam(string desc) => new() { ["type"] = "integer", ["description"] = desc };
    private static JsonObject BoolParam(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
    private static JsonObject StringArrayParam(string desc) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = desc };
    private static JsonObject EnumParam(string desc, params string[] values) => new() { ["type"] = "string", ["description"] = desc, ["enum"] = new JsonArray([.. values.Select(v => JsonValue.Create(v))]) };
    private static string? Str(JsonElement args, string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string RequireStr(JsonElement args, string name, string msg) => Str(args, name) is { Length: > 0 } val ? val : throw new ArgumentException(msg);
    private static int? Int(JsonElement args, string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
    private static bool? Bool(JsonElement args, string name) => args.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
    private static List<string> StrArray(JsonElement args, string name) => args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
    private static JsonArray ToJsonArray(IEnumerable<string> values) => new([.. values.Select(v => JsonValue.Create(v))]);
    private static JsonArray SpacesToJson(IReadOnlyList<HostShareSpace> spaces) => new([.. spaces.Select(s => new JsonObject { ["space_id"] = s.SpaceId, ["name"] = s.Name, ["owner_node_id"] = s.OwnerNodeId, ["generation"] = s.Generation, ["members"] = s.Members.Count })]);

    private sealed class ToolBundle(IReadOnlyList<IDisposable> disposables, ConcurrentDictionary<string, (HostShareSession Session, HostSharePortForwarder Forwarder)> forwarders) : IDisposable
    {
        public void Dispose()
        {
            foreach (var d in disposables) d.Dispose();
            foreach (var entry in forwarders.Values)
            {
                try { entry.Forwarder.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { entry.Session.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            }
            forwarders.Clear();
        }
    }
}
