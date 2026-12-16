using Dsh.Agent;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Runtime;

namespace Dsh.Collab;

public static class CollabCommands
{
    private const int DefaultReadLimit = 100;

    public static IDisposable Apply(Context ctx, ICollaborationRoomService rooms)
    {
        var commands = ctx.Get<CommandsService>(CommandsService.ServiceName, false);
        if (commands is null)
            return new DisposeBag();

        var roomCommand = commands.Register(new CommandDefinition
        {
            Name = "room",
            Description = "Manage HostShare-linked collaboration rooms, members, agents, and messages",
            Input = new CommandInputDescriptor("list | create <name> [--space <spaceId>] | member-set <roomId> <principalId> <Approver|Collaborator|Observer> | member-remove <roomId> <principalId> | post <roomId> <body> | read <roomId> [afterSeq] [limit] | add-agent <roomId> <agentId> [displayName]"),
            Subcommands =
            [
                new CommandDescriptor("list", "List collaboration rooms"),
                new CommandDescriptor("create", "Create a new collaboration room", new CommandInputDescriptor("<name> [--space <spaceId>]")),
                new CommandDescriptor("member-set", "Assign a non-Owner room role to a member", new CommandInputDescriptor("<roomId> <principalId> <Approver|Collaborator|Observer> [displayName]")),
                new CommandDescriptor("member-remove", "Remove a participant from a room", new CommandInputDescriptor("<roomId> <principalId>")),
                new CommandDescriptor("post", "Post a message to a room", new CommandInputDescriptor("<roomId> <body>")),
                new CommandDescriptor("read", "Read messages in a room", new CommandInputDescriptor("<roomId> [afterSeq] [limit]")),
                new CommandDescriptor("add-agent", "Add an agent participant to a room", new CommandInputDescriptor("<roomId> <agentId> [displayName]")),
            ],
            Handler = invocation => HandleRoomAsync(invocation, rooms),
        });

        return new DisposeBag([roomCommand]);
    }

    private static async Task<CommandResult> HandleRoomAsync(CommandInvocation invocation, ICollaborationRoomService rooms)
    {
        var tokens = invocation.RawInput.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var sub = tokens.Length > 0 ? tokens[0].ToLowerInvariant() : "list";
        var rest = tokens.Length > 1 ? tokens[1].Trim() : string.Empty;
        var attribution = ResolveCallerAttribution(invocation);
        var actor = attribution?.Sender
            ?? AgentEnvelopeFactory.PrincipalForAgent(invocation.Agent, "collab-commands", "CollabCommands");

        try
        {
            return sub switch
            {
                "list" => HandleList(rooms, actor),
                "create" => await HandleCreateAsync(rooms, actor, attribution, rest, invocation.Signal).ConfigureAwait(false),
                "member-set" => await HandleMemberSetAsync(rooms, actor, attribution, rest, invocation.Signal).ConfigureAwait(false),
                "member-remove" => await HandleMemberRemoveAsync(rooms, actor, attribution, rest, invocation.Signal).ConfigureAwait(false),
                "post" => await HandlePostAsync(rooms, actor, attribution, rest, invocation.Signal).ConfigureAwait(false),
                "read" => HandleRead(rooms, actor, rest),
                "add-agent" => await HandleAddAgentAsync(rooms, actor, attribution, rest, invocation.Signal).ConfigureAwait(false),
                _ => new CommandResult.Error($"Unknown /room subcommand '{sub}'."),
            };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return new CommandResult.Error(error.Message);
        }
    }

    private static CommandResult HandleList(ICollaborationRoomService rooms, MessagePrincipal actor)
    {
        var list = rooms.ListRoomsFor(actor.Id);
        if (list.Count == 0)
            return new CommandResult.Success("No collaboration rooms.");
        return new CommandResult.Success(string.Join('\n', list.Select(r =>
            $"{r.Id.Value}: {r.Name} ({r.Participants.Count} participants{(r.SpaceId is { } sid ? $", space={sid}" : string.Empty)})")));
    }

    private static async Task<CommandResult> HandleCreateAsync(
        ICollaborationRoomService rooms,
        MessagePrincipal actor,
        MessageAttribution? attribution,
        string rest,
        CancellationToken signal)
    {
        if (IsExternalAgentAttribution(attribution))
            return new CommandResult.Error("ExternalAgent turns cannot run /room create.");
        if (ParseCreateArgs(rest) is not { } parsed)
            return new CommandResult.Error("usage: /room create <name> [--space <spaceId>]");
        var created = await rooms.CreateRoomAsync(parsed.Name, actor, spaceId: parsed.SpaceId, cancellationToken: signal).ConfigureAwait(false);
        return new CommandResult.Success($"Created room {created.Id.Value}: {created.Name}");
    }

    private static async Task<CommandResult> HandleMemberSetAsync(
        ICollaborationRoomService rooms,
        MessagePrincipal actor,
        MessageAttribution? attribution,
        string rest,
        CancellationToken signal)
    {
        if (IsExternalAgentAttribution(attribution))
            return new CommandResult.Error("ExternalAgent turns cannot run /room member-set.");
        var parts = rest.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || ParseAssignableRole(parts[2]) is not { } role)
            return new CommandResult.Error("usage: /room member-set <roomId> <principalId> <Approver|Collaborator|Observer> [displayName]");
        var displayName = parts.Length == 4 ? parts[3].Trim() : null;
        var member = new MessagePrincipal(PrincipalKind.Human, parts[1], displayName);
        var updated = await rooms.SetParticipantRoleAsync(RoomId.Create(parts[0]), actor, member, role, signal).ConfigureAwait(false);
        return new CommandResult.Success($"Set {parts[1]} to {role} in {updated.Id.Value}");
    }

    private static async Task<CommandResult> HandleMemberRemoveAsync(
        ICollaborationRoomService rooms,
        MessagePrincipal actor,
        MessageAttribution? attribution,
        string rest,
        CancellationToken signal)
    {
        if (IsExternalAgentAttribution(attribution))
            return new CommandResult.Error("ExternalAgent turns cannot run /room member-remove.");
        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            return new CommandResult.Error("usage: /room member-remove <roomId> <principalId>");
        var removed = await rooms.RemoveParticipantAsync(RoomId.Create(parts[0]), actor, parts[1], signal).ConfigureAwait(false);
        return removed
            ? new CommandResult.Success($"Removed {parts[1]} from {parts[0]}")
            : new CommandResult.Error($"Participant '{parts[1]}' was not found in room '{parts[0]}'.");
    }

    private static async Task<CommandResult> HandlePostAsync(
        ICollaborationRoomService rooms,
        MessagePrincipal actor,
        MessageAttribution? attribution,
        string rest,
        CancellationToken signal)
    {
        var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return new CommandResult.Error("usage: /room post <roomId> <body>");
        var roomId = RoomId.Create(parts[0]);
        var posted = await rooms.PostMessageAsync(roomId, actor, parts[1], cancellationToken: signal, callerTrust: attribution?.TrustLevel).ConfigureAwait(false);
        if (posted.TargetAgentId is not null)
        {
            var diagnostic = rooms.ReadMessagesFor(roomId, actor.Id, afterSeq: posted.Seq, limit: 20)
                .FirstOrDefault(m => string.Equals(m.ReplyToMessageId, posted.MessageId, StringComparison.Ordinal)
                    && m.SenderKind == PrincipalKind.System
                    && m.Body.StartsWith("[Diagnostic]", StringComparison.Ordinal));
            if (diagnostic is not null)
                return new CommandResult.Success($"Posted #{posted.Seq} ({posted.MessageId}); {diagnostic.Body}");
        }
        return new CommandResult.Success($"Posted #{posted.Seq} ({posted.MessageId})");
    }

    private static CommandResult HandleRead(ICollaborationRoomService rooms, MessagePrincipal actor, string rest)
    {
        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 3)
            return new CommandResult.Error("usage: /room read <roomId> [afterSeq] [limit]");
        var afterSeq = 0L;
        if (parts.Length >= 2 && (!long.TryParse(parts[1], out afterSeq) || afterSeq < 0))
            return new CommandResult.Error("Invalid afterSeq; expected a non-negative integer.");
        var limit = DefaultReadLimit;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out limit) || limit < 1))
            return new CommandResult.Error("Invalid limit; expected a positive integer.");
        var messages = rooms.ReadMessagesFor(RoomId.Create(parts[0]), actor.Id, afterSeq, limit);
        if (messages.Count == 0)
            return new CommandResult.Success("No room messages.");
        return new CommandResult.Success(string.Join('\n', messages.Select(m => $"#{m.Seq} [{m.SenderDisplayName}] {m.Body}")));
    }

    private static async Task<CommandResult> HandleAddAgentAsync(
        ICollaborationRoomService rooms,
        MessagePrincipal actor,
        MessageAttribution? attribution,
        string rest,
        CancellationToken signal)
    {
        if (IsExternalAgentAttribution(attribution))
            return new CommandResult.Error("ExternalAgent turns cannot run /room add-agent.");
        var parts = rest.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return new CommandResult.Error("usage: /room add-agent <roomId> <agentId> [displayName]");
        var displayName = parts.Length == 3 ? parts[2].Trim() : null;
        var room = await rooms.AddAgentAsync(RoomId.Create(parts[0]), actor, AgentId.Create(parts[1]), displayName, signal).ConfigureAwait(false);
        return new CommandResult.Success($"Added agent {parts[1]} to {room.Id.Value}");
    }

    private static (string Name, string? SpaceId)? ParseCreateArgs(string rest)
    {
        if (string.IsNullOrWhiteSpace(rest))
            return null;
        var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<string> nameParts = [];
        string? spaceId = null;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (string.Equals(tokens[i], "--space", StringComparison.Ordinal))
            {
                if (i + 1 >= tokens.Length)
                    return null;
                spaceId = tokens[++i];
                continue;
            }
            nameParts.Add(tokens[i]);
        }
        var name = string.Join(' ', nameParts);
        return string.IsNullOrWhiteSpace(name) ? null : (name, spaceId);
    }

    private static RoomRole? ParseAssignableRole(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "approver" => RoomRole.Approver,
        "collaborator" => RoomRole.Collaborator,
        "observer" => RoomRole.Observer,
        _ => null,
    };

    private static MessageAttribution? ResolveCallerAttribution(CommandInvocation invocation)
        => AgentTurnAttribution.MostRestrictiveWith((invocation.Agent as AgentLoopAgent)?.ActiveTurnAttribution);

    private static bool IsExternalAgentAttribution(MessageAttribution? attribution)
        => attribution?.TrustLevel == MessageTrustLevel.ExternalAgent;
}
