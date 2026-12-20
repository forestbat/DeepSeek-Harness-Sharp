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
    private const string TruncatedSuffix = "\n... (truncated)";
    private const string SystemPrincipalId = "system";
    private const string SystemDisplayName = "CollabRooms";
    public const int MaxMessageBytes = 4 * 1024;
    public const int MaxMessagesPerRoom = 1000;
    public const int MaxBytesPerRoom = 2 * 1024 * 1024;
    private const long PendingPromptTtlMs = 3_600_000;
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);

    public event Action<RoomId>? RoomChanged;

    private sealed class RoomState(CollaborationRoom room, long nextSeq)
    {
        public CollaborationRoom Room { get; set; } = room;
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
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<RoomId, RoomState> _rooms = [];
    private FileStatStamp? _roomsFileStamp;
    private readonly Dictionary<string, PendingAgentPrompt> _pendingPrompts = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _busSubscriptions = [];
    private IAgentMessageBus? _subscribedBus;
    private int _disposedFlag;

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
        string? spaceId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner.Id);
        var now = NowMs();
        var roomId = RoomId.New();
        var normalizedSpaceId = string.IsNullOrWhiteSpace(spaceId) ? null : spaceId.Trim();
        var authority = ResolveAuthority();
        ValidateRoomSpaceBinding(roomId, owner, normalizedSpaceId, authority);

        var room = new CollaborationRoom(
            roomId,
            name.Trim(),
            owner.Id,
            policy ?? new RoomPolicy(),
            [CreateParticipant(owner, RoomRole.Owner, now)],
            now,
            now,
            normalizedSpaceId);

        await RunUnderPersistLockAsync(createDirectory: true, ct =>
        {
            CollabRoomsDocument snapshot;
            FileStatStamp? previousStamp;
            lock (_stateLock)
            {
                ct.ThrowIfCancellationRequested();
                ReloadRoomsFromDiskLocked();
                previousStamp = _roomsFileStamp;
                _rooms[roomId] = new RoomState(room, 1);
                snapshot = CaptureRoomsDocumentLocked();
            }
            PersistSnapshotOrRollback(snapshot, state: null, previousRoom: null, previousStamp, removeRoomId: roomId);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        NotifyRoomChanged(roomId);
        return room;
    }

    public CollaborationRoom? GetRoom(RoomId roomId)
        => ReadRoomsState(() => _rooms.TryGetValue(roomId, out var state) ? state.Room : null);

    public IReadOnlyList<CollaborationRoom> ListAll()
        => ReadRoomsState(() => _rooms.Values
            .Select(entry => entry.Room)
            .OrderBy(room => room.CreatedAt)
            .ToList());

    public IReadOnlyList<CollaborationRoom> ListRoomsFor(string principalId)
    {
        if (string.IsNullOrWhiteSpace(principalId))
            return [];
        var authority = ResolveAuthority();
        return ReadRoomsState(() => _rooms.Values
            .Where(entry => CanPerformLocked(entry.Room, principalId, RoomActions.Read, authority))
            .Select(entry => entry.Room)
            .OrderBy(room => room.CreatedAt)
            .ToList());
    }

    public async Task<CollaborationRoom> SetParticipantRoleAsync(
        RoomId roomId,
        MessagePrincipal actor,
        MessagePrincipal member,
        RoomRole role,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(member.Id);
        if (!Enum.IsDefined(role) || role is RoomRole.Owner or RoomRole.AgentParticipant)
            throw new ArgumentException($"Role '{role}' cannot be assigned via SetParticipantRoleAsync.", nameof(role));

        var now = NowMs();
        var authority = ResolveAuthority();
        var updatedRoom = await RunUnderPersistLockAsync(createDirectory: true, ct =>
        {
            CollabRoomsDocument snapshot;
            RoomState state;
            CollaborationRoom previousRoom;
            FileStatStamp? previousStamp;
            lock (_stateLock)
            {
                ct.ThrowIfCancellationRequested();
                ReloadRoomsFromDiskLocked();
                previousStamp = _roomsFileStamp;
                state = RequireRoomLocked(roomId);
                previousRoom = state.Room;
                AssertCanPerformLocked(state.Room, actor.Id, RoomActions.ManageMembers, authority);
                ValidateMemberRoleTargetLocked(state.Room, member.Id, authority);
                snapshot = UpdateRoomAndCaptureLocked(state, UpsertParticipant(state.Room, CreateParticipant(member, role, now), now));
            }
            PersistSnapshotOrRollback(snapshot, state, previousRoom, previousStamp);
            return state.Room;
        }, cancellationToken).ConfigureAwait(false);
        NotifyRoomChanged(roomId);
        return updatedRoom;
    }

    public async Task<RoomParticipantRemovalResult> RemoveParticipantAsync(
        RoomId roomId,
        MessagePrincipal actor,
        string principalId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);

        var now = NowMs();
        var authority = ResolveAuthority();
        var removal = await RunUnderPersistLockAsync(createDirectory: true, ct =>
        {
            CollabRoomsDocument? snapshot = null;
            RoomState? state = null;
            CollaborationRoom? previousRoom = null;
            FileStatStamp? previousStamp = null;
            RoomParticipantRemovalResult result;
            lock (_stateLock)
            {
                ct.ThrowIfCancellationRequested();
                ReloadRoomsFromDiskLocked();
                previousStamp = _roomsFileStamp;
                state = RequireRoomLocked(roomId);
                previousRoom = state.Room;
                AssertCanPerformLocked(state.Room, actor.Id, RoomActions.ManageMembers, authority);
                if (string.Equals(state.Room.OwnerPrincipalId, principalId, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Cannot remove room owner '{principalId}' from room '{roomId.Value}'.");
                bool removed;
                (removed, snapshot) = RemoveMatchingParticipantLocked(state, principalId, now);
                result = BuildRemovalResultLocked(state.Room, principalId, removed, authority);
            }
            if (snapshot is not null)
                PersistSnapshotOrRollback(snapshot, state, previousRoom, previousStamp);
            return result;
        }, cancellationToken).ConfigureAwait(false);
        if (removal.Removed)
            NotifyRoomChanged(roomId);
        return removal;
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

        var now = NowMs();
        var authority = ResolveAuthority();
        var updatedRoom = await RunUnderPersistLockAsync(createDirectory: true, ct =>
        {
            lock (_stateLock)
            {
                ct.ThrowIfCancellationRequested();
                ReloadRoomsFromDiskLocked();
                AssertCanPerformLocked(RequireRoomLocked(roomId).Room, actor.Id, RoomActions.ManageMembers, authority);
            }
            // Check tracked agent stores outside _stateLock so external stores never nest locks with _stateLock.
            AssertTargetAgentExistsIfTracked(agentId);
            CollabRoomsDocument snapshot;
            RoomState state;
            CollaborationRoom previousRoom;
            FileStatStamp? previousStamp;
            lock (_stateLock)
            {
                previousStamp = _roomsFileStamp;
                state = RequireRoomLocked(roomId);
                previousRoom = state.Room;
                var participant = new RoomParticipant(
                    agentId.Value,
                    PrincipalKind.Agent,
                    string.IsNullOrWhiteSpace(displayName) ? agentId.Value : displayName.Trim(),
                    RoomRole.AgentParticipant,
                    now,
                    AgentId: agentId);
                snapshot = UpdateRoomAndCaptureLocked(state, UpsertParticipant(state.Room, participant, now));
            }
            PersistSnapshotOrRollback(snapshot, state, previousRoom, previousStamp);
            return state.Room;
        }, cancellationToken).ConfigureAwait(false);

        EnsureBusSubscription();
        NotifyRoomChanged(roomId);
        return updatedRoom;
    }

    public async Task<RoomPostResult> PostMessageAsync(
        RoomId roomId,
        MessagePrincipal sender,
        string body,
        AgentId? targetAgentId = null,
        string? replyToMessageId = null,
        CancellationToken cancellationToken = default,
        MessageTrustLevel? callerTrust = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sender.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        if ((sender.Kind == PrincipalKind.Agent || callerTrust == MessageTrustLevel.ExternalAgent) && targetAgentId is not null)
            throw new UnauthorizedAccessException("Agent senders and ExternalAgent turns cannot target another agent with target_agent_id in collaboration rooms.");
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        if (bodyBytes > MaxMessageBytes)
            throw new InvalidOperationException($"Room message exceeds maximum size of {MaxMessageBytes} bytes.");

        var now = NowMs();
        var authority = ResolveAuthority();
        var (message, roomSnapshot, resolvedTargetAgent, senderRole) = await RunUnderPersistLockAsync(
            createDirectory: true,
            ct => PersistMessageAppend(roomId, sender, body, bodyBytes, targetAgentId, replyToMessageId, callerTrust, now, authority, ct),
            cancellationToken).ConfigureAwait(false);

        NotifyRoomChanged(roomId);
        if (resolvedTargetAgent is not { } agentTarget)
            return new RoomPostResult(message);

        var (dispatchStatus, dispatchError) = await DispatchAgentPromptAsync(
            roomSnapshot, message, senderRole, agentTarget, callerTrust, cancellationToken).ConfigureAwait(false);
        return new RoomPostResult(message, dispatchStatus, dispatchError);
    }

    public IReadOnlyList<RoomMessage> ReadMessagesFor(RoomId roomId, string principalId, long afterSeq = 0, int limit = 100)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);
        return ReadMessagesCore(roomId, principalId, afterSeq, limit);
    }

    public bool CanPerform(RoomId roomId, string principalId, string action)
    {
        if (string.IsNullOrWhiteSpace(principalId) || string.IsNullOrWhiteSpace(action))
            return false;
        var authority = ResolveAuthority();
        return ReadRoomsState(() =>
            _rooms.TryGetValue(roomId, out var state)
            && CanPerformLocked(state.Room, principalId, action, authority));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;
        _disposeCts.Cancel();
        List<IDisposable> subscriptions;
        lock (_stateLock)
        {
            subscriptions = [.. _busSubscriptions];
            _busSubscriptions.Clear();
            _subscribedBus = null;
        }
        foreach (var subscription in subscriptions)
            subscription.Dispose();
        _persistLock.Wait();
        _persistLock.Dispose();
        _disposeCts.Dispose();
    }

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    private IHostShareRoomSpaceAuthority? ResolveAuthority()
        => Ctx.Get<IHostShareRoomSpaceAuthority>(IHostShareRoomSpaceAuthority.ServiceName, false);

    private (RoomMessage Message, CollaborationRoom Room, AgentId? TargetAgent, RoomRole SenderRole) PersistMessageAppend(
        RoomId roomId,
        MessagePrincipal sender,
        string body,
        int bodyBytes,
        AgentId? targetAgentId,
        string? replyToMessageId,
        MessageTrustLevel? callerTrust,
        long now,
        IHostShareRoomSpaceAuthority? authority,
        CancellationToken cancellationToken)
    {
        RoomState state;
        CollaborationRoom previousRoom;
        long previousNextSeq;
        int previousMessageBytes;
        (RoomMessage Message, CollaborationRoom Room, AgentId? TargetAgent, RoomRole SenderRole) appended;
        lock (_stateLock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryReloadRoomsFromDiskLocked();
            state = RequireRoomLocked(roomId);
            previousRoom = state.Room;
            previousNextSeq = state.NextSeq;
            previousMessageBytes = state.MessageBytes;
            appended = AppendMessageLocked(state, roomId, sender, body, bodyBytes, targetAgentId, replyToMessageId, callerTrust, now, authority);
        }
        try
        {
            AppendMessage(appended.Message);
            return appended;
        }
        catch
        {
            lock (_stateLock)
            {
                if (state.Messages.Count > 0 && string.Equals(state.Messages[^1].MessageId, appended.Message.MessageId, StringComparison.Ordinal))
                    state.Messages.RemoveAt(state.Messages.Count - 1);
                state.Room = previousRoom;
                state.NextSeq = previousNextSeq;
                state.MessageBytes = previousMessageBytes;
            }
            throw;
        }
    }

    private (RoomMessage Message, CollaborationRoom Room, AgentId? TargetAgent, RoomRole SenderRole) AppendMessageLocked(
        RoomState state,
        RoomId roomId,
        MessagePrincipal sender,
        string body,
        int bodyBytes,
        AgentId? targetAgentId,
        string? replyToMessageId,
        MessageTrustLevel? callerTrust,
        long now,
        IHostShareRoomSpaceAuthority? authority)
    {
        EnsureMessagesLoadedLocked(state);
        AssertCanPerformLocked(state.Room, sender.Id, RoomActions.Post, authority);
        if (state.Messages.Count >= MaxMessagesPerRoom)
            throw new InvalidOperationException($"Room '{roomId.Value}' reached maximum message count ({MaxMessagesPerRoom}).");
        if (state.MessageBytes + bodyBytes > MaxBytesPerRoom)
            throw new InvalidOperationException($"Room '{roomId.Value}' reached maximum message byte budget ({MaxBytesPerRoom} bytes).");
        var senderRole = ResolveRoleLocked(state.Room, sender.Id, authority)
            ?? throw new UnauthorizedAccessException($"Principal '{sender.Id}' is not a participant of room '{roomId.Value}'.");
        var resolvedTargetAgent = sender.Kind == PrincipalKind.Agent || callerTrust == MessageTrustLevel.ExternalAgent
            ? null
            : ResolveTargetAgent(state.Room, body, targetAgentId);
        if (resolvedTargetAgent is not null)
            AssertCanPerformLocked(state.Room, sender.Id, RoomActions.PromptAgent, authority);
        var message = new RoomMessage(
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
        return (message, state.Room, resolvedTargetAgent, senderRole);
    }

    private IReadOnlyList<RoomMessage> ReadMessagesCore(RoomId roomId, string principalId, long afterSeq, int limit)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var authority = ResolveAuthority();
        lock (_stateLock)
        {
            if (!AreRoomsStaleLocked()
                && _rooms.TryGetValue(roomId, out var cached)
                && cached.MessagesLoaded
                && cached.MessagesStamp == CurrentMessagesStamp(roomId))
            {
                AssertCanPerformLocked(cached.Room, principalId, RoomActions.Read, authority);
                return FilterMessages(cached.Messages, afterSeq, limit);
            }
        }

        WaitPersistSync();
        try
        {
            using var fileLock = OwnerOnlyStorage.AcquireLockFile(LockFilePath(), createDirectory: false, timeout: LockTimeout);
            lock (_stateLock)
            {
                TryReloadRoomsFromDiskLocked();
                var state = RequireRoomLocked(roomId);
                AssertCanPerformLocked(state.Room, principalId, RoomActions.Read, authority);
                EnsureMessagesLoadedLocked(state);
                return FilterMessages(state.Messages, afterSeq, limit);
            }
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private static IReadOnlyList<RoomMessage> FilterMessages(List<RoomMessage> messages, long afterSeq, int limit)
        => limit <= 0
            ? []
            : messages.Where(msg => msg.Seq > afterSeq).OrderBy(msg => msg.Seq).Take(limit).ToList();

    private async Task<(string DispatchStatus, string? DispatchError)> DispatchAgentPromptAsync(
        CollaborationRoom room,
        RoomMessage roomMessage,
        RoomRole senderRole,
        AgentId targetAgentId,
        MessageTrustLevel? callerTrust,
        CancellationToken cancellationToken)
    {
        var agentParticipant = room.Participants.FirstOrDefault(p => p.AgentId == targetAgentId || p.PrincipalId == targetAgentId.Value);
        var agentDisplayName = agentParticipant?.DisplayName ?? targetAgentId.Value;

        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
        {
            const string missingBusReason = "Agent message bus (IAgentMessageBus) is unavailable; enable agent messaging to dispatch @agent mentions in collaboration rooms.";
            await EmitRejectedDiagnosticAsync(room.Id, roomMessage.MessageId, targetAgentId, agentDisplayName, missingBusReason, cancellationToken)
                .ConfigureAwait(false);
            return ("rejected", missingBusReason);
        }

        EnsureBusSubscription(bus);
        var correlationId = $"room:{room.Id.Value}:{roomMessage.MessageId}";
        RecordPendingPrompt(correlationId, room.Id, roomMessage.MessageId, targetAgentId, agentDisplayName);
        var envelope = BuildPromptEnvelope(room, roomMessage, senderRole, targetAgentId, correlationId, callerTrust);
        AgentDeliveryResult result;
        try
        {
            result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
        {
            return await FailDispatchAsync(correlationId, room.Id, roomMessage.MessageId, targetAgentId, agentDisplayName, error.Message, cancellationToken)
                .ConfigureAwait(false);
        }

        if (result.Status == AgentDeliveryStatus.Rejected)
        {
            return await FailDispatchAsync(correlationId, room.Id, roomMessage.MessageId, targetAgentId, agentDisplayName, result.Reason, cancellationToken)
                .ConfigureAwait(false);
        }

        return ("sent", null);
    }

    private async Task<(string DispatchStatus, string DispatchError)> FailDispatchAsync(
        string correlationId,
        RoomId roomId,
        string replyToMessageId,
        AgentId targetAgentId,
        string agentDisplayName,
        string? reason,
        CancellationToken cancellationToken)
    {
        lock (_stateLock)
            _pendingPrompts.Remove(correlationId);
        var detail = string.IsNullOrWhiteSpace(reason) ? "rejected" : reason;
        await EmitRejectedDiagnosticAsync(roomId, replyToMessageId, targetAgentId, agentDisplayName, detail, cancellationToken)
            .ConfigureAwait(false);
        return ("rejected", detail);
    }

    private void RecordPendingPrompt(string correlationId, RoomId roomId, string messageId, AgentId agentId, string displayName)
    {
        var now = NowMs();
        lock (_stateLock)
        {
            SweepExpiredPromptsLocked(now);
            _pendingPrompts[correlationId] = new PendingAgentPrompt(roomId, messageId, agentId, displayName, now);
        }
    }

    private static AgentEnvelope BuildPromptEnvelope(
        CollaborationRoom room,
        RoomMessage roomMessage,
        RoomRole senderRole,
        AgentId targetAgentId,
        string correlationId,
        MessageTrustLevel? callerTrust)
    {
        var isOwner = string.Equals(roomMessage.SenderPrincipalId, room.OwnerPrincipalId, StringComparison.Ordinal);
        var isDelegated = !isOwner && senderRole != RoomRole.AgentParticipant;
        var trustLevel = AgentEnvelopeFactory.ResolveRoomTrust(senderRole, isDelegated, roomMessage.SenderKind, isOwner, callerTrust);
        var senderKind = roomMessage.SenderKind switch
        {
            PrincipalKind.RemoteUser => PrincipalKind.RemoteUser,
            PrincipalKind.ExternalChannel => PrincipalKind.ExternalChannel,
            PrincipalKind.Agent => PrincipalKind.Agent,
            PrincipalKind.System => PrincipalKind.System,
            _ => PrincipalKind.Human,
        };
        var sender = new MessagePrincipal(senderKind, roomMessage.SenderPrincipalId, roomMessage.SenderDisplayName, ChannelId: room.Id.Value);
        var promptBody = $"[Room: {room.Name} ({room.Id.Value})] {roomMessage.SenderDisplayName}: {roomMessage.Body}";
        return AgentEnvelopeFactory.Create(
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
    }

    private async Task EmitRejectedDiagnosticAsync(
        RoomId roomId,
        string replyToMessageId,
        AgentId targetAgentId,
        string agentDisplayName,
        string? reason,
        CancellationToken cancellationToken)
    {
        var detail = string.IsNullOrWhiteSpace(reason) ? "rejected" : reason;
        Ctx.LoggerFor("collab").Warn("%s", $"Room '{roomId.Value}' prompt dispatch to agent '{targetAgentId.Value}' was rejected: {detail}");
        if (IsDisposed)
            return;

        var body = BoundMessageBytes($"[Diagnostic] Failed to deliver prompt to @{agentDisplayName} ({targetAgentId.Value}): {detail}");
        var bodyBytes = Encoding.UTF8.GetByteCount(body);
        var now = NowMs();
        RoomMessage? diagnosticMessage = null;
        await WaitPersistAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = AcquireRoomFileLock(cancellationToken, createDirectory: true);
            RoomState? state = null;
            CollaborationRoom? previousRoom = null;
            long previousNextSeq = 0;
            int previousMessageBytes = 0;
            lock (_stateLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReloadRoomsFromDiskLocked();
                if (_rooms.TryGetValue(roomId, out state))
                {
                    EnsureMessagesLoadedLocked(state);
                    if (state.Messages.Count < MaxMessagesPerRoom && state.MessageBytes + bodyBytes <= MaxBytesPerRoom)
                    {
                        previousRoom = state.Room;
                        previousNextSeq = state.NextSeq;
                        previousMessageBytes = state.MessageBytes;
                        diagnosticMessage = new RoomMessage(
                            $"rmsg-{Guid.NewGuid():N}",
                            roomId,
                            state.NextSeq++,
                            SystemPrincipalId,
                            PrincipalKind.System,
                            SystemDisplayName,
                            body,
                            now,
                            ReplyToMessageId: replyToMessageId);
                        state.Messages.Add(diagnosticMessage);
                        state.MessageBytes += bodyBytes;
                        state.Room = state.Room with { UpdatedAt = now };
                    }
                }
            }
            if (diagnosticMessage is not null)
            {
                try
                {
                    AppendMessage(diagnosticMessage);
                }
                catch
                {
                    lock (_stateLock)
                    {
                        if (state is not null && previousRoom is not null)
                        {
                            if (state.Messages.Count > 0 && string.Equals(state.Messages[^1].MessageId, diagnosticMessage.MessageId, StringComparison.Ordinal))
                                state.Messages.RemoveAt(state.Messages.Count - 1);
                            state.Room = previousRoom;
                            state.NextSeq = previousNextSeq;
                            state.MessageBytes = previousMessageBytes;
                        }
                    }
                    throw;
                }
            }
        }
        finally
        {
            _persistLock.Release();
        }
        if (diagnosticMessage is not null)
            NotifyRoomChanged(roomId);
    }

    private void NotifyRoomChanged(RoomId roomId)
    {
        if (RoomChanged is not { } handlers)
            return;
        foreach (var entry in handlers.GetInvocationList())
        {
            try
            {
                ((Action<RoomId>)entry)(roomId);
            }
            catch (Exception error)
            {
                Ctx.LoggerFor("collab").Warn("%s", $"RoomChanged subscriber failed for room '{roomId.Value}': {error.Message}");
            }
        }
    }

    private void EnsureBusSubscription(IAgentMessageBus? resolvedBus = null)
    {
        var bus = resolvedBus ?? Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return;

        lock (_stateLock)
        {
            if (IsDisposed || ReferenceEquals(_subscribedBus, bus))
                return;
            foreach (var old in _busSubscriptions)
                old.Dispose();
            _busSubscriptions.Clear();
            _subscribedBus = bus;
        }

        var wildcard = new AgentEventSubscription(
            $"collab-rooms-wildcard-{Guid.NewGuid():N}",
            default,
            null,
            [AgentRuntimeEventKind.TurnCompleted],
            WakeSubscriber: false);
        var handle = bus.Subscribe(wildcard, OnAgentRuntimeEventAsync);
        var discard = false;
        lock (_stateLock)
        {
            if (IsDisposed || !ReferenceEquals(_subscribedBus, bus))
                discard = true;
            else
                _busSubscriptions.Add(handle);
        }
        if (discard)
            handle.Dispose();
    }

    private async ValueTask OnAgentRuntimeEventAsync(AgentRuntimeEvent runtimeEvent)
    {
        if (IsDisposed || runtimeEvent.Kind != AgentRuntimeEventKind.TurnCompleted)
            return;
        if (string.IsNullOrWhiteSpace(runtimeEvent.CorrelationId))
            return;

        PendingAgentPrompt? pending;
        var now = NowMs();
        lock (_stateLock)
        {
            SweepExpiredPromptsLocked(now);
            if (!_pendingPrompts.Remove(runtimeEvent.CorrelationId, out pending))
                return;
        }

        var extracted = ExtractReplyText(runtimeEvent);
        if (string.IsNullOrWhiteSpace(extracted))
            return;

        var replyText = BoundMessageBytes(extracted);
        var agentPrincipal = new MessagePrincipal(PrincipalKind.Agent, pending.AgentId.Value, pending.AgentDisplayName);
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
        if (registry is null)
            return null;

        var agent = runtimeEvent.SessionId is { } sid
            ? registry.Get(sid)
            : registry.GetByAgent(runtimeEvent.AgentId);
        if (agent is null)
            return null;

        var found = agent.Session.LastOwnEventWhere(ev =>
            ev.Data is TurnStartPayload
            || (ev.Data is AssistantMessagePayload payload && !string.IsNullOrWhiteSpace(MessageText.Flatten(payload.Message.Content))));
        return found?.Data is AssistantMessagePayload assistant
            ? MessageText.Flatten(assistant.Message.Content)
            : null;
    }

    private static string BoundMessageBytes(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxMessageBytes)
            return text;
        var maxContentBytes = MaxMessageBytes - Encoding.UTF8.GetByteCount(TruncatedSuffix);
        if (maxContentBytes <= 0)
            return TruncatedSuffix[..Math.Min(TruncatedSuffix.Length, MaxMessageBytes)];
        var end = 0;
        var usedBytes = 0;
        while (end < text.Length)
        {
            var runeLen = char.IsHighSurrogate(text[end]) && end + 1 < text.Length && char.IsLowSurrogate(text[end + 1]) ? 2 : 1;
            var chunkBytes = Encoding.UTF8.GetByteCount(text.AsSpan(end, runeLen));
            if (usedBytes + chunkBytes > maxContentBytes)
                break;
            usedBytes += chunkBytes;
            end += runeLen;
        }
        return $"{text[..end]}{TruncatedSuffix}";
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

        var agents = room.Participants.Where(p => p.Role == RoomRole.AgentParticipant || p.AgentId is not null).ToList();
        if (agents.Count == 0)
            return null;
        if (FindBestMention(body, agents) is { } matched)
            return matched.AgentId ?? AgentId.Create(matched.PrincipalId);
        return !room.Policy.RequireExplicitAgentMention
            ? agents[0].AgentId ?? AgentId.Create(agents[0].PrincipalId)
            : null;
    }

    private static RoomParticipant? FindBestMention(string body, List<RoomParticipant> agentParticipants)
    {
        RoomParticipant? bestMatch = null;
        var bestLength = 0;
        foreach (var participant in agentParticipants)
        {
            foreach (var candidate in new[] { participant.AgentId?.Value, participant.PrincipalId, participant.DisplayName })
            {
                if (!string.IsNullOrWhiteSpace(candidate) && candidate.Length > bestLength && ContainsMention(body, candidate))
                {
                    bestMatch = participant;
                    bestLength = candidate.Length;
                }
            }
        }
        return bestMatch;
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

    private static RoomParticipant CreateParticipant(MessagePrincipal principal, RoomRole role, long now)
        => new(
            principal.Id,
            principal.Kind,
            string.IsNullOrWhiteSpace(principal.DisplayName) ? principal.Id : principal.DisplayName.Trim(),
            role,
            now,
            principal.MachineId);

    private static CollaborationRoom UpsertParticipant(CollaborationRoom room, RoomParticipant participant, long now)
    {
        var updated = room.Participants.Where(existing => !MatchesParticipant(existing, participant)).ToList();
        updated.Add(participant);
        return room with { Participants = updated, UpdatedAt = now };
    }

    private static bool MatchesParticipant(RoomParticipant existing, RoomParticipant candidate)
        => string.Equals(existing.PrincipalId, candidate.PrincipalId, StringComparison.Ordinal)
            || (existing.AgentId is { } existingAgent
                && (existingAgent == candidate.AgentId
                    || string.Equals(existingAgent.Value, candidate.PrincipalId, StringComparison.Ordinal)))
            || (candidate.AgentId is { } candidateAgent
                && string.Equals(existing.PrincipalId, candidateAgent.Value, StringComparison.Ordinal));

    private (bool Removed, CollabRoomsDocument? Snapshot) RemoveMatchingParticipantLocked(RoomState state, string principalId, long now)
    {
        var remaining = state.Room.Participants
            .Where(p => !string.Equals(p.PrincipalId, principalId, StringComparison.Ordinal)
                && (p.AgentId is not { } aid || !string.Equals(aid.Value, principalId, StringComparison.Ordinal)))
            .ToList();
        if (remaining.Count == state.Room.Participants.Count)
            return (false, null);
        state.Room = state.Room with { Participants = remaining, UpdatedAt = now };
        return (true, CaptureRoomsDocumentLocked());
    }

    private void ValidateMemberRoleTargetLocked(CollaborationRoom room, string memberId, IHostShareRoomSpaceAuthority? authority)
    {
        if (string.Equals(room.OwnerPrincipalId, memberId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Cannot reassign role of room owner '{memberId}'.");
        var isAgentParticipant = room.Participants.Any(p =>
            p.Role == RoomRole.AgentParticipant
            && (string.Equals(p.PrincipalId, memberId, StringComparison.Ordinal)
                || (p.AgentId is { } aid && string.Equals(aid.Value, memberId, StringComparison.Ordinal))));
        if (isAgentParticipant)
            throw new InvalidOperationException($"Principal '{memberId}' is an AgentParticipant; remove or manage them as an agent instead.");
        if (!string.IsNullOrWhiteSpace(room.SpaceId) && authority is not null && authority.IsSpaceKnown(room.SpaceId))
        {
            var spaceMember = authority.ResolveSpaceMember(room.SpaceId, memberId);
            if (spaceMember is null || (spaceMember.ExpiresAtUtc is { } exp && exp <= _clock.GetUtcNow()))
            {
                throw new UnauthorizedAccessException(
                    $"Principal '{memberId}' is not an active member of HostShare space '{room.SpaceId}'; invite them first with `dsharp host share invite {room.SpaceId}`.");
            }
        }
    }

    public RoomRole? ResolveRole(RoomId roomId, string principalId)
    {
        if (string.IsNullOrWhiteSpace(principalId))
            return null;
        var authority = ResolveAuthority();
        return ReadRoomsState(() => _rooms.TryGetValue(roomId, out var state)
            ? ResolveRoleLocked(state.Room, principalId, authority)
            : null);
    }

    private RoomRole? ResolveRoleLocked(CollaborationRoom room, string principalId, IHostShareRoomSpaceAuthority? authority)
    {
        if (string.Equals(room.OwnerPrincipalId, principalId, StringComparison.Ordinal))
            return RoomRole.Owner;
        var explicitParticipant = room.Participants.FirstOrDefault(p =>
            string.Equals(p.PrincipalId, principalId, StringComparison.Ordinal)
            || (p.AgentId is { } aid && string.Equals(aid.Value, principalId, StringComparison.Ordinal)));
        if (explicitParticipant is { Role: RoomRole.AgentParticipant })
            return RoomRole.AgentParticipant;
        if (!string.IsNullOrWhiteSpace(room.SpaceId) && authority is not null && authority.IsSpaceKnown(room.SpaceId))
        {
            var spaceMember = authority.ResolveSpaceMember(room.SpaceId, principalId);
            if (spaceMember is null || (spaceMember.ExpiresAtUtc is { } exp && exp <= _clock.GetUtcNow()))
                return null;
            return explicitParticipant?.Role
                ?? (spaceMember.CanControlAgent ? RoomRole.Collaborator : RoomRole.Observer);
        }
        return explicitParticipant?.Role;
    }

    private bool CanPerformLocked(CollaborationRoom room, string principalId, string action, IHostShareRoomSpaceAuthority? authority)
        => ResolveRoleLocked(room, principalId, authority) is { } role
            && CanPerformRoomAction(role, room.Policy, action);

    private static bool CanPerformRoomAction(RoomRole role, RoomPolicy policy, string action) => role switch
    {
        RoomRole.Owner => action is RoomActions.Read or RoomActions.Post or RoomActions.PromptAgent or RoomActions.Approve or RoomActions.ManageMembers,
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

    private async Task<T> RunUnderPersistLockAsync<T>(
        bool createDirectory,
        Func<CancellationToken, T> action,
        CancellationToken cancellationToken)
    {
        await WaitPersistAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var fileLock = AcquireRoomFileLock(cancellationToken, createDirectory);
            return action(cancellationToken);
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private void PersistSnapshotOrRollback(
        CollabRoomsDocument snapshot,
        RoomState? state,
        CollaborationRoom? previousRoom,
        FileStatStamp? previousStamp,
        RoomId? removeRoomId = null)
    {
        try
        {
            PersistRooms(snapshot);
        }
        catch
        {
            lock (_stateLock)
            {
                if (removeRoomId is { } rid)
                    _rooms.Remove(rid);
                else if (state is not null && previousRoom is not null)
                    state.Room = previousRoom;
                _roomsFileStamp = previousStamp;
            }
            throw;
        }
    }

    private CollabRoomsDocument UpdateRoomAndCaptureLocked(RoomState state, CollaborationRoom updatedRoom)
    {
        state.Room = updatedRoom;
        return CaptureRoomsDocumentLocked();
    }

    private RoomParticipantRemovalResult BuildRemovalResultLocked(
        CollaborationRoom room,
        string principalId,
        bool removed,
        IHostShareRoomSpaceAuthority? authority)
    {
        if (string.IsNullOrWhiteSpace(room.SpaceId) || ResolveRoleLocked(room, principalId, authority) is not { } remainingRole)
            return new RoomParticipantRemovalResult(removed, RemainingParticipantCount: room.Participants.Count);
        var prefix = removed
            ? $"Removed explicit room membership for '{principalId}', while access remains active as {remainingRole}"
            : $"No explicit room override existed for '{principalId}', and access remains active as {remainingRole}";
        var notice = $"{prefix} via bound HostShare space '{room.SpaceId}'. Full revocation requires `dsharp host share revoke {room.SpaceId} {principalId}`.";
        return new RoomParticipantRemovalResult(removed, SpaceAccessStillActive: true, remainingRole, room.SpaceId, notice, room.Participants.Count);
    }

    private void ValidateRoomSpaceBinding(
        RoomId roomId,
        MessagePrincipal owner,
        string? normalizedSpaceId,
        IHostShareRoomSpaceAuthority? authority)
    {
        if (normalizedSpaceId is null)
            return;
        if (authority is null)
        {
            Ctx.LoggerFor("collab").Warn(
                "%s",
                $"Room '{roomId.Value}' bound to space '{normalizedSpaceId}' without IHostShareRoomSpaceAuthority in this process; membership falls back to explicit room participants until opened in the host process.");
            return;
        }
        if (!authority.IsSpaceKnown(normalizedSpaceId))
        {
            throw new InvalidOperationException(
                $"HostShare space '{normalizedSpaceId}' was not found; create the space first with `dsharp host share space-create <name>` or omit space_id.");
        }
        // Local host principals (`Human`, `Agent`, and `System`) act as trusted operators on this host when binding a known HostShare space.
        // Remote and external principals (`RemoteUser` and `ExternalChannel`) must hold active membership in that space before owning a space-bound room.
        if (owner.Kind is PrincipalKind.RemoteUser or PrincipalKind.ExternalChannel
            && (authority.ResolveSpaceMember(normalizedSpaceId, owner.Id) is not { } creatorMember
                || (creatorMember.ExpiresAtUtc is { } exp && exp <= _clock.GetUtcNow())))
        {
            throw new UnauthorizedAccessException(
                $"Principal '{owner.Id}' is not an active member of HostShare space '{normalizedSpaceId}'; join or invite the space first.");
        }
    }

    private void AssertTargetAgentExistsIfTracked(AgentId agentId)
    {
        var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        var directory = Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false);
        var registry = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (manager is null && directory is null && registry is null)
            return;

        var exists = manager?.Get(agentId) is not null
            || directory?.Get(agentId) is not null
            || registry?.GetByAgent(agentId) is not null;
        if (!exists)
        {
            throw new InvalidOperationException(
                $"Agent '{agentId.Value}' was not found; create it first with agent_spawn before adding it to a collaboration room.");
        }
    }

    private void AssertCanPerformLocked(CollaborationRoom room, string principalId, string action, IHostShareRoomSpaceAuthority? authority)
    {
        if (CanPerformLocked(room, principalId, action, authority))
            return;
        var spaceHint = room.SpaceId is { } sid ? $" or verify active HostShare membership in space '{sid}'" : string.Empty;
        var message = action switch
        {
            RoomActions.ManageMembers => $"Principal '{principalId}' is not permitted to manage members in room '{room.Id.Value}'. Only room owner '{room.OwnerPrincipalId}' can manage members{spaceHint}.",
            RoomActions.PromptAgent => $"Principal '{principalId}' is not permitted to prompt agents in room '{room.Id.Value}'. Grant Approver/Collaborator role (with AllowCollaboratorPrompts) or HostShare Agent capability{spaceHint}.",
            RoomActions.Approve => $"Principal '{principalId}' is not permitted to approve requests in room '{room.Id.Value}'. Grant Approver role (or Collaborator role with AllowCollaboratorApprovals){spaceHint}.",
            _ => $"Principal '{principalId}' is not permitted to perform '{action}' in room '{room.Id.Value}'. Request access from room owner '{room.OwnerPrincipalId}'{spaceHint}.",
        };
        throw new UnauthorizedAccessException(message);
    }

    private RoomState RequireRoomLocked(RoomId roomId)
        => _rooms.TryGetValue(roomId, out var state)
            ? state
            : throw new InvalidOperationException($"Collaboration room '{roomId.Value}' not found.");

    private CollabRoomsDocument CaptureRoomsDocumentLocked()
        => new([.. _rooms.Values.Select(entry => new CollabRoomEntry(entry.Room, entry.NextSeq))]);

    private T ReadRoomsState<T>(Func<T> readLocked)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        lock (_stateLock)
        {
            if (!AreRoomsStaleLocked())
                return readLocked();
        }

        WaitPersistSync();
        try
        {
            using var fileLock = OwnerOnlyStorage.AcquireLockFile(LockFilePath(), createDirectory: false, timeout: LockTimeout);
            lock (_stateLock)
            {
                TryReloadRoomsFromDiskLocked();
                return readLocked();
            }
        }
        finally
        {
            _persistLock.Release();
        }
    }

    private async Task WaitPersistAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        try
        {
            await _persistLock.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(CollaborationRoomService));
        }
    }

    private void WaitPersistSync()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        try
        {
            _persistLock.Wait(_disposeCts.Token);
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            throw new ObjectDisposedException(nameof(CollaborationRoomService));
        }
    }

    private bool AreRoomsStaleLocked()
    {
        if (RoomsFilePath() is not { } roomsPath)
            return false;
        return _roomsFileStamp != OwnerOnlyStorage.ReadStatStamp(roomsPath);
    }

    private void LoadFromDisk()
    {
        if (RoomsFilePath() is not { } roomsPath || !File.Exists(roomsPath))
        {
            lock (_stateLock)
                _roomsFileStamp = FileStatStamp.Missing;
            return;
        }
        try
        {
            using var fileLock = OwnerOnlyStorage.AcquireLockFile(LockFilePath(), createDirectory: false, timeout: LockTimeout);
            lock (_stateLock)
                ReloadRoomsFromDiskLocked();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            lock (_stateLock)
                RecordFailedRoomsLoadLocked(roomsPath, error);
        }
    }

    private void RecordFailedRoomsLoadLocked(string roomsPath, Exception error)
    {
        Ctx.LoggerFor("collab").Warn("%s", $"Failed to load collaboration rooms from '{roomsPath}': {error.Message}");
        _rooms.Clear();
        _roomsFileStamp = error is JsonException or InvalidDataException
            ? OwnerOnlyStorage.ReadStatStamp(roomsPath)
            : FileStatStamp.Missing;
    }

    private void TryReloadRoomsFromDiskLocked()
    {
        try
        {
            ReloadRoomsFromDiskLocked();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (RoomsFilePath() is { } roomsPath)
                RecordFailedRoomsLoadLocked(roomsPath, error);
        }
    }

    private void ReloadRoomsFromDiskLocked()
    {
        if (RoomsFilePath() is not { } roomsPath)
            return;
        var currentStamp = OwnerOnlyStorage.ReadStatStamp(roomsPath);
        if (_roomsFileStamp == currentStamp)
            return;
        if (!currentStamp.Exists)
        {
            _roomsFileStamp = FileStatStamp.Missing;
            _rooms.Clear();
            return;
        }
        var (doc, stamp) = OwnerOnlyStorage.ReadJsonWithVerifiedStamp(roomsPath, DshCollabJsonContext.Default.CollabRoomsDocument);
        _roomsFileStamp = stamp;
        if (doc is null)
        {
            _rooms.Clear();
            return;
        }
        ApplyLoadedRoomsLocked(doc);
    }

    private void ApplyLoadedRoomsLocked(CollabRoomsDocument doc)
    {
        HashSet<RoomId> present = [];
        foreach (var entry in doc.Rooms)
        {
            present.Add(entry.Room.Id);
            if (_rooms.TryGetValue(entry.Room.Id, out var existing))
            {
                existing.Room = entry.Room;
                existing.NextSeq = Math.Max(existing.NextSeq, entry.NextSeq);
            }
            else
            {
                _rooms[entry.Room.Id] = new RoomState(entry.Room, Math.Max(1, entry.NextSeq));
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
            LoadJsonlMessagesLocked(state, logPath);
        else
            state.MessagesStamp = FileStatStamp.Missing;

        if (state.Messages.Count > 0)
            state.NextSeq = Math.Max(state.NextSeq, state.Messages[^1].Seq + 1);
    }

    private static void LoadJsonlMessagesLocked(RoomState state, string logPath)
    {
        var (text, verifiedStamp) = OwnerOnlyStorage.ReadTextWithVerifiedStamp(logPath);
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

    private FileStatStamp CurrentMessagesStamp(RoomId roomId)
        => MessagesLogPath(roomId) is { } logPath && File.Exists(logPath)
            ? OwnerOnlyStorage.ReadStatStamp(logPath)
            : FileStatStamp.Missing;

    private FileStream? AcquireRoomFileLock(CancellationToken cancellationToken, bool createDirectory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return OwnerOnlyStorage.AcquireLockFile(LockFilePath(), createDirectory: createDirectory, timeout: LockTimeout);
    }

    private void PersistRooms(CollabRoomsDocument document)
    {
        if (RoomsFilePath() is { } path)
        {
            OwnerOnlyStorage.WriteJson(path, document, DshCollabJsonContext.Default.CollabRoomsDocument);
            lock (_stateLock)
                _roomsFileStamp = OwnerOnlyStorage.ReadStatStamp(path);
        }
    }

    private void AppendMessage(RoomMessage message)
    {
        if (MessagesLogPath(message.RoomId) is { } path)
        {
            OwnerOnlyStorage.AppendJsonLine(path, message, DshCollabJsonContext.Default.RoomMessage);
            var stamp = OwnerOnlyStorage.ReadStatStamp(path);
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
}
