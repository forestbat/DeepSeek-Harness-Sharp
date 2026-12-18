using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Collab;

public static class CollabTools
{
    public const string RoomCreateTool = "room_create";
    public const string RoomListTool = "room_list";
    public const string RoomAddAgentTool = "room_add_agent";
    public const string RoomMemberSetTool = "room_member_set";
    public const string RoomPostTool = "room_post";
    public const string RoomReadTool = "room_read";

    private const int DefaultReadLimit = 100;
    private static readonly ToolDisclosure CollabDisclosure = new(
        "collab",
        "Collaboration room storage, role matrix, HostShare Space authorization, and agent-side room actions.",
        DefaultVisible: false);

    public static IDisposable Apply(Context ctx, ICollaborationRoomService rooms)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new DisposeBag();

        return new DisposeBag(
        [
            tools.Register(CreateRoomTool(rooms)),
            tools.Register(ListRoomsTool(rooms)),
            tools.Register(AddAgentTool(rooms)),
            tools.Register(MemberSetTool(rooms)),
            tools.Register(PostRoomTool(rooms)),
            tools.Register(ReadRoomTool(rooms)),
        ]);
    }

    private static ToolDefinition CreateRoomTool(ICollaborationRoomService rooms) => new()
    {
        Name = RoomCreateTool,
        Description = "Create a collaboration room with persistent storage and role policy, optionally bound to a HostShare space for member authorization.",
        Disclosure = CollabDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["name"],
            new JsonObject
            {
                ["name"] = AgentToolSchema.Prop("string", "Room display name."),
                ["space_id"] = AgentToolSchema.Prop("string", "Optional HostShare space ID linking remote peer membership."),
                ["allow_collaborator_prompts"] = AgentToolSchema.Prop("boolean", "Allow Collaborator participants to prompt room agents."),
                ["allow_collaborator_approvals"] = AgentToolSchema.Prop("boolean", "Allow Collaborator participants to approve pending tool requests."),
                ["allow_observer_read"] = AgentToolSchema.Prop("boolean", "Allow Observer participants to read room messages."),
                ["require_explicit_agent_mention"] = AgentToolSchema.Prop("boolean", "Require @mention or target_agent_id to prompt an agent."),
            }),
        Output = AgentToolSchema.ObjectOutput(
            AgentToolSchema.ObjectSchema(
                new JsonObject
                {
                    ["roomId"] = AgentToolSchema.Prop("string"),
                    ["name"] = AgentToolSchema.Prop("string"),
                    ["ownerPrincipalId"] = AgentToolSchema.Prop("string"),
                    ["spaceId"] = AgentToolSchema.Prop("string"),
                },
                disallowExtra: true,
                "roomId", "name", "ownerPrincipalId"),
            value => $"Created room {value.GetProperty("roomId").GetString()} ({value.GetProperty("name").GetString()})."),
        Execute = async (args, exec) =>
        {
            AssertNotExternalAgent(exec, RoomCreateTool);
            var name = AgentToolSchema.RequireString(args, "name");
            var spaceId = AgentToolSchema.OptionalString(args, "space_id");
            var policy = new RoomPolicy(
                AllowCollaboratorPrompts: AgentToolSchema.BoolOr(args, "allow_collaborator_prompts", true),
                AllowCollaboratorApprovals: AgentToolSchema.BoolOr(args, "allow_collaborator_approvals", false),
                AllowObserverRead: AgentToolSchema.BoolOr(args, "allow_observer_read", true),
                RequireExplicitAgentMention: AgentToolSchema.BoolOr(args, "require_explicit_agent_mention", true));
            var room = await rooms.CreateRoomAsync(name, CallerPrincipal(exec), policy, spaceId, exec.Signal).ConfigureAwait(false);
            var result = new JsonObject
            {
                ["roomId"] = room.Id.Value,
                ["name"] = room.Name,
                ["ownerPrincipalId"] = room.OwnerPrincipalId,
            };
            if (room.SpaceId is not null)
                result["spaceId"] = room.SpaceId;
            return result;
        },
    };

    private static ToolDefinition ListRoomsTool(ICollaborationRoomService rooms) => new()
    {
        Name = RoomListTool,
        Description = "List stored collaboration rooms readable by the caller under the room role matrix and HostShare Space authorization (agent-side read view; ExternalAgent turns only see rooms they belong to).",
        Disclosure = CollabDisclosure,
        IsConcurrencySafe = _ => true,
        Parameters = AgentToolSchema.ObjectSchema(new JsonObject()),
        Output = AgentToolSchema.ObjectOutput(
            AgentToolSchema.ObjectSchema(
                new JsonObject
                {
                    ["rooms"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = AgentToolSchema.ObjectSchema(
                            new JsonObject
                            {
                                ["roomId"] = AgentToolSchema.Prop("string"),
                                ["name"] = AgentToolSchema.Prop("string"),
                                ["ownerPrincipalId"] = AgentToolSchema.Prop("string"),
                                ["spaceId"] = AgentToolSchema.Prop("string"),
                                ["participantCount"] = AgentToolSchema.Prop("integer"),
                                ["updatedAt"] = AgentToolSchema.Prop("integer"),
                            },
                            disallowExtra: true,
                            "roomId", "name", "ownerPrincipalId", "participantCount", "updatedAt"),
                    },
                },
                disallowExtra: true,
                "rooms"),
            value => $"Listed {value.GetProperty("rooms").GetArrayLength()} room(s)."),
        Execute = (_, exec) =>
        {
            var caller = CallerPrincipal(exec);
            var rows = new JsonArray();
            foreach (var room in rooms.ListRoomsFor(caller.Id))
                rows.Add(SerializeRoomSummary(room));
            return Task.FromResult<object?>(new JsonObject { ["rooms"] = rows });
        },
    };

    private static ToolDefinition AddAgentTool(ICollaborationRoomService rooms) => new()
    {
        Name = RoomAddAgentTool,
        Description = "Add a persistent agent participant to a collaboration room.",
        Disclosure = CollabDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["room_id", "agent_id"],
            new JsonObject
            {
                ["room_id"] = AgentToolSchema.Prop("string", "Target collaboration room ID."),
                ["agent_id"] = AgentToolSchema.Prop("string", "Persistent AgentId to add."),
                ["display_name"] = AgentToolSchema.Prop("string", "Optional display name for @mentions."),
            }),
        Output = AgentToolSchema.ObjectOutput(
            AgentToolSchema.ObjectSchema(
                new JsonObject
                {
                    ["roomId"] = AgentToolSchema.Prop("string"),
                    ["agentId"] = AgentToolSchema.Prop("string"),
                    ["participantCount"] = AgentToolSchema.Prop("integer"),
                },
                disallowExtra: true,
                "roomId", "agentId", "participantCount"),
            value => $"Added agent {value.GetProperty("agentId").GetString()} to room {value.GetProperty("roomId").GetString()}."),
        Execute = async (args, exec) =>
        {
            AssertNotExternalAgent(exec, RoomAddAgentTool);
            var roomId = RoomId.Create(AgentToolSchema.RequireString(args, "room_id"));
            var agentId = AgentId.Create(AgentToolSchema.RequireString(args, "agent_id"));
            var displayName = AgentToolSchema.OptionalString(args, "display_name");
            var room = await rooms.AddAgentAsync(roomId, CallerPrincipal(exec), agentId, displayName, exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["roomId"] = room.Id.Value,
                ["agentId"] = agentId.Value,
                ["participantCount"] = room.Participants.Count,
            };
        },
    };

    private static ToolDefinition MemberSetTool(ICollaborationRoomService rooms) => new()
    {
        Name = RoomMemberSetTool,
        Description = "Assign a non-Owner room role (Approver/Collaborator/Observer) to a verified local or HostShare Space member, or remove an explicit room override.",
        Disclosure = CollabDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["room_id", "principal_id"],
            new JsonObject
            {
                ["room_id"] = AgentToolSchema.Prop("string", "Target collaboration room ID."),
                ["principal_id"] = AgentToolSchema.Prop("string", "Participant principal ID or HostShare NodeId."),
                ["action"] = AgentToolSchema.Prop("string", "Action to perform (default set).", "set", "remove"),
                ["role"] = AgentToolSchema.Prop("string", "Target room role when action is set.", "Approver", "Collaborator", "Observer"),
                ["kind"] = AgentToolSchema.Prop("string", "Optional principal kind when action is set.", "Human", "RemoteUser", "ExternalChannel"),
                ["display_name"] = AgentToolSchema.Prop("string", "Optional display name when action is set."),
            }),
        Output = AgentToolSchema.ObjectOutput(
            AgentToolSchema.ObjectSchema(
                new JsonObject
                {
                    ["roomId"] = AgentToolSchema.Prop("string"),
                    ["principalId"] = AgentToolSchema.Prop("string"),
                    ["action"] = AgentToolSchema.Prop("string"),
                    ["role"] = AgentToolSchema.Prop("string"),
                    ["removed"] = AgentToolSchema.Prop("boolean"),
                    ["spaceAccessStillActive"] = AgentToolSchema.Prop("boolean"),
                    ["remainingRole"] = AgentToolSchema.Prop("string"),
                    ["notice"] = AgentToolSchema.Prop("string"),
                    ["participantCount"] = AgentToolSchema.Prop("integer"),
                },
                disallowExtra: true,
                "roomId", "principalId", "action", "participantCount"),
            value => value.TryGetProperty("notice", out var notice)
                ? notice.GetString()!
                : value.GetProperty("action").GetString() == "remove"
                    ? $"Removed member {value.GetProperty("principalId").GetString()} from room {value.GetProperty("roomId").GetString()}."
                    : $"Set member {value.GetProperty("principalId").GetString()} role in room {value.GetProperty("roomId").GetString()}."),
        Execute = (args, exec) => ExecuteMemberSetAsync(rooms, args, exec),
    };

    private static ToolDefinition PostRoomTool(ICollaborationRoomService rooms) => new()
    {
        Name = RoomPostTool,
        Description = "Post a message to a collaboration room log where the caller has Post permission, optionally dispatching to an @agent participant (agent-side action; ExternalAgent turns and Agent senders cannot target another agent).",
        Disclosure = CollabDisclosure,
        Parameters = AgentToolSchema.ObjectSchema(
            ["room_id", "body"],
            new JsonObject
            {
                ["room_id"] = AgentToolSchema.Prop("string", "Target collaboration room ID."),
                ["body"] = AgentToolSchema.Prop("string", "Message text."),
                ["target_agent_id"] = AgentToolSchema.Prop("string", "Optional AgentId participant to prompt."),
                ["reply_to_message_id"] = AgentToolSchema.Prop("string", "Optional parent room message ID."),
            }),
        Output = AgentToolSchema.ObjectOutput(
            AgentToolSchema.ObjectSchema(
                new JsonObject
                {
                    ["messageId"] = AgentToolSchema.Prop("string"),
                    ["roomId"] = AgentToolSchema.Prop("string"),
                    ["seq"] = AgentToolSchema.Prop("integer"),
                    ["targetAgentId"] = AgentToolSchema.Prop("string"),
                    ["dispatchStatus"] = AgentToolSchema.Prop("string"),
                    ["dispatchError"] = AgentToolSchema.Prop("string"),
                },
                disallowExtra: true,
                "messageId", "roomId", "seq"),
            value => value.TryGetProperty("dispatchError", out var dispatchErr)
                ? $"Posted room message {value.GetProperty("messageId").GetString()} (seq {value.GetProperty("seq").GetInt64()}); agent prompt dispatch failed: {dispatchErr.GetString()}"
                : $"Posted room message {value.GetProperty("messageId").GetString()} (seq {value.GetProperty("seq").GetInt64()})."),
        Execute = async (args, exec) =>
        {
            var roomId = RoomId.Create(AgentToolSchema.RequireString(args, "room_id"));
            var body = AgentToolSchema.RequireString(args, "body");
            var targetAgentId = AgentToolSchema.OptionalString(args, "target_agent_id") is { } raw ? AgentId.Create(raw) : (AgentId?)null;
            var replyTo = AgentToolSchema.OptionalString(args, "reply_to_message_id");
            var caller = CallerPrincipal(exec);
            var callerTrust = CallerAttribution(exec)?.TrustLevel;
            var posted = await rooms.PostMessageAsync(roomId, caller, body, targetAgentId, replyTo, exec.Signal, callerTrust).ConfigureAwait(false);
            var message = posted.Message;
            var result = new JsonObject
            {
                ["messageId"] = message.MessageId,
                ["roomId"] = message.RoomId.Value,
                ["seq"] = message.Seq,
            };
            if (message.TargetAgentId is { } target)
                result["targetAgentId"] = target.Value;
            if (posted.DispatchStatus is { } dispatchStatus)
                result["dispatchStatus"] = dispatchStatus;
            if (posted.DispatchError is { } dispatchError)
                result["dispatchError"] = dispatchError;
            return result;
        },
    };

    private static ToolDefinition ReadRoomTool(ICollaborationRoomService rooms) => new()
    {
        Name = RoomReadTool,
        Description = "Read persisted messages from a collaboration room log where the caller has Read permission under the room role matrix or HostShare Space authorization.",
        Disclosure = CollabDisclosure,
        IsConcurrencySafe = _ => true,
        Parameters = AgentToolSchema.ObjectSchema(
            ["room_id"],
            new JsonObject
            {
                ["room_id"] = AgentToolSchema.Prop("string", "Target collaboration room ID."),
                ["after_seq"] = NonNegativeIntProp("Return messages with sequence number strictly greater than this value."),
                ["limit"] = PositiveIntProp("Maximum number of messages to return (minimum 1)."),
            }),
        Output = AgentToolSchema.ObjectOutput(
            AgentToolSchema.ObjectSchema(
                new JsonObject
                {
                    ["roomId"] = AgentToolSchema.Prop("string"),
                    ["messages"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = AgentToolSchema.ObjectSchema(
                            new JsonObject
                            {
                                ["messageId"] = AgentToolSchema.Prop("string"),
                                ["seq"] = AgentToolSchema.Prop("integer"),
                                ["senderPrincipalId"] = AgentToolSchema.Prop("string"),
                                ["senderDisplayName"] = AgentToolSchema.Prop("string"),
                                ["body"] = AgentToolSchema.Prop("string"),
                                ["timestamp"] = AgentToolSchema.Prop("integer"),
                                ["targetAgentId"] = AgentToolSchema.Prop("string"),
                                ["replyToMessageId"] = AgentToolSchema.Prop("string"),
                            },
                            disallowExtra: true,
                            "messageId", "seq", "senderPrincipalId", "senderDisplayName", "body", "timestamp"),
                    },
                },
                disallowExtra: true,
                "roomId", "messages"),
            value => $"Read {value.GetProperty("messages").GetArrayLength()} room message(s)."),
        Execute = (args, exec) =>
        {
            var roomId = RoomId.Create(AgentToolSchema.RequireString(args, "room_id"));
            var caller = CallerPrincipal(exec);
            var afterSeq = AgentToolSchema.LongOr(args, "after_seq") ?? 0;
            if (afterSeq < 0)
                throw new ArgumentException("\"after_seq\" must be >= 0.");
            var limit = AgentToolSchema.IntOr(args, "limit") ?? DefaultReadLimit;
            if (limit < 1)
                throw new ArgumentException("\"limit\" must be >= 1.");
            var messages = rooms.ReadMessagesFor(roomId, caller.Id, afterSeq, limit);
            var rows = new JsonArray();
            foreach (var message in messages)
                rows.Add(SerializeRoomMessage(message));
            return Task.FromResult<object?>(new JsonObject { ["roomId"] = roomId.Value, ["messages"] = rows });
        },
    };

    private static async Task<object?> ExecuteMemberSetAsync(ICollaborationRoomService rooms, JsonElement args, ToolRunContext exec)
    {
        AssertNotExternalAgent(exec, RoomMemberSetTool);
        var roomId = RoomId.Create(AgentToolSchema.RequireString(args, "room_id"));
        var principalId = AgentToolSchema.RequireString(args, "principal_id");
        var action = (AgentToolSchema.OptionalString(args, "action") ?? "set").ToLowerInvariant();
        var actor = CallerPrincipal(exec);
        if (action == "remove")
        {
            var removal = await rooms.RemoveParticipantAsync(roomId, actor, principalId, exec.Signal).ConfigureAwait(false);
            return BuildMemberRemoveResult(roomId, principalId, removal, removal.RemainingParticipantCount);
        }
        if (action != "set")
            throw new ArgumentException($"Unsupported room_member_set action '{action}'.");
        var role = ParseAssignableRole(AgentToolSchema.RequireString(args, "role"));
        var kind = ParseMemberKind(AgentToolSchema.OptionalString(args, "kind"));
        var displayName = AgentToolSchema.OptionalString(args, "display_name");
        var member = new MessagePrincipal(kind, principalId, displayName);
        var updated = await rooms.SetParticipantRoleAsync(roomId, actor, member, role, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["roomId"] = updated.Id.Value,
            ["principalId"] = principalId,
            ["action"] = "set",
            ["role"] = role.ToString(),
            ["participantCount"] = updated.Participants.Count,
        };
    }

    private static JsonObject BuildMemberRemoveResult(
        RoomId roomId,
        string principalId,
        RoomParticipantRemovalResult removal,
        int participantCount)
    {
        var result = new JsonObject
        {
            ["roomId"] = roomId.Value,
            ["principalId"] = principalId,
            ["action"] = "remove",
            ["removed"] = removal.Removed,
            ["participantCount"] = participantCount,
        };
        if (removal.SpaceAccessStillActive)
            result["spaceAccessStillActive"] = true;
        if (removal.RemainingRole is { } remainingRole)
            result["remainingRole"] = remainingRole.ToString();
        if (removal.Notice is { } notice)
            result["notice"] = notice;
        return result;
    }

    private static JsonObject SerializeRoomSummary(CollaborationRoom room)
    {
        var row = new JsonObject
        {
            ["roomId"] = room.Id.Value,
            ["name"] = room.Name,
            ["ownerPrincipalId"] = room.OwnerPrincipalId,
            ["participantCount"] = room.Participants.Count,
            ["updatedAt"] = room.UpdatedAt,
        };
        if (room.SpaceId is not null)
            row["spaceId"] = room.SpaceId;
        return row;
    }

    private static JsonObject SerializeRoomMessage(RoomMessage message)
    {
        var row = new JsonObject
        {
            ["messageId"] = message.MessageId,
            ["seq"] = message.Seq,
            ["senderPrincipalId"] = message.SenderPrincipalId,
            ["senderDisplayName"] = message.SenderDisplayName,
            ["body"] = message.Body,
            ["timestamp"] = message.Timestamp,
        };
        if (message.TargetAgentId is { } target)
            row["targetAgentId"] = target.Value;
        if (message.ReplyToMessageId is not null)
            row["replyToMessageId"] = message.ReplyToMessageId;
        return row;
    }

    private static JsonObject PositiveIntProp(string description)
    {
        var obj = AgentToolSchema.Prop("integer", description);
        obj["minimum"] = 1;
        return obj;
    }

    private static JsonObject NonNegativeIntProp(string description)
    {
        var obj = AgentToolSchema.Prop("integer", description);
        obj["minimum"] = 0;
        return obj;
    }

    private static RoomRole ParseAssignableRole(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "approver" => RoomRole.Approver,
        "collaborator" => RoomRole.Collaborator,
        "observer" => RoomRole.Observer,
        _ => throw new ArgumentException($"Unsupported assignable room role '{raw}'; expected Approver, Collaborator, or Observer."),
    };

    private static PrincipalKind ParseMemberKind(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "human" => PrincipalKind.Human,
        "remoteuser" => PrincipalKind.RemoteUser,
        "externalchannel" => PrincipalKind.ExternalChannel,
        _ => throw new ArgumentException($"Unsupported member principal kind '{raw}'; expected Human, RemoteUser, or ExternalChannel."),
    };

    private static MessageAttribution? CallerAttribution(ToolRunContext exec)
        => AgentTurnAttribution.MostRestrictiveWith((exec.Agent as AgentLoopAgent)?.ActiveTurnAttribution);

    private static MessagePrincipal CallerPrincipal(ToolRunContext exec)
        => CallerAttribution(exec)?.Sender
            ?? AgentEnvelopeFactory.PrincipalForAgent(exec.Agent, "collab-tools", "CollabTools");

    private static void AssertNotExternalAgent(ToolRunContext exec, string toolName)
    {
        if (CallerAttribution(exec)?.TrustLevel == MessageTrustLevel.ExternalAgent)
            throw new UnauthorizedAccessException($"ExternalAgent turns cannot invoke '{toolName}'.");
    }
}
