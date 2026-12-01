using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Transport;

namespace Dsh.Ma2a.Runtime;

internal sealed class Ma2aApiException(string error, string? remediation = null) : Exception(error)
{
    public string ErrorCode { get; } = error;
    public string? Remediation { get; } = remediation;
}

/** Thread-safe persistent and ephemeral state store for an MA2A Runtime instance. */
internal sealed class Ma2aStateStore
{
    private const int MaxIdempotencyEntries = 2048;
    private const int MaxControlRounds = 64;

    private readonly string _stateFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Ma2aSpaceRecord> _spaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ma2aInvitationRecord> _invitations = new(StringComparer.Ordinal);
    private readonly List<Ma2aExposureRecord> _exposures = [];
    private readonly Dictionary<string, Ma2aAgentDefinition> _agents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ma2aHostedServiceDefinition> _services = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _knownPeers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ma2aIdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private readonly Queue<string> _idempotencyOrder = new();
    private readonly List<Ma2aControlRoundRecord> _controlRounds = [];
    private readonly Dictionary<string, string> _connections = new(StringComparer.Ordinal);

    private ulong _revision = 1;
    private string? _publicRelayUrl;
    private ulong _echoSuccesses;
    private ulong _echoFailures;

    private Ma2aStateStore(string stateDirectory, Ma2aIdentity identity)
    {
        StateDirectory = Path.GetFullPath(stateDirectory);
        Identity = identity;
        _stateFilePath = Path.Combine(StateDirectory, "state.json");
        RuntimeBootId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    }

    public string StateDirectory { get; }
    public Ma2aIdentity Identity { get; }
    public string RuntimeBootId { get; }
    public bool HasPublicRelayConfigured => _publicRelayUrl is not null;

    public event Action? AuthorizationChanged;

    public static Ma2aStateStore Load(string stateDirectory, Ma2aIdentity identity)
    {
        Directory.CreateDirectory(stateDirectory);
        var store = new Ma2aStateStore(stateDirectory, identity);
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
                    ["runtime_version"] = Ma2aProtocolConstants.RuntimeVersion,
                    ["online"] = true,
                },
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
                    throw new Ma2aApiException("conflict", "A different payload already used this request_id.");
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
        var space = new Ma2aSpaceRecord
        {
            SpaceId = spaceId,
            Name = name,
            OwnerEndpointId = Identity.EndpointId,
            Generation = 1,
            ChainHash = chainHash,
            RevokedCount = 0,
            Members = new Dictionary<string, Ma2aMemberRecord>(StringComparer.Ordinal)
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
        _spaces[spaceId] = space;
        return space.ToSummaryJson();
    }

    public JsonArray SpaceListLocked()
        => new([.. _spaces.Values
            .Where(IsLocalMemberActive)
            .OrderBy(space => space.SpaceId, StringComparer.Ordinal)
            .Select(space => (JsonNode)space.ToSummaryJson())]);

    public Ma2aSpaceRecord RequireActiveSpaceLocked(string spaceId)
    {
        if (!_spaces.TryGetValue(spaceId, out var space) || !IsLocalMemberActive(space))
            throw new Ma2aApiException("not_found", $"Space '{spaceId}' was not found.");
        return space;
    }

    public string CreateInvitationTokenLocked(string spaceId, long ttlMs, string issuerTicket)
    {
        var space = RequireActiveSpaceLocked(spaceId);
        if (!string.Equals(space.OwnerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            throw new Ma2aApiException("unauthorized", "Only the Space owner can issue invitations.");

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
        _invitations[nonce] = new Ma2aInvitationRecord
        {
            Nonce = nonce,
            SpaceId = space.SpaceId,
            ExpiresAtMs = expiresAtMs,
        };
        return $"{Ma2aProtocolConstants.InvitationPrefix}{Base64UrlEncode(payloadBytes)}.{Base64UrlEncode(sig)}";
    }

    public static JsonObject ParseAndVerifyInvitation(string token)
    {
        if (!token.StartsWith(Ma2aProtocolConstants.InvitationPrefix, StringComparison.Ordinal))
            throw new Ma2aApiException("unauthorized", "Invalid invitation format.");

        var body = token[Ma2aProtocolConstants.InvitationPrefix.Length..];
        var dot = body.IndexOf('.');
        if (dot <= 0 || dot >= body.Length - 1)
            throw new Ma2aApiException("unauthorized", "Malformed invitation payload.");

        byte[] payloadBytes;
        byte[] sig;
        try
        {
            payloadBytes = Base64UrlDecode(body[..dot]);
            sig = Base64UrlDecode(body[(dot + 1)..]);
        }
        catch (FormatException)
        {
            throw new Ma2aApiException("unauthorized", "Malformed invitation encoding.");
        }

        JsonObject claims;
        try
        {
            claims = JsonNode.Parse(payloadBytes) as JsonObject
                ?? throw new Ma2aApiException("unauthorized", "Malformed invitation claims.");
        }
        catch (JsonException)
        {
            throw new Ma2aApiException("unauthorized", "Malformed invitation JSON.");
        }

        var issuerId = claims["issuer_endpoint_id"]?.GetValue<string>() ?? string.Empty;
        if (!Ma2aIdentity.Verify(issuerId, payloadBytes, sig))
            throw new Ma2aApiException("unauthorized", "Invitation signature verification failed.");

        var expiresAtMs = claims["expires_at_ms"]?.GetValue<long>() ?? 0;
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > expiresAtMs)
            throw new Ma2aApiException("unauthorized", "Invitation has expired.");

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
            throw new Ma2aApiException("unauthorized", "Invitation is not valid for this endpoint.");

        var nonce = claims["nonce"]?.GetValue<string>() ?? string.Empty;
        var spaceId = claims["space_id"]?.GetValue<string>() ?? string.Empty;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_invitations.TryGetValue(nonce, out var record) || record.SpaceId != spaceId)
                throw new Ma2aApiException("unauthorized", "Invitation nonce is unknown.");
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > record.ExpiresAtMs)
                throw new Ma2aApiException("unauthorized", "Invitation has expired.");
            if (record.RedeemedByEndpointId is not null)
                throw new Ma2aApiException("unauthorized", "Invitation has already been redeemed.");
            if (!_spaces.TryGetValue(spaceId, out var space))
                throw new Ma2aApiException("not_found", "Target Space no longer exists.");

            record.RedeemedByEndpointId = callerEndpointId;
            if (!space.Members.TryGetValue(callerEndpointId, out var member))
            {
                member = new Ma2aMemberRecord { EndpointId = callerEndpointId };
                space.Members[callerEndpointId] = member;
            }
            member.Revoked = false;
            space.Generation++;
            space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"enroll:{space.ChainHash}:{callerEndpointId}:{space.Generation}"));
            if (!string.IsNullOrWhiteSpace(callerAddr))
                _knownPeers[callerEndpointId] = callerAddr;
            _revision++;
            SaveToDiskLocked();
            return space.ToPersistedJson();
        }
        finally { _gate.Release(); }
    }

    public async Task ApplySpaceFromPeerAsync(string peerEndpointId, string? peerAddr, JsonObject spaceObj, CancellationToken cancellationToken)
    {
        var incoming = Ma2aSpaceRecord.FromJson(spaceObj);
        var authChanged = false;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(peerAddr))
                _knownPeers[peerEndpointId] = peerAddr;

            if (_spaces.TryGetValue(incoming.SpaceId, out var existing))
            {
                // Owner-authoritative updates or higher generation replace our cached view.
                if (incoming.OwnerEndpointId == peerEndpointId || incoming.Generation > existing.Generation)
                {
                    if (incoming.Generation >= existing.Generation)
                    {
                        _spaces[incoming.SpaceId] = incoming;
                        authChanged = true;
                    }
                }
            }
            else if (incoming.Members.TryGetValue(Identity.EndpointId, out var self) && !self.Revoked)
            {
                _spaces[incoming.SpaceId] = incoming;
                authChanged = true;
            }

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
        var authChanged = false;
        JsonArray reply;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(remoteAddr))
                _knownPeers[remoteEndpointId] = remoteAddr;

            foreach (var item in remoteSpaces)
            {
                if (item is not JsonObject obj)
                    continue;
                var incoming = Ma2aSpaceRecord.FromJson(obj);
                if (incoming.OwnerEndpointId != remoteEndpointId)
                    continue;

                if (_spaces.TryGetValue(incoming.SpaceId, out var existing))
                {
                    if (incoming.Generation > existing.Generation)
                    {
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
                && space.Members.TryGetValue(departingPeerId, out var member)
                && !member.Revoked)
            {
                member.Revoked = true;
                ClearCapabilities(member);
                space.Generation++;
                space.RevokedCount++;
                space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"leave:{space.ChainHash}:{departingPeerId}:{space.Generation}"));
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
            throw new Ma2aApiException("unauthorized", "Only the Space owner can grant capabilities.");
        if (!space.Members.TryGetValue(peerEndpointId, out var member) || member.Revoked)
            throw new Ma2aApiException("not_found", $"Peer '{peerEndpointId}' is not an active member of Space '{spaceId}'.");

        member.FilesRead = filesRead;
        member.FilesWrite = filesWrite;
        member.Exec = exec;
        member.Shell = shell;
        member.Proxy = proxy;
        member.Process = process;
        member.Agent = agent;
        member.Service = service;
        space.Generation++;
        space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"grant:{space.ChainHash}:{peerEndpointId}:{space.Generation}"));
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
            throw new Ma2aApiException("unauthorized", "Only the Space owner can revoke members.");
        if (string.Equals(peerEndpointId, Identity.EndpointId, StringComparison.Ordinal))
            throw new Ma2aApiException("invalid_request", "Cannot revoke the local Space owner; use space_leave instead.");
        if (!space.Members.TryGetValue(peerEndpointId, out var member) || member.Revoked)
            throw new Ma2aApiException("not_found", $"Peer '{peerEndpointId}' is not an active member of Space '{spaceId}'.");

        member.Revoked = true;
        ClearCapabilities(member);
        space.Generation++;
        space.RevokedCount++;
        space.ChainHash = HashHex(Encoding.UTF8.GetBytes($"revoke:{space.ChainHash}:{peerEndpointId}:{space.Generation}"));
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
        space.Generation++;
        space.RevokedCount++;
        _exposures.RemoveAll(exposure => exposure.SpaceId == spaceId);
        SaveToDiskLocked();
        var owner = space.OwnerEndpointId == Identity.EndpointId ? null : space.OwnerEndpointId;
        return (owner, new JsonObject { ["space_id"] = spaceId });
    }

    public JsonObject ExposeLocked(Ma2aExposureRecord exposure)
    {
        _ = RequireActiveSpaceLocked(exposure.SpaceId);
        ValidateExposure(exposure);
        _exposures.RemoveAll(existing => existing.MatchesSelector(exposure));
        _exposures.Add(exposure);
        SaveToDiskLocked();
        return exposure.ToJson();
    }

    public JsonObject UnexposeLocked(Ma2aExposureRecord selector)
    {
        var removed = _exposures.RemoveAll(existing => existing.MatchesSelector(selector));
        if (removed == 0)
            throw new Ma2aApiException("not_found", "Matching exposure was not found.");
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
                throw new Ma2aApiException("invalid_request", "Public relay URL must be an HTTPS URL without credentials.");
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
            if (!string.IsNullOrWhiteSpace(addr))
                _knownPeers[endpointId] = addr;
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
            _controlRounds.Add(new Ma2aControlRoundRecord(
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

    public async Task<IReadOnlyList<Ma2aExposureRecord>> GetAuthorizedExposuresAsync(
        string peerEndpointId,
        string capability,
        string kind,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var results = new List<Ma2aExposureRecord>();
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
        Func<Ma2aExposureRecord, bool>? filter,
        CancellationToken cancellationToken)
    {
        var exposures = await GetAuthorizedExposuresAsync(peerEndpointId, capability, kind, cancellationToken).ConfigureAwait(false);
        return filter is null ? exposures.Count > 0 : exposures.Any(filter);
    }

    // Agent & Hosted service registry helpers (under gate when mutated)
    public Ma2aAgentDefinition DefineAgentLocked(Ma2aAgentDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(definition.Program))
            throw new Ma2aApiException("invalid_request", "Agent program must not be empty.");
        _agents[definition.Agent] = definition;
        SaveToDiskLocked();
        return definition;
    }

    public void UndefineAgentLocked(string agentName)
    {
        if (!_agents.Remove(agentName))
            throw new Ma2aApiException("not_found", $"Agent '{agentName}' is not defined.");
        SaveToDiskLocked();
    }

    public Ma2aAgentDefinition RequireAgentLocked(string agentName)
        => _agents.TryGetValue(agentName, out var agent)
            ? agent
            : throw new Ma2aApiException("not_found", $"Agent '{agentName}' is not defined.");

    public IReadOnlyList<Ma2aAgentDefinition> ListAgentsLocked()
        => [.. _agents.Values.OrderBy(a => a.Agent, StringComparer.Ordinal)];

    public Ma2aHostedServiceDefinition RegisterServiceLocked(string serviceName, JsonObject manifest)
    {
        var record = new Ma2aHostedServiceDefinition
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
            throw new Ma2aApiException("not_found", $"Service '{serviceName}' is not registered.");
        SaveToDiskLocked();
    }

    public Ma2aHostedServiceDefinition RequireServiceLocked(string serviceName)
        => _services.TryGetValue(serviceName, out var service)
            ? service
            : throw new Ma2aApiException("not_found", $"Service '{serviceName}' is not registered.");

    public IReadOnlyList<Ma2aHostedServiceDefinition> ListServicesLocked()
        => [.. _services.Values.OrderBy(s => s.Service, StringComparer.Ordinal)];

    public void PersistMutationLocked() => SaveToDiskLocked();

    private bool SharesActiveSpaceLocked(string peerEndpointId)
        => _spaces.Values.Any(space =>
            IsLocalMemberActive(space)
            && space.Members.TryGetValue(peerEndpointId, out var peer)
            && !peer.Revoked);

    private bool IsLocalMemberActive(Ma2aSpaceRecord space)
        => space.Members.TryGetValue(Identity.EndpointId, out var self) && !self.Revoked;

    private static void ClearCapabilities(Ma2aMemberRecord member)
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

    private static void ValidateExposure(Ma2aExposureRecord exposure)
    {
        switch (exposure.Kind)
        {
            case "files_root":
                if (string.IsNullOrWhiteSpace(exposure.Root) || string.IsNullOrWhiteSpace(exposure.Path)
                    || exposure.Access is not ("read_only" or "read_write"))
                    throw new Ma2aApiException("invalid_request", "files_root exposure requires root, path, and access.");
                break;
            case "proxy":
                if (string.IsNullOrWhiteSpace(exposure.Host) || exposure.PortStart is null || exposure.PortEnd is null
                    || exposure.PortStart <= 0 || exposure.PortStart > exposure.PortEnd)
                    throw new Ma2aApiException("invalid_request", "proxy exposure requires host, port_start, and port_end.");
                break;
            case "agent":
                if (string.IsNullOrWhiteSpace(exposure.Agent))
                    throw new Ma2aApiException("invalid_request", "agent exposure requires agent.");
                break;
            case "service":
                if (string.IsNullOrWhiteSpace(exposure.Service))
                    throw new Ma2aApiException("invalid_request", "service exposure requires service.");
                break;
            case "exec" or "shell" or "process":
                break;
            default:
                throw new Ma2aApiException("invalid_request", $"Unknown exposure kind '{exposure.Kind}'.");
        }
    }

    private void RecordIdempotencyLocked(string key, string digest, string resultType, JsonNode? payload)
    {
        if (!_idempotency.ContainsKey(key) && _idempotencyOrder.Count >= MaxIdempotencyEntries)
        {
            var oldest = _idempotencyOrder.Dequeue();
            _idempotency.Remove(oldest);
        }
        _idempotency[key] = new Ma2aIdempotencyEntry(digest, resultType, payload?.DeepClone());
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
            ?? throw new InvalidDataException($"Corrupt MA2A state file '{_stateFilePath}'.");

        _revision = json["revision"]?.GetValue<ulong>() ?? 1;
        _publicRelayUrl = json["public_relay_url"]?.GetValue<string>();

        if (json["spaces"] is JsonArray spaces)
            foreach (var obj in spaces.OfType<JsonObject>())
            {
                var s = Ma2aSpaceRecord.FromJson(obj);
                _spaces[s.SpaceId] = s;
            }

        if (json["invitations"] is JsonArray invitations)
            foreach (var obj in invitations.OfType<JsonObject>())
            {
                var inv = Ma2aInvitationRecord.FromJson(obj);
                _invitations[inv.Nonce] = inv;
            }

        if (json["exposures"] is JsonArray exposures)
            foreach (var obj in exposures.OfType<JsonObject>())
                _exposures.Add(Ma2aExposureRecord.FromJson(obj));

        if (json["agents"] is JsonArray agents)
            foreach (var obj in agents.OfType<JsonObject>())
            {
                var a = Ma2aAgentDefinition.FromJson(obj);
                _agents[a.Agent] = a;
            }

        if (json["services"] is JsonArray services)
            foreach (var obj in services.OfType<JsonObject>())
            {
                var s = Ma2aHostedServiceDefinition.FromJson(obj);
                _services[s.Service] = s;
            }

        if (json["known_peers"] is JsonObject peers)
            foreach (var kv in peers)
                if (kv.Value?.GetValue<string>() is { } addr)
                    _knownPeers[kv.Key] = addr;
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

    private static string HashHex(byte[] bytes)
        => global::Blake3.Hasher.Hash(bytes).ToString();

    private static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string text)
    {
        var padded = text.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 2) padded += "==";
        else if (mod == 3) padded += "=";
        else if (mod == 1) throw new FormatException("Invalid base64url length.");
        return Convert.FromBase64String(padded);
    }
}
