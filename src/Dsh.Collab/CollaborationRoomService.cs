using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Collab;

public sealed class CollaborationRoomService : Service, ICollaborationRoomService, IDisposable
{
    private const string RoomsFileName = "rooms.json";
    private const string LockFileName = ".collab.lock";
    private const string MessagesDirectoryName = "messages";
    private const string HashedTokenPrefix = "sha256:";
    private const int InviteTokenByteCount = 24;
    private static readonly TimeSpan DefaultInviteTtl = TimeSpan.FromHours(24);
    public const int MaxMessageBytes = 4 * 1024;
    public const int MaxMessagesPerRoom = 1000;
    public const int MaxBytesPerRoom = 2 * 1024 * 1024;
    private const int MaxProjectedCorrelations = 4096;
    private const long PendingPromptTtlMs = 3_600_000;

    public event Action<RoomId>? RoomChanged;

    private sealed class RoomState(CollaborationRoom room, List<RoomInvite> invites, long nextSeq)
    {
        public CollaborationRoom Room { get; set; } = room;
        public List<RoomInvite> Invites { get; } = invites;
        public long NextSeq { get; set; } = nextSeq;
        public List<RoomMessage> Messages { get; } = [];
        public int MessageBytes { get; set; }
        public bool MessagesLoaded { get; set; }
        public FileStatStamp MessagesStamp { get; set; } = FileStatStamp.Missing;
    }

    private sealed record PendingAgentPrompt(
        RoomId RoomId,
        string MessageId,
        AgentId AgentId,
        string AgentDisplayName,
        long CreatedAtMs);

    private readonly TimeProvider _clock;
    private readonly string? _collabDirectory;
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly Dictionary<RoomId, RoomState> _rooms = [];
    private FileStatStamp? _roomsFileStamp;
    private readonly Dictionary<string, PendingAgentPrompt> _pendingPrompts = new(StringComparer.Ordinal);
    private readonly BoundedSet<string> _projectedCorrelations = new(MaxProjectedCorrelations, StringComparer.Ordinal);
    private readonly HashSet<AgentId> _subscribedAgents = [];
    private readonly List<IDisposable> _busSubscriptions = [];
    private IAgentMessageBus? _subscribedBus;
    private bool _disposed;

    public CollaborationRoomService(Context ctx, TimeProvider? clock = null, string? collabDirectory = null)
        : base(ctx, ICollaborationRoomService.ServiceName)
    {
        _clock = clock ?? TimeProvider.System;
        _collabDirectory = CollabStorage.ResolveCollabDirectory(ctx, collabDirectory);
        LoadFromDisk();
    }

    public async Task<CollaborationRoom> CreateRoomAsync(
        string name,
        MessagePrincipal owner,
        RoomPolicy? policy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner.Id);
        var now = NowMs();
        var roomId = RoomId.New();
        var participant = new RoomParticipant(
            owner.Id,
            owner.Kind,
            string.IsNullOrWhiteSpace(owner.DisplayName) ? owner.Id : owner.DisplayName,
            RoomRole.Owner,
            now,
            owner.MachineId);
        var room = new CollaborationRoom(
            roomId,
            name.Trim(),
            owner.Id,
            policy ?? new RoomPolicy(),
            [participant],
            now,
            now);
        CollaborationRoom created;
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockFileAsync(LockFilePath(), cancellationToken, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            CollabRoomsDocument snapshot;
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                _rooms[roomId] = new RoomState(room, [], 1);
                snapshot = CaptureRoomsDocumentLocked();
                created = room;
            }
            await PersistRoomsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }
        RoomChanged?.Invoke(roomId);
        return created;
    }

    public CollaborationRoom? GetRoom(RoomId roomId)
        => ReadRoomsState(() => _rooms.TryGetValue(roomId, out var state) ? state.Room : null);

    public IReadOnlyList<CollaborationRoom> ListRooms()
        => ReadRoomsState(() => _rooms.Values.Select(entry => entry.Room).OrderBy(room => room.CreatedAt).ToList());

    public async Task<RoomInvite> CreateInviteAsync(
        RoomId roomId,
        MessagePrincipal actor,
        RoomRole role,
        TimeSpan? ttl = null,
        int maxUses = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.Id);
        if (role == RoomRole.Owner)
            throw new ArgumentException("Room invites cannot grant the Owner role.", nameof(role));
        if (maxUses < 1)
            throw new ArgumentOutOfRangeException(nameof(maxUses), "maxUses must be at least 1.");
        var effectiveTtl = ttl ?? DefaultInviteTtl;
        var now = NowMs();
        var expiresAt = now + (long)effectiveTtl.TotalMilliseconds;
        var plaintextToken = GenerateInviteToken();
        var storedInvite = new RoomInvite(
            $"inv-{Guid.NewGuid():N}",
            roomId,
            HashInviteToken(plaintextToken),
            role,
            actor.Id,
            now,
            expiresAt,
            maxUses);

        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockFileAsync(LockFilePath(), cancellationToken, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            CollabRoomsDocument snapshot;
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                var state = RequireRoomLocked(roomId);
                AssertCanPerformLocked(state.Room, actor.Id, RoomActions.Invite);
                state.Invites.Add(storedInvite);
                snapshot = CaptureRoomsDocumentLocked();
            }
            await PersistRoomsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return storedInvite with { Token = plaintextToken };
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public async Task<CollaborationRoom> RedeemInviteAsync(
        string token,
        MessagePrincipal joiner,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(joiner.Id);
        var now = NowMs();

        CollaborationRoom updatedRoom;
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockFileAsync(LockFilePath(), cancellationToken, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            CollabRoomsDocument snapshot;
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                var (state, inviteIndex) = FindInviteByTokenLocked(token);
                var invite = state.Invites[inviteIndex];
                if (invite.Revoked)
                    throw new InvalidOperationException("Invite has been revoked.");
                if (now >= invite.ExpiresAt)
                    throw new InvalidOperationException("Invite has expired.");
                if (invite.UsedCount >= invite.MaxUses)
                    throw new InvalidOperationException("Invite has reached its maximum uses.");
                if (string.Equals(state.Room.OwnerPrincipalId, joiner.Id, StringComparison.Ordinal)
                    || state.Room.Participants.Any(p =>
                        string.Equals(p.PrincipalId, joiner.Id, StringComparison.Ordinal)
                        || (p.AgentId is { } existingAgent && string.Equals(existingAgent.Value, joiner.Id, StringComparison.Ordinal))
                        || (agentId is { } requestedAgent && (p.AgentId == requestedAgent || string.Equals(p.PrincipalId, requestedAgent.Value, StringComparison.Ordinal))))
                    || (agentId is { } targetAgent && string.Equals(state.Room.OwnerPrincipalId, targetAgent.Value, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"Principal '{joiner.Id}' is already a participant or owner of room '{state.Room.Id.Value}'.");
                }

                state.Invites[inviteIndex] = invite with { UsedCount = invite.UsedCount + 1 };
                var resolvedRole = invite.Role;
                var participant = new RoomParticipant(
                    joiner.Id,
                    joiner.Kind,
                    string.IsNullOrWhiteSpace(joiner.DisplayName) ? joiner.Id : joiner.DisplayName,
                    resolvedRole,
                    now,
                    joiner.MachineId,
                    agentId);
                updatedRoom = state.Room with { Participants = [.. state.Room.Participants, participant], UpdatedAt = now };
                state.Room = updatedRoom;
                snapshot = CaptureRoomsDocumentLocked();
            }
            await PersistRoomsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }
        RoomChanged?.Invoke(updatedRoom.Id);
        return updatedRoom;
    }

    public async Task<bool> RevokeInviteAsync(
        RoomId roomId,
        string inviteId,
        MessagePrincipal actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inviteId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.Id);

        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockFileAsync(LockFilePath(), cancellationToken, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            CollabRoomsDocument? snapshot = null;
            var revoked = false;
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                var state = RequireRoomLocked(roomId);
                AssertCanPerformLocked(state.Room, actor.Id, RoomActions.Invite);
                var index = state.Invites.FindIndex(item => string.Equals(item.InviteId, inviteId, StringComparison.Ordinal));
                if (index >= 0)
                {
                    state.Invites[index] = state.Invites[index] with { Revoked = true };
                    snapshot = CaptureRoomsDocumentLocked();
                    revoked = true;
                }
            }
            if (snapshot is not null)
                await PersistRoomsAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return revoked;
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public async Task<CollaborationRoom> AddAgentAsync(
        RoomId roomId,
        MessagePrincipal actor,
        AgentId agentId,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId.Value);
        if (Ctx.Get<IAgentDiscoveryService>(IAgentDiscoveryService.ServiceName, false) is { } discovery)
        {
            var trust = discovery.FindTrustForTarget(agentId: agentId, targetId: agentId.Value);
            if (trust is not null
                && (trust.Status is AgentTrustStatus.Revoked or AgentTrustStatus.PendingApproval
                    || (discovery.RequiresExplicitTrust(trust.CardId)
                        && (trust.Status != AgentTrustStatus.Trusted || !trust.Permissions.AllowRoomParticipation))))
            {
                throw new UnauthorizedAccessException($"Agent '{agentId.Value}' is not trusted for room participation ({trust.Status}).");
            }
        }
        var now = NowMs();

        CollaborationRoom updatedRoom;
        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockFileAsync(LockFilePath(), cancellationToken, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            CollabRoomsDocument snapshot;
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                var state = RequireRoomLocked(roomId);
                AssertCanPerformLocked(state.Room, actor.Id, RoomActions.ManageMembers);
                var participant = new RoomParticipant(
                    agentId.Value,
                    PrincipalKind.Agent,
                    string.IsNullOrWhiteSpace(displayName) ? agentId.Value : displayName.Trim(),
                    RoomRole.AgentParticipant,
                    now,
                    AgentId: agentId);
                updatedRoom = UpsertParticipant(state.Room, participant, now);
                state.Room = updatedRoom;
                snapshot = CaptureRoomsDocumentLocked();
            }
            await PersistRoomsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }

        EnsureBusSubscription(agentId);
        RoomChanged?.Invoke(roomId);
        return updatedRoom;
    }

    public async Task<RoomMessage> PostMessageAsync(
        RoomId roomId,
        MessagePrincipal sender,
        string body,
        AgentId? targetAgentId = null,
        string? replyToMessageId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sender.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        if (bodyBytes > MaxMessageBytes)
            throw new InvalidOperationException($"Room message exceeds maximum size of {MaxMessageBytes} bytes.");
        var now = NowMs();

        RoomMessage message;
        CollaborationRoom roomSnapshot;
        AgentId? resolvedTargetAgent;
        RoomRole senderRole;

        await _persistLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockFileAsync(LockFilePath(), cancellationToken, timeout: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                var state = RequireRoomLocked(roomId);
                EnsureMessagesLoadedLocked(state);
                AssertCanPerformLocked(state.Room, sender.Id, RoomActions.Post);
                if (state.Messages.Count >= MaxMessagesPerRoom)
                    throw new InvalidOperationException($"Room '{roomId.Value}' reached maximum message count ({MaxMessagesPerRoom}).");
                if (state.MessageBytes + bodyBytes > MaxBytesPerRoom)
                    throw new InvalidOperationException($"Room '{roomId.Value}' reached maximum message byte budget ({MaxBytesPerRoom} bytes).");
                senderRole = ResolveRoleLocked(state.Room, sender.Id)
                    ?? throw new UnauthorizedAccessException($"Principal '{sender.Id}' is not a participant of room '{roomId.Value}'.");
                resolvedTargetAgent = ResolveTargetAgent(state.Room, body, targetAgentId);
                if (resolvedTargetAgent is not null && sender.Kind != PrincipalKind.Agent)
                    AssertCanPerformLocked(state.Room, sender.Id, RoomActions.PromptAgent);

                message = new RoomMessage(
                    $"rmsg-{Guid.NewGuid():N}",
                    roomId,
                    state.NextSeq++,
                    sender.Id,
                    sender.Kind,
                    string.IsNullOrWhiteSpace(sender.DisplayName) ? sender.Id : sender.DisplayName,
                    body,
                    now,
                    resolvedTargetAgent,
                    replyToMessageId);
                state.Messages.Add(message);
                state.MessageBytes += bodyBytes;
                state.Room = state.Room with { UpdatedAt = now };
                roomSnapshot = state.Room;
            }
            await AppendMessageAsync(message, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _persistLock.Release();
        }

        RoomChanged?.Invoke(roomId);
        if (resolvedTargetAgent is { } agentTarget && sender.Kind != PrincipalKind.Agent)
            await DispatchAgentPromptAsync(roomSnapshot, message, senderRole, agentTarget, cancellationToken).ConfigureAwait(false);

        return message;
    }

    public IReadOnlyList<RoomMessage> ReadMessages(RoomId roomId, long afterSeq = 0, int limit = 100)
    {
        if (limit <= 0)
            return [];

        lock (_stateLock)
        {
            if (!AreRoomsStaleLocked()
                && _rooms.TryGetValue(roomId, out var cachedState)
                && cachedState.MessagesLoaded
                && cachedState.MessagesStamp == CurrentMessagesStamp(roomId))
            {
                return cachedState.Messages
                    .Where(msg => msg.Seq > afterSeq)
                    .OrderBy(msg => msg.Seq)
                    .Take(limit)
                    .ToList();
            }
        }

        _persistLock.Wait();
        try
        {
            using var fileLock = OwnerOnlyAtomicFile.AcquireLockFile(LockFilePath(), timeout: TimeSpan.FromSeconds(15));
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                if (!_rooms.TryGetValue(roomId, out var state))
                    return [];
                EnsureMessagesLoadedLocked(state);
                return state.Messages
                    .Where(msg => msg.Seq > afterSeq)
                    .OrderBy(msg => msg.Seq)
                    .Take(limit)
                    .ToList();
            }
        }
        finally
        {
            _persistLock.Release();
        }
    }

    public bool CanPerform(RoomId roomId, string principalId, string action)
    {
        if (string.IsNullOrWhiteSpace(principalId) || string.IsNullOrWhiteSpace(action))
            return false;
        return ReadRoomsState(() => _rooms.TryGetValue(roomId, out var state) && CanPerformLocked(state.Room, principalId, action));
    }

    public IReadOnlyList<RoomInvite> ListInvites(RoomId roomId)
        => ReadRoomsState(() => _rooms.TryGetValue(roomId, out var state) ? state.Invites.ToList() : []);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        List<IDisposable> subscriptions;
        lock (_stateLock)
        {
            subscriptions = [.. _busSubscriptions];
            _busSubscriptions.Clear();
            _subscribedAgents.Clear();
            _subscribedBus = null;
        }
        foreach (var subscription in subscriptions)
            subscription.Dispose();
        _persistLock.Dispose();
    }

    private async Task DispatchAgentPromptAsync(
        CollaborationRoom room,
        RoomMessage roomMessage,
        RoomRole senderRole,
        AgentId targetAgentId,
        CancellationToken cancellationToken)
    {
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return;

        EnsureBusSubscription(targetAgentId, bus);

        var correlationId = $"room:{room.Id.Value}:{roomMessage.MessageId}";
        var agentParticipant = room.Participants.FirstOrDefault(p => p.AgentId == targetAgentId || p.PrincipalId == targetAgentId.Value);
        var agentDisplayName = agentParticipant?.DisplayName ?? targetAgentId.Value;
        var now = NowMs();

        lock (_stateLock)
        {
            SweepExpiredPromptsLocked(now);
            _pendingPrompts[correlationId] = new PendingAgentPrompt(room.Id, roomMessage.MessageId, targetAgentId, agentDisplayName, now);
        }

        var isRoomOwnerPrincipal = string.Equals(roomMessage.SenderPrincipalId, room.OwnerPrincipalId, StringComparison.Ordinal);
        var trustLevel = AgentEnvelopeFactory.ResolveRoomTrust(
            senderRole,
            isInviteScoped: senderRole != RoomRole.Owner && senderRole != RoomRole.AgentParticipant,
            roomMessage.SenderKind,
            isRoomOwnerPrincipal);
        var senderKind = roomMessage.SenderKind switch
        {
            PrincipalKind.RemoteUser => PrincipalKind.RemoteUser,
            PrincipalKind.ExternalChannel => PrincipalKind.ExternalChannel,
            PrincipalKind.Agent => PrincipalKind.Agent,
            _ => PrincipalKind.Human,
        };
        var sender = new MessagePrincipal(
            senderKind,
            roomMessage.SenderPrincipalId,
            roomMessage.SenderDisplayName,
            ChannelId: room.Id.Value);
        var promptBody = $"[Room: {room.Name} ({room.Id.Value})] {roomMessage.SenderDisplayName}: {roomMessage.Body}";
        var envelope = AgentEnvelopeFactory.Create(
            targetAgentId,
            sender,
            trustLevel,
            AgentMessageIntent.Task,
            promptBody,
            correlationId: correlationId,
            idempotencyKey: correlationId,
            createdAt: roomMessage.Timestamp,
            wakeIfSuspended: true,
            metadata: new Dictionary<string, string>
            {
                ["roomId"] = room.Id.Value,
                ["roomMessageId"] = roomMessage.MessageId,
                ["roomSenderId"] = roomMessage.SenderPrincipalId,
            });

        var result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (result.Status == AgentDeliveryStatus.Rejected)
        {
            lock (_stateLock)
                _pendingPrompts.Remove(correlationId);
        }
    }

    private void EnsureBusSubscription(AgentId agentId, IAgentMessageBus? resolvedBus = null)
    {
        var bus = resolvedBus ?? Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return;

        var subscribeWildcard = false;
        var subscribeAgent = false;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_subscribedBus, bus))
            {
                foreach (var old in _busSubscriptions)
                    old.Dispose();
                _busSubscriptions.Clear();
                _subscribedAgents.Clear();
                _subscribedBus = bus;
                subscribeWildcard = true;
            }
            if (_subscribedAgents.Add(agentId))
                subscribeAgent = true;
        }

        if (subscribeWildcard)
        {
            var wildcard = new AgentEventSubscription(
                $"collab-rooms-wildcard-{Guid.NewGuid():N}",
                default,
                null,
                [AgentRuntimeEventKind.TurnCompleted],
                WakeSubscriber: false);
            var handle = bus.Subscribe(wildcard, OnAgentRuntimeEventAsync);
            lock (_stateLock)
                _busSubscriptions.Add(handle);
        }

        if (subscribeAgent)
        {
            var perAgent = new AgentEventSubscription(
                $"collab-rooms-{agentId.Value}-{Guid.NewGuid():N}",
                agentId,
                null,
                [AgentRuntimeEventKind.TurnCompleted],
                WakeSubscriber: false);
            var handle = bus.Subscribe(perAgent, OnAgentRuntimeEventAsync);
            lock (_stateLock)
                _busSubscriptions.Add(handle);
        }
    }

    private async ValueTask OnAgentRuntimeEventAsync(AgentRuntimeEvent runtimeEvent)
    {
        if (_disposed || runtimeEvent.Kind != AgentRuntimeEventKind.TurnCompleted)
            return;
        if (string.IsNullOrWhiteSpace(runtimeEvent.CorrelationId))
            return;

        PendingAgentPrompt? pending;
        var now = NowMs();
        lock (_stateLock)
        {
            SweepExpiredPromptsLocked(now);
            if (!_pendingPrompts.TryGetValue(runtimeEvent.CorrelationId, out pending))
                return;
            if (!_projectedCorrelations.Add(runtimeEvent.CorrelationId))
                return;
            _pendingPrompts.Remove(runtimeEvent.CorrelationId);
        }

        var replyText = ExtractReplyText(runtimeEvent);
        if (string.IsNullOrWhiteSpace(replyText))
            return;

        var agentPrincipal = new MessagePrincipal(
            PrincipalKind.Agent,
            pending.AgentId.Value,
            pending.AgentDisplayName);
        await PostMessageAsync(
            pending.RoomId,
            agentPrincipal,
            replyText,
            replyToMessageId: pending.MessageId).ConfigureAwait(false);
    }

    private string? ExtractReplyText(AgentRuntimeEvent runtimeEvent)
    {
        if (!string.IsNullOrWhiteSpace(runtimeEvent.Detail))
            return runtimeEvent.Detail;

        var registry = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (registry is not null)
        {
            var agent = runtimeEvent.SessionId is { } sid
                ? registry.Get(sid)
                : registry.List().FirstOrDefault(candidate => candidate.AgentId == runtimeEvent.AgentId);
            if (agent is not null)
            {
                var assistant = agent.Session.SnapshotEvents()
                    .Select(ev => ev.Data)
                    .OfType<AssistantMessagePayload>()
                    .LastOrDefault();
                if (assistant is not null)
                {
                    var text = MessageText.Flatten(assistant.Message.Content);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
            }
        }

        return string.IsNullOrWhiteSpace(runtimeEvent.Summary) ? null : runtimeEvent.Summary;
    }

    private static AgentId? ResolveTargetAgent(CollaborationRoom room, string body, AgentId? explicitTarget)
    {
        if (explicitTarget is { } target)
        {
            var isParticipant = room.Participants.Any(p =>
                (p.Role == RoomRole.AgentParticipant || p.AgentId is not null)
                && (p.AgentId == target || string.Equals(p.PrincipalId, target.Value, StringComparison.Ordinal)));
            if (!isParticipant)
                throw new UnauthorizedAccessException($"Agent '{target.Value}' is not an agent participant of room '{room.Id.Value}'.");
            return target;
        }

        var agentParticipants = room.Participants
            .Where(p => p.Role == RoomRole.AgentParticipant || p.AgentId is not null)
            .ToList();
        if (agentParticipants.Count == 0)
            return null;

        RoomParticipant? bestMatch = null;
        var bestMatchLength = 0;
        foreach (var participant in agentParticipants)
        {
            var candidates = new[] { participant.AgentId?.Value, participant.PrincipalId, participant.DisplayName };
            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;
                if (candidate.Length > bestMatchLength && ContainsMention(body, candidate))
                {
                    bestMatch = participant;
                    bestMatchLength = candidate.Length;
                }
            }
        }

        if (bestMatch is not null)
            return bestMatch.AgentId ?? AgentId.Create(bestMatch.PrincipalId);

        if (!room.Policy.RequireExplicitAgentMention)
            return agentParticipants[0].AgentId ?? AgentId.Create(agentParticipants[0].PrincipalId);

        return null;
    }

    private static bool ContainsMention(string body, string handle)
    {
        var search = $"@{handle}";
        var startIndex = 0;
        while (startIndex < body.Length)
        {
            var found = body.IndexOf(search, startIndex, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                return false;
            var beforeOk = found == 0 || !IsHandleChar(body[found - 1]);
            var afterIndex = found + search.Length;
            var afterOk = afterIndex >= body.Length || !IsHandleChar(body[afterIndex]);
            if (beforeOk && afterOk)
                return true;
            startIndex = found + 1;
        }
        return false;
    }

    private static bool IsHandleChar(char ch) => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.';

    private static CollaborationRoom UpsertParticipant(CollaborationRoom room, RoomParticipant participant, long now)
    {
        var updated = room.Participants
            .Where(existing => !string.Equals(existing.PrincipalId, participant.PrincipalId, StringComparison.Ordinal))
            .ToList();
        updated.Add(participant);
        return room with { Participants = updated, UpdatedAt = now };
    }

    private static RoomRole? ResolveRoleLocked(CollaborationRoom room, string principalId)
    {
        if (string.Equals(room.OwnerPrincipalId, principalId, StringComparison.Ordinal))
            return RoomRole.Owner;
        var participant = room.Participants.FirstOrDefault(p =>
            string.Equals(p.PrincipalId, principalId, StringComparison.Ordinal)
            || (p.AgentId is { } aid && string.Equals(aid.Value, principalId, StringComparison.Ordinal)));
        return participant?.Role;
    }

    private static bool CanPerformLocked(CollaborationRoom room, string principalId, string action)
        => ResolveRoleLocked(room, principalId) is { } role
            && CanPerformRoomAction(role, room.Policy, action);

    private static bool CanPerformRoomAction(RoomRole role, RoomPolicy policy, string action) => role switch
    {
        RoomRole.Owner => action is RoomActions.Read or RoomActions.Post or RoomActions.PromptAgent or RoomActions.Approve or RoomActions.Invite or RoomActions.ManageMembers,
        RoomRole.Approver => action is RoomActions.Read or RoomActions.Post or RoomActions.PromptAgent or RoomActions.Approve,
        RoomRole.Collaborator => action switch
        {
            RoomActions.Read or RoomActions.Post => true,
            RoomActions.PromptAgent => policy.AllowCollaboratorPrompts,
            RoomActions.Approve => policy.AllowCollaboratorApprovals,
            _ => false,
        },
        RoomRole.Observer => action == RoomActions.Read && policy.AllowObserverRead,
        RoomRole.AgentParticipant => action is RoomActions.Read or RoomActions.Post,
        _ => false,
    };

    private static void AssertCanPerformLocked(CollaborationRoom room, string principalId, string action)
    {
        if (!CanPerformLocked(room, principalId, action))
            throw new UnauthorizedAccessException($"Principal '{principalId}' is not permitted to perform '{action}' in room '{room.Id.Value}'.");
    }

    private RoomState RequireRoomLocked(RoomId roomId)
        => _rooms.TryGetValue(roomId, out var state)
            ? state
            : throw new InvalidOperationException($"Collaboration room '{roomId.Value}' not found.");

    private (RoomState State, int InviteIndex) FindInviteByTokenLocked(string token)
    {
        var candidateBytes = Encoding.UTF8.GetBytes(HashInviteToken(token));
        foreach (var state in _rooms.Values)
        {
            for (var index = 0; index < state.Invites.Count; index++)
            {
                var storedToken = state.Invites[index].Token;
                if (!storedToken.StartsWith(HashedTokenPrefix, StringComparison.Ordinal))
                    continue;
                var expectedBytes = Encoding.UTF8.GetBytes(storedToken);
                if (expectedBytes.Length == candidateBytes.Length
                    && CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes))
                {
                    return (state, index);
                }
            }
        }
        throw new InvalidOperationException("Invite token is invalid.");
    }

    private static string HashInviteToken(string token)
        => $"{HashedTokenPrefix}{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))}";

    private static string GenerateInviteToken()
    {
        Span<byte> buffer = stackalloc byte[InviteTokenByteCount];
        RandomNumberGenerator.Fill(buffer);
        return Convert.ToBase64String(buffer).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private CollabRoomsDocument CaptureRoomsDocumentLocked()
        => new([.. _rooms.Values.Select(entry => new CollabRoomEntry(entry.Room, [.. entry.Invites], entry.NextSeq))]);

    private T ReadRoomsState<T>(Func<T> readLocked)
    {
        lock (_stateLock)
        {
            if (!AreRoomsStaleLocked())
                return readLocked();
        }

        _persistLock.Wait();
        try
        {
            using var fileLock = OwnerOnlyAtomicFile.AcquireLockFile(LockFilePath(), timeout: TimeSpan.FromSeconds(15));
            lock (_stateLock)
            {
                ReloadRoomsFromDiskLocked();
                return readLocked();
            }
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private bool AreRoomsStaleLocked()
    {
        if (RoomsFilePath() is not { } roomsPath)
            return false;
        return _roomsFileStamp != OwnerOnlyAtomicFile.ReadStatStamp(roomsPath);
    }

    private void LoadFromDisk()
    {
        if (RoomsFilePath() is not { } roomsPath)
        {
            lock (_stateLock)
                _roomsFileStamp = FileStatStamp.Missing;
            return;
        }
        if (!File.Exists(roomsPath))
        {
            lock (_stateLock)
                _roomsFileStamp = FileStatStamp.Missing;
            return;
        }
        using var fileLock = OwnerOnlyAtomicFile.AcquireLockFile(LockFilePath(), timeout: TimeSpan.FromSeconds(15));
        lock (_stateLock)
            ReloadRoomsFromDiskLocked();
    }

    private void ReloadRoomsFromDiskLocked()
    {
        if (RoomsFilePath() is not { } roomsPath)
            return;
        var currentStamp = OwnerOnlyAtomicFile.ReadStatStamp(roomsPath);
        if (_roomsFileStamp == currentStamp)
            return;
        if (!currentStamp.Exists)
        {
            _roomsFileStamp = FileStatStamp.Missing;
            return;
        }
        var (doc, stamp) = OwnerOnlyAtomicFile.ReadJsonWithVerifiedStamp(roomsPath, DshCollabJsonContext.Default.CollabRoomsDocument);
        _roomsFileStamp = stamp;
        if (doc is null)
            return;
        HashSet<RoomId> present = [];
        foreach (var entry in doc.Rooms)
        {
            present.Add(entry.Room.Id);
            if (_rooms.TryGetValue(entry.Room.Id, out var existing))
            {
                existing.Room = entry.Room;
                existing.Invites.Clear();
                existing.Invites.AddRange(entry.Invites);
                existing.NextSeq = Math.Max(existing.NextSeq, entry.NextSeq);
            }
            else
            {
                _rooms[entry.Room.Id] = new RoomState(entry.Room, [.. entry.Invites], Math.Max(1, entry.NextSeq));
            }
        }
        foreach (var staleId in _rooms.Keys.Where(id => !present.Contains(id)).ToList())
            _rooms.Remove(staleId);
    }

    private void EnsureMessagesLoadedLocked(RoomState state)
    {
        var currentStamp = CurrentMessagesStamp(state.Room.Id);
        if (state.MessagesLoaded && state.MessagesStamp == currentStamp)
            return;
        state.MessagesLoaded = true;
        state.Messages.Clear();
        state.MessageBytes = 0;

        if (MessagesLogPath(state.Room.Id) is { } logPath && File.Exists(logPath))
        {
            var (text, verifiedStamp) = OwnerOnlyAtomicFile.ReadTextWithVerifiedStamp(logPath);
            state.MessagesStamp = verifiedStamp;
            if (!string.IsNullOrEmpty(text))
            {
                using var reader = new StringReader(text);
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    if (JsonSerializer.Deserialize(line, DshCollabJsonContext.Default.RoomMessage) is { } msg)
                    {
                        state.Messages.Add(msg);
                        state.MessageBytes += Encoding.UTF8.GetByteCount(msg.Body);
                    }
                }
            }
            state.Messages.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        }
        else if (MessagesFilePath(state.Room.Id) is { } legacyPath && File.Exists(legacyPath))
        {
            var (doc, verifiedStamp) = OwnerOnlyAtomicFile.ReadJsonWithVerifiedStamp(legacyPath, DshCollabJsonContext.Default.CollabRoomMessagesDocument);
            state.MessagesStamp = verifiedStamp;
            if (doc is not null)
            {
                state.Messages.AddRange(doc.Messages.OrderBy(msg => msg.Seq));
                state.MessageBytes = state.Messages.Sum(msg => Encoding.UTF8.GetByteCount(msg.Body));
            }
        }
        else
        {
            state.MessagesStamp = FileStatStamp.Missing;
        }

        if (state.Messages.Count > 0)
            state.NextSeq = Math.Max(state.NextSeq, state.Messages[^1].Seq + 1);
    }

    private FileStatStamp CurrentMessagesStamp(RoomId roomId)
    {
        if (MessagesLogPath(roomId) is { } logPath && File.Exists(logPath))
            return OwnerOnlyAtomicFile.ReadStatStamp(logPath);
        if (MessagesFilePath(roomId) is { } legacyPath && File.Exists(legacyPath))
            return OwnerOnlyAtomicFile.ReadStatStamp(legacyPath);
        return FileStatStamp.Missing;
    }

    private async Task PersistRoomsAsync(CollabRoomsDocument document, CancellationToken cancellationToken)
    {
        if (RoomsFilePath() is { } path)
        {
            await OwnerOnlyAtomicFile.WriteJsonAsync(path, document, DshCollabJsonContext.Default.CollabRoomsDocument, cancellationToken).ConfigureAwait(false);
            lock (_stateLock)
                _roomsFileStamp = OwnerOnlyAtomicFile.ReadStatStamp(path);
        }
    }

    private async Task AppendMessageAsync(RoomMessage message, CancellationToken cancellationToken)
    {
        if (MessagesLogPath(message.RoomId) is { } path)
        {
            await OwnerOnlyAtomicFile.AppendJsonLineAsync(path, message, DshCollabJsonContext.Default.RoomMessage, cancellationToken).ConfigureAwait(false);
            var stamp = OwnerOnlyAtomicFile.ReadStatStamp(path);
            lock (_stateLock)
            {
                if (_rooms.TryGetValue(message.RoomId, out var state) && state.MessagesLoaded)
                    state.MessagesStamp = stamp;
            }
        }
    }

    private string? LockFilePath()
        => _collabDirectory is null ? null : Path.Combine(_collabDirectory, LockFileName);

    private string? RoomsFilePath()
        => _collabDirectory is null ? null : Path.Combine(_collabDirectory, RoomsFileName);

    private string? MessagesLogPath(RoomId roomId)
        => _collabDirectory is null
            ? null
            : Path.Combine(_collabDirectory, MessagesDirectoryName, $"{CollabStorage.SanitizeFileSegment(roomId.Value)}.jsonl");

    private string? MessagesFilePath(RoomId roomId)
        => _collabDirectory is null
            ? null
            : Path.Combine(_collabDirectory, MessagesDirectoryName, $"{CollabStorage.SanitizeFileSegment(roomId.Value)}.json");

    private void SweepExpiredPromptsLocked(long nowMs)
    {
        if (_pendingPrompts.Count == 0)
            return;
        List<string>? expired = null;
        foreach (var (key, entry) in _pendingPrompts)
        {
            if (nowMs - entry.CreatedAtMs > PendingPromptTtlMs)
                (expired ??= []).Add(key);
        }
        if (expired is null)
            return;
        foreach (var key in expired)
            _pendingPrompts.Remove(key);
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private sealed class BoundedSet<T>(int maxEntries, IEqualityComparer<T>? comparer = null) where T : notnull
    {
        private readonly HashSet<T> _set = new(comparer);
        private readonly Queue<T> _order = new();

        public bool Contains(T item) => _set.Contains(item);

        public bool Add(T item)
        {
            if (!_set.Add(item))
                return false;
            _order.Enqueue(item);
            while (_set.Count > maxEntries && _order.Count > 0)
                _set.Remove(_order.Dequeue());
            return true;
        }
    }
}
