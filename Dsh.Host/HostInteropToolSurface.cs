using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Board;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Host;

internal sealed record InteropCaller(
    string SenderId,
    string DisplayName,
    PrincipalKind Kind,
    MessageTrustLevel TrustLevel,
    string? SessionId = null);

internal sealed record HostInteropToolSpec(
    string Name,
    string Description,
    JsonObject Parameters,
    bool IsReadOnly,
    Func<JsonElement, InteropCaller, CancellationToken, Task<JsonElement>> Execute);

/** Shared discovery, dispatch, cross-agent messaging, output reading, board, and room handlers reused by MCP and native tools. */
internal sealed class HostInteropToolSurface(Context ctx, HostAgentDiscoveryService discovery)
{
    private const string DefaultBoardId = "host";

    public IReadOnlyList<HostInteropToolSpec> BuildTools() =>
    [
        new(
            "dsh_agents_discover",
            "Discover all agents across native DSH sessions, subagents, external ACP/Terminal CLIs, local dsharp instances, HostShare spaces, and LAN beacons.",
            ObjectSchema(new JsonObject
            {
                ["query"] = Prop("string", "Optional filter on name, id, kind, branch, or cwd."),
                ["kind"] = Prop("string", "Optional agent kind filter (dsharp, claude-code, codex, opencode, kilocode, gemini, acp, terminal)."),
                ["scope"] = Prop("string", "Discovery scope: all, host, localMachine, lan, space.", ["all", "host", "localMachine", "lan", "space"]),
                ["cwd"] = Prop("string", "Optional working directory substring filter."),
                ["include_exited"] = Prop("boolean", "Include stopped or exited sessions (default false)."),
                ["limit"] = Prop("integer", "Maximum entries to return (default 50)."),
            }),
            IsReadOnly: true,
            async (args, _, ct) =>
            {
                var scope = Enum.TryParse<AgentDiscoveryScope>(OptionalString(args, "scope"), ignoreCase: true, out var parsed)
                    ? parsed
                    : AgentDiscoveryScope.All;
                var query = new AgentDiscoveryQuery(
                    Query: OptionalString(args, "query"),
                    Kind: OptionalString(args, "kind"),
                    Scope: scope,
                    Cwd: OptionalString(args, "cwd"),
                    IncludeExited: BoolOr(args, "include_exited", false),
                    Limit: IntOr(args, "limit") ?? 50);
                var items = await discovery.DiscoverAsync(query, caller: null, ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(items, DshHostJsonContext.Default.IReadOnlyListAgentDiscoveryEntry);
            }),

        new(
            "dsh_agent_dispatch",
            "Launch or dispatch a native DSH or external ACP/Terminal CLI agent (Claude Code, Codex, OpenCode, Kilo, Gemini), optionally in a new git worktree.",
            ObjectSchema(new JsonObject
            {
                ["agent_kind"] = Prop("string", "Agent kind: dsharp, claude-code, codex, opencode, kilocode, gemini, acp, terminal, fleet, or a2a."),
                ["mode"] = Prop("string", "Execution mode for external CLIs: acp or terminal.", ["acp", "terminal"]),
                ["cwd"] = Prop("string", "Project working directory."),
                ["prompt"] = Prop("string", "Optional initial task prompt."),
                ["name"] = Prop("string", "Optional display name for the spawned session or agent."),
                ["target_id"] = Prop("string", "Optional explicit target specifier (e.g. fleet:host or a2a:name)."),
                ["worktree_branch"] = Prop("string", "Optional branch name to create and isolate in a dedicated git worktree."),
                ["worktree_path"] = Prop("string", "Optional git worktree path."),
                ["wait_for_completion"] = Prop("boolean", "Wait for the initial turn to complete (default false)."),
                ["wait_timeout_ms"] = Prop("integer", "Wait timeout in milliseconds (default 120000)."),
            }, "agent_kind"),
            IsReadOnly: false,
            async (args, caller, ct) =>
            {
                var request = new RemoteMeshDispatchRequest(
                    RequireString(args, "agent_kind"),
                    OptionalString(args, "mode"),
                    OptionalString(args, "cwd"),
                    OptionalString(args, "prompt"),
                    OptionalString(args, "name"),
                    OptionalString(args, "target_id"),
                    WorktreeBranch: OptionalString(args, "worktree_branch"),
                    WorktreePath: OptionalString(args, "worktree_path"),
                    WaitForCompletion: BoolOr(args, "wait_for_completion", false),
                    WaitTimeoutMs: IntOr(args, "wait_timeout_ms") ?? 120_000);
                var snapshot = await discovery.DispatchAsync(request, new MessagePrincipal(caller.Kind, caller.SenderId, caller.DisplayName), ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(snapshot, DshHostJsonContext.Default.AgentExecutionSnapshot);
            }),

        new(
            "dsh_agent_message",
            "Send a message, task, review request, or steer instruction to any discovered persistent agent, ACP/Terminal session, subagent, or sibling instance.",
            ObjectSchema(new JsonObject
            {
                ["target_id"] = Prop("string", "Target AgentId, sessionId, or instance target from dsh_agents_discover."),
                ["body"] = Prop("string", "Message or task text to deliver."),
                ["intent"] = Prop("string", "Delivery intent: notify, task, or steer (default task).", ["notify", "task", "steer"]),
                ["wake_if_suspended"] = Prop("boolean", "Wake suspended target agent before delivering (default true)."),
            }, "target_id", "body"),
            IsReadOnly: false,
            async (args, caller, ct) =>
            {
                var intent = Enum.TryParse<AgentMessageIntent>(OptionalString(args, "intent"), ignoreCase: true, out var parsed)
                    ? parsed
                    : AgentMessageIntent.Task;
                if (intent == AgentMessageIntent.Control && caller.TrustLevel != MessageTrustLevel.OwnerHuman)
                    intent = AgentMessageIntent.Task;
                var result = await discovery.SendAsync(
                    RequireString(args, "target_id"),
                    RequireString(args, "body"),
                    intent,
                    new MessagePrincipal(caller.Kind, caller.SenderId, caller.DisplayName),
                    caller.TrustLevel,
                    wakeIfSuspended: BoolOr(args, "wake_if_suspended", true),
                    cancellationToken: ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(result, DshHostJsonContext.Default.AgentDeliveryResult);
            }),

        new(
            "dsh_agent_read",
            "Read recent output, transcript messages, or PTY screen lines from a peer or child agent.",
            ObjectSchema(new JsonObject
            {
                ["target_id"] = Prop("string", "Target AgentId or sessionId."),
                ["after_seq"] = Prop("integer", "Read transcript events strictly after this sequence cursor."),
                ["max_lines"] = Prop("integer", "Maximum trailing lines to return (default 80)."),
            }, "target_id"),
            IsReadOnly: true,
            async (args, _, ct) =>
            {
                var snapshot = await discovery.ReadOutputAsync(
                    RequireString(args, "target_id"),
                    LongOr(args, "after_seq") ?? 0,
                    IntOr(args, "max_lines") ?? 80,
                    ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(snapshot, DshHostJsonContext.Default.AgentOutputSnapshot);
            }),

        new(
            "dsh_agent_wait",
            "Wait until a peer or child agent settles or finishes its active turn.",
            ObjectSchema(new JsonObject
            {
                ["target_id"] = Prop("string", "Target AgentId or sessionId."),
                ["timeout_ms"] = Prop("integer", "Wait timeout in milliseconds (default 30000)."),
            }, "target_id"),
            IsReadOnly: true,
            async (args, _, ct) =>
            {
                var snapshot = await discovery.WaitAsync(
                    RequireString(args, "target_id"),
                    IntOr(args, "timeout_ms") ?? 30_000,
                    ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(snapshot, DshHostJsonContext.Default.AgentExecutionSnapshot);
            }),

        new(
            "dsh_agent_cancel",
            "Cancel or stop an active turn on a peer or child agent.",
            ObjectSchema(new JsonObject
            {
                ["target_id"] = Prop("string", "Target AgentId or sessionId."),
            }, "target_id"),
            IsReadOnly: false,
            async (args, _, ct) =>
            {
                var cancelled = await discovery.CancelAsync(RequireString(args, "target_id"), ct).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(new JsonObject { ["cancelled"] = cancelled }, DshHostJsonContext.Default.JsonObject);
            }),

        new(
            "dsh_board_read",
            "Read peer coordination messages and active file-line claims on a shared SwarmBoard.",
            ObjectSchema(new JsonObject
            {
                ["board_id"] = Prop("string", "Shared board identifier (default: host)."),
                ["since"] = Prop("integer", "Return messages strictly after this sequence cursor."),
                ["limit"] = Prop("integer", "Maximum messages to read (default 20)."),
            }),
            IsReadOnly: true,
            (args, _, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var snapshot = discovery.ReadBoard(new HostBoardReadRequest(
                    OptionalString(args, "board_id"),
                    LongOr(args, "since") ?? 0,
                    IntOr(args, "limit") ?? 20));
                return Task.FromResult(JsonSerializer.SerializeToElement(snapshot, DshHostJsonContext.Default.HostBoardSnapshot));
            }),

        new(
            "dsh_board_post",
            "Post an advisory coordination note (INFO, ASK, RESULT, HOLD, VETO) to a shared SwarmBoard.",
            ObjectSchema(new JsonObject
            {
                ["to"] = Prop("string", "Recipient session/agent id or ALL."),
                ["kind"] = Prop("string", "Message kind: INFO, ASK, RESULT, HOLD, VETO.", ["INFO", "ASK", "RESULT", "HOLD", "VETO"]),
                ["body"] = Prop("string", "Message body within 4 KiB."),
                ["board_id"] = Prop("string", "Shared board identifier (default: host)."),
                ["reply_to"] = Prop("string", "Optional parent board message id."),
            }, "to", "kind", "body"),
            IsReadOnly: false,
            (args, caller, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var posted = discovery.PostBoard(new HostBoardPostRequest(
                    RequireString(args, "to"),
                    RequireString(args, "kind"),
                    RequireString(args, "body"),
                    OptionalString(args, "board_id"),
                    caller.SenderId,
                    OptionalString(args, "reply_to")));
                return Task.FromResult(JsonSerializer.SerializeToElement(posted, DshHostJsonContext.Default.HostBoardMessageInfo));
            }),

        new(
            "dsh_board_claim",
            "Reserve an advisory file line range [start_line, end_line] on a shared SwarmBoard to coordinate concurrent edits.",
            ObjectSchema(new JsonObject
            {
                ["path"] = Prop("string", "File path to claim."),
                ["start_line"] = Prop("integer", "1-based start line."),
                ["end_line"] = Prop("integer", "1-based end line."),
                ["intent"] = Prop("string", "Short description of planned edit."),
                ["board_id"] = Prop("string", "Shared board identifier (default: host)."),
                ["ttl_seconds"] = Prop("integer", "Lease TTL in seconds (default 600)."),
            }, "path", "start_line", "end_line", "intent"),
            IsReadOnly: false,
            (args, caller, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var board = RequireBoard();
                var boardId = OptionalString(args, "board_id") ?? DefaultBoardId;
                var (claim, conflicts) = board.ClaimExplicit(
                    SessionId.Create(caller.SenderId),
                    boardId,
                    RequireString(args, "path"),
                    IntOr(args, "start_line") ?? throw new ArgumentException("start_line is required"),
                    IntOr(args, "end_line") ?? throw new ArgumentException("end_line is required"),
                    RequireString(args, "intent"),
                    IntOr(args, "ttl_seconds"));
                var claimDto = new HostBoardClaimInfo(claim.Id, claim.Owner.Value, claim.Path, claim.StartLine, claim.EndLine, claim.Intent, claim.Timestamp, claim.ExpiresAt);
                var conflictDtos = conflicts.Select(c => new HostBoardClaimInfo(c.Id, c.Owner.Value, c.Path, c.StartLine, c.EndLine, c.Intent, c.Timestamp, c.ExpiresAt)).ToList();
                var result = new JsonObject
                {
                    ["claim"] = JsonSerializer.SerializeToNode(claimDto, DshHostJsonContext.Default.HostBoardClaimInfo),
                    ["conflicts"] = JsonSerializer.SerializeToNode(conflictDtos, DshHostJsonContext.Default.IReadOnlyListHostBoardClaimInfo),
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(result, DshHostJsonContext.Default.JsonObject));
            }),

        new(
            "dsh_board_release",
            "Release a previously claimed file region on a shared SwarmBoard.",
            ObjectSchema(new JsonObject
            {
                ["board_id"] = Prop("string", "Shared board identifier (default: host)."),
                ["claim_id"] = Prop("string", "Claim id returned by dsh_board_claim."),
                ["path"] = Prop("string", "Release all claims owned by the caller on this path when claim_id is omitted."),
            }),
            IsReadOnly: false,
            (args, caller, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var removed = RequireBoard().ReleaseExplicit(
                    SessionId.Create(caller.SenderId),
                    OptionalString(args, "board_id") ?? DefaultBoardId,
                    OptionalString(args, "claim_id"),
                    OptionalString(args, "path"));
                return Task.FromResult(JsonSerializer.SerializeToElement(new JsonObject { ["released"] = removed }, DshHostJsonContext.Default.JsonObject));
            }),

        new(
            "dsh_room_list",
            "List multi-agent and HostShare collaboration rooms.",
            ObjectSchema(new JsonObject()),
            IsReadOnly: true,
            (args, caller, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var rooms = ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false)?.ListRoomsFor(caller.SenderId) ?? [];
                return Task.FromResult(JsonSerializer.SerializeToElement(rooms, DshHostJsonContext.Default.IReadOnlyListCollaborationRoom));
            }),

        new(
            "dsh_room_post",
            "Post a message (and optionally @target an agent) inside a collaboration room.",
            ObjectSchema(new JsonObject
            {
                ["room_id"] = Prop("string", "Room id."),
                ["body"] = Prop("string", "Message text."),
                ["target_agent_id"] = Prop("string", "Optional AgentId to invoke directly."),
                ["reply_to"] = Prop("string", "Optional parent room message id."),
            }, "room_id", "body"),
            IsReadOnly: false,
            async (args, caller, ct) =>
            {
                var rooms = ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false)
                    ?? throw new InvalidOperationException("collabRooms service is not active on this host");
                var target = OptionalString(args, "target_agent_id") is { } tid ? AgentId.Create(tid) : (AgentId?)null;
                var posted = await rooms.PostMessageAsync(
                    RoomId.Create(RequireString(args, "room_id")),
                    new MessagePrincipal(caller.Kind, caller.SenderId, caller.DisplayName),
                    RequireString(args, "body"),
                    target,
                    OptionalString(args, "reply_to"),
                    ct,
                    caller.TrustLevel).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(posted.Message, DshHostJsonContext.Default.RoomMessage);
            }),

        new(
            "dsh_room_read",
            "Read recent messages from a collaboration room.",
            ObjectSchema(new JsonObject
            {
                ["room_id"] = Prop("string", "Room id."),
                ["after_seq"] = Prop("integer", "Read messages after this sequence number."),
                ["limit"] = Prop("integer", "Maximum messages to return (default 50)."),
            }, "room_id"),
            IsReadOnly: true,
            (args, caller, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var rooms = ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false);
                IReadOnlyList<RoomMessage> messages = rooms is null
                    ? []
                    : rooms.ReadMessagesFor(RoomId.Create(RequireString(args, "room_id")), caller.SenderId, LongOr(args, "after_seq") ?? 0, IntOr(args, "limit") ?? 50);
                return Task.FromResult(JsonSerializer.SerializeToElement(messages, DshHostJsonContext.Default.IReadOnlyListRoomMessage));
            }),
    ];

    private SwarmBoard RequireBoard()
        => ctx.Get<SwarmBoard>(SwarmBoard.ServiceName, false)
            ?? throw new InvalidOperationException("SwarmBoard service is not available");

    private static JsonObject Prop(string type, string? description = null, IReadOnlyList<string>? enums = null)
        => enums is { Count: > 0 }
            ? AgentToolSchema.Prop(type, description, enums)
            : AgentToolSchema.Prop(type, description);

    private static JsonObject ObjectSchema(JsonObject properties, params string[] required)
        => AgentToolSchema.ObjectSchema(properties, disallowExtra: true, required);

    private static string RequireString(JsonElement args, string name) => AgentToolSchema.RequireString(args, name);
    private static string? OptionalString(JsonElement args, string name) => AgentToolSchema.OptionalString(args, name);
    private static bool BoolOr(JsonElement args, string name, bool fallback) => AgentToolSchema.BoolOr(args, name, fallback);
    private static int? IntOr(JsonElement args, string name) => AgentToolSchema.IntOr(args, name);
    private static long? LongOr(JsonElement args, string name) => AgentToolSchema.LongOr(args, name);
}
