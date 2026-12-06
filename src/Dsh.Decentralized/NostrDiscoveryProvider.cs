using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Core;
using Dsh.Federation.Core;

namespace Dsh.Decentralized;

/** Discovers decentralized relay-published agent capability cards and WoT endorsements/revocations, discarding forged events before indexing and feeding verified trust edges into ProgressiveTrustEngine. */
public sealed class NostrDiscoveryProvider(
    NostrKeyPair localKeys,
    HybridSigningKeyPair localHybridSigning,
    HybridEncryptionKeyPair localHybridEncryption,
    NostrRelayClient relays,
    ProgressiveTrustEngine trustEngine,
    TimeProvider? clock = null) : IAgentDiscoveryProvider
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Name => "decentralized";

    public async Task<IReadOnlyList<RelayPublishResult>> PublishCardAsync(
        string cardId,
        string name,
        string description,
        string endpoint,
        IReadOnlyList<string> capabilities,
        AgentId? agentId = null,
        AgentBackendKind backendKind = AgentBackendKind.A2a,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cardId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);

        var unsignedPayload = new NostrAgentCardPayload(
            cardId,
            name,
            description,
            endpoint,
            capabilities,
            agentId?.Value,
            backendKind.ToString(),
            HybridSigningPublicKeyDto.FromKey(localHybridSigning.PublicKey),
            HybridEncryptionPublicKeyDto.FromKey(localHybridEncryption.PublicKey));
        var canonical = CanonicalCardBytes(unsignedPayload);
        var hybridSig = HybridPqCrypto.Sign(localHybridSigning, canonical);
        var signedPayload = unsignedPayload with { HybridSignature = HybridSignatureDto.FromSignature(hybridSig) };
        var content = JsonSerializer.Serialize(signedPayload, DecentralizedJsonContext.Default.NostrAgentCardPayload);

        var nowSec = _clock.GetUtcNow().ToUnixTimeSeconds();
        var ev = NostrEvent.CreateSigned(
            localKeys,
            nowSec,
            NostrKinds.AgentCard,
            [["d", cardId], ["t", "dsh-agent"]],
            content);
        if (agentId is { } id)
            trustEngine.BindPrincipal(ProtocolKind.Nostr, localKeys.Npub, id, cardId);
        return await relays.PublishAsync(ev, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelayPublishResult>> PublishEndorsementAsync(
        string subjectPubKeyOrNpub,
        string scope,
        int trustLevel = 1,
        long ttlSeconds = 86_400 * 30,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        var subjectHex = NostrCrypto.ResolveHexPubKey(subjectPubKeyOrNpub);
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAt = nowMs + Math.Max(1, ttlSeconds) * 1000;
        var endorsementId = $"end-{Guid.NewGuid():N}";
        var sigBytes = ProgressiveTrustEngine.CanonicalEndorsementBytes(localKeys.PublicKeyHex, subjectHex, scope, nowMs, expiresAt);
        var hybridSig = HybridPqCrypto.Sign(localHybridSigning, sigBytes);
        var hybridDto = HybridSignatureDto.FromSignature(hybridSig);

        var payload = new NostrWotEndorsementPayload(
            endorsementId,
            subjectHex,
            trustLevel,
            scope,
            nowMs,
            expiresAt,
            HybridSigningPublicKeyDto.FromKey(localHybridSigning.PublicKey),
            hybridDto,
            note);
        var content = JsonSerializer.Serialize(payload, DecentralizedJsonContext.Default.NostrWotEndorsementPayload);
        var ev = NostrEvent.CreateSigned(
            localKeys,
            nowMs / 1000,
            NostrKinds.WotEndorsement,
            [["p", subjectHex], ["d", endorsementId]],
            content);

        trustEngine.AddEndorsement(
            new TrustEndorsement(endorsementId, localKeys.PublicKeyHex, subjectHex, trustLevel, scope, nowMs, expiresAt, hybridDto, note),
            localHybridSigning.PublicKey);
        return await relays.PublishAsync(ev, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RelayPublishResult>> PublishRevocationAsync(
        string targetPubKeyOrNpub,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var targetHex = NostrCrypto.ResolveHexPubKey(targetPubKeyOrNpub);
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var revocationId = $"rev-{Guid.NewGuid():N}";
        var sigBytes = ProgressiveTrustEngine.CanonicalRevocationBytes(localKeys.PublicKeyHex, targetHex, reason);
        var hybridSig = HybridPqCrypto.Sign(localHybridSigning, sigBytes);
        var hybridDto = HybridSignatureDto.FromSignature(hybridSig);

        var payload = new NostrWotRevocationPayload(
            revocationId,
            targetHex,
            reason,
            nowMs,
            HybridSigningPublicKeyDto.FromKey(localHybridSigning.PublicKey),
            hybridDto);
        var content = JsonSerializer.Serialize(payload, DecentralizedJsonContext.Default.NostrWotRevocationPayload);
        var ev = NostrEvent.CreateSigned(
            localKeys,
            nowMs / 1000,
            NostrKinds.WotRevocation,
            [["p", targetHex], ["d", revocationId]],
            content);

        trustEngine.Revoke(targetHex, localKeys.PublicKeyHex, reason, hybridSig, localHybridSigning.PublicKey);
        return await relays.PublishAsync(ev, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var events = await relays.QueryAsync(
            new NostrFilter(Kinds: [NostrKinds.AgentCard, NostrKinds.WotEndorsement, NostrKinds.WotRevocation], Limit: 200),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var cards = new List<(NostrEvent Event, NostrAgentCardPayload Payload)>();
        foreach (var ev in events)
        {
            if (!ev.VerifySignature())
                continue;
            switch (ev.Kind)
            {
                case NostrKinds.WotRevocation:
                    TryApplyRevocation(ev);
                    break;
                case NostrKinds.WotEndorsement:
                    TryApplyEndorsement(ev);
                    break;
                case NostrKinds.AgentCard:
                    if (TryParseAndVerifyCard(ev) is { } cardPayload)
                        cards.Add((ev, cardPayload));
                    break;
            }
        }

        var discovered = new List<DiscoveredAgentCard>();
        foreach (var (ev, payload) in cards)
        {
            var signingKey = payload.HybridSigningKey?.ToKey();
            var encryptionKey = payload.HybridEncryptionKey?.ToKey();
            var agentId = !string.IsNullOrWhiteSpace(payload.AgentId) ? AgentId.Create(payload.AgentId) : (AgentId?)null;
            var peer = trustEngine.RegisterDiscovery(
                ev.PubKey,
                payload.CardId,
                payload.Name,
                agentId,
                payload.Capabilities,
                signingKey,
                encryptionKey);
            if (peer.Stage == TrustStage.Revoked)
                continue;

            var admission = trustEngine.EvaluateAdmission(ev.PubKey);
            if (admission.Stage == TrustStage.Revoked)
                continue;

            var npub = NostrCrypto.EncodeNpub(Convert.FromHexString(ev.PubKey));
            var backend = Enum.TryParse<AgentBackendKind>(payload.BackendKind, ignoreCase: true, out var parsedBackend)
                ? parsedBackend
                : AgentBackendKind.A2a;
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["nostrPubKey"] = ev.PubKey,
                ["nostrNpub"] = npub,
                ["trustStage"] = peer.Stage.ToString(),
                ["wotAdmitted"] = admission.Admitted.ToString(),
            };
            if (payload.HybridEncryptionKey is not null)
            {
                metadata["hybridEncryptionKey"] = JsonSerializer.Serialize(
                    payload.HybridEncryptionKey,
                    DecentralizedJsonContext.Default.HybridEncryptionPublicKeyDto);
            }
            if (agentId is { } resolvedAgentId)
                trustEngine.BindPrincipal(ProtocolKind.Nostr, npub, resolvedAgentId, payload.CardId);

            discovered.Add(new DiscoveredAgentCard(
                payload.CardId,
                payload.Name,
                payload.Description,
                backend,
                payload.Endpoint,
                payload.Capabilities,
                npub,
                ev.PubKey,
                agentId,
                Name,
                ev.CreatedAt * 1000,
                metadata));
        }

        return discovered;
    }

    private NostrAgentCardPayload? TryParseAndVerifyCard(NostrEvent ev)
    {
        NostrAgentCardPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(ev.Content, DecentralizedJsonContext.Default.NostrAgentCardPayload);
        }
        catch (JsonException)
        {
            return null;
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.CardId) || string.IsNullOrWhiteSpace(payload.Name) || string.IsNullOrWhiteSpace(payload.Endpoint))
            return null;

        try
        {
            _ = payload.HybridEncryptionKey?.ToKey();
            if (payload.HybridSignature is not null || payload.HybridSigningKey is not null)
            {
                if (payload.HybridSignature is null || payload.HybridSigningKey is null)
                    return null;
                var unsigned = payload with { HybridSignature = null };
                if (!HybridPqCrypto.Verify(payload.HybridSigningKey.ToKey(), CanonicalCardBytes(unsigned), payload.HybridSignature.ToSignature()))
                    return null;
            }
        }
        catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException)
        {
            return null;
        }
        return payload;
    }

    private void TryApplyEndorsement(NostrEvent ev)
    {
        NostrWotEndorsementPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(ev.Content, DecentralizedJsonContext.Default.NostrWotEndorsementPayload);
        }
        catch (JsonException)
        {
            return;
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.SubjectPubKey))
            return;
        if ((payload.HybridSignature is not null) != (payload.IssuerHybridKey is not null))
            return;

        HybridSigningPublicKey? issuerKey = null;
        if (payload.IssuerHybridKey is not null)
        {
            var knownKey = trustEngine.GetPeer(ev.PubKey)?.SigningPublicKey;
            if (knownKey is not null && !SigningKeysMatch(knownKey, payload.IssuerHybridKey))
                return;
            try
            {
                issuerKey = payload.IssuerHybridKey.ToKey();
            }
            catch (Exception error) when (error is FormatException or ArgumentException)
            {
                return;
            }
        }

        string subjectHex;
        try
        {
            subjectHex = NostrCrypto.ResolveHexPubKey(payload.SubjectPubKey);
        }
        catch (FormatException)
        {
            return;
        }

        var endorsement = new TrustEndorsement(
            payload.EndorsementId,
            ev.PubKey,
            subjectHex,
            payload.TrustLevel,
            payload.Scope,
            payload.IssuedAt,
            payload.ExpiresAt,
            payload.HybridSignature,
            payload.Note);
        trustEngine.AddEndorsement(endorsement, issuerKey);
    }

    private void TryApplyRevocation(NostrEvent ev)
    {
        NostrWotRevocationPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(ev.Content, DecentralizedJsonContext.Default.NostrWotRevocationPayload);
        }
        catch (JsonException)
        {
            return;
        }
        if (payload is null || string.IsNullOrWhiteSpace(payload.TargetPubKey) || string.IsNullOrWhiteSpace(payload.Reason))
            return;
        if ((payload.HybridSignature is not null) != (payload.IssuerHybridKey is not null))
            return;

        string targetHex;
        try
        {
            targetHex = NostrCrypto.ResolveHexPubKey(payload.TargetPubKey);
        }
        catch (FormatException)
        {
            return;
        }

        var authorizedIssuer = string.Equals(ev.PubKey, targetHex, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ev.PubKey, localKeys.PublicKeyHex, StringComparison.OrdinalIgnoreCase)
            || trustEngine.EvaluateAdmission(ev.PubKey).Admitted;
        if (!authorizedIssuer)
            return;

        try
        {
            HybridSigningPublicKey? issuerKey = null;
            if (payload.IssuerHybridKey is not null)
            {
                var knownKey = trustEngine.GetPeer(ev.PubKey)?.SigningPublicKey;
                if (knownKey is not null && !SigningKeysMatch(knownKey, payload.IssuerHybridKey))
                    return;
                issuerKey = payload.IssuerHybridKey.ToKey();
            }
            var signature = payload.HybridSignature?.ToSignature();
            trustEngine.Revoke(targetHex, ev.PubKey, payload.Reason, signature, issuerKey);
        }
        catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException)
        {
            // Ignore malformed or invalidly signed revocations from untrusted relay payloads.
        }
    }

    private static bool SigningKeysMatch(HybridSigningPublicKeyDto a, HybridSigningPublicKeyDto b)
        => string.Equals(a.Ed25519PublicKeyBase64, b.Ed25519PublicKeyBase64, StringComparison.Ordinal)
            && string.Equals(a.MlDsaPublicKeyBase64, b.MlDsaPublicKeyBase64, StringComparison.Ordinal);

    private static byte[] CanonicalCardBytes(NostrAgentCardPayload payload)
    {
        using var stream = new MemoryStream();
        WriteField(stream, "dsh-nostr-card-v1");
        WriteField(stream, payload.CardId);
        WriteField(stream, payload.Name);
        WriteField(stream, payload.Description);
        WriteField(stream, payload.Endpoint);
        WriteField(stream, payload.AgentId ?? string.Empty);
        WriteField(stream, payload.BackendKind ?? string.Empty);
        WriteField(stream, payload.HybridSigningKey?.Ed25519PublicKeyBase64 ?? string.Empty);
        WriteField(stream, payload.HybridSigningKey?.MlDsaPublicKeyBase64 ?? string.Empty);
        WriteField(stream, payload.HybridEncryptionKey?.X25519PublicKeyBase64 ?? string.Empty);
        WriteField(stream, payload.HybridEncryptionKey?.MlKemPublicKeyBase64 ?? string.Empty);
        var caps = payload.Capabilities ?? [];
        WriteInt32(stream, caps.Count);
        foreach (var cap in caps)
            WriteField(stream, cap);
        return stream.ToArray();
    }

    private static void WriteField(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        stream.Write(buf);
    }
}
