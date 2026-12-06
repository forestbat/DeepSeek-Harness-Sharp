using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime.Iroh;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime.Services;

internal sealed class PendingHostedCall(
    string callId,
    string serviceName,
    IrohBiStream remoteStream)
{
    public string CallId => callId;
    public string ServiceName => serviceName;
    public IrohBiStream RemoteStream => remoteStream;
    public TaskCompletionSource<Stream> WorkerAccepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class AttachedServiceWorker(string serviceName) : IDisposable
{
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    public string ServiceName => serviceName;
    public Stream? AttachStream { get; set; }
    public ulong AttachCorrelation { get; set; }
    public CancellationToken Token => _cts.Token;

    public async Task SendOfferAsync(
        string callId,
        ushort version,
        string operation,
        string bodyHex,
        ulong revision,
        string runtimeBootId,
        CancellationToken cancellationToken)
    {
        if (AttachStream is null)
            throw new FabricApiException("unavailable", $"No worker attached for service '{ServiceName}'.");

        var notification = new JsonObject
        {
            ["version"] = 1,
            ["request_id"] = null,
            ["revision"] = revision,
            ["runtime_boot_id"] = runtimeBootId,
            ["result"] = new JsonObject
            {
                ["type"] = "service_call_offer",
                ["payload"] = new JsonObject
                {
                    ["service"] = ServiceName,
                    ["call_id"] = callId,
                    ["version"] = version,
                    ["operation"] = operation,
                    ["body_hex"] = bodyHex,
                },
            },
        };
        var bytes = Encoding.UTF8.GetBytes(notification.ToJsonString());
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await FabricLengthPrefixedFrame.WriteLocalAsync(AttachStream, AttachCorrelation, bytes, cancellationToken).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        _cts.Dispose();
        _writeGate.Dispose();
    }
}

/** Manages hosted service registration, lifecycle, local attach/accept streams, and remote `service` RPCs. */
internal sealed class FabricHostedServiceManager(FabricStateStore state) : IDisposable
{
    private readonly ConcurrentDictionary<string, AttachedServiceWorker> _attached = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingHostedCall> _pendingCalls = new(StringComparer.Ordinal);

    public JsonObject StartService(FabricHostedServiceDefinition definition)
    {
        definition.Enabled = true;
        state.PersistMutationLocked();
        return new JsonObject { ["service"] = definition.Service };
    }

    public JsonObject StopService(FabricHostedServiceDefinition definition)
    {
        definition.Enabled = false;
        state.PersistMutationLocked();
        if (_attached.TryRemove(definition.Service, out var worker))
            worker.Dispose();
        return new JsonObject { ["service"] = definition.Service };
    }

    public JsonObject ListServices(string? after)
    {
        var defs = state.ListServicesLocked();
        var items = after is null
            ? defs
            : [.. defs.SkipWhile(s => string.CompareOrdinal(s.Service, after) <= 0)];

        var array = new JsonArray();
        foreach (var def in items)
        {
            var workerReady = def.Enabled && _attached.TryGetValue(def.Service, out var w) && !w.Token.IsCancellationRequested;
            var status = !def.Enabled ? "stopped" : workerReady ? "ready" : "starting";
            array.Add(new JsonObject
            {
                ["service"] = def.Service,
                ["manifest"] = def.Manifest.DeepClone(),
                ["enabled"] = def.Enabled,
                ["state"] = status,
            });
        }
        return new JsonObject
        {
            ["services"] = array,
            ["next"] = null,
        };
    }

    public async Task AttachWorkerLoopAsync(
        string serviceName,
        Stream localStream,
        ulong correlation,
        Func<ulong, string, JsonNode?, byte[]> envelopeBuilder,
        CancellationToken cancellationToken)
    {
        var (_, def) = await state.ReadAsync(() => state.RequireServiceLocked(serviceName), cancellationToken).ConfigureAwait(false);
        if (!def.Enabled)
            throw new FabricApiException("conflict", $"Service '{serviceName}' is not started.");

        var worker = new AttachedServiceWorker(serviceName)
        {
            AttachStream = localStream,
            AttachCorrelation = correlation,
        };

        if (_attached.TryRemove(serviceName, out var old))
            old.Dispose();
        _attached[serviceName] = worker;

        try
        {
            var ackBytes = envelopeBuilder(correlation, "service_attached", new JsonObject { ["service"] = serviceName });
            await FabricLengthPrefixedFrame.WriteLocalAsync(localStream, correlation, ackBytes, cancellationToken).ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, worker.Token);
            var probe = new byte[1];
            while (!linked.Token.IsCancellationRequested)
            {
                var n = await localStream.ReadAsync(probe, linked.Token).ConfigureAwait(false);
                if (n == 0)
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            _attached.TryRemove(new KeyValuePair<string, AttachedServiceWorker>(serviceName, worker));
            worker.Dispose();
        }
    }

    public async Task AcceptWorkerCallAsync(
        string serviceName,
        string callId,
        Stream localStream,
        ulong correlation,
        Func<ulong, string, JsonNode?, byte[]> envelopeBuilder,
        CancellationToken cancellationToken)
    {
        if (!_pendingCalls.TryGetValue(callId, out var pending) || pending.ServiceName != serviceName)
            throw new FabricApiException("not_found", $"Pending hosted call '{callId}' was not found.");

        var ackBytes = envelopeBuilder(correlation, "service_accepted", new JsonObject
        {
            ["service"] = serviceName,
            ["call_id"] = callId,
        });
        await FabricLengthPrefixedFrame.WriteLocalAsync(localStream, correlation, ackBytes, cancellationToken).ConfigureAwait(false);
        pending.WorkerAccepted.TrySetResult(localStream);
        await pending.Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task HandleRemoteAsync(
        string peerEndpointId,
        IrohBiStream remoteStream,
        JsonNode body,
        FabricSessionLease lease)
    {
        if (body is not JsonArray req || req.Count == 0)
        {
            await SendOutcomeErrorAsync(remoteStream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var op = req[0]!.GetValue<ulong>();
        switch (op)
        {
            case 0: // Describe: NO Accept frame!
                await HandleDescribeRemoteAsync(peerEndpointId, remoteStream, lease.Token).ConfigureAwait(false);
                break;
            case 1: // Call: [1, serviceName, version, operation, $bytes]
                await HandleCallRemoteAsync(peerEndpointId, remoteStream, req, lease).ConfigureAwait(false);
                break;
            default:
                await SendOutcomeErrorAsync(remoteStream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleDescribeRemoteAsync(string peerEndpointId, IrohBiStream remoteStream, CancellationToken ct)
    {
        var exposures = await state.GetAuthorizedExposuresAsync(peerEndpointId, "service", "service", ct).ConfigureAwait(false);
        if (exposures.Count == 0)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(remoteStream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var exposedNames = exposures.Select(e => e.Service).Where(n => n is not null).ToHashSet(StringComparer.Ordinal);
        var (_, defs) = await state.ReadAsync(() => state.ListServicesLocked(), ct).ConfigureAwait(false);

        var descriptors = new JsonArray();
        foreach (var def in defs)
        {
            if (!exposedNames.Contains(def.Service))
                continue;
            var ready = def.Enabled && _attached.TryGetValue(def.Service, out var worker) && !worker.Token.IsCancellationRequested;
            var description = def.Manifest["description"]?.GetValue<string>() ?? string.Empty;
            var maxCalls = def.Manifest["max_calls"]?.GetValue<ulong>() ?? 1;
            var versions = BuildVersionsCborArray(def.Manifest["versions"] as JsonArray);
            descriptors.Add(new JsonArray(1, def.Service, description, new JsonArray(maxCalls, versions), ready));
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(remoteStream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(descriptors, null)), ct).ConfigureAwait(false);
    }

    private async Task HandleCallRemoteAsync(string peerEndpointId, IrohBiStream remoteStream, JsonArray req, FabricSessionLease lease)
    {
        if (req.Count < 5)
        {
            await SendOutcomeErrorAsync(remoteStream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var serviceName = req[1]?.GetValue<string>() ?? string.Empty;
        var version = checked((ushort)FabricProtocolConstants.ReadUInt64(req[2]));
        var operation = req[3]?.GetValue<string>() ?? string.Empty;
        var bodyHex = req[4]?["$bytes"]?.GetValue<string>() ?? string.Empty;

        var authorized = await state.IsAuthorizedForServiceAsync(
            peerEndpointId, "service", "service", e => e.Service == serviceName, lease.Token).ConfigureAwait(false);
        if (!authorized)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(remoteStream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), lease.Token).ConfigureAwait(false);
            return;
        }

        if (!_attached.TryGetValue(serviceName, out var worker) || worker.Token.IsCancellationRequested)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(remoteStream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnavailableStatus), lease.Token).ConfigureAwait(false);
            return;
        }

        var callId = Guid.NewGuid().ToString("N");
        var pending = new PendingHostedCall(callId, serviceName, remoteStream);
        _pendingCalls[callId] = pending;
        try
        {
            var (revision, bootId) = await state.GetStampAsync(lease.Token).ConfigureAwait(false);
            await worker.SendOfferAsync(callId, version, operation, bodyHex, revision, bootId, lease.Token).ConfigureAwait(false);

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, worker.Token);
            waitCts.CancelAfter(TimeSpan.FromSeconds(10));
            var workerStream = await pending.WorkerAccepted.Task.WaitAsync(waitCts.Token).ConfigureAwait(false);
            await FabricLengthPrefixedFrame.RelayBidirectionalAsync(workerStream, remoteStream, lease.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lease.RevokedByAuthorization)
        {
            try { await SendOutcomeErrorAsync(remoteStream, FabricProtocolConstants.ShutdownStatus).ConfigureAwait(false); }
            catch { }
        }
        catch
        {
            if (!pending.WorkerAccepted.Task.IsCompletedSuccessfully)
            {
                try { await SendOutcomeErrorAsync(remoteStream, FabricProtocolConstants.UnavailableStatus).ConfigureAwait(false); }
                catch { }
            }
        }
        finally
        {
            _pendingCalls.TryRemove(callId, out _);
            pending.Completed.TrySetResult();
        }
    }

    private static JsonArray BuildVersionsCborArray(JsonArray? versionsJson)
    {
        var result = new JsonArray();
        if (versionsJson is null)
            return result;
        foreach (var v in versionsJson.OfType<JsonObject>())
        {
            var verNum = v["version"]?.GetValue<ushort>() ?? 1;
            var ops = new JsonArray();
            if (v["operations"] is JsonArray opsArr)
            {
                foreach (var op in opsArr.OfType<JsonObject>())
                    ops.Add(new JsonArray(op["name"]?.GetValue<string>() ?? "", op["interaction"]?.GetValue<string>() ?? "unary"));
            }
            result.Add(new JsonArray(verNum, ops));
        }
        return result;
    }

    private static Task SendOutcomeErrorAsync(IrohBiStream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);

    public void Dispose()
    {
        foreach (var w in _attached.Values)
            w.Dispose();
    }
}
