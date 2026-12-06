using System.Text.Json.Nodes;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime.Services;

/** Authenticates incoming `fabric/service/1` streams, enforces capability grants/exposures, and dispatches by service family. */
internal sealed class FabricServiceDispatcher(
    FabricStateStore state,
    FabricActiveSessions sessions,
    FabricFilesService filesService,
    FabricProcessManager processManager,
    FabricAgentManager agentManager,
    FabricHostedServiceManager hostedServiceManager,
    FabricSecurityGuard? security = null)
{
    public async Task HandleConnectionAsync(IFabricPeerConnection connection, CancellationToken hostToken)
    {
        var peerId = connection.RemoteEndpointId;
        if (!FabricJson.IsHex(peerId, 32))
            return;
        await state.RememberPeerAsync(peerId, addr: null, "peer", hostToken).ConfigureAwait(false);

        try
        {
            while (!hostToken.IsCancellationRequested)
            {
                var bi = await connection.AcceptBiAsync(hostToken).ConfigureAwait(false);
                if (bi is null)
                    break;
                _ = Task.Run(() => HandleStreamAsync(peerId, bi, hostToken), CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (hostToken.IsCancellationRequested) { }
        catch (IOException) { }
    }

    private async Task HandleStreamAsync(string peerEndpointId, FabricPeerStream stream, CancellationToken hostToken)
    {
        await using (stream)
        {
            var openFrame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, hostToken).ConfigureAwait(false);
            if (openFrame is null || openFrame.Value.Kind != FabricFrameKind.Open)
                return;

            JsonObject open;
            try
            {
                open = openFrame.Value.DecodeCbor() as JsonObject
                    ?? throw new InvalidDataException("Invalid Open CBOR.");
            }
            catch
            {
                await RejectAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                return;
            }

            var targetIdHex = open["2"]?["$bytes"]?.GetValue<string>();
            var familyCode = open["3"]?.GetValue<ulong>() ?? 0;
            var requestIdHex = open["1"]?["$bytes"]?.GetValue<string>() ?? string.Empty;
            var body = open["4"];
            var family = FabricProtocolConstants.FamilyName(familyCode);

            if (!string.Equals(targetIdHex, state.Identity.EndpointId, StringComparison.Ordinal) || family is null || body is null)
            {
                await RejectAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                return;
            }

            var authSpec = ResolveAuthorizationSpec(family, body);
            if (authSpec is null)
            {
                await RejectAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                return;
            }

            var (capability, kind, filter) = authSpec.Value;
            var authorized = await state.IsAuthorizedForServiceAsync(peerEndpointId, capability, kind, filter, hostToken).ConfigureAwait(false);
            if (!authorized)
            {
                await RejectAsync(stream, FabricProtocolConstants.UnauthorizedStatus).ConfigureAwait(false);
                return;
            }

            var lease = sessions.Register(peerEndpointId, capability, kind, filter, hostToken);
            try
            {
                switch (family)
                {
                    case "files":
                        await filesService.HandleFilesAsync(peerEndpointId, stream, body, lease).ConfigureAwait(false);
                        break;
                    case "transfer":
                        await filesService.HandleTransferAsync(peerEndpointId, requestIdHex, stream, body, lease).ConfigureAwait(false);
                        break;
                    case "exec":
                        await FabricExecService.HandleAsync(stream, body, lease, security).ConfigureAwait(false);
                        break;
                    case "shell":
                        await FabricShellService.HandleAsync(stream, body, lease, security).ConfigureAwait(false);
                        break;
                    case "proxy":
                        await FabricProxyService.HandleAsync(state, peerEndpointId, stream, body, lease).ConfigureAwait(false);
                        break;
                    case "process":
                        await processManager.HandleRemoteAsync(stream, body, lease).ConfigureAwait(false);
                        break;
                    case "agent":
                        await agentManager.HandleRemoteAsync(peerEndpointId, stream, body, lease).ConfigureAwait(false);
                        break;
                    case "service":
                        await hostedServiceManager.HandleRemoteAsync(peerEndpointId, stream, body, lease).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (lease.RevokedByAuthorization)
            {
                try
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeErrorFrame(FabricProtocolConstants.ShutdownStatus), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            catch (UnauthorizedAccessException)
            {
                try
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeErrorFrame(FabricProtocolConstants.UnauthorizedStatus), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            catch (Exception)
            {
                try
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeErrorFrame(FabricProtocolConstants.InternalErrorStatus), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            finally
            {
                sessions.Unregister(lease);
            }
        }
    }

    private static (string Capability, string Kind, Func<FabricExposureRecord, bool>? Filter)? ResolveAuthorizationSpec(string family, JsonNode body)
    {
        switch (family)
        {
            case "files" or "transfer":
            {
                if (body is not JsonArray req || req.Count < 1) return null;
                var op = req[0]?.GetValue<ulong>();
                var write = family == "files" ? op is 2 or 4 or 5 or 6 : op == 1;
                return (write ? "files_write" : "files_read", "files_root", null);
            }
            case "exec":
                return ("exec", "exec", null);
            case "shell":
                return ("shell", "shell", null);
            case "proxy":
                return ("proxy", "proxy", null);
            case "process":
                return ("process", "process", null);
            case "agent":
                return ("agent", "agent", null);
            case "service":
                return ("service", "service", null);
            default:
                return null;
        }
    }

    private static async Task RejectAsync(FabricPeerStream stream, byte status)
    {
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.RejectFrame(status), CancellationToken.None).ConfigureAwait(false);
        await stream.FinishSendAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
