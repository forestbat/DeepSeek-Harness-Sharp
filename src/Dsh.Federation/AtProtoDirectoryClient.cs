using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Runtime;

namespace Dsh.Federation;

/** XRPC directory client, discovery provider, and channel adapter for ATProto agent cards, org contracts, task RFPs, and third-party labeler verdicts. */
public sealed class AtProtoDirectoryClient(
    FederationOptions options,
    HttpClient httpClient,
    DidWebResolver didResolver,
    ProgressiveTrustEngine trustEngine,
    HybridSigningKeyPair? localSigningKey = null,
    HarnessHome? home = null)
{
    public async Task<XrpcRecordRef> PublishAgentCardAsync(
        string pdsBaseUrl,
        string repoDid,
        AgentCardRecord card,
        string? rkey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdsBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoDid);
        ArgumentNullException.ThrowIfNull(card);

        OutboundPrivacyGuard.ValidateFields([card.CardId, card.Name, card.Description, card.Endpoint, card.AgentId, .. card.Capabilities], home);

        var signedCard = card;
        if (localSigningKey is not null && signedCard.HybridSignature is null)
        {
            var withKey = signedCard with
            {
                HybridSigningKey = signedCard.HybridSigningKey ?? HybridSigningPublicKeyDto.FromKey(localSigningKey.PublicKey),
            };
            var canonical = CanonicalCardBytes(withKey with { HybridSignature = null });
            var sig = HybridPqCrypto.Sign(localSigningKey, canonical);
            signedCard = withKey with
            {
                HybridSignature = HybridSignatureDto.FromSignature(sig),
            };
        }

        var endpoint = didResolver.ValidateEndpointUrl($"{pdsBaseUrl.TrimEnd('/')}/xrpc/com.atproto.repo.createRecord");
        var requestBody = new XrpcCreateRecordRequest<AgentCardRecord>(repoDid, AgentLexicons.AgentCardCollection, rkey ?? signedCard.CardId, signedCard);
        var json = JsonSerializer.Serialize(requestBody, FederationPluginJsonContext.Default.XrpcCreateRecordRequestAgentCardRecord);
        return await PostXrpcRecordRefAsync(endpoint, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task<XrpcRecordRef> PublishTaskRfpAsync(
        string pdsBaseUrl,
        string repoDid,
        TaskRfpRecord rfp,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdsBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoDid);
        ArgumentNullException.ThrowIfNull(rfp);

        OutboundPrivacyGuard.ValidateFields([rfp.RfpId, rfp.IssuerDid, rfp.TaskTitle, rfp.TargetAgentId, rfp.PayloadJson, .. rfp.RequiredCapabilities], home);

        var endpoint = didResolver.ValidateEndpointUrl($"{pdsBaseUrl.TrimEnd('/')}/xrpc/com.atproto.repo.createRecord");
        var requestBody = new XrpcCreateRecordRequest<TaskRfpRecord>(repoDid, AgentLexicons.TaskRfpCollection, rfp.RfpId, rfp);
        var json = JsonSerializer.Serialize(requestBody, FederationPluginJsonContext.Default.XrpcCreateRecordRequestTaskRfpRecord);
        return await PostXrpcRecordRefAsync(endpoint, json, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<XrpcListRecordsItem>> ListRecordsAsync(
        string pdsBaseUrl,
        string repoDid,
        string collection,
        CancellationToken cancellationToken = default)
    {
        var uri = didResolver.ValidateEndpointUrl($"{pdsBaseUrl.TrimEnd('/')}/xrpc/com.atproto.repo.listRecords?repo={Uri.EscapeDataString(repoDid)}&collection={Uri.EscapeDataString(collection)}");
        using var response = await httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize(json, FederationPluginJsonContext.Default.XrpcListRecordsResponse);
        return parsed?.Records ?? [];
    }

    public async Task<IReadOnlyList<AtProtoLabel>> QueryAndApplyLabelsAsync(
        string labelerBaseUrl,
        IEnumerable<string>? uriPatterns = null,
        CancellationToken cancellationToken = default)
    {
        var patterns = uriPatterns?.ToList() ?? [];
        var query = patterns.Count == 0
            ? "uriPatterns=*"
            : string.Join("&", patterns.Select(p => $"uriPatterns={Uri.EscapeDataString(p)}"));
        var uri = didResolver.ValidateEndpointUrl($"{labelerBaseUrl.TrimEnd('/')}/xrpc/com.atproto.label.queryLabels?{query}");
        using var response = await httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize(json, FederationPluginJsonContext.Default.XrpcQueryLabelsResponse);
        var labels = parsed?.Labels ?? [];

        foreach (var label in labels)
            ApplyLabelToTrust(label);
        return labels;
    }

    public void ApplyLabelToTrust(AtProtoLabel label)
    {
        if (label is null || label.Neg)
            return;
        if (!string.IsNullOrWhiteSpace(label.Exp)
            && DateTimeOffset.TryParse(label.Exp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiresAt)
            && expiresAt <= DateTimeOffset.UtcNow)
        {
            return;
        }

        var targetKey = ExtractSubjectKey(label.Uri);
        if (string.IsNullOrWhiteSpace(targetKey))
            return;

        if (label.Val is "!suspend" or "!takedown" or "revoked" or "malicious")
        {
            trustEngine.Revoke(targetKey, label.Src, $"ATProto labeler '{label.Src}' applied '{label.Val}'.");
            return;
        }
        if (label.Val is "verified-org" or "verified-verifier" or "trusted-agent")
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            trustEngine.AddEndorsement(new TrustEndorsement(
                $"lbl-{label.Src}-{targetKey}-{label.Val}",
                label.Src,
                targetKey,
                1,
                label.Val,
                now,
                now + 86_400_000L * 30));
        }
    }

    public async Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverDirectoryAsync(
        IEnumerable<string>? seedDidsOrEndpoints = null,
        CancellationToken cancellationToken = default)
    {
        foreach (var labeler in options.LabelerEndpoints)
        {
            if (!string.IsNullOrWhiteSpace(labeler))
                await QueryAndApplyLabelsAsync(labeler, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.PdsEndpoint))
            targets.Add(options.PdsEndpoint);
        targets.AddRange(options.DirectoryEndpoints);
        if (seedDidsOrEndpoints is not null)
            targets.AddRange(seedDidsOrEndpoints);

        var cards = new List<DiscoveredAgentCard>();
        foreach (var target in targets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (target.StartsWith("did:", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = await didResolver.ResolveDidAsync(target, cancellationToken).ConfigureAwait(false);
                if (resolved.AgentCard is { } wellKnown)
                    TryAddDiscoveredCard(cards, wellKnown.Did ?? resolved.Did, wellKnown.CardId, wellKnown.Name, wellKnown.Description, wellKnown.Endpoint, wellKnown.Capabilities, wellKnown.AgentId, wellKnown.HybridSigningKey, wellKnown.HybridEncryptionKey, null, 0);
                if (!string.IsNullOrWhiteSpace(resolved.PdsEndpoint))
                    await FetchCardsFromPdsAsync(resolved.PdsEndpoint, resolved.Did, cards, cancellationToken).ConfigureAwait(false);
            }
            else if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
            {
                if (!string.IsNullOrWhiteSpace(options.Did))
                    await FetchCardsFromPdsAsync(uri.AbsoluteUri, options.Did, cards, cancellationToken).ConfigureAwait(false);
                else if (await didResolver.TryFetchWellKnownAgentAsync(uri, cancellationToken).ConfigureAwait(false) is { } wellKnown)
                    TryAddDiscoveredCard(cards, wellKnown.Did ?? uri.Host, wellKnown.CardId, wellKnown.Name, wellKnown.Description, wellKnown.Endpoint, wellKnown.Capabilities, wellKnown.AgentId, wellKnown.HybridSigningKey, wellKnown.HybridEncryptionKey, null, 0);
            }
        }
        return cards;
    }

    private async Task FetchCardsFromPdsAsync(string pdsUrl, string repoDid, List<DiscoveredAgentCard> cards, CancellationToken ct)
    {
        IReadOnlyList<XrpcListRecordsItem> records;
        try
        {
            records = await ListRecordsAsync(pdsUrl, repoDid, AgentLexicons.AgentCardCollection, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return;
        }

        foreach (var item in records)
        {
            var card = item.Value.Deserialize(FederationPluginJsonContext.Default.AgentCardRecord);
            if (card is null)
                continue;
            TryAddDiscoveredCard(
                cards,
                repoDid,
                card.CardId,
                card.Name,
                card.Description,
                card.Endpoint,
                card.Capabilities,
                card.AgentId,
                card.HybridSigningKey,
                card.HybridEncryptionKey,
                card.HybridSignature,
                card.CreatedAt,
                card);
        }
    }

    private void TryAddDiscoveredCard(
        List<DiscoveredAgentCard> cards,
        string principalDid,
        string cardId,
        string name,
        string description,
        string endpoint,
        IReadOnlyList<string>? capabilities,
        string? agentIdRaw,
        HybridSigningPublicKeyDto? signingKeyDto,
        HybridEncryptionPublicKeyDto? encryptionKeyDto,
        HybridSignatureDto? signatureDto,
        long createdAt,
        AgentCardRecord? rawRecord = null)
    {
        var safeCapabilities = capabilities ?? [];
        HybridSigningPublicKey? signingKey;
        HybridEncryptionPublicKey? encryptionKey;
        try
        {
            if (rawRecord is not null && (signatureDto is not null || signingKeyDto is not null))
            {
                if (signatureDto is null || signingKeyDto is null)
                    return;
                var unsigned = rawRecord with { HybridSignature = null };
                if (!HybridPqCrypto.Verify(signingKeyDto.ToKey(), CanonicalCardBytes(unsigned), signatureDto.ToSignature()))
                    return;
            }
            signingKey = signingKeyDto?.ToKey();
            encryptionKey = encryptionKeyDto?.ToKey();
        }
        catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException)
        {
            return;
        }

        var agentId = !string.IsNullOrWhiteSpace(agentIdRaw) ? AgentId.Create(agentIdRaw) : (AgentId?)null;
        var peer = trustEngine.RegisterDiscovery(
            principalDid,
            cardId,
            name,
            agentId,
            safeCapabilities,
            signingKey,
            encryptionKey);
        if (peer.Stage == TrustStage.Revoked)
            return;

        if (agentId is { } resolvedAgent)
        {
            var protocol = principalDid.StartsWith("did:plc:", StringComparison.OrdinalIgnoreCase) ? ProtocolKind.DidPlc : ProtocolKind.DidWeb;
            trustEngine.BindPrincipal(protocol, principalDid, resolvedAgent, cardId);
        }

        var backend = rawRecord is not null && Enum.TryParse<AgentBackendKind>(rawRecord.BackendKind, ignoreCase: true, out var parsed)
            ? parsed
            : AgentBackendKind.A2a;
        cards.Add(new DiscoveredAgentCard(
            cardId,
            name,
            description,
            backend,
            endpoint,
            safeCapabilities,
            principalDid,
            signingKeyDto?.Ed25519PublicKeyBase64,
            agentId,
            "federation",
            createdAt));
    }

    private async Task<XrpcRecordRef> PostXrpcRecordRefAsync(Uri endpoint, string json, CancellationToken cancellationToken)
    {
        using var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await httpClient.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, FederationPluginJsonContext.Default.XrpcRecordRef)
            ?? throw new InvalidDataException("Empty XRPC record reference response.");
    }

    private static string ExtractSubjectKey(string uri)
    {
        if (uri.StartsWith("at://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = uri["at://".Length..];
            var slash = rest.IndexOf('/');
            return slash > 0 ? rest[..slash] : rest;
        }
        return uri;
    }

    private static byte[] CanonicalCardBytes(AgentCardRecord card)
    {
        using var stream = new MemoryStream();
        WriteField(stream, "dsh-atproto-card-v1");
        WriteField(stream, card.Type);
        WriteField(stream, card.CardId);
        WriteField(stream, card.Name);
        WriteField(stream, card.Description);
        WriteField(stream, card.Endpoint);
        WriteField(stream, card.AgentId ?? string.Empty);
        WriteField(stream, card.BackendKind ?? string.Empty);
        WriteField(stream, card.HybridSigningKey?.Ed25519PublicKeyBase64 ?? string.Empty);
        WriteField(stream, card.HybridSigningKey?.MlDsaPublicKeyBase64 ?? string.Empty);
        WriteField(stream, card.HybridEncryptionKey?.X25519PublicKeyBase64 ?? string.Empty);
        WriteField(stream, card.HybridEncryptionKey?.MlKemPublicKeyBase64 ?? string.Empty);
        var caps = card.Capabilities ?? [];
        WriteInt32(stream, caps.Count);
        foreach (var cap in caps)
            WriteField(stream, cap);
        Span<byte> tsBuf = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(tsBuf, card.CreatedAt);
        stream.Write(tsBuf);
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

public sealed class AtProtoDiscoveryProvider(AtProtoDirectoryClient directory) : IAgentDiscoveryProvider
{
    public string Name => "federation";

    public Task<IReadOnlyList<DiscoveredAgentCard>> DiscoverAsync(CancellationToken cancellationToken = default)
        => directory.DiscoverDirectoryAsync(cancellationToken: cancellationToken);
}

public sealed class AtProtoChannelAdapter(
    Context ctx,
    FederationOptions options,
    AtProtoDirectoryClient directory,
    ProgressiveTrustEngine trustEngine) : IExternalChannelAdapter
{
    public string AdapterKind => "federation";

    public async Task SendAsync(ChannelBinding binding, ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(message);

        var pds = binding.OutboundUrl ?? options.PdsEndpoint
            ?? throw new InvalidOperationException("No PDS or outbound endpoint configured for federated channel send.");
        var issuerDid = options.Did ?? binding.ChannelKey;
        var rfp = new TaskRfpRecord(
            AgentLexicons.TaskRfpCollection,
            $"rfp-{Guid.NewGuid():N}",
            issuerDid,
            message.ThreadId ?? "federated-task",
            [],
            10_000,
            1.0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 600_000,
            binding.TargetAgentId.Value,
            message.Body);
        await directory.PublishTaskRfpAsync(pds, issuerDid, rfp, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentDeliveryResult?> DispatchInboundRecordAsync(
        string senderDid,
        string recordCid,
        string body,
        AgentId? targetAgentId = null,
        long timestampMs = 0,
        CancellationToken cancellationToken = default)
    {
        var effectiveTs = timestampMs > 0 ? timestampMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var check = trustEngine.CheckInbound(senderDid, recordCid, effectiveTs);
        if (!check.Accepted)
        {
            return new AgentDeliveryResult(
                recordCid,
                AgentDeliveryStatus.Rejected,
                targetAgentId ?? AgentId.Create("unassigned"),
                Reason: check.RejectionReason);
        }

        var router = ctx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, false);
        if (router is not null)
        {
            var binding = router.ListBindings().FirstOrDefault(b =>
                b.Enabled
                && string.Equals(b.AdapterKind, AdapterKind, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(b.ChannelKey, senderDid, StringComparison.OrdinalIgnoreCase) || b.ChannelKey == "*"));
            if (binding is not null)
            {
                var inbound = new ChannelInboundMessage(
                    binding.BindingId,
                    AdapterKind,
                    senderDid,
                    recordCid,
                    senderDid,
                    senderDid,
                    body,
                    effectiveTs,
                    EventType: "atproto-record");
                return await router.DispatchInboundAsync(inbound, cancellationToken).ConfigureAwait(false);
            }
        }

        var resolvedAgent = targetAgentId
            ?? trustEngine.ResolveAgentId(ProtocolKind.DidWeb, senderDid)
            ?? trustEngine.ResolveAgentId(ProtocolKind.DidPlc, senderDid)
            ?? (!string.IsNullOrWhiteSpace(options.DefaultAgentId) ? AgentId.Create(options.DefaultAgentId) : (AgentId?)null);
        if (resolvedAgent is null)
            return null;

        var bus = ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return null;

        var envelope = AgentEnvelopeFactory.Create(
            resolvedAgent.Value,
            new MessagePrincipal(PrincipalKind.ExternalChannel, senderDid, senderDid, ChannelId: $"atproto:{senderDid}"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task,
            body,
            idempotencyKey: $"atproto:{recordCid}",
            createdAt: effectiveTs,
            envelopePrefix: "atproto",
            downgradeControl: true);
        return await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
    }
}
