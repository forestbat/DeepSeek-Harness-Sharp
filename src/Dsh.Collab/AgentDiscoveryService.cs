using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Collab;

public sealed class AgentDiscoveryService : Service, IAgentDiscoveryService, IDisposable
{
    private const string TrustFileName = "trust.json";

    public static readonly AgentTrustPermissions NoPermissions = new(
        AllowMessaging: false,
        AllowTaskDelegation: false,
        AllowEventSubscription: false,
        AllowRoomParticipation: false,
        AllowFileAccess: false,
        AllowToolControl: false);

    private readonly TimeProvider _clock;
    private readonly string? _collabDirectory;
    private readonly Lock _gate = new();
    private readonly RevisionSnapshotPersister<AgentTrustStoreDocument> _trustPersister = new();
    private readonly List<IAgentDiscoveryProvider> _providers = [];
    private readonly Dictionary<string, DiscoveredAgentCard> _knownCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DiscoveredAgentCard> _importedCards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AgentTrustRecord> _trustRecords = new(StringComparer.Ordinal);
    private TrustSnapshot _snapshot = TrustSnapshot.Empty;

    public AgentDiscoveryService(Context ctx, TimeProvider? clock = null, string? collabDirectory = null)
        : base(ctx, IAgentDiscoveryService.ServiceName)
    {
        _clock = clock ?? TimeProvider.System;
        _collabDirectory = CollabStorage.ResolveCollabDirectory(ctx, collabDirectory);
        LoadFromDisk();
    }

    public IDisposable RegisterProvider(IAgentDiscoveryProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_gate)
            _providers.Add(provider);
        return new CallbackDisposable(() =>
        {
            lock (_gate)
                _providers.Remove(provider);
        });
    }

    public async Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAsync(string? query = null, CancellationToken cancellationToken = default)
    {
        List<IAgentDiscoveryProvider> providersSnapshot;
        List<DiscoveredAgentCard> importedSnapshot;
        lock (_gate)
        {
            providersSnapshot = [.. _providers];
            importedSnapshot = [.. _importedCards.Values];
        }

        var discovered = new Dictionary<string, DiscoveredAgentCard>(StringComparer.Ordinal);
        foreach (var card in await CollectBuiltInCardsAsync(cancellationToken).ConfigureAwait(false))
            discovered.TryAdd(card.CardId, card);

        foreach (var provider in providersSnapshot)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cards = await provider.DiscoverAsync(cancellationToken).ConfigureAwait(false);
            foreach (var card in cards)
                discovered.TryAdd(card.CardId, card);
        }

        foreach (var card in importedSnapshot)
            discovered.TryAdd(card.CardId, card);

        var now = NowMs();
        long? targetRevision = null;
        lock (_gate)
        {
            var dirty = false;
            foreach (var card in discovered.Values)
            {
                _knownCards[card.CardId] = card;
                if (!_trustRecords.TryGetValue(card.CardId, out var existing))
                {
                    _trustRecords[card.CardId] = new AgentTrustRecord(
                        card.CardId,
                        card.Name,
                        card.Endpoint,
                        AgentTrustStatus.Discovered,
                        NoPermissions,
                        "system:discovery",
                        now,
                        "Discovered; explicit approval required",
                        card.PublicKey);
                    dirty = true;
                }
                else if (existing.Status == AgentTrustStatus.Trusted && HasIdentityChanged(existing, card))
                {
                    _trustRecords[card.CardId] = new AgentTrustRecord(
                        card.CardId,
                        card.Name,
                        card.Endpoint,
                        AgentTrustStatus.PendingApproval,
                        NoPermissions,
                        "system:discovery",
                        now,
                        "Card endpoint or public key changed; re-approval required",
                        card.PublicKey);
                    dirty = true;
                }
            }
            if (dirty)
                targetRevision = _trustPersister.MarkDirty();
            if (discovered.Count > 0)
                PublishSnapshotLocked();
        }
        if (targetRevision is { } rev)
            await PersistLatestTrustAsync(rev, cancellationToken).ConfigureAwait(false);

        return discovered.Values
            .Where(card => MatchesQuery(card, query))
            .OrderBy(card => card.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(card => card.CardId, StringComparer.Ordinal)
            .ToList();
    }

    public DiscoveredAgentCard? ImportCard(string cardJson, string? source = null)
    {
        if (string.IsNullOrWhiteSpace(cardJson))
            return null;
        var parsed = JsonSerializer.Deserialize(cardJson, DshCollabJsonContext.Default.DiscoveredAgentCard);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.CardId) || string.IsNullOrWhiteSpace(parsed.Name))
            return null;

        var now = NowMs();
        var normalized = parsed with
        {
            SourceProvider = string.IsNullOrWhiteSpace(source) ? (parsed.SourceProvider ?? "imported") : source,
            DiscoveredAt = parsed.DiscoveredAt > 0 ? parsed.DiscoveredAt : now,
        };

        long targetRevision;
        lock (_gate)
        {
            _importedCards[normalized.CardId] = normalized;
            _knownCards[normalized.CardId] = normalized;
            // Discovery or card import never grants permissions; explicit GrantTrust is required.
            if (!_trustRecords.TryGetValue(normalized.CardId, out var existing))
            {
                _trustRecords[normalized.CardId] = new AgentTrustRecord(
                    normalized.CardId,
                    normalized.Name,
                    normalized.Endpoint,
                    AgentTrustStatus.PendingApproval,
                    NoPermissions,
                    "system:import",
                    now,
                    "Imported card awaiting explicit trust approval",
                    normalized.PublicKey);
            }
            else if (existing.Status == AgentTrustStatus.Trusted && HasIdentityChanged(existing, normalized))
            {
                _trustRecords[normalized.CardId] = new AgentTrustRecord(
                    normalized.CardId,
                    normalized.Name,
                    normalized.Endpoint,
                    AgentTrustStatus.PendingApproval,
                    NoPermissions,
                    "system:import",
                    now,
                    "Card endpoint or public key changed; re-approval required",
                    normalized.PublicKey);
            }
            else if (existing.Status != AgentTrustStatus.Trusted)
            {
                _trustRecords[normalized.CardId] = existing with
                {
                    Name = normalized.Name,
                    Endpoint = normalized.Endpoint,
                    Permissions = NoPermissions,
                    PublicKey = normalized.PublicKey,
                };
            }
            targetRevision = _trustPersister.MarkDirty();
            PublishSnapshotLocked();
        }
        PersistLatestTrustSync(targetRevision);
        return normalized;
    }

    public string ExportLocalCardJson(AgentId agentId)
    {
        var profile = ResolveLocalProfile(agentId)
            ?? throw new InvalidOperationException($"Local agent '{agentId.Value}' not found.");
        var card = CardFromProfile(profile, NowMs(), "local-export");
        return JsonSerializer.Serialize(card, DshCollabJsonContext.Default.DiscoveredAgentCard);
    }

    public IReadOnlyList<AgentTrustRecord> ListTrust()
    {
        lock (_gate)
            return _trustRecords.Values.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public AgentTrustRecord? GetTrust(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId))
            return null;
        lock (_gate)
            return _trustRecords.TryGetValue(cardId, out var record) ? record : null;
    }

    public AgentTrustRecord GrantTrust(
        string cardId,
        AgentTrustPermissions permissions,
        string actorPrincipalId,
        string? note = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorPrincipalId);
        ArgumentNullException.ThrowIfNull(permissions);
        var now = NowMs();

        AgentTrustRecord updated;
        long targetRevision;
        lock (_gate)
        {
            var (name, endpoint, publicKey) = ResolveCardIdentityLocked(cardId);
            updated = new AgentTrustRecord(
                cardId,
                name,
                endpoint,
                AgentTrustStatus.Trusted,
                permissions,
                actorPrincipalId,
                now,
                note,
                publicKey);
            _trustRecords[cardId] = updated;
            targetRevision = _trustPersister.MarkDirty();
            PublishSnapshotLocked();
        }
        PersistLatestTrustSync(targetRevision);
        return updated;
    }

    public AgentTrustRecord RevokeTrust(string cardId, string actorPrincipalId, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorPrincipalId);
        var now = NowMs();

        AgentTrustRecord revoked;
        long targetRevision;
        lock (_gate)
        {
            var (name, endpoint, publicKey) = ResolveCardIdentityLocked(cardId);
            revoked = new AgentTrustRecord(
                cardId,
                name,
                endpoint,
                AgentTrustStatus.Revoked,
                NoPermissions,
                actorPrincipalId,
                now,
                reason ?? "Trust revoked",
                publicKey);
            _trustRecords[cardId] = revoked;
            targetRevision = _trustPersister.MarkDirty();
            PublishSnapshotLocked();
        }
        PersistLatestTrustSync(targetRevision);
        return revoked;
    }

    public bool IsTrustedFor(string cardId, Func<AgentTrustPermissions, bool> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (string.IsNullOrWhiteSpace(cardId))
            return false;
        var snapshot = Volatile.Read(ref _snapshot);
        return snapshot.TrustByCardId.TryGetValue(cardId, out var record)
            && record.Status == AgentTrustStatus.Trusted
            && check(record.Permissions);
    }

    public AgentTrustRecord? FindTrustForTarget(AgentId? agentId = null, string? endpoint = null, string? targetId = null)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        if (TryLookupByCandidate(snapshot.TrustByCardId, targetId) is { } directTarget)
            return directTarget;
        if (agentId is { } id && TryLookupByCandidate(snapshot.TrustByCardId, $"local:{id.Value}") is { } localDirect)
            return localDirect;
        if (TryLookupByCandidate(snapshot.TrustByCardId, agentId?.Value) is { } agentDirect)
            return agentDirect;
        if (!string.IsNullOrWhiteSpace(targetId)
            && TryLookupByCandidate(snapshot.TrustByCardId, $"target:{targetId}") is { } targetPrefixed)
        {
            return targetPrefixed;
        }

        if (agentId is { } targetAgent
            && !string.IsNullOrWhiteSpace(targetAgent.Value)
            && snapshot.CardTrustByAgentId.TryGetValue(targetAgent.Value, out var matchedByAgent))
        {
            return matchedByAgent;
        }
        if (!string.IsNullOrWhiteSpace(endpoint)
            && snapshot.CardTrustByEndpoint.TryGetValue(endpoint, out var matchedByEndpoint))
        {
            return matchedByEndpoint;
        }
        if (!string.IsNullOrWhiteSpace(targetId)
            && snapshot.CardTrustByEndpoint.TryGetValue(targetId, out var matchedByTargetEndpoint))
        {
            return matchedByTargetEndpoint;
        }

        if (!string.IsNullOrWhiteSpace(endpoint)
            && snapshot.RecordTrustByEndpoint.TryGetValue(endpoint, out var matchedByRecordEndpoint))
        {
            return matchedByRecordEndpoint;
        }

        return null;
    }

    public bool RequiresExplicitTrust(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId))
            return true;
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot.ImportedCardIds.Contains(cardId))
            return true;
        if (snapshot.TrustByCardId.TryGetValue(cardId, out var record)
            && record.Status is AgentTrustStatus.PendingApproval or AgentTrustStatus.Revoked or AgentTrustStatus.Trusted)
        {
            return true;
        }
        return !snapshot.ImplicitlyTrustedLocalCardIds.Contains(cardId);
    }

    public void Dispose()
    {
        lock (_gate)
            _providers.Clear();
        _trustPersister.Dispose();
    }

    private async Task<IReadOnlyList<DiscoveredAgentCard>> CollectBuiltInCardsAsync(CancellationToken cancellationToken)
    {
        var now = NowMs();
        var cards = new Dictionary<string, DiscoveredAgentCard>(StringComparer.Ordinal);

        if (Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false) is { } manager)
        {
            foreach (var profile in manager.List())
            {
                var card = CardFromProfile(profile, now, "persistent-agents");
                cards.TryAdd(card.CardId, card);
            }
        }
        else if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false) is { } directory)
        {
            foreach (var profile in directory.List())
            {
                var card = CardFromProfile(profile, now, "local-directory");
                cards.TryAdd(card.CardId, card);
            }
        }

        if (Ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName, false) is { } router)
        {
            var targets = await router.ListTargetsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var target in targets)
            {
                var card = new DiscoveredAgentCard(
                    $"target:{target.TargetId}",
                    target.DisplayName,
                    $"{target.Kind} execution target ({target.TargetId})",
                    target.Kind,
                    target.Endpoint ?? target.MachineName ?? target.TargetId,
                    target.Capabilities ?? [],
                    SourceProvider: $"router:{target.Kind}",
                    DiscoveredAt: now,
                    Metadata: target.Metadata);
                cards.TryAdd(card.CardId, card);
            }
        }

        return cards.Values.ToList();
    }

    private AgentProfile? ResolveLocalProfile(AgentId agentId)
    {
        var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        if (manager is not null)
        {
            if (manager.Get(agentId) is { } managed)
                return managed;
        }
        else if (Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false)?.Get(agentId) is { } stored)
        {
            return stored;
        }
        var live = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false)?
            .List()
            .FirstOrDefault(agent => agent.AgentId == agentId || agent.Id.Value == agentId.Value);
        if (live is null)
            return null;
        return new AgentProfile(
            live.AgentId,
            live.AgentId.Value,
            null,
            AgentBackendKind.Local,
            live.Id,
            [live.Id],
            live.Status == AgentStatus.Running ? AgentLifecycleState.Active : AgentLifecycleState.Idle);
    }

    private static DiscoveredAgentCard CardFromProfile(AgentProfile profile, long now, string source)
        => new(
            $"local:{profile.AgentId.Value}",
            profile.Name,
            profile.Description ?? $"Agent {profile.Name}",
            profile.BackendKind,
            profile.TargetUri ?? profile.TargetMachine ?? "local",
            profile.Capabilities ?? [],
            AgentId: profile.AgentId,
            SourceProvider: source,
            DiscoveredAt: now,
            Metadata: profile.Metadata);

    private (string Name, string Endpoint, string? PublicKey) ResolveCardIdentityLocked(string cardId)
    {
        if (_knownCards.TryGetValue(cardId, out var card))
            return (card.Name, card.Endpoint, card.PublicKey);
        if (_importedCards.TryGetValue(cardId, out var imported))
            return (imported.Name, imported.Endpoint, imported.PublicKey);
        if (_trustRecords.TryGetValue(cardId, out var existing))
            return (existing.Name, existing.Endpoint, existing.PublicKey);
        return (cardId, "unknown", null);
    }

    private static bool HasIdentityChanged(AgentTrustRecord existing, DiscoveredAgentCard candidate)
    {
        if (!string.Equals(existing.Endpoint, candidate.Endpoint, StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrEmpty(existing.PublicKey) && !string.Equals(existing.PublicKey, candidate.PublicKey, StringComparison.Ordinal))
            return true;
        if (string.IsNullOrEmpty(existing.PublicKey) && !string.IsNullOrEmpty(candidate.PublicKey))
            return true;
        return false;
    }

    private static bool MatchesQuery(DiscoveredAgentCard card, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        var needle = query.Trim();
        return card.CardId.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || card.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || card.Description.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || card.Endpoint.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || card.Capabilities.Any(cap => cap.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    private AgentTrustStoreDocument CaptureDocumentLocked()
        => new([.. _trustRecords.Values], [.. _importedCards.Values]);

    private void LoadFromDisk()
    {
        if (TrustFilePath() is not { } path || !File.Exists(path))
            return;
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
        var doc = OwnerOnlyAtomicFile.ReadJson(path, DshCollabJsonContext.Default.AgentTrustStoreDocument);
        if (doc is null)
            return;
        lock (_gate)
        {
            foreach (var card in doc.ImportedCards)
            {
                _importedCards[card.CardId] = card;
                _knownCards[card.CardId] = card;
            }
            foreach (var record in doc.TrustRecords)
            {
                // Enforce safety invariant even if a persisted file was manually altered for non-trusted states.
                var sanitized = record.Status == AgentTrustStatus.Trusted
                    ? record
                    : record with { Permissions = NoPermissions };
                _trustRecords[record.CardId] = sanitized;
            }
            PublishSnapshotLocked();
        }
    }

    private static AgentTrustRecord? TryLookupByCandidate(
        Dictionary<string, AgentTrustRecord> trustByCardId,
        string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return null;
        return trustByCardId.TryGetValue(candidate, out var record) ? record : null;
    }

    private void PublishSnapshotLocked()
    {
        var trustByCardId = new Dictionary<string, AgentTrustRecord>(_trustRecords, StringComparer.Ordinal);
        var importedCardIds = new HashSet<string>(_importedCards.Keys, StringComparer.Ordinal);
        var implicitlyTrustedLocalCardIds = new HashSet<string>(StringComparer.Ordinal);
        var cardTrustByAgentId = new Dictionary<string, AgentTrustRecord>(StringComparer.Ordinal);
        var cardTrustByEndpoint = new Dictionary<string, AgentTrustRecord>(StringComparer.OrdinalIgnoreCase);
        var recordTrustByEndpoint = new Dictionary<string, AgentTrustRecord>(StringComparer.OrdinalIgnoreCase);

        foreach (var card in _knownCards.Values.Concat(_importedCards.Values))
        {
            if (card.CardId.StartsWith("local:", StringComparison.Ordinal) && card.BackendKind == AgentBackendKind.Local)
                implicitlyTrustedLocalCardIds.Add(card.CardId);

            if (!trustByCardId.TryGetValue(card.CardId, out var matched))
                continue;
            if (card.AgentId is { } cardAgent && !string.IsNullOrWhiteSpace(cardAgent.Value))
                cardTrustByAgentId.TryAdd(cardAgent.Value, matched);
            if (!string.IsNullOrWhiteSpace(card.Endpoint))
                cardTrustByEndpoint.TryAdd(card.Endpoint, matched);
        }

        foreach (var record in trustByCardId.Values)
        {
            if (!string.IsNullOrWhiteSpace(record.Endpoint))
                recordTrustByEndpoint.TryAdd(record.Endpoint, record);
        }

        Volatile.Write(ref _snapshot, new TrustSnapshot(
            trustByCardId,
            importedCardIds,
            implicitlyTrustedLocalCardIds,
            cardTrustByAgentId,
            cardTrustByEndpoint,
            recordTrustByEndpoint));
    }

    private sealed record TrustSnapshot(
        Dictionary<string, AgentTrustRecord> TrustByCardId,
        HashSet<string> ImportedCardIds,
        HashSet<string> ImplicitlyTrustedLocalCardIds,
        Dictionary<string, AgentTrustRecord> CardTrustByAgentId,
        Dictionary<string, AgentTrustRecord> CardTrustByEndpoint,
        Dictionary<string, AgentTrustRecord> RecordTrustByEndpoint)
    {
        public static readonly TrustSnapshot Empty = new(
            new Dictionary<string, AgentTrustRecord>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new Dictionary<string, AgentTrustRecord>(StringComparer.Ordinal),
            new Dictionary<string, AgentTrustRecord>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, AgentTrustRecord>(StringComparer.OrdinalIgnoreCase));
    }

    private void PersistLatestTrustSync(long targetRevision)
        => _trustPersister.FlushSync(
            targetRevision,
            TrustFilePath(),
            CaptureDocument,
            static (path, document) =>
            {
                using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
                OwnerOnlyAtomicFile.WriteJson(path, document, DshCollabJsonContext.Default.AgentTrustStoreDocument);
            });

    private Task PersistLatestTrustAsync(long targetRevision, CancellationToken cancellationToken)
        => _trustPersister.FlushAsync(
            targetRevision,
            TrustFilePath(),
            CaptureDocument,
            static async (path, document, token) =>
            {
                using var fileLock = await OwnerOnlyAtomicFile.AcquireLockAsync(path, token).ConfigureAwait(false);
                await OwnerOnlyAtomicFile.WriteJsonAsync(path, document, DshCollabJsonContext.Default.AgentTrustStoreDocument, token).ConfigureAwait(false);
            },
            cancellationToken);

    private AgentTrustStoreDocument CaptureDocument()
    {
        lock (_gate)
            return CaptureDocumentLocked();
    }

    private string? TrustFilePath()
        => _collabDirectory is null ? null : Path.Combine(_collabDirectory, TrustFileName);

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

}
