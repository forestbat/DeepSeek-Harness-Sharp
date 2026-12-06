using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Fabric.Runtime;

/** Implements authenticated `fabric/control/1` RPCs (invitation redemption, space sync, echo, leave). */
internal sealed class FabricControlProtocol(IFabricPeerEndpoint endpoint, FabricStateStore state)
{
    public async Task HandleConnectionAsync(IFabricPeerConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            var remoteId = connection.RemoteEndpointId;
            if (!FabricJson.IsHex(remoteId, 32))
                return;
            await state.RememberPeerAsync(remoteId, addr: null, "peer", cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                await using var stream = await connection.AcceptBiAsync(cancellationToken).ConfigureAwait(false);
                if (stream is null)
                    break;

                var requestBytes = await FabricLengthPrefixedFrame.ReadControlAsync(stream, cancellationToken).ConfigureAwait(false);
                if (requestBytes is null)
                    break;

                var response = await DispatchInboundAsync(remoteId, requestBytes, cancellationToken).ConfigureAwait(false);
                await FabricLengthPrefixedFrame.WriteControlAsync(stream, Encoding.UTF8.GetBytes(response.ToJsonString()), cancellationToken).ConfigureAwait(false);
                await stream.FinishSendAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { }
    }

    public async Task<JsonObject> RedeemAsync(string invitationToken, CancellationToken cancellationToken)
    {
        var claims = FabricStateStore.ParseAndVerifyInvitation(invitationToken);
        var issuerId = claims["issuer_endpoint_id"]?.GetValue<string>()
            ?? throw new FabricApiException("unauthorized", "Invitation omitted issuer_endpoint_id.");
        var issuerAddr = claims["issuer_addr"]?.GetValue<string>();
        var target = string.IsNullOrWhiteSpace(issuerAddr) ? issuerId : issuerAddr;
        var callerAddr = await GetLocalTicketAsync(cancellationToken).ConfigureAwait(false);

        var reply = await SendControlRequestAsync(target, new JsonObject
        {
            ["op"] = "redeem",
            ["invitation"] = invitationToken,
            ["caller_addr"] = callerAddr,
        }, expectedPeerId: issuerId, cancellationToken).ConfigureAwait(false);

        var spaceObj = reply["space"] as JsonObject
            ?? throw new FabricApiException("failed", "Issuer returned invalid Space payload.");
        var expectedSpaceId = claims["space_id"]?.GetValue<string>()
            ?? throw new FabricApiException("unauthorized", "Invitation omitted space_id.");
        var returnedSpace = FabricSpaceRecord.FromJson(spaceObj);
        var expectedChainHash = FabricStateStore.ComputeEnrollChainHash(returnedSpace.PrevChainHash, state.Identity.EndpointId, returnedSpace.Generation);
        if (!string.Equals(returnedSpace.ChainHash, expectedChainHash, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Returned Space chain_hash failed enrollment verification.");

        var peerAddr = reply["peer_addr"]?.GetValue<string>() ?? issuerAddr;
        await state.ApplySpaceFromPeerAsync(issuerId, peerAddr, spaceObj, cancellationToken, expectedSpaceId).ConfigureAwait(false);
        await state.RecordControlRoundAsync(issuerId, "redeemed", returnedSpace.SpaceId, cancellationToken).ConfigureAwait(false);

        return new JsonObject
        {
            ["space_id"] = spaceObj["space_id"]?.GetValue<string>(),
            ["name"] = spaceObj["name"]?.GetValue<string>(),
            ["generation"] = spaceObj["generation"]?.DeepClone(),
            ["chain_hash"] = spaceObj["chain_hash"]?.DeepClone(),
        };
    }

    public async Task<JsonObject> SyncWithPeerAsync(string peerEndpointId, CancellationToken cancellationToken)
    {
        var target = await ResolveTargetAsync(peerEndpointId, cancellationToken).ConfigureAwait(false);
        var myAddr = await GetLocalTicketAsync(cancellationToken).ConfigureAwait(false);
        var ownedSpaces = await state.GetSyncPayloadForPeerAsync(peerEndpointId, cancellationToken).ConfigureAwait(false);

        var reply = await SendControlRequestAsync(target, new JsonObject
        {
            ["op"] = "sync",
            ["peer_addr"] = myAddr,
            ["spaces"] = new JsonArray([.. ownedSpaces.Select(s => (JsonNode)s)]),
        }, expectedPeerId: peerEndpointId, cancellationToken).ConfigureAwait(false);

        var remoteAddr = reply["peer_addr"]?.GetValue<string>();
        if (reply["spaces"] is JsonArray remoteSpaces)
            _ = await state.SyncSpacesFromPeerAsync(peerEndpointId, remoteAddr, remoteSpaces, cancellationToken).ConfigureAwait(false);

        await state.RecordControlRoundAsync(peerEndpointId, "ok", "sync", cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["peer_endpoint_id"] = peerEndpointId,
            ["outcome"] = "ok",
        };
    }

    public async Task<JsonObject> EchoAsync(string targetEndpointId, string payload, CancellationToken cancellationToken)
    {
        var target = await ResolveTargetAsync(targetEndpointId, cancellationToken).ConfigureAwait(false);
        var reply = await SendControlRequestAsync(target, new JsonObject
        {
            ["op"] = "echo",
            ["payload"] = payload,
        }, expectedPeerId: targetEndpointId, cancellationToken).ConfigureAwait(false);

        await state.RecordEchoAsync(true, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["target_endpoint_id"] = targetEndpointId,
            ["payload"] = reply["payload"]?.GetValue<string>() ?? payload,
        };
    }

    public async Task NotifyLeaveAsync(string ownerEndpointId, string spaceId, CancellationToken cancellationToken)
    {
        try
        {
            var target = await ResolveTargetAsync(ownerEndpointId, cancellationToken).ConfigureAwait(false);
            _ = await SendControlRequestAsync(target, new JsonObject
            {
                ["op"] = "leave",
                ["space_id"] = spaceId,
            }, expectedPeerId: ownerEndpointId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Peer may be offline during local departure; owner sync will observe later if offline.
        }
    }

    public async Task<string> GetLocalTicketAsync(CancellationToken cancellationToken)
    {
        var (_, relay) = await state.ReadAsync(() => state.PublicRelayStatusLocked()["url"]?.GetValue<string>(), cancellationToken).ConfigureAwait(false);
        return await endpoint.GetTicketAsync(relay is null ? null : [relay], cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> DispatchInboundAsync(string remoteEndpointId, byte[] requestBytes, CancellationToken cancellationToken)
    {
        JsonObject req;
        try
        {
            req = JsonNode.Parse(requestBytes) as JsonObject
                ?? throw new FabricApiException("invalid_request");
        }
        catch (JsonException)
        {
            return ErrorJson("invalid_frame");
        }

        var op = req["op"]?.GetValue<string>() ?? string.Empty;
        try
        {
            return op switch
            {
                "redeem" => await HandleInboundRedeemAsync(remoteEndpointId, req, cancellationToken).ConfigureAwait(false),
                "sync" => await HandleInboundSyncAsync(remoteEndpointId, req, cancellationToken).ConfigureAwait(false),
                "echo" => await HandleInboundEchoAsync(remoteEndpointId, req, cancellationToken).ConfigureAwait(false),
                "leave" => await HandleInboundLeaveAsync(remoteEndpointId, req, cancellationToken).ConfigureAwait(false),
                _ => ErrorJson("invalid_request"),
            };
        }
        catch (FabricApiException error)
        {
            return ErrorJson(error.ErrorCode, error.Remediation);
        }
    }

    private async Task<JsonObject> HandleInboundRedeemAsync(string remoteEndpointId, JsonObject req, CancellationToken cancellationToken)
    {
        var token = req["invitation"]?.GetValue<string>() ?? throw new FabricApiException("invalid_request");
        var callerAddr = req["caller_addr"]?.GetValue<string>() ?? string.Empty;
        var spaceJson = await state.RedeemInvitationOnIssuerAsync(remoteEndpointId, callerAddr, token, cancellationToken).ConfigureAwait(false);
        var myAddr = await GetLocalTicketAsync(cancellationToken).ConfigureAwait(false);
        await state.RecordControlRoundAsync(remoteEndpointId, "enrolled", spaceJson["space_id"]?.GetValue<string>(), cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["space"] = spaceJson,
            ["peer_addr"] = myAddr,
        };
    }

    private async Task<JsonObject> HandleInboundSyncAsync(string remoteEndpointId, JsonObject req, CancellationToken cancellationToken)
    {
        var peerAddr = req["peer_addr"]?.GetValue<string>();
        var spaces = req["spaces"] as JsonArray ?? new JsonArray();
        var replySpaces = await state.SyncSpacesFromPeerAsync(remoteEndpointId, peerAddr, spaces, cancellationToken).ConfigureAwait(false);
        var myAddr = await GetLocalTicketAsync(cancellationToken).ConfigureAwait(false);
        await state.RecordControlRoundAsync(remoteEndpointId, "ok", "inbound_sync", cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["peer_addr"] = myAddr,
            ["spaces"] = replySpaces,
        };
    }

    private async Task<JsonObject> HandleInboundEchoAsync(string remoteEndpointId, JsonObject req, CancellationToken cancellationToken)
    {
        if (!await state.SharesActiveSpaceAsync(remoteEndpointId, cancellationToken).ConfigureAwait(false))
        {
            await state.RecordEchoAsync(false, cancellationToken).ConfigureAwait(false);
            throw new FabricApiException("unauthorized", "Caller is not an active member of a shared Space.");
        }
        await state.RecordEchoAsync(true, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["payload"] = req["payload"]?.GetValue<string>() ?? string.Empty,
        };
    }

    private async Task<JsonObject> HandleInboundLeaveAsync(string remoteEndpointId, JsonObject req, CancellationToken cancellationToken)
    {
        var spaceId = req["space_id"]?.GetValue<string>() ?? throw new FabricApiException("invalid_request");
        await state.ApplyPeerDepartureAsync(spaceId, remoteEndpointId, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true };
    }

    private async Task<JsonObject> SendControlRequestAsync(
        string target,
        JsonObject payload,
        string expectedPeerId,
        CancellationToken cancellationToken)
    {
        await using var conn = await endpoint.ConnectAsync(target, FabricProtocolConstants.ControlAlpn, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(conn.RemoteEndpointId, expectedPeerId, StringComparison.Ordinal))
            throw new FabricApiException("unauthorized", "Authenticated remote endpoint identity did not match.");

        await state.RememberPeerAsync(conn.RemoteEndpointId, addr: null, "peer", cancellationToken).ConfigureAwait(false);
        await using var stream = await conn.OpenBiAsync(cancellationToken).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteControlAsync(stream, Encoding.UTF8.GetBytes(payload.ToJsonString()), cancellationToken).ConfigureAwait(false);
        await stream.FinishSendAsync(cancellationToken).ConfigureAwait(false);

        var replyBytes = await FabricLengthPrefixedFrame.ReadControlAsync(stream, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("Control stream closed without response.");
        var reply = JsonNode.Parse(replyBytes) as JsonObject
            ?? throw new InvalidDataException("Invalid control response JSON.");

        if (reply["error"]?.GetValue<string>() is { } err)
            throw new FabricApiException(err, reply["remediation"]?.GetValue<string>());
        return reply;
    }

    private async Task<string> ResolveTargetAsync(string endpointId, CancellationToken cancellationToken)
        => await state.ResolvePeerAddressAsync(endpointId, cancellationToken).ConfigureAwait(false) ?? endpointId;

    private static JsonObject ErrorJson(string code, string? remediation = null) => new()
    {
        ["error"] = code,
        ["remediation"] = remediation,
    };
}
