using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime.Services;
using Dsh.Transport;

namespace Dsh.Fabric.Runtime;

/** Hosts the Local API IPC endpoint (Unix domain socket / Windows named pipe) and routes all 49 local commands. */
internal sealed class FabricLocalServer(
    FabricStateStore state,
    IFabricPeerEndpoint endpoint,
    FabricControlProtocol control,
    FabricProcessManager processManager,
    FabricAgentManager agentManager,
    FabricHostedServiceManager hostedServiceManager,
    Action requestShutdown) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, IFabricPeerConnection> _serviceConnections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _connectGates = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private Socket? _unixListener;
    private Task? _acceptLoopTask;
    private string? _unixSocketPath;

    public void Start(CancellationToken hostToken)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(hostToken, _cts.Token);
        if (OperatingSystem.IsWindows())
        {
            var pipeName = FabricConnection.WindowsPipeName(state.StateDirectory)
                ?? throw new InvalidOperationException("Failed to derive Windows named pipe for Fabric runtime.");
            _acceptLoopTask = Task.Run(() => AcceptWindowsPipesAsync(pipeName, linked), CancellationToken.None);
        }
        else
        {
            var runDir = Path.Combine(state.StateDirectory, "run-v1");
            Directory.CreateDirectory(runDir);
            _unixSocketPath = Path.Combine(runDir, "control.sock");
            if (File.Exists(_unixSocketPath))
                File.Delete(_unixSocketPath);
            _unixListener = OwnerOnlyFiles.ListenUnixSocket(_unixSocketPath, backlog: 64);
            _acceptLoopTask = Task.Run(() => AcceptUnixSocketsAsync(_unixListener, linked), CancellationToken.None);
        }
    }

    private async Task AcceptUnixSocketsAsync(Socket listener, CancellationTokenSource linked)
    {
        try
        {
            while (!linked.IsCancellationRequested)
            {
                var client = await listener.AcceptAsync(linked.Token).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    await using var stream = new NetworkStream(client, ownsSocket: true);
                    await HandleConnectionAsync(stream, linked.Token).ConfigureAwait(false);
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        finally { linked.Dispose(); }
    }

    private async Task AcceptWindowsPipesAsync(string pipeName, CancellationTokenSource linked)
    {
        try
        {
            while (!linked.IsCancellationRequested)
            {
                var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await server.WaitForConnectionAsync(linked.Token).ConfigureAwait(false);
                }
                catch
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                _ = Task.Run(async () =>
                {
                    await using (server)
                        await HandleConnectionAsync(server, linked.Token).ConfigureAwait(false);
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally { linked.Dispose(); }
    }

    private async Task HandleConnectionAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                LocalIpcFrame? frame;
                try
                {
                    frame = await FabricLengthPrefixedFrame.ReadLocalAsync(stream, cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidDataException)
                {
                    await WriteErrorAsync(stream, 0, "invalid_frame", "Frame length or encoding is invalid.", cancellationToken).ConfigureAwait(false);
                    break;
                }
                if (frame is null)
                    break;

                JsonObject request;
                try
                {
                    request = JsonNode.Parse(frame.Value.Payload) as JsonObject
                        ?? throw new InvalidDataException("Request JSON must be an object.");
                }
                catch (Exception)
                {
                    await WriteErrorAsync(stream, frame.Value.Correlation, "invalid_frame", "Invalid request JSON.", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!TryValidateVersion(request, out var versionError))
                {
                    await WriteErrorAsync(stream, frame.Value.Correlation, versionError!, "Set version to 1.", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var operation = request["operation"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(operation))
                {
                    await WriteErrorAsync(stream, frame.Value.Correlation, "invalid_request", "Missing operation.", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (operation == "stream_open")
                {
                    await HandleStreamOpenAsync(stream, frame.Value.Correlation, request, cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (operation == "service_attach")
                {
                    await HandleServiceAttachAsync(stream, frame.Value.Correlation, request, cancellationToken).ConfigureAwait(false);
                    return;
                }
                if (operation == "service_accept")
                {
                    await HandleServiceAcceptAsync(stream, frame.Value.Correlation, request, cancellationToken).ConfigureAwait(false);
                    return;
                }

                await DispatchStandardCommandAsync(stream, frame.Value.Correlation, operation, request, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private async Task DispatchStandardCommandAsync(
        Stream stream,
        ulong correlation,
        string operation,
        JsonObject request,
        CancellationToken cancellationToken)
    {
        var requestId = request["request_id"]?.GetValue<string>();
        try
        {
            var (revision, resultType, payload, fragmentAllowed, shouldShutdown) = operation switch
            {
                "handshake" => await SimpleReadAsync("handshake", () => new JsonObject
                {
                    ["endpoint_id"] = state.Identity.EndpointId,
                    ["runtime_version"] = FabricProtocolConstants.RuntimeVersion,
                    ["runtime_boot_id"] = state.RuntimeBootId,
                }, cancellationToken).ConfigureAwait(false),

                "status" => await SimpleReadAsync("status", () => new JsonObject
                {
                    ["endpoint_id"] = state.Identity.EndpointId,
                    ["runtime_version"] = FabricProtocolConstants.RuntimeVersion,
                    ["online"] = true,
                    ["runtime_boot_id"] = state.RuntimeBootId,
                    ["transport"] = state.BuildTransportJson(),
                }, cancellationToken).ConfigureAwait(false),

                "endpoint_info" => await HandleEndpointInfoAsync(cancellationToken).ConfigureAwait(false),
                "snapshot_fetch" => await HandleSnapshotFetchAsync(cancellationToken).ConfigureAwait(false),
                "snapshot_stamp" => await HandleSnapshotStampAsync(cancellationToken).ConfigureAwait(false),
                "operations_status" => await SimpleReadAsync("operations_status", () => new JsonObject { ["pending"] = 0 }, cancellationToken).ConfigureAwait(false),

                "graceful_shutdown" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () => ("shutdown", new JsonObject { ["stopping"] = true }, false), cancellationToken, triggerShutdown: true).ConfigureAwait(false),

                "space_create" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () => ("space_created", state.SpaceCreateLocked(RequireString(request, "name")), false), cancellationToken).ConfigureAwait(false),
                "space_list" => await ReadWithFragmentAsync("spaces", () => state.SpaceListLocked(), cancellationToken).ConfigureAwait(false),
                "space_show" => await SimpleReadAsync("space", () => state.RequireActiveSpaceLocked(RequireHex(request, "space_id", 32)).ToSummaryJson(), cancellationToken).ConfigureAwait(false),
                "space_details_fetch" => await SimpleReadAsync("space_details", () => state.RequireActiveSpaceLocked(RequireHex(request, "space_id", 32)).ToDetailsJson(), cancellationToken).ConfigureAwait(false),

                "space_invite" => await HandleSpaceInviteAsync(request, cancellationToken).ConfigureAwait(false),
                "space_redeem" => await HandleSpaceRedeemAsync(request, cancellationToken).ConfigureAwait(false),
                "space_grant" => await HandleSpaceGrantAsync(request, cancellationToken).ConfigureAwait(false),
                "space_revoke" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var result = state.RevokeLocked(RequireHex(request, "space_id", 32), RequireHex(request, "peer_endpoint_id", 32));
                    return ("space_revoked", result, true);
                }, cancellationToken).ConfigureAwait(false),
                "space_leave" => await HandleSpaceLeaveAsync(request, cancellationToken).ConfigureAwait(false),

                "control_sync_trigger" => await HandleControlSyncTriggerAsync(request, cancellationToken).ConfigureAwait(false),
                "control_sync_status" => await HandleControlSyncStatusAsync(request, cancellationToken).ConfigureAwait(false),
                "echo_call" => await HandleEchoCallAsync(request, cancellationToken).ConfigureAwait(false),

                "public_relay_configure" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var url = RequireString(request, "url");
                    state.ConfigurePublicRelayLocked(url);
                    return ("public_relay_configured", state.PublicRelayStatusLocked(), false);
                }, cancellationToken).ConfigureAwait(false),
                "public_relay_status" => await SimpleReadAsync("public_relay_status", state.PublicRelayStatusLocked, cancellationToken).ConfigureAwait(false),
                "public_relay_disable" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    state.ConfigurePublicRelayLocked(null);
                    return ("public_relay_status", state.PublicRelayStatusLocked(), false);
                }, cancellationToken).ConfigureAwait(false),

                "service_expose" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var exposure = ParseExposure(request);
                    return ("service_exposed", state.ExposeLocked(exposure), true);
                }, cancellationToken).ConfigureAwait(false),
                "service_unexpose" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var exposure = ParseExposure(request, forUnexpose: true);
                    return ("service_unexposed", state.UnexposeLocked(exposure), true);
                }, cancellationToken).ConfigureAwait(false),
                "service_exposure_list" => await SimpleReadAsync("service_exposures", state.ListExposuresLocked, cancellationToken).ConfigureAwait(false),

                "process_list" => await SimpleReadAsync("processes", () => processManager.ListLocal(OptionalString(request, "after")), cancellationToken).ConfigureAwait(false),
                "process_inspect" => await SimpleReadAsync("process", () => processManager.InspectLocal(RequireHex(request, "process_id", 16)), cancellationToken).ConfigureAwait(false),
                "process_terminate" => await HandleProcessTerminateAsync(request, cancellationToken).ConfigureAwait(false),
                "process_delete" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () => ("process_deleted", processManager.DeleteLocal(RequireHex(request, "process_id", 16)), false), cancellationToken).ConfigureAwait(false),

                "agent_define" => await HandleAgentDefineAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_undefine" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var name = RequireString(request, "agent");
                    state.UndefineAgentLocked(name);
                    return ("agent_undefined", new JsonObject { ["agent"] = name }, false);
                }, cancellationToken).ConfigureAwait(false),
                "agent_start" => await HandleAgentStartAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_stop" => await HandleAgentStopAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_list" => await HandleAgentListAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_task_list" => await SimpleReadAsync("agent_tasks", () => agentManager.ListTasksLocal(OptionalString(request, "agent"), OptionalString(request, "after")), cancellationToken).ConfigureAwait(false),
                "agent_task_inspect" => await SimpleReadAsync("agent_task", () => agentManager.InspectTaskLocal(RequireHex(request, "task_id", 16)), cancellationToken).ConfigureAwait(false),
                "agent_task_events" => await SimpleReadAsync("agent_task_events", () => agentManager.TaskEventsLocal(RequireHex(request, "task_id", 16), RequireUInt(request, "after")), cancellationToken).ConfigureAwait(false),
                "agent_task_artifact_read" => await HandleAgentArtifactReadAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_task_submit" => await HandleAgentTaskSubmitAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_task_send" => await HandleAgentTaskSendAsync(request, cancellationToken).ConfigureAwait(false),
                "agent_task_cancel" => await HandleAgentTaskCancelAsync(request, cancellationToken).ConfigureAwait(false),

                "service_register" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var name = RequireString(request, "service");
                    var manifest = request["manifest"] as JsonObject ?? throw new FabricApiException("invalid_request", "Expected manifest object.");
                    state.RegisterServiceLocked(name, manifest);
                    return ("service_registered", new JsonObject { ["service"] = name }, false);
                }, cancellationToken).ConfigureAwait(false),
                "service_unregister" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                {
                    var name = RequireString(request, "service");
                    state.UnregisterServiceLocked(name);
                    return ("service_unregistered", new JsonObject { ["service"] = name }, false);
                }, cancellationToken).ConfigureAwait(false),
                "service_start" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                    ("service_started", hostedServiceManager.StartService(state.RequireServiceLocked(RequireString(request, "service"))), false), cancellationToken).ConfigureAwait(false),
                "service_stop" => await MutateSimpleAsync(operation, RequireRequestId(request), request, () =>
                    ("service_stopped", hostedServiceManager.StopService(state.RequireServiceLocked(RequireString(request, "service"))), false), cancellationToken).ConfigureAwait(false),
                "service_hosted_list" => await SimpleReadAsync("services", () => hostedServiceManager.ListServices(OptionalString(request, "after")), cancellationToken).ConfigureAwait(false),

                _ => throw new FabricApiException("invalid_request", $"Unsupported operation '{operation}'."),
            };

            var responseBytes = BuildSuccessEnvelopeBytes(requestId, revision, resultType, payload);
            if (fragmentAllowed && responseBytes.Length > FabricProtocolConstants.MaxLocalFrameBytes)
            {
                await WriteFragmentedAsync(stream, correlation, revision, responseBytes, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await FabricLengthPrefixedFrame.WriteLocalAsync(stream, correlation, responseBytes, cancellationToken).ConfigureAwait(false);
            }

            if (shouldShutdown)
                requestShutdown();
        }
        catch (FabricApiException error)
        {
            await WriteErrorAsync(stream, correlation, error.ErrorCode, error.Remediation, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleStreamOpenAsync(Stream stream, ulong correlation, JsonObject request, CancellationToken cancellationToken)
    {
        try
        {
            _ = RequireRequestId(request);
            var targetId = RequireHex(request, "target_endpoint_id", 32);
            var service = RequireString(request, "service");
            if (FabricProtocolConstants.FamilyCode(service) is null)
                throw new FabricApiException("invalid_request", $"Unknown service family '{service}'.");

            var conn = await GetOrConnectServiceAsync(targetId, cancellationToken).ConfigureAwait(false);
            FabricPeerStream bi;
            try
            {
                bi = await conn.OpenBiAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (_serviceConnections.TryRemove(new KeyValuePair<string, IFabricPeerConnection>(targetId, conn)))
                    await conn.DisposeAsync().ConfigureAwait(false);
                conn = await GetOrConnectServiceAsync(targetId, cancellationToken).ConfigureAwait(false);
                bi = await conn.OpenBiAsync(cancellationToken).ConfigureAwait(false);
            }

            var (revision, _) = await state.GetStampAsync(cancellationToken).ConfigureAwait(false);
            var ackBytes = BuildSuccessEnvelopeBytes(
                requestId: null,
                revision,
                "stream_opened",
                new JsonObject
                {
                    ["service"] = service,
                    ["target_endpoint_id"] = targetId,
                });
            await FabricLengthPrefixedFrame.WriteLocalAsync(stream, correlation, ackBytes, cancellationToken).ConfigureAwait(false);

            await using (bi)
                await FabricLengthPrefixedFrame.RelayBidirectionalAsync(stream, bi, cancellationToken).ConfigureAwait(false);
        }
        catch (FabricApiException error)
        {
            await WriteErrorAsync(stream, correlation, error.ErrorCode, error.Remediation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await WriteErrorAsync(stream, correlation, "unavailable", error.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleServiceAttachAsync(Stream stream, ulong correlation, JsonObject request, CancellationToken cancellationToken)
    {
        try
        {
            var serviceName = RequireString(request, "service");
            var (_, bootId) = await state.GetStampAsync(cancellationToken).ConfigureAwait(false);
            await hostedServiceManager.AttachWorkerLoopAsync(
                serviceName,
                stream,
                correlation,
                (corr, type, payload) => BuildSuccessEnvelopeBytes(null, state.GetStampAsync(CancellationToken.None).GetAwaiter().GetResult().Revision, type, payload, bootId),
                cancellationToken).ConfigureAwait(false);
        }
        catch (FabricApiException error)
        {
            await WriteErrorAsync(stream, correlation, error.ErrorCode, error.Remediation, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleServiceAcceptAsync(Stream stream, ulong correlation, JsonObject request, CancellationToken cancellationToken)
    {
        try
        {
            var serviceName = RequireString(request, "service");
            var callId = RequireString(request, "call_id");
            var (_, bootId) = await state.GetStampAsync(cancellationToken).ConfigureAwait(false);
            await hostedServiceManager.AcceptWorkerCallAsync(
                serviceName,
                callId,
                stream,
                correlation,
                (corr, type, payload) => BuildSuccessEnvelopeBytes(null, state.GetStampAsync(CancellationToken.None).GetAwaiter().GetResult().Revision, type, payload, bootId),
                cancellationToken).ConfigureAwait(false);
        }
        catch (FabricApiException error)
        {
            await WriteErrorAsync(stream, correlation, error.ErrorCode, error.Remediation, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IFabricPeerConnection> GetOrConnectServiceAsync(string targetEndpointId, CancellationToken cancellationToken)
    {
        if (_serviceConnections.TryGetValue(targetEndpointId, out var cached))
        {
            if (cached.IsValid)
                return cached;
            if (_serviceConnections.TryRemove(new KeyValuePair<string, IFabricPeerConnection>(targetEndpointId, cached)))
                await cached.DisposeAsync().ConfigureAwait(false);
        }

        var gate = _connectGates.GetOrAdd(targetEndpointId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_serviceConnections.TryGetValue(targetEndpointId, out cached))
            {
                if (cached.IsValid)
                    return cached;
                if (_serviceConnections.TryRemove(new KeyValuePair<string, IFabricPeerConnection>(targetEndpointId, cached)))
                    await cached.DisposeAsync().ConfigureAwait(false);
            }

            var peerTarget = await state.ResolvePeerAddressAsync(targetEndpointId, cancellationToken).ConfigureAwait(false) ?? targetEndpointId;
            var conn = await endpoint.ConnectAsync(peerTarget, FabricProtocolConstants.ServiceAlpn, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(conn.RemoteEndpointId, targetEndpointId, StringComparison.Ordinal))
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                throw new FabricApiException("unauthorized", "Authenticated service peer did not match target endpoint ID.");
            }
            _serviceConnections[targetEndpointId] = conn;
            return conn;
        }
        finally { gate.Release(); }
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleEndpointInfoAsync(CancellationToken ct)
    {
        var ticket = await control.GetLocalTicketAsync(ct).ConfigureAwait(false);
        return await SimpleReadAsync("endpoint_info", () => new JsonObject
        {
            ["endpoint_id"] = state.Identity.EndpointId,
            ["runtime_version"] = FabricProtocolConstants.RuntimeVersion,
            ["online"] = true,
            ["ticket"] = ticket,
            ["transport"] = state.BuildTransportJson(),
        }, ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleSnapshotFetchAsync(CancellationToken ct)
    {
        var (revision, snapshot) = await state.BuildSnapshotAsync(ct).ConfigureAwait(false);
        return (revision, "snapshot", snapshot, true, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleSnapshotStampAsync(CancellationToken ct)
    {
        var (revision, bootId) = await state.GetStampAsync(ct).ConfigureAwait(false);
        return (revision, "snapshot_stamp", new JsonObject
        {
            ["revision"] = revision,
            ["runtime_boot_id"] = bootId,
        }, false, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleSpaceInviteAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var spaceId = RequireHex(request, "space_id", 32);
        var ttlMs = request["ttl_ms"]?.GetValue<long>() ?? throw new FabricApiException("invalid_request", "Missing ttl_ms.");
        if (ttlMs <= 0)
            throw new FabricApiException("invalid_request", "ttl_ms must be positive.");
        var outputPath = RequireString(request, "output_path");
        var ticket = await control.GetLocalTicketAsync(ct).ConfigureAwait(false);

        return await MutateSimpleAsync("space_invite", requestId, request, () =>
        {
            var token = state.CreateInvitationTokenLocked(spaceId, ttlMs, ticket);
            OwnerOnlyFiles.Write(outputPath, token);
            return ("space_invitation_created", new JsonObject
            {
                ["space_id"] = spaceId,
                ["output_path"] = outputPath,
            }, false);
        }, ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleSpaceRedeemAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var invitation = RequireString(request, "invitation");
        var result = await control.RedeemAsync(invitation, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("space_redeem", requestId, request, () => ("space_redeemed", result, false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleSpaceGrantAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var spaceId = RequireHex(request, "space_id", 32);
        var peerId = RequireHex(request, "peer_endpoint_id", 32);
        var result = await MutateSimpleAsync("space_grant", requestId, request, () =>
        {
            var granted = state.GrantLocked(
                spaceId,
                peerId,
                RequireBool(request, "files_read"),
                RequireBool(request, "files_write"),
                RequireBool(request, "exec"),
                RequireBool(request, "shell"),
                RequireBool(request, "proxy"),
                RequireBool(request, "process"),
                RequireBool(request, "agent"),
                RequireBool(request, "service"));
            return ("space_granted", granted, true);
        }, ct).ConfigureAwait(false);
        return result;
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleSpaceLeaveAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var spaceId = RequireHex(request, "space_id", 32);
        string? owner = null;
        var res = await MutateSimpleAsync("space_leave", requestId, request, () =>
        {
            var (spaceOwner, leftJson) = state.LeaveLocked(spaceId);
            owner = spaceOwner;
            return ("space_left", leftJson, true);
        }, ct).ConfigureAwait(false);
        if (owner is not null)
            await control.NotifyLeaveAsync(owner, spaceId, ct).ConfigureAwait(false);
        return res;
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleControlSyncTriggerAsync(JsonObject request, CancellationToken ct)
    {
        _ = RequireRequestId(request);
        var peerId = RequireHex(request, "peer_endpoint_id", 32);
        var result = await control.SyncWithPeerAsync(peerId, ct).ConfigureAwait(false);
        var (revision, _) = await state.GetStampAsync(ct).ConfigureAwait(false);
        return (revision, "control_sync_triggered", result, false, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleControlSyncStatusAsync(JsonObject request, CancellationToken ct)
    {
        var peerId = RequireHex(request, "peer_endpoint_id", 32);
        var (revision, snapshot) = await state.BuildSnapshotAsync(ct).ConfigureAwait(false);
        var rounds = snapshot["control_rounds"] as JsonArray ?? new JsonArray();
        var latest = rounds.OfType<JsonObject>().LastOrDefault(r => r["peer_endpoint_id"]?.GetValue<string>() == peerId);
        return (revision, "control_sync_status", new JsonObject
        {
            ["peer_endpoint_id"] = peerId,
            ["last_round"] = latest?.DeepClone(),
        }, false, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleEchoCallAsync(JsonObject request, CancellationToken ct)
    {
        _ = RequireRequestId(request);
        var targetId = RequireHex(request, "target_endpoint_id", 32);
        var payload = RequireString(request, "payload");
        var result = await control.EchoAsync(targetId, payload, ct).ConfigureAwait(false);
        var (revision, _) = await state.GetStampAsync(ct).ConfigureAwait(false);
        return (revision, "echo_result", result, false, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleProcessTerminateAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var processId = RequireHex(request, "process_id", 16);
        var graceMs = RequireUInt(request, "grace_ms");
        var result = await processManager.TerminateLocalAsync(processId, graceMs, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("process_terminate", requestId, request, () => ("process_terminated", result, false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentDefineAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var definition = new FabricAgentDefinition
        {
            Agent = RequireString(request, "agent"),
            Description = request["description"]?.GetValue<string>() ?? string.Empty,
            Program = RequireString(request, "program"),
            Args = request["args"] is JsonArray args ? [.. args.Select(a => a!.GetValue<string>())] : [],
            Cwd = OptionalString(request, "cwd"),
            Env = request["env"] is JsonArray env
                ? [.. env.OfType<JsonObject>().Select(e => new FabricEnvPair(e["name"]!.GetValue<string>(), e["value"]!.GetValue<string>()))]
                : [],
            Tools = request["tools"] is JsonArray tools ? [.. tools.Select(t => t!.GetValue<string>())] : [],
            MaxTasks = request["max_tasks"]?.GetValue<byte>() ?? 1,
        };
        return await MutateSimpleAsync("agent_define", requestId, request, () =>
            ("agent_defined", state.DefineAgentLocked(definition).ToPublicJson(agentManager.GetInstanceJson(definition.Agent)), false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentStartAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var agentName = RequireString(request, "agent");
        var (_, def) = await state.ReadAsync(() => state.RequireAgentLocked(agentName), ct).ConfigureAwait(false);
        var res = await agentManager.StartAgentAsync(def, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("agent_start", requestId, request, () => ("agent_started", res, false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentStopAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var agentName = RequireString(request, "agent");
        var (_, def) = await state.ReadAsync(() => state.RequireAgentLocked(agentName), ct).ConfigureAwait(false);
        var res = await agentManager.StopAgentAsync(def, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("agent_stop", requestId, request, () => ("agent_stopped", res, false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentListAsync(JsonObject request, CancellationToken ct)
    {
        var after = OptionalString(request, "after");
        return await SimpleReadAsync("agents", () =>
        {
            var items = state.ListAgentsLocked();
            var filtered = after is null ? items : [.. items.SkipWhile(a => string.CompareOrdinal(a.Agent, after) <= 0)];
            return new JsonObject
            {
                ["agents"] = new JsonArray([.. filtered.Select(a => (JsonNode)a.ToPublicJson(agentManager.GetInstanceJson(a.Agent)))]),
                ["next"] = null,
            };
        }, ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentArtifactReadAsync(JsonObject request, CancellationToken ct)
    {
        var taskId = RequireHex(request, "task_id", 16);
        var name = RequireString(request, "name");
        var offset = request["offset"]?.GetValue<ulong>() ?? 0;
        var res = await agentManager.ReadArtifactLocalAsync(taskId, name, offset, ct).ConfigureAwait(false);
        var (revision, _) = await state.GetStampAsync(ct).ConfigureAwait(false);
        return (revision, "agent_task_artifact", res, false, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentTaskSubmitAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var agent = RequireString(request, "agent");
        var message = ExtractLocalAgentMessage(request["message"]);
        var task = await agentManager.SubmitTaskAsync(agent, message, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("agent_task_submit", requestId, request, () => ("agent_task_submitted", task.ToLocalSummaryJson(), false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentTaskSendAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var taskId = RequireHex(request, "task_id", 16);
        var message = ExtractLocalAgentMessage(request["message"]);
        var inspect = agentManager.InspectTaskLocal(taskId);
        var agent = inspect["task"]?["agent"]?.GetValue<string>() ?? throw new FabricApiException("not_found");
        var task = await agentManager.SendTaskMessageAsync(agent, taskId, message, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("agent_task_send", requestId, request, () => ("agent_task_sent", task.ToLocalSummaryJson(), false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> HandleAgentTaskCancelAsync(JsonObject request, CancellationToken ct)
    {
        var requestId = RequireRequestId(request);
        var taskId = RequireHex(request, "task_id", 16);
        var inspect = agentManager.InspectTaskLocal(taskId);
        var agent = inspect["task"]?["agent"]?.GetValue<string>() ?? throw new FabricApiException("not_found");
        var task = await agentManager.CancelTaskAsync(agent, taskId, ct).ConfigureAwait(false);
        return await MutateSimpleAsync("agent_task_cancel", requestId, request, () => ("agent_task_cancelled", task.ToLocalSummaryJson(), false), ct).ConfigureAwait(false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> SimpleReadAsync(
        string type,
        Func<JsonNode?> reader,
        CancellationToken ct)
    {
        var (rev, payload) = await state.ReadAsync(reader, ct).ConfigureAwait(false);
        return (rev, type, payload, false, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> ReadWithFragmentAsync(
        string type,
        Func<JsonNode?> reader,
        CancellationToken ct)
    {
        var (rev, payload) = await state.ReadAsync(reader, ct).ConfigureAwait(false);
        return (rev, type, payload, true, false);
    }

    private async Task<(ulong Revision, string Type, JsonNode? Payload, bool Fragment, bool Shutdown)> MutateSimpleAsync(
        string operation,
        string requestId,
        JsonObject request,
        Func<(string Type, JsonNode? Payload, bool NotifyAuth)> action,
        CancellationToken ct,
        bool triggerShutdown = false)
    {
        var (rev, type, payload) = await state.ExecuteMutationAsync(operation, requestId, request, action, ct).ConfigureAwait(false);
        return (rev, type, payload, false, triggerShutdown);
    }

    private byte[] BuildSuccessEnvelopeBytes(string? requestId, ulong revision, string resultType, JsonNode? payload, string? bootOverride = null)
    {
        var envelope = new JsonObject
        {
            ["version"] = 1,
            ["request_id"] = requestId,
            ["revision"] = revision,
            ["runtime_boot_id"] = bootOverride ?? state.RuntimeBootId,
            ["result"] = new JsonObject
            {
                ["type"] = resultType,
                ["payload"] = payload,
            },
        };
        return Encoding.UTF8.GetBytes(envelope.ToJsonString());
    }

    private async Task WriteFragmentedAsync(Stream stream, ulong correlation, ulong revision, byte[] fullPayload, CancellationToken ct)
    {
        var totalChunks = (fullPayload.Length + FabricProtocolConstants.MaxSnapshotChunkBytes - 1) / FabricProtocolConstants.MaxSnapshotChunkBytes;
        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * FabricProtocolConstants.MaxSnapshotChunkBytes;
            var count = Math.Min(FabricProtocolConstants.MaxSnapshotChunkBytes, fullPayload.Length - offset);
            var fragment = new JsonObject
            {
                ["type"] = "snapshot_fragment",
                ["revision"] = revision,
                ["runtime_boot_id"] = state.RuntimeBootId,
                ["index"] = (ulong)i,
                ["last"] = i == totalChunks - 1,
                ["data_hex"] = Convert.ToHexStringLower(fullPayload.AsSpan(offset, count)),
            };
            await FabricLengthPrefixedFrame.WriteLocalAsync(stream, correlation, Encoding.UTF8.GetBytes(fragment.ToJsonString()), ct).ConfigureAwait(false);
        }
    }

    private static Task WriteErrorAsync(Stream stream, ulong correlation, string error, string? remediation, CancellationToken ct)
    {
        var obj = new JsonObject
        {
            ["version"] = 1,
            ["error"] = error,
            ["remediation"] = remediation,
        };
        return FabricLengthPrefixedFrame.WriteLocalAsync(stream, correlation, Encoding.UTF8.GetBytes(obj.ToJsonString()), ct);
    }

    private static bool TryValidateVersion(JsonObject request, out string? error)
    {
        if (request["version"] is JsonValue val && val.TryGetValue<int>(out var v) && v == 1)
        {
            error = null;
            return true;
        }
        error = "version_mismatch";
        return false;
    }

    private static string RequireRequestId(JsonObject request)
        => RequireHex(request, "request_id", 16);

    private static string RequireString(JsonObject request, string field)
        => request[field] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s)
            ? s
            : throw new FabricApiException("invalid_request", $"Missing or empty '{field}'.");

    private static string? OptionalString(JsonObject request, string field)
        => request[field] is null ? null : request[field]!.GetValue<string>();

    private static bool RequireBool(JsonObject request, string field)
        => request[field]?.GetValue<bool>() ?? throw new FabricApiException("invalid_request", $"Missing '{field}'.");

    private static uint RequireUInt(JsonObject request, string field)
        => request[field]?.GetValue<uint>() ?? throw new FabricApiException("invalid_request", $"Missing '{field}'.");

    private static string RequireHex(JsonObject request, string field, int byteLength)
    {
        var value = RequireString(request, field);
        if (!FabricJson.IsHex(value, byteLength))
            throw new FabricApiException("invalid_request", $"Field '{field}' must be {byteLength * 2} lowercase hex chars.");
        return value;
    }

    private static FabricExposureRecord ParseExposure(JsonObject request, bool forUnexpose = false) => new()
    {
        SpaceId = RequireHex(request, "space_id", 32),
        Kind = RequireString(request, "kind"),
        Root = OptionalString(request, "root"),
        Path = forUnexpose ? null : OptionalString(request, "path"),
        Access = forUnexpose ? null : OptionalString(request, "access"),
        Host = OptionalString(request, "host"),
        PortStart = request["port_start"] is null ? null : request["port_start"]!.GetValue<int>(),
        PortEnd = request["port_end"] is null ? null : request["port_end"]!.GetValue<int>(),
        Agent = OptionalString(request, "agent"),
        Service = OptionalString(request, "service"),
    };

    private static string ExtractLocalAgentMessage(JsonNode? node)
    {
        if (node is JsonObject obj && obj["parts"] is JsonArray parts && parts.Count > 0)
            return string.Join("\n", parts.OfType<JsonObject>().Select(p => p["content"]?.GetValue<string>() ?? string.Empty));
        return node?.ToString() ?? string.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _unixListener?.Dispose(); } catch { }
        if (_acceptLoopTask is not null)
            try { await _acceptLoopTask.ConfigureAwait(false); } catch { }
        foreach (var conn in _serviceConnections.Values)
            await conn.DisposeAsync().ConfigureAwait(false);
        if (_unixSocketPath is not null && File.Exists(_unixSocketPath))
            try { File.Delete(_unixSocketPath); } catch { }
        _cts.Dispose();
    }
}
