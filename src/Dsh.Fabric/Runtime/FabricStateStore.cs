using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Transport;

namespace Dsh.Fabric.Runtime;

internal sealed class FabricApiException(string error, string? remediation = null) : Exception(error)
{
    public string ErrorCode { get; } = error;
    public string? Remediation { get; } = remediation;
}

/** Thread-safe persistent and ephemeral state store for an Fabric Runtime instance. */
internal sealed class FabricStateStore
{
    private const int MaxIdempotencyEntries = 2048;
    private const int MaxControlRounds = 64;
    private const int MaxInvitations = 256;
    private const int MaxKnownPeers = 512;

    private readonly string _stateFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, FabricSpaceRecord> _spaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FabricInvitationRecord> _invitations = new(StringComparer.Ordinal);
    private readonly List<FabricExposureRecord> _exposures = [];
    private readonly Dictionary<string, FabricAgentDefinition> _agents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FabricHostedServiceDefinition> _services = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _knownPeers = new(StringComparer.Ordinal);
    private readonly Queue<string> _knownPeerOrder = new();
    private readonly Dictionary<string, FabricIdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private readonly Queue<string> _idempotencyOrder = new();
    private readonly List<FabricControlRoundRecord> _controlRounds = [];
    private readonly Dictionary<string, string> _connections = new(StringComparer.Ordinal);

    private ulong _revision = 1;
    private string? _publicRelayUrl;
    private ulong _echoSuccesses;
    private ulong _echoFailures;

    private FabricStateStore(string stateDirectory, FabricIdentity identity)
    {
        StateDirectory = Path.GetFullPath(stateDirectory);
        Identity = identity;
        _stateFilePath = Path.Combine(StateDirectory, "state.json");
        RuntimeBootId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    }

    public string StateDirectory { get; }
    public FabricIdentity Identity { get; }
    public string RuntimeBootId { get; }
    public bool HasPublicRelayConfigured => _publicRelayUrl is not null;
    internal FabricStartupDiagnostics? TransportDiagnostics { get; set; }

    public JsonObject BuildTransportJson()
    {
        var diag = TransportDiagnostics;
        var selection = diag is null ? FabricTransportSelector.SelectProvider() : default;
        var mode = diag?.Mode ?? selection.Mode;
        var directAvailable = diag?.DirectAvailable ?? selection.DirectAvailable;
        var irohAvailable = diag?.IrohAvailable ?? selection.IrohAvailable;
        var addresses = diag?.ListenAddresses ?? [];
        return new JsonObject
        {
            ["mode"] = mode,
            ["direct_available"] = directAvailable,
            ["iroh_available"] = irohAvailable,
            ["listen_addresses"] = new JsonArray([.. addresses.Select(addr => (JsonNode)JsonValue.Create(addr)!)]),
        };
    }

    public event Action? AuthorizationChanged;

    public static FabricStateStore Load(string stateDirectory, FabricIdentity identity)
    {
        Directory.CreateDirectory(stateDirectory);
        var store = new FabricStateStore(stateDirectory, identity);
        store.LoadFromDisk();
        return store;
    }

    public async Task<(ulong Revision, string BootId)> GetStampAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return (_revision, RuntimeBootId); }
        finally { _gate.Release(); }
    }

    public async Task<(ulong Revision, JsonObject Snapshot)> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var spacesArray = new JsonArray([.. _spaces.Values
                .Where(space => IsLocalMemberActive(space))
                .OrderBy(space => space.SpaceId, StringComparer.Ordinal)
                .Select(space => (JsonNode)space.ToSummaryJson())]);

            var peers = _spaces.Values
                .Where(space => IsLocalMemberActive(space))
                .SelectMany(space => space.Members.Values)
                .Where(member => !member.Revoked && member.EndpointId != Identity.EndpointId)
                .Select(member => member.EndpointId)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();

            var connectionsArray = new JsonArray([.. _connections
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => (JsonNode)new JsonObject
                {
                    ["endpoint_id"] = entry.Key,
                    ["state"] = "connected",
                    ["path"] = entry.Value,
                })]);

            var relayFallbacks = _publicRelayUrl is null
                ? new JsonArray()
                : new JsonArray(JsonValue.Create(_publicRelayUrl));

            var roundsArray = new JsonArray([.. _controlRounds.Select(round => (JsonNode)new JsonObject
            {
                ["timestamp_ms"] = round.TimestampMs,
                ["peer_count"] = round.PeerCount,
                ["peer_endpoint_id"] = round.PeerEndpointId,
                ["outcome"] = round.Outcome,
                ["detail"] = round.Detail,
            })]);

            var snapshot = new JsonObject
            {
                ["revision"] = _revision,
                ["endpoint"] = new JsonObject
                {
                    ["endpoint_id"] = Identity.EndpointId,
                    ["runtime_version"] = FabricProtocolConstants.RuntimeVersion,
                    ["online"] = true,
                },
                ["transport"] = BuildTransportJson(),
                ["spaces"] = spacesArray,
                ["control_sync"] = new JsonObject
                {
                    ["peer_endpoint_ids"] = new JsonArray([.. peers.Select(p => (JsonNode)JsonValue.Create(p)!)]),
                },
                ["connections"] = connectionsArray,
                ["private_relay_candidates"] = new JsonArray(),
                ["public_relay_fallbacks"] = relayFallbacks,
                ["control_rounds"] = roundsArray,
                ["observed_relay_state"] = new JsonObject
                {
                    ["private_relay_provider_running"] = false,
                    ["public_relay_connected"] = _publicRelayUrl is not null,
                },
                ["reachability"] = new JsonObject
                {
                    ["state"] = "Ready",
                    ["direct"] = true,
                    ["relayed"] = _publicRelayUrl is not null,
                },
                ["recent_echo_summary"] = new JsonObject
                {
                    ["successes"] = _echoSuccesses,
                    ["failures"] = _echoFailures,
                },
            };
            return (_revision, snapshot);
        }
        finally { _gate.Release(); }
    }

    public async Task<(ulong Revision, string ResultType, JsonNode? Payload)> ExecuteMutationAsync(
        string operation,
        string requestId,
        JsonObject request,
        Func<(string ResultType, JsonNode? Payload, bool NotifyAuth)> action,
        CancellationToken cancellationToken)
    {
        var digest = ComputeRequestDigest(operation, request);
        var notify = false;
        ulong revision;
        string resultType;
        JsonNode? payload;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var key = $"{operation}:{requestId}";
            if (_idempotency.TryGetValue(key, out var existing))
            {
                if (!string.Equals(existing.DigestHex, digest, StringComparison.Ordinal))
                    throw new FabricApiException("conflict", "A different payload already used this request_id.");
                return (_revision, existing.ResultType, existing.Payload?.DeepClone());
            }

            (resultType, payload, notify) = action();
            _revision++;
            revision = _revision;
            RecordIdempotencyLocked(key, digest, resultType, payload);
            SaveToDiskLocked();
        }
        finally { _gate.Release(); }

        if (notify)
            AuthorizationChanged?.Invoke();
        return (revision, resultType, payload);
    }

    public async Task<(ulong Revision, TResult Value)> ReadAsync<TResult>(
        Func<TResult> reader,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return (_revision, reader()); }
        finally { _gate.Release(); }
    }

    public async Task MutateWithoutBumpAsync(Action mutator, CancellationToken cancellationToken)
    {
        var notify = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            mutator();
            notify = true;
        }
        finally { _gate.Release(); }

        if (notify)
            AuthorizationChanged?.Invoke();
    }

    public JsonNode? SpaceCreateLocked(string name)
    {
        var entropy = RandomNumberGenerator.GetBytes(32);
        var spaceId = HashHex([.. Encoding.UTF8.GetBytes(Identity.EndpointId), .. Encoding.UTF8.GetBytes(name), .. entropy]);
        var chainHash = HashHex(Encoding.UTF8.GetBytes($"create:{spaceId}:{Identity.EndpointId}:{name}"));
        var space = new FabricSpaceRecord
        {
            SpaceId = spaceId,
            Name = name,
            OwnerEndpointId = Identity.EndpointId,
            Generation = 1,
            PrevChainHash = string.Empty,
            ChainHash = chainHash,
            RevokedCount = 0,
            Members = new Dictionary<string, FabricMemberRecord>(StringComparer.Ordinal)
            {
                [Identity.EndpointId] = new()
                {
                    EndpointId = Identity.EndpointId,
                    FilesRead = true,
                    FilesWrite = true,
                    Exec = true,
                    Shell = true,
                    Proxy = true,
                    Process = true,
                    Agent = true,
                    Service = true,
                    Revoked = false,
                },
            },
        };
        SignSpaceLocked(space);
        _spaces[spaceId] = space;
        return space.ToSummaryJson();
    }

    public JsonArray SpaceListLocked()
        => new([.. _spaces.Values
            .Where(IsLocalMemberActive)
            .OrderBy(space => space.SpaceId, StringComparer.Ordinal)
            .Select(space => (JsonNode)space.ToSummaryJson())]);

    public FabricSpaceRecord RequireActiveSpaceLocked(string spaceId)
    {
        if (!_spaces.TryGetValue(spaceId, out var space) || !IsLocalMemberActive(space))
            throw new FabricApiException("not_found", $"Space '{spaceId}' was not found.");
        return space;
    }

    public string CreateInvitationTokenLocked(string spaceId, long ttlMs, string issuerTicket)
    {
        var space = RequireActiveSpaceLocked(spaceId);
        if (!string.Equals(space.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Only the Space owner can issue invitations.");

        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var expiresAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ttlMs;
        var claims = new JsonObject
        {
            ["v"] = 1,
            ["space_id"] = space.SpaceId,
            ["space_name"] = space.Name,
            ["issuer_endpoint_id"] = Identity.EndpointId,
            ["issuer_addr"] = issuerTicket,
            ["nonce"] = nonce,
            ["expires_at_ms"] = expiresAtMs,
        };
        var payloadBytes = Encoding.UTF8.GetBytes(claims.ToJsonString());
        var sig = Identity.Sign(payloadBytes);
        PruneAndBoundInvitationsLocked();
        _invitations[nonce] = new FabricInvitationRecord
        {
            Nonce = nonce,
            SpaceId = space.SpaceId,
            ExpiresAtMs = expiresAtMs,
        };
        return $"{FabricProtocolConstants.InvitationPrefix}{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(sig)}";
    }

    public static JsonObject ParseAndVerifyInvitation(string token)
    {
        if (!token.StartsWith(FabricProtocolConstants.InvitationPrefix, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Invalid invitation format.");

        var body = token[FabricProtocolConstants.InvitationPrefix.Length..];
        var dot = body.IndexOf('.');
        if (dot <= 0 || dot >= body.Length - 1)
            throw new FabricApiException("unauthorized", "Malformed invitation payload.");

        byte[] payloadBytes;
        byte[] sig;
        try
        {
            payloadBytes = Base64UrlDecode(body[..dot]);
            sig = Base64UrlDecode(body[(dot + 1)..]);
        }
        catch (FormatException)
        {
            throw new FabricApiException("unauthorized", "Malformed invitation encoding.");
        }

        JsonObject claims;
        try
        {
            claims = JsonNode.Parse(payloadBytes) as JsonObject
                ?? throw new FabricApiException("unauthorized", "Malformed invitation claims.");
        }
        catch (JsonException)
        {
            throw new FabricApiException("unauthorized", "Malformed invitation JSON.");
        }

        var issuerId = claims["issuer_endpoint_id"]?.GetValue<string>() ?? string.Empty;
        if (!FabricIdentity.Verify(issuerId, payloadBytes, sig))
            throw new FabricApiException("unauthorized", "Invitation signature verification failed.");

        var expiresAtMs = claims["expires_at_ms"]?.GetValue<long>() ?? 0;
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > expiresAtMs)
            throw new FabricApiException("unauthorized", "Invitation has expired.");

        return claims;
    }

    public async Task<JsonObject> RedeemInvitationOnIssuerAsync(
        string callerEndpointId,
        string callerAddr,
        string token,
        CancellationToken cancellationToken)
    {
        var claims = ParseAndVerifyInvitation(token);
        var issuerId = claims["issuer_endpoint_id"]?.GetValue<string>() ?? string.Empty;
        if (!string.Equals(issuerId, Identity.EndpointId, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Invitation is not valid for this endpoint.");

        var nonce = claims["nonce"]?.GetValue<string>() ?? string.Empty;
        var spaceId = claims["space_id"]?.GetValue<string>() ?? string.Empty;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_invitations.TryGetValue(nonce, out var record) || record.SpaceId != spaceId)
                throw new FabricApiException("unauthorized", "Invitation nonce is unknown.");
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > record.ExpiresAtMs)
                throw new FabricApiException("unauthorized", "Invitation has expired.");
            if (record.RedeemedByEndpointId is not null)
                throw new FabricApiException("unauthorized", "Invitation has already been redeemed.");
            if (!_spaces.TryGetValue(spaceId, out var space))
                throw new FabricApiException("not_found", "Target Space no longer exists.");

            record.RedeemedByEndpointId = callerEndpointId;
            if (!space.Members.TryGetValue(callerEndpointId, out var member))
            {
                member = new FabricMemberRecord { EndpointId = callerEndpointId };
                space.Members[callerEndpointId] = member;
            }
            member.Revoked = false;
            space.PrevChainHash = space.ChainHash;
            space.Generation++;
            space.ChainHash = ComputeEnrollChainHash(space.PrevChainHash, callerEndpointId, space.Generation);
            SignSpaceLocked(space);
            RememberKnownPeerLocked(callerEndpointId, callerAddr);
            _revision++;
            SaveToDiskLocked();
            return space.ToPersistedJson();
        }
        finally { _gate.Release(); }
    }

    public async Task ApplySpaceFromPeerAsync(
        string peerEndpointId,
        string? peerAddr,
        JsonObject spaceObj,
        CancellationToken cancellationToken,
        string? expectedSpaceId = null)
    {
        var incoming = FabricSpaceRecord.FromJson(spaceObj);
        if (expectedSpaceId is not null && !string.Equals(incoming.SpaceId, expectedSpaceId, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Returned Space identifier does not match invitation.");
        if (!string.Equals(incoming.OwnerEndpointId, peerEndpointId, StringComparison.Ordinal)
            || string.Equals(incoming.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal)
            || !incoming.HasValidOwnerSignature())
            throw new FabricApiException("unauthorized", "Space update failed owner signature verification.");

        var authChanged = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_spaces.TryGetValue(incoming.SpaceId, out var existing))
            {
                if (!string.Equals(existing.OwnerEndpointId, incoming.OwnerEndpointId, StringComparison.Ordinal))
                    throw new FabricApiException("unauthorized", "Space owner is immutable.");
                if (incoming.Generation <= existing.Generation)
                    throw new FabricApiException("unauthorized", "Space generation must increase monotonically.");
                if (incoming.Generation == existing.Generation + 1
                    && (string.IsNullOrWhiteSpace(incoming.PrevChainHash)
                        || !string.Equals(incoming.PrevChainHash, existing.ChainHash, StringComparison.Ordinal)))
                    throw new FabricApiException("unauthorized", "Space hash chain continuity check failed.");

                _spaces[incoming.SpaceId] = incoming;
                authChanged = true;
            }
            else if (incoming.Members.TryGetValue(Identity.EndpointId, out var self) && !self.Revoked)
            {
                _spaces[incoming.SpaceId] = incoming;
                authChanged = true;
            }
            else
            {
                throw new FabricApiException("unauthorized", "Space state does not include an active membership for this endpoint.");
            }

            RememberKnownPeerLocked(peerEndpointId, peerAddr);
            if (authChanged)
            {
                _revision++;
                SaveToDiskLocked();
            }
        }
        finally { _gate.Release(); }

        if (authChanged)
            AuthorizationChanged?.Invoke();
    }

    public async Task<JsonArray> SyncSpacesFromPeerAsync(
        string remoteEndpointId,
        string? remoteAddr,
        JsonArray remoteSpaces,
        CancellationToken cancellationToken)
    {
        var parsedIncoming = new List<FabricSpaceRecord>();
        foreach (var item in remoteSpaces)
        {
            if (item is not JsonObject obj)
                continue;
            var incoming = FabricSpaceRecord.FromJson(obj);
            if (!string.Equals(incoming.OwnerEndpointId, remoteEndpointId, StringComparison.Ordinal)
                || string.Equals(incoming.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal)
                || !incoming.HasValidOwnerSignature())
                throw new FabricApiException("unauthorized", "Synchronized Space update failed owner signature verification.");
            parsedIncoming.Add(incoming);
        }

        var authChanged = false;
        JsonArray reply;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var isKnownMember = _spaces.Values.Any(space => space.Members.ContainsKey(remoteEndpointId));
            var grantsMembership = parsedIncoming.Any(space => space.Members.ContainsKey(Identity.EndpointId));
            if (!isKnownMember && !grantsMembership)
                throw new FabricApiException("unauthorized", "Caller is not an authorized Space peer.");

            foreach (var incoming in parsedIncoming)
            {
                if (_spaces.TryGetValue(incoming.SpaceId, out var existing))
                {
                    if (!string.Equals(existing.OwnerEndpointId, incoming.OwnerEndpointId, StringComparison.Ordinal))
                        throw new FabricApiException("unauthorized", "Space owner is immutable.");
                    if (incoming.Generation > existing.Generation)
                    {
                        if (incoming.Generation == existing.Generation + 1
                            && (string.IsNullOrWhiteSpace(incoming.PrevChainHash)
                                || !string.Equals(incoming.PrevChainHash, existing.ChainHash, StringComparison.Ordinal)))
                            throw new FabricApiException("unauthorized", "Space hash chain continuity check failed.");
                        _spaces[incoming.SpaceId] = incoming;
                        authChanged = true;
                    }
                }
                else if (incoming.Members.ContainsKey(Identity.EndpointId))
                {
                    _spaces[incoming.SpaceId] = incoming;
                    authChanged = true;
                }
            }

            RememberKnownPeerLocked(remoteEndpointId, remoteAddr);
            if (authChanged)
            {
                _revision++;
                SaveToDiskLocked();
            }

            // Return every Space where remoteEndpointId is listed as a member (active or recently revoked).
            reply = new JsonArray([.. _spaces.Values
                .Where(space => space.Members.ContainsKey(remoteEndpointId))
                .Select(space => (JsonNode)space.ToPersistedJson())]);
        }
        finally { _gate.Release(); }

        if (authChanged)
            AuthorizationChanged?.Invoke();
        return reply;
    }

    public async Task<List<JsonObject>> GetSyncPayloadForPeerAsync(string peerEndpointId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return [.. _spaces.Values
                .Where(space => space.OwnerEndpointId == Identity.EndpointId && space.Members.ContainsKey(peerEndpointId))
                .Select(space => space.ToPersistedJson())];
        }
        finally { _gate.Release(); }
    }

    public async Task ApplyPeerDepartureAsync(string spaceId, string departingPeerId, CancellationToken cancellationToken)
    {
        var changed = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_spaces.TryGetValue(spaceId, out var space)
                && string.Equals(space.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal)
                && space.Members.TryGetValue(departingPeerId, out var member)
                && !member.Revoked)
            {
                member.Revoked = true;
                ClearCapabilities(member);
                space.PrevChainHash = space.ChainHash;
                space.Generation++;
                space.RevokedCount++;
                space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"leave:{space.PrevChainHash}:{departingPeerId}:{space.Generation}"));
                SignSpaceLocked(space);
                _revision++;
                SaveToDiskLocked();
                changed = true;
            }
        }
        finally { _gate.Release(); }

        if (changed)
            AuthorizationChanged?.Invoke();
    }

    public JsonObject GrantLocked(
        string spaceId,
        string peerEndpointId,
        bool filesRead,
        bool filesWrite,
        bool exec,
        bool shell,
        bool proxy,
        bool process,
        bool agent,
        bool service)
    {
        var space = RequireActiveSpaceLocked(spaceId);
        if (!string.Equals(space.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Only the Space owner can grant capabilities.");
        if (!space.Members.TryGetValue(peerEndpointId, out var member) || member.Revoked)
            throw new FabricApiException("not_found", $"Peer '{peerEndpointId}' is not an active member of Space '{spaceId}'.");

        member.FilesRead = filesRead;
        member.FilesWrite = filesWrite;
        member.Exec = exec;
        member.Shell = shell;
        member.Proxy = proxy;
        member.Process = process;
        member.Agent = agent;
        member.Service = service;
        space.PrevChainHash = space.ChainHash;
        space.Generation++;
        space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"grant:{space.PrevChainHash}:{peerEndpointId}:{space.Generation}"));
        SignSpaceLocked(space);
        SaveToDiskLocked();

        return new JsonObject
        {
            ["space_id"] = space.SpaceId,
            ["peer_endpoint_id"] = peerEndpointId,
            ["files_read"] = filesRead,
            ["files_write"] = filesWrite,
            ["exec"] = exec,
            ["shell"] = shell,
            ["proxy"] = proxy,
            ["process"] = process,
            ["agent"] = agent,
            ["service"] = service,
            ["generation"] = space.Generation,
            ["chain_hash"] = space.ChainHash,
        };
    }

    public JsonObject RevokeLocked(string spaceId, string peerEndpointId)
    {
        var space = RequireActiveSpaceLocked(spaceId);
        if (!string.Equals(space.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Only the Space owner can revoke members.");
        if (string.Equals(peerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            throw new FabricApiException("invalid_request", "Cannot revoke the local Space owner; use space_leave instead.");
        if (!space.Members.TryGetValue(peerEndpointId, out var member) || member.Revoked)
            throw new FabricApiException("not_found", $"Peer '{peerEndpointId}' is not an active member of Space '{spaceId}'.");

        member.Revoked = true;
        ClearCapabilities(member);
        space.PrevChainHash = space.ChainHash;
        space.Generation++;
        space.RevokedCount++;
        space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"revoke:{space.PrevChainHash}:{peerEndpointId}:{space.Generation}"));
        SignSpaceLocked(space);
        SaveToDiskLocked();
        return new JsonObject
        {
            ["space_id"] = space.SpaceId,
            ["peer_endpoint_id"] = peerEndpointId,
            ["generation"] = space.Generation,
            ["chain_hash"] = space.ChainHash,
        };
    }

    public (string? OwnerEndpointId, JsonObject Result) LeaveLocked(string spaceId)
    {
        var space = RequireActiveSpaceLocked(spaceId);
        var member = space.Members[Identity.EndpointId];
        member.Revoked = true;
        ClearCapabilities(member);
        space.PrevChainHash = space.ChainHash;
        space.Generation++;
        space.RevokedCount++;
        space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"leave:{space.PrevChainHash}:{Identity.EndpointId}:{space.Generation}"));
        if (string.Equals(space.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            SignSpaceLocked(space);
        _exposures.RemoveAll(exposure => exposure.SpaceId == spaceId);
        SaveToDiskLocked();
        var owner = space.OwnerEndpointId == Identity.EndpointId ? null : space.OwnerEndpointId;
        return (owner, new JsonObject { ["space_id"] = spaceId });
    }

    public JsonObject ExposeLocked(FabricExposureRecord exposure)
    {
        _ = RequireActiveSpaceLocked(exposure.SpaceId);
        ValidateExposure(exposure);
        _exposures.RemoveAll(existing => existing.MatchesSelector(exposure));
        _exposures.Add(exposure);
        SaveToDiskLocked();
        return exposure.ToJson();
    }

    public JsonObject UnexposeLocked(FabricExposureRecord selector)
    {
        var removed = _exposures.RemoveAll(existing => existing.MatchesSelector(selector));
        if (removed == 0)
            throw new FabricApiException("not_found", "Matching exposure was not found.");
        SaveToDiskLocked();
        return selector.ToJson();
    }

    public JsonArray ListExposuresLocked()
        => new([.. _exposures.Select(exposure => (JsonNode)exposure.ToJson())]);

    public void ConfigurePublicRelayLocked(string? url)
    {
        if (url is not null)
        {
            if (Encoding.UTF8.GetByteCount(url) > 512 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
                throw new FabricApiException("invalid_request", "Public relay URL must be an HTTPS URL without credentials.");
            _publicRelayUrl = uri.AbsoluteUri;
        }
        else
        {
            _publicRelayUrl = null;
        }
        SaveToDiskLocked();
    }

    public JsonObject PublicRelayStatusLocked() => new()
    {
        ["configured"] = _publicRelayUrl is not null,
        ["url"] = _publicRelayUrl,
    };

    public async Task<string?> ResolvePeerAddressAsync(string endpointId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return _knownPeers.GetValueOrDefault(endpointId); }
        finally { _gate.Release(); }
    }

    public async Task RememberPeerAsync(string endpointId, string? addr, string pathDescription, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RememberKnownPeerLocked(endpointId, addr);
            if (_connections.Count >= MaxKnownPeers && !_connections.ContainsKey(endpointId))
            {
                var evict = _connections.Keys.FirstOrDefault(id => !_spaces.Values.Any(space => space.Members.ContainsKey(id)))
                    ?? _connections.Keys.First();
                _connections.Remove(evict);
            }
            _connections[endpointId] = pathDescription;
        }
        finally { _gate.Release(); }
    }

    public async Task RecordControlRoundAsync(string peerEndpointId, string outcome, string? detail, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_controlRounds.Count >= MaxControlRounds)
                _controlRounds.RemoveAt(0);
            _controlRounds.Add(new FabricControlRoundRecord(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                1,
                peerEndpointId,
                outcome,
                detail));
        }
        finally { _gate.Release(); }
    }

    public async Task RecordEchoAsync(bool success, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (success) _echoSuccesses++;
            else _echoFailures++;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> SharesActiveSpaceAsync(string peerEndpointId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return SharesActiveSpaceLocked(peerEndpointId); }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<string>> GetActivePeerEndpointIdsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return [.. _spaces.Values
                .Where(IsLocalMemberActive)
                .SelectMany(space => space.Members.Values)
                .Where(member => !member.Revoked && member.EndpointId != Identity.EndpointId)
                .Select(member => member.EndpointId)
                .Distinct(StringComparer.Ordinal)];
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<FabricExposureRecord>> GetAuthorizedExposuresAsync(
        string peerEndpointId,
        string capability,
        string kind,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var results = new List<FabricExposureRecord>();
            foreach (var exposure in _exposures)
            {
                if (exposure.Kind != kind)
                    continue;
                if (!_spaces.TryGetValue(exposure.SpaceId, out var space) || !IsLocalMemberActive(space))
                    continue;
                if (space.Members.TryGetValue(peerEndpointId, out var member) && member.HasCapability(capability))
                    results.Add(exposure);
            }
            return results;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> IsAuthorizedForServiceAsync(
        string peerEndpointId,
        string capability,
        string kind,
        Func<FabricExposureRecord, bool>? filter,
        CancellationToken cancellationToken)
    {
        var exposures = await GetAuthorizedExposuresAsync(peerEndpointId, capability, kind, cancellationToken).ConfigureAwait(false);
        return filter is null ? exposures.Count > 0 : exposures.Any(filter);
    }

    // Agent & Hosted service registry helpers (under gate when mutated)
    public FabricAgentDefinition DefineAgentLocked(FabricAgentDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Program))
            throw new FabricApiException("invalid_request", "Agent program must not be empty.");
        _agents[definition.Agent] = definition;
        SaveToDiskLocked();
        return definition;
    }

    public void UndefineAgentLocked(string agentName)
    {
        if (!_agents.Remove(agentName))
            throw new FabricApiException("not_found", $"Agent '{agentName}' is not defined.");
        SaveToDiskLocked();
    }

    public FabricAgentDefinition RequireAgentLocked(string agentName)
        => _agents.TryGetValue(agentName, out var agent)
            ? agent
            : throw new FabricApiException("not_found", $"Agent '{agentName}' is not defined.");

    public IReadOnlyList<FabricAgentDefinition> ListAgentsLocked()
        => [.. _agents.Values.OrderBy(a => a.Agent, StringComparer.Ordinal)];

    public FabricHostedServiceDefinition RegisterServiceLocked(string serviceName, JsonObject manifest)
    {
        var record = new FabricHostedServiceDefinition
        {
            Service = serviceName,
            Manifest = manifest.DeepClone() as JsonObject ?? new JsonObject(),
            Enabled = _services.TryGetValue(serviceName, out var existing) && existing.Enabled,
        };
        _services[serviceName] = record;
        SaveToDiskLocked();
        return record;
    }

    public void UnregisterServiceLocked(string serviceName)
    {
        if (!_services.Remove(serviceName))
            throw new FabricApiException("not_found", $"Service '{serviceName}' is not registered.");
        SaveToDiskLocked();
    }

    public FabricHostedServiceDefinition RequireServiceLocked(string serviceName)
        => _services.TryGetValue(serviceName, out var service)
            ? service
            : throw new FabricApiException("not_found", $"Service '{serviceName}' is not registered.");

    public IReadOnlyList<FabricHostedServiceDefinition> ListServicesLocked()
        => [.. _services.Values.OrderBy(s => s.Service, StringComparer.Ordinal)];

    public void PersistMutationLocked() => SaveToDiskLocked();

    private bool SharesActiveSpaceLocked(string peerEndpointId)
        => _spaces.Values.Any(space =>
            IsLocalMemberActive(space)
            && space.Members.TryGetValue(peerEndpointId, out var peer)
            && !peer.Revoked);

    private bool IsLocalMemberActive(FabricSpaceRecord space)
        => space.Members.TryGetValue(Identity.EndpointId, out var self) && !self.Revoked;

    private static void ClearCapabilities(FabricMemberRecord member)
    {
        member.FilesRead = false;
        member.FilesWrite = false;
        member.Exec = false;
        member.Shell = false;
        member.Proxy = false;
        member.Process = false;
        member.Agent = false;
        member.Service = false;
    }

    private static void ValidateExposure(FabricExposureRecord exposure)
    {
        switch (exposure.Kind)
        {
            case "files_root":
                if (string.IsNullOrWhiteSpace(exposure.Root) || string.IsNullOrWhiteSpace(exposure.Path)
                    || exposure.Access is not ("read_only" or "read_write"))
                    throw new FabricApiException("invalid_request", "files_root exposure requires root, path, and access.");
                break;
            case "proxy":
                if (string.IsNullOrWhiteSpace(exposure.Host) || exposure.PortStart is null || exposure.PortEnd is null
                    || exposure.PortStart <= 0 || exposure.PortStart > exposure.PortEnd)
                    throw new FabricApiException("invalid_request", "proxy exposure requires host, port_start, and port_end.");
                break;
            case "agent":
                if (string.IsNullOrWhiteSpace(exposure.Agent))
                    throw new FabricApiException("invalid_request", "agent exposure requires agent.");
                break;
            case "service":
                if (string.IsNullOrWhiteSpace(exposure.Service))
                    throw new FabricApiException("invalid_request", "service exposure requires service.");
                break;
            case "exec" or "shell" or "process":
                break;
            default:
                throw new FabricApiException("invalid_request", $"Unknown exposure kind '{exposure.Kind}'.");
        }
    }

    private void RecordIdempotencyLocked(string key, string digest, string resultType, JsonNode? payload)
    {
        if (!_idempotency.ContainsKey(key) && _idempotencyOrder.Count >= MaxIdempotencyEntries)
        {
            var oldest = _idempotencyOrder.Dequeue();
            _idempotency.Remove(oldest);
        }
        _idempotency[key] = new FabricIdempotencyEntry(digest, resultType, payload?.DeepClone());
        _idempotencyOrder.Enqueue(key);
    }

    private static string ComputeRequestDigest(string operation, JsonObject request)
    {
        var canonical = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["__op"] = operation,
        };
        foreach (var prop in request)
        {
            if (prop.Key is "request_id" or "version")
                continue;
            canonical[prop.Key] = prop.Value?.ToJsonString() ?? "null";
        }
        var sb = new StringBuilder();
        foreach (var kv in canonical)
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
        return HashHex(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_stateFilePath))
            return;
        var json = JsonNode.Parse(File.ReadAllText(_stateFilePath)) as JsonObject
            ?? throw new InvalidDataException($"Corrupt Fabric state file '{_stateFilePath}'.");

        _revision = json["revision"]?.GetValue<ulong>() ?? 1;
        _publicRelayUrl = json["public_relay_url"]?.GetValue<string>();

        if (json["spaces"] is JsonArray spaces)
            foreach (var obj in spaces.OfType<JsonObject>())
            {
                var s = FabricSpaceRecord.FromJson(obj);
                _spaces[s.SpaceId] = s;
            }

        if (json["invitations"] is JsonArray invitations)
            foreach (var obj in invitations.OfType<JsonObject>())
            {
                var inv = FabricInvitationRecord.FromJson(obj);
                _invitations[inv.Nonce] = inv;
            }

        if (json["exposures"] is JsonArray exposures)
            foreach (var obj in exposures.OfType<JsonObject>())
                _exposures.Add(FabricExposureRecord.FromJson(obj));

        if (json["agents"] is JsonArray agents)
            foreach (var obj in agents.OfType<JsonObject>())
            {
                var a = FabricAgentDefinition.FromJson(obj);
                _agents[a.Agent] = a;
            }

        if (json["services"] is JsonArray services)
            foreach (var obj in services.OfType<JsonObject>())
            {
                var s = FabricHostedServiceDefinition.FromJson(obj);
                _services[s.Service] = s;
            }

        if (json["known_peers"] is JsonObject peers)
            foreach (var kv in peers)
                if (kv.Value?.GetValue<string>() is { } addr)
                    RememberKnownPeerLocked(kv.Key, addr);
        PruneAndBoundInvitationsLocked();
    }

    private void SaveToDiskLocked()
    {
        var doc = new JsonObject
        {
            ["revision"] = _revision,
            ["public_relay_url"] = _publicRelayUrl,
            ["spaces"] = new JsonArray([.. _spaces.Values.Select(s => (JsonNode)s.ToPersistedJson())]),
            ["invitations"] = new JsonArray([.. _invitations.Values.Select(i => (JsonNode)i.ToJson())]),
            ["exposures"] = new JsonArray([.. _exposures.Select(e => (JsonNode)e.ToJson())]),
            ["agents"] = new JsonArray([.. _agents.Values.Select(a => (JsonNode)a.ToPersistedJson())]),
            ["services"] = new JsonArray([.. _services.Values.Select(s => (JsonNode)s.ToPersistedJson())]),
            ["known_peers"] = CreatePeersObjectLocked(),
        };
        OwnerOnlyFiles.Write(_stateFilePath, doc.ToJsonString());
    }

    private JsonObject CreatePeersObjectLocked()
    {
        var obj = new JsonObject();
        foreach (var kv in _knownPeers)
            obj[kv.Key] = kv.Value;
        return obj;
    }

    private void SignSpaceLocked(FabricSpaceRecord space)
        => space.OwnerSignature = Base64UrlEncode(Identity.Sign(space.CanonicalSigningBytes()));

    internal static string ComputeEnrollChainHash(string prevChainHash, string endpointId, ulong generation)
        => HashHex(Encoding.UTF8.GetBytes($"enroll:{prevChainHash}:{endpointId}:{generation}"));

    private void PruneAndBoundInvitationsLocked()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expired = _invitations.Where(kv => kv.Value.ExpiresAtMs <= now).Select(kv => kv.Key).ToList();
        foreach (var key in expired)
            _invitations.Remove(key);

        while (_invitations.Count >= MaxInvitations)
        {
            var oldestKey = _invitations.Values
                .OrderBy(inv => inv.RedeemedByEndpointId is not null ? 0 : 1)
                .ThenBy(inv => inv.ExpiresAtMs)
                .Select(inv => inv.Nonce)
                .First();
            _invitations.Remove(oldestKey);
        }
    }

    private void RememberKnownPeerLocked(string endpointId, string? addr)
    {
        if (string.IsNullOrWhiteSpace(addr) || !FabricJson.IsHex(endpointId, Ed25519.PublicKeySize))
            return;

        if (_knownPeers.Count >= MaxKnownPeers && !_knownPeers.ContainsKey(endpointId))
        {
            var remaining = _knownPeerOrder.Count;
            while (_knownPeers.Count >= MaxKnownPeers && remaining-- > 0 && _knownPeerOrder.TryDequeue(out var oldest))
            {
                if (!_knownPeers.ContainsKey(oldest))
                    continue;
                if (_spaces.Values.Any(space => space.Members.ContainsKey(oldest)))
                {
                    _knownPeerOrder.Enqueue(oldest);
                    continue;
                }
                _knownPeers.Remove(oldest);
            }
            if (_knownPeers.Count >= MaxKnownPeers && _knownPeerOrder.TryDequeue(out var forced))
                _knownPeers.Remove(forced);
        }

        if (!_knownPeers.ContainsKey(endpointId))
            _knownPeerOrder.Enqueue(endpointId);
        _knownPeers[endpointId] = addr;
    }

    private static string HashHex(byte[] bytes)
        => global::Blake3.Hasher.Hash(bytes).ToString();

    internal static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 2) padded += "==";
        else if (mod == 3) padded += "=";
        else if (mod == 1) throw new FormatException("Invalid base64url length.");
        return Convert.FromBase64String(padded);
    }
}
