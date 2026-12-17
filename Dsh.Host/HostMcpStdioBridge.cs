using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Boot;
using Dsh.Core;
using Dsh.RemoteHost;
using Dsh.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Dsh.Host;

/**
 * Stdio MCP server bridge (`dsharp host mcp`) forwarding MCP tool calls over host.sock to the active host's IMeshRpc domain.
 * Used as a universal fallback for ACP bridges and terminal CLIs that prefer stdio MCP over streamable HTTP.
 */
internal static class HostMcpStdioBridge
{
    public static async Task<int> RunAsync(HarnessHome home, IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var effectiveHome = ResolveHomeOverride(home, args);
        await using var client = await RemoteHostConnector.TryConnectClientAsync(
            effectiveHome.Root, null, "dsharp-mcp-bridge", cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            await Console.Error.WriteLineAsync($"dsharp: unable to connect to host daemon for {effectiveHome.Root}").ConfigureAwait(false);
            return 1;
        }
        var mesh = client.GetCapability<IWorkspaceMesh>();
        if (mesh is null)
        {
            await Console.Error.WriteLineAsync("dsharp: connected host does not advertise Agent Mesh capability").ConfigureAwait(false);
            return 1;
        }

        var schemas = BridgeToolSpecs();
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = HostOrchestratorMcpServer.ServerName, Version = "1.0" },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = schemas }),
                CallToolHandler = (request, signal) => DispatchBridgeCallAsync(mesh, request.Params, signal),
            },
        };
        await using var server = McpServer.Create(new StdioServerTransport(HostOrchestratorMcpServer.ServerName), options);
        await server.RunAsync(cancellationToken).ConfigureAwait(false);
        return 0;
    }

    private static HarnessHome ResolveHomeOverride(HarnessHome fallback, IReadOnlyList<string> args)
    {
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "--home-root" && !string.IsNullOrWhiteSpace(args[i + 1]))
                return HarnessHome.Resolve(args[i + 1]);
        }
        return fallback;
    }

    private static async ValueTask<CallToolResult> DispatchBridgeCallAsync(
        IWorkspaceMesh mesh,
        CallToolRequestParams? request,
        CancellationToken cancellationToken)
    {
        if (request?.Name is not { } name)
            return ErrorResult("tool name is required");
        var args = request.Arguments ?? new Dictionary<string, JsonElement>();
        try
        {
            var payload = name switch
            {
                "dsh_agents_discover" => JsonSerializer.Serialize(
                    await mesh.DiscoverAgentsAsync(new AgentDiscoveryQuery(
                        Query: Str(args, "query"),
                        Kind: Str(args, "kind"),
                        Scope: Enum.TryParse<AgentDiscoveryScope>(Str(args, "scope"), true, out var sc) ? sc : AgentDiscoveryScope.All,
                        Cwd: Str(args, "cwd"),
                        IncludeExited: Bool(args, "include_exited") ?? false,
                        Limit: Int(args, "limit") ?? 50), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.IReadOnlyListAgentDiscoveryEntry),
                "dsh_agent_dispatch" => JsonSerializer.Serialize(
                    await mesh.DispatchAgentAsync(new RemoteMeshDispatchRequest(
                        Str(args, "agent_kind") ?? throw new ArgumentException("agent_kind is required"),
                        Str(args, "mode"),
                        Str(args, "cwd"),
                        Str(args, "prompt"),
                        Str(args, "name"),
                        Str(args, "target_id"),
                        WorktreeBranch: Str(args, "worktree_branch"),
                        WorktreePath: Str(args, "worktree_path"),
                        WaitForCompletion: Bool(args, "wait_for_completion") ?? false,
                        WaitTimeoutMs: Int(args, "wait_timeout_ms") ?? 120_000), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.AgentExecutionSnapshot),
                "dsh_agent_message" => JsonSerializer.Serialize(
                    await mesh.SendToAgentAsync(new RemoteMeshSendRequest(
                        Str(args, "target_id") ?? throw new ArgumentException("target_id is required"),
                        Str(args, "body") ?? throw new ArgumentException("body is required"),
                        Enum.TryParse<AgentMessageIntent>(Str(args, "intent"), true, out var intent) ? intent : AgentMessageIntent.Task,
                        WakeIfSuspended: Bool(args, "wake_if_suspended") ?? true), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.AgentDeliveryResult),
                "dsh_agent_read" => JsonSerializer.Serialize(
                    await mesh.ReadAgentOutputAsync(new RemoteMeshReadRequest(
                        Str(args, "target_id") ?? throw new ArgumentException("target_id is required"),
                        Long(args, "after_seq") ?? 0,
                        Int(args, "max_lines") ?? 80), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.AgentOutputSnapshot),
                "dsh_agent_wait" => JsonSerializer.Serialize(
                    await mesh.WaitAgentAsync(new RemoteMeshWaitRequest(
                        Str(args, "target_id") ?? throw new ArgumentException("target_id is required"),
                        Int(args, "timeout_ms") ?? 30_000), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.AgentExecutionSnapshot),
                "dsh_agent_cancel" => $"{{\"cancelled\":{(await mesh.CancelAgentAsync(Str(args, "target_id") ?? throw new ArgumentException("target_id is required"), cancellationToken).ConfigureAwait(false) ? "true" : "false")}}}",
                "dsh_board_read" => JsonSerializer.Serialize(
                    await mesh.ReadBoardAsync(new HostBoardReadRequest(Str(args, "board_id"), Long(args, "since") ?? 0, Int(args, "limit") ?? 20), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.HostBoardSnapshot),
                "dsh_board_post" => JsonSerializer.Serialize(
                    await mesh.PostBoardAsync(new HostBoardPostRequest(
                        Str(args, "to") ?? throw new ArgumentException("to is required"),
                        Str(args, "kind") ?? throw new ArgumentException("kind is required"),
                        Str(args, "body") ?? throw new ArgumentException("body is required"),
                        Str(args, "board_id"),
                        ReplyTo: Str(args, "reply_to")), cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.HostBoardMessageInfo),
                "dsh_room_list" => JsonSerializer.Serialize(
                    await mesh.ListRoomsAsync(cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.IReadOnlyListCollaborationRoom),
                "dsh_room_post" => JsonSerializer.Serialize(
                    await mesh.PostRoomMessageAsync(
                        Str(args, "room_id") ?? throw new ArgumentException("room_id is required"),
                        Str(args, "body") ?? throw new ArgumentException("body is required"),
                        Str(args, "target_agent_id"),
                        Str(args, "reply_to"),
                        cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.RoomMessage),
                "dsh_room_read" => JsonSerializer.Serialize(
                    await mesh.ReadRoomMessagesAsync(
                        Str(args, "room_id") ?? throw new ArgumentException("room_id is required"),
                        Long(args, "after_seq") ?? 0,
                        Int(args, "limit") ?? 50,
                        cancellationToken).ConfigureAwait(false),
                    DshHostJsonContext.Default.IReadOnlyListRoomMessage),
                _ => throw new ArgumentException($"unknown tool \"{name}\""),
            };
            return new CallToolResult { Content = [new TextContentBlock { Text = payload }] };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return ErrorResult($"{name} failed: {error.Message}");
        }
    }

    private static List<Tool> BridgeToolSpecs() =>
    [
        Schema("dsh_agents_discover", "Discover all agents across native DSH sessions, external CLIs, local instances, spaces, and LAN."),
        Schema("dsh_agent_dispatch", "Launch or dispatch a native DSH or external ACP/Terminal CLI agent with optional git worktree isolation.", "agent_kind"),
        Schema("dsh_agent_message", "Send a message or task to any discovered agent or session.", "target_id", "body"),
        Schema("dsh_agent_read", "Read recent transcript or PTY output lines from an agent.", "target_id"),
        Schema("dsh_agent_wait", "Wait for a peer agent turn to settle.", "target_id"),
        Schema("dsh_agent_cancel", "Cancel or stop an active agent turn.", "target_id"),
        Schema("dsh_board_read", "Read messages and active file-line claims from a shared SwarmBoard."),
        Schema("dsh_board_post", "Post a coordination note to a shared SwarmBoard.", "to", "kind", "body"),
        Schema("dsh_room_list", "List collaboration rooms."),
        Schema("dsh_room_post", "Post a message into a collaboration room.", "room_id", "body"),
        Schema("dsh_room_read", "Read messages from a collaboration room.", "room_id"),
    ];

    private static Tool Schema(string name, string description, params string[] required)
    {
        var req = new JsonArray();
        foreach (var item in required)
            req.Add(JsonValue.Create(item));
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = true,
            ["required"] = req,
            ["properties"] = new JsonObject(),
        };
        return new Tool
        {
            Name = name,
            Description = description,
            InputSchema = JsonSerializer.SerializeToElement(schema, DshHostJsonContext.Default.JsonObject),
        };
    }

    private static string? Str(IDictionary<string, JsonElement> args, string key)
        => args.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static bool? Bool(IDictionary<string, JsonElement> args, string key)
        => args.TryGetValue(key, out var val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False ? val.GetBoolean() : null;

    private static int? Int(IDictionary<string, JsonElement> args, string key)
        => args.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var num) ? num : null;

    private static long? Long(IDictionary<string, JsonElement> args, string key)
        => args.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var num) ? num : null;

    private static CallToolResult ErrorResult(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}
