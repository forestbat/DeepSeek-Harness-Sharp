using System.Security.Cryptography;
using System.Text;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Federation.Core;

/** Four-stage progressive trust engine (Untrusted -> Probing -> Trusted -> Revoked) with Web-of-Trust endorsements, immediate revocation filtering, multi-protocol principal bindings, and bounded replay/rate limits. */
public sealed class ProgressiveTrustEngine : Service, IDisposable
{
    public const string ServiceName = "progressiveTrust";
    private const string StoreFileName = "trust-state.json";
    private const int DefaultMaxWotHops = 3;
    private const int DefaultRequiredSuccessfulProbes = 2;

    public static readonly AgentTrustPermissions DefaultUntrustedPermissions = new(
        AllowMessaging: false,
        AllowTaskDelegation: false,
        AllowEventSubscription: false,
        AllowRoomParticipation: false,
        AllowFileAccess: false,
        AllowToolControl: false);

    public static readonly AgentTrustPermissions DefaultProbingPermissions = new(
        AllowMessaging: true,
        AllowTaskDelegation: false,
        AllowEventSubscription: true,
        AllowRoomParticipation: false,
        AllowFileAccess: false,
        AllowToolControl: false);

    public static readonly AgentTrustPermissions DefaultTrustedPermissions = new(
        AllowMessaging: true,
        AllowTaskDelegation: true,
        AllowEventSubscription: true,
        AllowRoomParticipation: true,
        AllowFileAccess: false,
        AllowToolControl: false);

    private readonly TimeProvider _clock;
    private readonly string _storePath;
    private readonly Lock _gate = new();
    private readonly ReplayProtectionWindow _replayWindow;
    private readonly Dictionary<string, FederationPeerRecord> _peers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrustEndorsement> _endorsements = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrustRevocation> _revocations = new(StringComparer.Ordinal);
    private readonly Dictionary<(ProtocolKind Protocol, string ExternalPrincipalId), PrincipalBinding> _bindings = [];

    public ProgressiveTrustEngine(
        Context ctx,
        HarnessHome? home = null,
        TimeProvider? clock = null,
        int maxTrackedIds = 10_000,
        long maxAgeMs = 300_000,
        int maxRequestsPerWindow = 60,
        long rateWindowMs = 60_000)
        : base(ctx, ServiceName)
    {
        _clock = clock ?? TimeProvider.System;
        var resolvedHome = FederationHome.Resolve(ctx, home);
        _storePath = Path.Combine(resolvedHome.SubPath("federation"), StoreFileName);
        _replayWindow = new ReplayProtectionWindow(maxTrackedIds, maxAgeMs, maxRequestsPerWindow, rateWindowMs, _clock);
        LoadFromDisk();
    }

    public FederationPeerRecord RegisterDiscovery(
        string pubKey,
        string? cardId = null,
        string? displayName = null,
        AgentId? agentId = null,
        IReadOnlyList<string>? capabilities = null,
        HybridSigningPublicKey? signingPublicKey = null,
        HybridEncryptionPublicKey? encryptionPublicKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pubKey);
        var now = NowMs();
        FederationPeerRecord record;
        lock (_gate)
        {
            if (_peers.TryGetValue(pubKey, out var existing))
            {
                if (existing.Stage == TrustStage.Revoked)
                    return existing;
                var signingDto = signingPublicKey is null ? existing.SigningPublicKey : HybridSigningPublicKeyDto.FromKey(signingPublicKey);
                var encryptionDto = encryptionPublicKey is null ? existing.EncryptionPublicKey : HybridEncryptionPublicKeyDto.FromKey(encryptionPublicKey);
                var keyChanged = HasSigningKeyChanged(existing.SigningPublicKey, signingDto);
                var resetTrust = keyChanged && existing.Stage is TrustStage.Trusted or TrustStage.Probing;
                var nextStage = resetTrust ? TrustStage.Untrusted : existing.Stage;
                var nextPermissions = resetTrust ? DefaultUntrustedPermissions : existing.Permissions;
                record = existing with
                {
                    CardId = cardId ?? existing.CardId,
                    DisplayName = displayName ?? existing.DisplayName,
                    AgentId = agentId ?? existing.AgentId,
                    Stage = nextStage,
                    Permissions = nextPermissions,
                    Capabilities = capabilities ?? existing.Capabilities,
                    ProbeCount = resetTrust ? 0 : existing.ProbeCount,
                    SuccessfulProbes = resetTrust ? 0 : existing.SuccessfulProbes,
                    LastSeenAt = now,
                    UpdatedAt = now,
                    SigningPublicKey = signingDto,
                    EncryptionPublicKey = encryptionDto,
                    Note = keyChanged ? "Signing key changed; reset to Untrusted" : existing.Note,
                };
            }
            else
            {
                var isRevoked = IsRevokedLocked(pubKey);
                record = new FederationPeerRecord(
                    pubKey,
                    cardId,
                    displayName ?? pubKey,
                    agentId,
                    isRevoked ? TrustStage.Revoked : TrustStage.Untrusted,
                    DefaultUntrustedPermissions,
                    capabilities ?? [],
                    0,
                    0,
                    now,
                    now,
                    signingPublicKey is null ? null : HybridSigningPublicKeyDto.FromKey(signingPublicKey),
                    encryptionPublicKey is null ? null : HybridEncryptionPublicKeyDto.FromKey(encryptionPublicKey),
                    isRevoked ? "Peer key was previously revoked" : "Discovered; starts Untrusted");
            }
            _peers[pubKey] = record;
            PersistLocked();
        }
        return record;
    }

    public FederationPeerRecord RecordProbeResult(
        string pubKey,
        bool success,
        bool autoPromoteAfterThreshold = false,
        int requiredSuccessfulProbes = DefaultRequiredSuccessfulProbes,
        string? note = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pubKey);
        var now = NowMs();
        lock (_gate)
        {
            var current = _peers.GetValueOrDefault(pubKey) ?? new FederationPeerRecord(
                pubKey,
                null,
                pubKey,
                null,
                TrustStage.Untrusted,
                DefaultUntrustedPermissions,
                [],
                0,
                0,
                now,
                now);
            if (current.Stage == TrustStage.Revoked || IsRevokedLocked(pubKey))
                return current with { Stage = TrustStage.Revoked, Permissions = DefaultUntrustedPermissions };

            var probes = current.ProbeCount + 1;
            var successes = current.SuccessfulProbes + (success ? 1 : 0);
            var nextStage = current.Stage;
            var nextPermissions = current.Permissions;
            if (current.Stage == TrustStage.Untrusted)
            {
                nextStage = TrustStage.Probing;
                nextPermissions = DefaultProbingPermissions;
            }
            if (success && autoPromoteAfterThreshold && successes >= requiredSuccessfulProbes)
            {
                nextStage = TrustStage.Trusted;
                nextPermissions = DefaultTrustedPermissions;
            }
            else if (!success && current.Stage == TrustStage.Trusted)
            {
                nextStage = TrustStage.Probing;
                nextPermissions = DefaultProbingPermissions;
            }

            var updated = current with
            {
                Stage = nextStage,
                Permissions = nextPermissions,
                ProbeCount = probes,
                SuccessfulProbes = successes,
                LastSeenAt = now,
                UpdatedAt = now,
                Note = note ?? current.Note,
            };
            _peers[pubKey] = updated;
            PersistLocked();
            return updated;
        }
    }

    public FederationPeerRecord Promote(
        string pubKey,
        AgentTrustPermissions? permissions = null,
        string? note = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pubKey);
        var now = NowMs();
        lock (_gate)
        {
            if (IsRevokedLocked(pubKey) || (_peers.TryGetValue(pubKey, out var existing) && existing.Stage == TrustStage.Revoked))
                throw new InvalidOperationException($"Peer '{pubKey}' is revoked and cannot be promoted.");

            var current = existing ?? new FederationPeerRecord(
                pubKey,
                null,
                pubKey,
                null,
                TrustStage.Untrusted,
                DefaultUntrustedPermissions,
                [],
                0,
                0,
                now,
                now);
            var updated = current with
            {
                Stage = TrustStage.Trusted,
                Permissions = permissions ?? DefaultTrustedPermissions,
                UpdatedAt = now,
                Note = note ?? "Explicitly promoted to Trusted",
            };
            _peers[pubKey] = updated;
            PersistLocked();
            return updated;
        }
    }

    public TrustRevocation Revoke(
        string targetPubKey,
        string issuerPubKey,
        string reason,
        HybridSignature? signature = null,
        HybridSigningPublicKey? issuerSigningKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPubKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuerPubKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var now = NowMs();
        var revocation = new TrustRevocation(
            $"rev-{Guid.NewGuid():N}",
            issuerPubKey,
            targetPubKey,
            reason,
            now,
            signature is null ? null : HybridSignatureDto.FromSignature(signature));

        if (signature is not null || issuerSigningKey is not null)
        {
            if (signature is null || issuerSigningKey is null)
                throw new CryptographicException("Both hybrid signature and issuer signing public key are required when verifying trust revocation.");
            var payload = CanonicalRevocationBytes(issuerPubKey, targetPubKey, reason);
            if (!HybridPqCrypto.Verify(issuerSigningKey, payload, signature))
                throw new CryptographicException("Hybrid PQ signature verification failed on trust revocation.");
        }

        lock (_gate)
        {
            _revocations[revocation.RevocationId] = revocation;
            foreach (var key in _endorsements.Where(pair => pair.Value.SubjectPubKey == targetPubKey).Select(pair => pair.Key).ToList())
                _endorsements.Remove(key);

            if (_peers.TryGetValue(targetPubKey, out var peer))
            {
                _peers[targetPubKey] = peer with
                {
                    Stage = TrustStage.Revoked,
                    Permissions = DefaultUntrustedPermissions,
                    UpdatedAt = now,
                    Note = $"Revoked by {issuerPubKey}: {reason}",
                };
            }
            else
            {
                _peers[targetPubKey] = new FederationPeerRecord(
                    targetPubKey,
                    null,
                    targetPubKey,
                    null,
                    TrustStage.Revoked,
                    DefaultUntrustedPermissions,
                    [],
                    0,
                    0,
                    now,
                    now,
                    Note: $"Revoked by {issuerPubKey}: {reason}");
            }
            PersistLocked();
        }
        return revocation;
    }

    public bool AddEndorsement(TrustEndorsement endorsement, HybridSigningPublicKey? issuerSigningKey = null)
    {
        ArgumentNullException.ThrowIfNull(endorsement);
        if (string.IsNullOrWhiteSpace(endorsement.EndorsementId)
            || string.IsNullOrWhiteSpace(endorsement.IssuerPubKey)
            || string.IsNullOrWhiteSpace(endorsement.SubjectPubKey))
        {
            return false;
        }
        var now = NowMs();
        if (endorsement.ExpiresAt > 0 && endorsement.ExpiresAt <= now)
            return false;
        if (endorsement.Signature is not null || issuerSigningKey is not null)
        {
            if (endorsement.Signature is null || issuerSigningKey is null)
                return false;
            try
            {
                var payload = CanonicalEndorsementBytes(endorsement.IssuerPubKey, endorsement.SubjectPubKey, endorsement.Scope, endorsement.IssuedAt, endorsement.ExpiresAt);
                if (!HybridPqCrypto.Verify(issuerSigningKey, payload, endorsement.Signature.ToSignature()))
                    return false;
            }
            catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException)
            {
                return false;
            }
        }

        lock (_gate)
        {
            if (IsRevokedLocked(endorsement.IssuerPubKey) || IsRevokedLocked(endorsement.SubjectPubKey))
                return false;
            _endorsements[endorsement.EndorsementId] = endorsement;
            PersistLocked();
            return true;
        }
    }

    public TrustAdmissionDecision EvaluateAdmission(
        string peerPubKey,
        TrustAdmissionMode mode = TrustAdmissionMode.DirectOrCommonTrustWot,
        IReadOnlySet<string>? caOrRootAnchors = null,
        int maxHops = DefaultMaxWotHops)
    {
        if (string.IsNullOrWhiteSpace(peerPubKey))
            return new(false, TrustStage.Untrusted, "Missing peer public key.");

        var now = NowMs();
        lock (_gate)
        {
            if (IsRevokedLocked(peerPubKey) || (_peers.TryGetValue(peerPubKey, out var existing) && existing.Stage == TrustStage.Revoked))
                return new(false, TrustStage.Revoked, "Peer public key has been revoked.");

            if (caOrRootAnchors is not null && caOrRootAnchors.Contains(peerPubKey))
                return new(true, TrustStage.Trusted, "Peer is a configured trust anchor.", 0, peerPubKey);

            if (existing?.Stage == TrustStage.Trusted)
                return new(true, TrustStage.Trusted, "Peer is explicitly trusted locally.", 0, peerPubKey);

            if (mode == TrustAdmissionMode.CaOnly)
            {
                if (caOrRootAnchors is null || caOrRootAnchors.Count == 0)
                    return new(false, existing?.Stage ?? TrustStage.Untrusted, "CA-only admission requires configured root anchors.");

                foreach (var endorsement in ActiveEndorsementsLocked(now))
                {
                    if (endorsement.SubjectPubKey == peerPubKey && caOrRootAnchors.Contains(endorsement.IssuerPubKey))
                        return new(true, TrustStage.Trusted, "Peer is directly endorsed by a CA root anchor.", 1, endorsement.IssuerPubKey);
                }
                return new(false, existing?.Stage ?? TrustStage.Untrusted, "Peer lacks a direct CA root anchor endorsement.");
            }

            return EvaluateWotGraphLocked(peerPubKey, caOrRootAnchors, maxHops, now, existing?.Stage ?? TrustStage.Untrusted);
        }
    }

    public InboundCheckResult CheckInbound(string pubKey, string messageId, long timestampMs)
    {
        lock (_gate)
        {
            if (IsRevokedLocked(pubKey) || (_peers.TryGetValue(pubKey, out var peer) && peer.Stage == TrustStage.Revoked))
                return new(false, $"Sender '{pubKey}' is revoked.");
        }
        return _replayWindow.TryAccept(pubKey, messageId, timestampMs);
    }

    public PrincipalBinding BindPrincipal(
        ProtocolKind protocol,
        string externalPrincipalId,
        AgentId agentId,
        string? cardId = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalPrincipalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId.Value);
        var binding = new PrincipalBinding(protocol, externalPrincipalId, agentId, cardId, NowMs(), metadata);
        lock (_gate)
        {
            _bindings[(protocol, externalPrincipalId)] = binding;
            PersistLocked();
        }
        return binding;
    }

    public AgentId? ResolveAgentId(ProtocolKind protocol, string externalPrincipalId)
    {
        if (string.IsNullOrWhiteSpace(externalPrincipalId))
            return null;
        lock (_gate)
            return _bindings.TryGetValue((protocol, externalPrincipalId), out var binding) ? binding.AgentId : null;
    }

    public IReadOnlyList<PrincipalBinding> GetBindingsForAgent(AgentId agentId)
    {
        lock (_gate)
            return [.. _bindings.Values.Where(binding => binding.AgentId == agentId).OrderBy(binding => binding.Protocol.ToString(), StringComparer.Ordinal)];
    }

    public FederationPeerRecord? GetPeer(string pubKey)
    {
        if (string.IsNullOrWhiteSpace(pubKey))
            return null;
        lock (_gate)
            return _peers.GetValueOrDefault(pubKey);
    }

    public IReadOnlyList<FederationPeerRecord> ListPeers()
    {
        lock (_gate)
            return [.. _peers.Values.OrderBy(peer => peer.PubKey, StringComparer.Ordinal)];
    }

    public IReadOnlyList<TrustEndorsement> ListEndorsements()
    {
        lock (_gate)
            return [.. _endorsements.Values];
    }

    public IReadOnlyList<TrustRevocation> ListRevocations()
    {
        lock (_gate)
            return [.. _revocations.Values];
    }

    public static byte[] CanonicalEndorsementBytes(string issuerPubKey, string subjectPubKey, string scope, long issuedAt, long expiresAt)
        => Encoding.UTF8.GetBytes($"endorse:{issuerPubKey}:{subjectPubKey}:{scope}:{issuedAt}:{expiresAt}");

    public static byte[] CanonicalRevocationBytes(string issuerPubKey, string targetPubKey, string reason)
        => Encoding.UTF8.GetBytes($"revoke:{issuerPubKey}:{targetPubKey}:{reason}");

    public void Dispose()
    {
    }

    private TrustAdmissionDecision EvaluateWotGraphLocked(
        string targetPubKey,
        IReadOnlySet<string>? rootAnchors,
        int maxHops,
        long now,
        TrustStage fallbackStage)
    {
        var seeds = new HashSet<string>(StringComparer.Ordinal);
        if (rootAnchors is not null)
        {
            foreach (var anchor in rootAnchors)
            {
                if (!IsRevokedLocked(anchor))
                    seeds.Add(anchor);
            }
        }
        foreach (var peer in _peers.Values)
        {
            if (peer.Stage == TrustStage.Trusted && !IsRevokedLocked(peer.PubKey))
                seeds.Add(peer.PubKey);
        }
        if (seeds.Count == 0)
            return new(false, fallbackStage, "No active trust anchors or trusted peers available.");

        var active = ActiveEndorsementsLocked(now);
        var queue = new Queue<(string Key, int Hops, string Anchor)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var seed in seeds)
        {
            queue.Enqueue((seed, 0, seed));
            visited.Add(seed);
        }

        while (queue.Count > 0)
        {
            var (current, hops, anchor) = queue.Dequeue();
            if (hops >= maxHops)
                continue;
            foreach (var endorsement in active)
            {
                if (endorsement.IssuerPubKey != current)
                    continue;
                if (IsRevokedLocked(endorsement.SubjectPubKey))
                    continue;
                if (endorsement.SubjectPubKey == targetPubKey)
                    return new(true, TrustStage.Trusted, $"Admitted via WoT endorsement path from '{anchor}'.", hops + 1, anchor);
                if (visited.Add(endorsement.SubjectPubKey))
                    queue.Enqueue((endorsement.SubjectPubKey, hops + 1, anchor));
            }
        }

        return new(false, fallbackStage, "Peer is not reachable in the active Web of Trust graph.");
    }

    private List<TrustEndorsement> ActiveEndorsementsLocked(long now)
        => [.. _endorsements.Values.Where(e =>
            (e.ExpiresAt <= 0 || e.ExpiresAt > now)
            && !IsRevokedLocked(e.IssuerPubKey)
            && !IsRevokedLocked(e.SubjectPubKey))];

    private bool IsRevokedLocked(string pubKey)
        => _revocations.Values.Any(revocation => revocation.TargetPubKey == pubKey);

    private static bool HasSigningKeyChanged(HybridSigningPublicKeyDto? existing, HybridSigningPublicKeyDto? incoming)
        => existing is not null
            && incoming is not null
            && (!string.Equals(existing.Ed25519PublicKeyBase64, incoming.Ed25519PublicKeyBase64, StringComparison.Ordinal)
                || !string.Equals(existing.MlDsaPublicKeyBase64, incoming.MlDsaPublicKeyBase64, StringComparison.Ordinal));

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private void LoadFromDisk()
    {
        if (!File.Exists(_storePath))
            return;
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(_storePath, createDirectory: false);
        var doc = OwnerOnlyAtomicFile.ReadJson(_storePath, FederationJsonContext.Default.FederationTrustDocument);
        if (doc is null)
            return;
        foreach (var peer in doc.Peers)
            _peers[peer.PubKey] = peer;
        foreach (var endorsement in doc.Endorsements)
            _endorsements[endorsement.EndorsementId] = endorsement;
        foreach (var revocation in doc.Revocations)
            _revocations[revocation.RevocationId] = revocation;
        foreach (var binding in doc.Bindings)
            _bindings[(binding.Protocol, binding.ExternalPrincipalId)] = binding;
    }

    private void PersistLocked()
    {
        var doc = new FederationTrustDocument(
            1,
            [.. _peers.Values.OrderBy(p => p.PubKey, StringComparer.Ordinal)],
            [.. _endorsements.Values.OrderBy(e => e.EndorsementId, StringComparer.Ordinal)],
            [.. _revocations.Values.OrderBy(r => r.RevocationId, StringComparer.Ordinal)],
            [.. _bindings.Values.OrderBy(b => b.ExternalPrincipalId, StringComparer.Ordinal)]);
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(_storePath);
        OwnerOnlyAtomicFile.WriteJson(_storePath, doc, FederationJsonContext.Default.FederationTrustDocument);
    }
}
