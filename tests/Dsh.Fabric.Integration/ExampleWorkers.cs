using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Integration;

/** In-repo reference agent and hosted service workers used by `Dsh.Fabric.Integration`. */
internal static class ExampleWorkers
{
    public static async Task<int> RunAgentAsync(string[] args, CancellationToken cancellationToken)
    {
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        _ = args; // Additional agent arguments are verified by caller configuration tests.
        string? stateDir = null;
        var waitingPrompts = new ConcurrentDictionary<string, (string Prompt, string ArtifactDir)>(StringComparer.Ordinal);
        var activeCancels = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var outputGate = new SemaphoreSlim(1, 1);

        async Task EmitAsync(JsonObject obj)
        {
            await outputGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await Console.Out.WriteLineAsync(obj.ToJsonString()).ConfigureAwait(false);
                await Console.Out.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally { outputGate.Release(); }
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await Console.In.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (JsonNode.Parse(line) is not JsonObject msg)
                continue;

            var type = msg["type"]?.GetValue<string>();
            switch (type)
            {
                case "init":
                    stateDir = msg["state_dir"]?.GetValue<string>();
                    await EmitAsync(new JsonObject { ["type"] = "ready" }).ConfigureAwait(false);
                    break;

                case "submit":
                {
                    var taskId = msg["task_id"]!.GetValue<string>();
                    var text = msg["message"]?.GetValue<string>() ?? string.Empty;
                    var artifactDir = msg["artifact_dir"]?.GetValue<string>() ?? Path.GetTempPath();
                    var cts = new CancellationTokenSource();
                    activeCancels[taskId] = cts;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (text.StartsWith("echo ", StringComparison.Ordinal))
                            {
                                var echoed = text["echo ".Length..];
                                await EmitAsync(new JsonObject
                                {
                                    ["type"] = "event",
                                    ["task_id"] = taskId,
                                    ["kind"] = "completed",
                                    ["text"] = echoed,
                                    ["state"] = 3,
                                    ["result"] = echoed,
                                }).ConfigureAwait(false);
                            }
                            else if (text.StartsWith("ask ", StringComparison.Ordinal))
                            {
                                var prompt = text["ask ".Length..];
                                waitingPrompts[taskId] = (prompt, artifactDir);
                                await EmitAsync(new JsonObject
                                {
                                    ["type"] = "event",
                                    ["task_id"] = taskId,
                                    ["kind"] = "input_required",
                                    ["text"] = "Waiting for continuation input.",
                                    ["state"] = 2,
                                }).ConfigureAwait(false);
                            }
                            else if (text.StartsWith("sleep ", StringComparison.Ordinal))
                            {
                                var msText = text["sleep ".Length..].Trim();
                                var ms = int.TryParse(msText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 60_000;
                                try
                                {
                                    await Task.Delay(ms, cts.Token).ConfigureAwait(false);
                                    await EmitAsync(new JsonObject
                                    {
                                        ["type"] = "event",
                                        ["task_id"] = taskId,
                                        ["kind"] = "completed",
                                        ["text"] = "slept",
                                        ["state"] = 3,
                                        ["result"] = "slept",
                                    }).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    await EmitAsync(new JsonObject
                                    {
                                        ["type"] = "event",
                                        ["task_id"] = taskId,
                                        ["kind"] = "cancelled",
                                        ["text"] = "cancelled",
                                        ["state"] = 5,
                                    }).ConfigureAwait(false);
                                }
                            }
                            else if (text.StartsWith("fetch ", StringComparison.Ordinal))
                            {
                                var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 5 && stateDir is not null)
                                {
                                    var peer = parts[1];
                                    var root = parts[2];
                                    var remotePath = parts[3];
                                    var artifactName = parts[4];
                                    var normalizedPath = remotePath.StartsWith('/') ? remotePath[1..] : remotePath;
                                    var localDest = Path.Combine(artifactDir, artifactName);
                                    Directory.CreateDirectory(artifactDir);
                                    var client = new FabricClient(stateDir);
                                    _ = await FabricFileTransfer.DownloadAsync(
                                        client, peer, $"{root}:/{normalizedPath}", localDest,
                                        Guid.NewGuid().ToString("N"), replace: true, resume: false,
                                        cancellationToken: cts.Token).ConfigureAwait(false);
                                    await EmitAsync(new JsonObject
                                    {
                                        ["type"] = "event",
                                        ["task_id"] = taskId,
                                        ["kind"] = "artifact",
                                        ["text"] = artifactName,
                                        ["artifact"] = artifactName,
                                        ["state"] = 3,
                                        ["result"] = artifactName,
                                    }).ConfigureAwait(false);
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            await EmitAsync(new JsonObject
                            {
                                ["type"] = "event",
                                ["task_id"] = taskId,
                                ["kind"] = "failed",
                                ["text"] = ex.Message,
                                ["state"] = 4,
                                ["result"] = ex.Message,
                            }).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (!waitingPrompts.ContainsKey(taskId) && activeCancels.TryRemove(taskId, out var removed))
                                removed.Dispose();
                        }
                    }, CancellationToken.None);
                    break;
                }

                case "send":
                {
                    var taskId = msg["task_id"]!.GetValue<string>();
                    var answer = msg["message"]?.GetValue<string>() ?? string.Empty;
                    if (waitingPrompts.TryRemove(taskId, out var entry))
                    {
                        var combined = $"{entry.Prompt} {answer}";
                        await EmitAsync(new JsonObject
                        {
                            ["type"] = "event",
                            ["task_id"] = taskId,
                            ["kind"] = "completed",
                            ["text"] = combined,
                            ["state"] = 3,
                            ["result"] = combined,
                        }).ConfigureAwait(false);
                    }
                    if (activeCancels.TryRemove(taskId, out var cts))
                        cts.Dispose();
                    break;
                }

                case "cancel":
                {
                    var taskId = msg["task_id"]!.GetValue<string>();
                    if (activeCancels.TryRemove(taskId, out var cts))
                    {
                        cts.Cancel();
                        cts.Dispose();
                    }
                    await EmitAsync(new JsonObject
                    {
                        ["type"] = "event",
                        ["task_id"] = taskId,
                        ["kind"] = "cancelled",
                        ["text"] = "cancelled",
                        ["state"] = 5,
                    }).ConfigureAwait(false);
                    break;
                }
            }
        }
        return 0;
    }

    public static async Task<int> RunServiceAsync(string[] args, CancellationToken cancellationToken)
    {
        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (args is ["manifest"])
        {
            var manifest = new JsonObject
            {
                ["description"] = "Fabric C# SDK integration hosted service",
                ["max_calls"] = 16,
                ["versions"] = new JsonArray(
                    new JsonObject
                    {
                        ["version"] = 1,
                        ["operations"] = new JsonArray(
                            new JsonObject { ["name"] = "echo", ["interaction"] = "unary" }),
                    },
                    new JsonObject
                    {
                        ["version"] = 2,
                        ["operations"] = new JsonArray(
                            new JsonObject { ["name"] = "pipe", ["interaction"] = "bytes" },
                            new JsonObject { ["name"] = "count", ["interaction"] = "stream" },
                            new JsonObject { ["name"] = "hold", ["interaction"] = "resource" }),
                    }),
            };
            await Console.Out.WriteLineAsync(manifest.ToJsonString()).ConfigureAwait(false);
            return 0;
        }

        if (args is ["serve", var stateDir, var serviceName])
            return await ServeHostedAsync(stateDir, serviceName, cancellationToken).ConfigureAwait(false);

        await Console.Error.WriteLineAsync("Usage: fabric-example-service <manifest|serve <state-dir> <service>>").ConfigureAwait(false);
        return 2;
    }

    private static async Task<int> ServeHostedAsync(string stateDir, string serviceName, CancellationToken cancellationToken)
    {
        await using var attachStream = await FabricConnection.ConnectAsync(stateDir, cancellationToken).ConfigureAwait(false);
        var attachReq = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["version"] = 1,
            ["operation"] = "service_attach",
            ["service"] = serviceName,
        }.ToJsonString());
        await FabricConnection.WriteAsync(attachStream, 1, attachReq, cancellationToken).ConfigureAwait(false);

        var ackFrame = await FabricLengthPrefixedFrame.ReadLocalAsync(attachStream, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("Attach ACK missing.");
        _ = JsonNode.Parse(ackFrame.Payload);

        while (!cancellationToken.IsCancellationRequested)
        {
            var offerFrame = await FabricLengthPrefixedFrame.ReadLocalAsync(attachStream, cancellationToken).ConfigureAwait(false);
            if (offerFrame is null)
                break;

            var offer = JsonNode.Parse(offerFrame.Value.Payload)?["result"]?["payload"] as JsonObject;
            if (offer is null)
                continue;

            var callId = offer["call_id"]?.GetValue<string>() ?? string.Empty;
            var version = offer["version"]?.GetValue<ushort>() ?? 0;
            var operation = offer["operation"]?.GetValue<string>() ?? string.Empty;
            var bodyHex = offer["body_hex"]?.GetValue<string>() ?? string.Empty;
            var body = Convert.FromHexString(bodyHex);

            _ = Task.Run(() => HandleCallAsync(stateDir, serviceName, callId, version, operation, body, cancellationToken), CancellationToken.None);
        }
        return 0;
    }

    private static async Task HandleCallAsync(
        string stateDir,
        string serviceName,
        string callId,
        ushort version,
        string operation,
        byte[] body,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await FabricConnection.ConnectAsync(stateDir, cancellationToken).ConfigureAwait(false);
            var acceptReq = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["version"] = 1,
                ["operation"] = "service_accept",
                ["service"] = serviceName,
                ["call_id"] = callId,
            }.ToJsonString());
            await FabricConnection.WriteAsync(stream, 1, acceptReq, cancellationToken).ConfigureAwait(false);
            var ack = await FabricLengthPrefixedFrame.ReadLocalAsync(stream, cancellationToken).ConfigureAwait(false);
            if (ack is null)
                return;

            switch ((version, operation))
            {
                case (1, "echo"):
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.AcceptFrame(new JsonObject { ["$bytes"] = string.Empty }), cancellationToken).ConfigureAwait(false);
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeOkFrame(new JsonObject { ["$bytes"] = Convert.ToHexStringLower(body) }), cancellationToken).ConfigureAwait(false);
                    break;

                case (2, "pipe"):
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.AcceptFrame(new JsonObject { ["$bytes"] = string.Empty }), cancellationToken).ConfigureAwait(false);
                    long total = 0;
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                        if (frame is null)
                            break;
                        if (frame.Value.Kind == FabricFrameKind.Cancel)
                        {
                            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                                FabricProtocolConstants.OutcomeErrorFrame(FabricProtocolConstants.CancelledStatus), CancellationToken.None).ConfigureAwait(false);
                            return;
                        }
                        if (frame.Value.Kind == FabricFrameKind.Data && frame.Value.Channel == 0)
                        {
                            total += frame.Value.Data.Length;
                            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                                FabricProtocolConstants.DataFrame(1, frame.Value.Data.Span), cancellationToken).ConfigureAwait(false);
                        }
                        else if (frame.Value.Kind == FabricFrameKind.End && frame.Value.Channel == 0)
                        {
                            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                                FabricProtocolConstants.EndFrame(1), cancellationToken).ConfigureAwait(false);
                            break;
                        }
                    }
                    var countBytes = Encoding.UTF8.GetBytes(total.ToString(CultureInfo.InvariantCulture));
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeOkFrame(new JsonObject { ["$bytes"] = Convert.ToHexStringLower(countBytes) }), cancellationToken).ConfigureAwait(false);
                    break;
                }

                case (2, "count"):
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.AcceptFrame(new JsonObject { ["$bytes"] = string.Empty }), cancellationToken).ConfigureAwait(false);
                    var n = int.Parse(Encoding.UTF8.GetString(body), CultureInfo.InvariantCulture);
                    for (var i = 1; i <= n; i++)
                    {
                        var item = Encoding.UTF8.GetBytes($"{i}\n");
                        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                            FabricProtocolConstants.DataFrame(1, item), cancellationToken).ConfigureAwait(false);
                    }
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeOkFrame(new JsonObject { ["$bytes"] = Convert.ToHexStringLower(body) }), cancellationToken).ConfigureAwait(false);
                    break;
                }

                case (2, "hold"):
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.AcceptFrame(new JsonObject { ["$bytes"] = string.Empty }), cancellationToken).ConfigureAwait(false);
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                        if (frame is null)
                            return;
                        if (frame.Value.Kind == FabricFrameKind.Cancel)
                        {
                            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                                FabricProtocolConstants.OutcomeErrorFrame(FabricProtocolConstants.CancelledStatus), CancellationToken.None).ConfigureAwait(false);
                            return;
                        }
                    }
                    break;
                }

                default:
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.OutcomeErrorFrame(FabricProtocolConstants.NotFoundStatus), CancellationToken.None).ConfigureAwait(false);
                    break;
            }
        }
        catch { }
    }
}
