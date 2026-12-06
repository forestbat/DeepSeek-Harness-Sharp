using System.Text.Json.Nodes;
using Dsh.Fabric.Services;
using Dsh.Pty;

namespace Dsh.Fabric.Runtime.Services;

/** Interactive remote `shell` service powered by `Dsh.Pty.PtySession` with resize and revocation handling. */
internal static class FabricShellService
{
    public static async Task HandleAsync(Stream stream, JsonNode body, FabricSessionLease lease, FabricSecurityGuard? security = null)
    {
        if (body is not JsonArray req || req.Count < 4 || req[0] is not JsonArray prog)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var program = prog[0]?.GetValue<string>()
            ?? (OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh");
        var args = prog.Count > 1 && prog[1] is JsonArray argsArr
            ? argsArr.Select(a => a?.GetValue<string>() ?? string.Empty).ToList()
            : [];
        var cwd = prog.Count > 2 ? prog[2]?.GetValue<string>() : null;
        var dims = req[2] as JsonArray;
        var cols = dims is { Count: 2 } ? checked((ushort)FabricProtocolConstants.ReadUInt64(dims[0])) : (ushort)80;
        var rows = dims is { Count: 2 } ? checked((ushort)FabricProtocolConstants.ReadUInt64(dims[1])) : (ushort)24;
        var lifetimeMs = FabricProtocolConstants.ReadUInt64(req[3]);
        var commandSummary = args.Count == 0 ? program : $"{program} {string.Join(' ', args)}";

        string workingDirectory;
        try
        {
            workingDirectory = security is not null
                ? security.ResolveValidatedWorkingDirectory(cwd, "fabric_shell", commandSummary)
                : (string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : cwd);
        }
        catch (UnauthorizedAccessException)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or ArgumentException)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        using var pty = await PtyHost.Default.StartAsync(new PtyStartInfo
        {
            FileName = program,
            Arguments = args,
            WorkingDirectory = workingDirectory,
            Environment = FabricProcessEnvironment.BuildPtyRemovalOverrides(),
            Columns = cols,
            Rows = rows,
        }, cancellationToken: lease.Token).ConfigureAwait(false);

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        sessionCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(lifetimeMs, 86_400_000)));
        var cancelledByClient = false;

        var outputTask = Task.Run(async () =>
        {
            var buf = new byte[16_384];
            try
            {
                while (!sessionCts.Token.IsCancellationRequested)
                {
                    var n = await pty.ReadAsync(buf, sessionCts.Token).ConfigureAwait(false);
                    if (n == 0)
                        break;
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.DataFrame(1, buf.AsSpan(0, n)), sessionCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }, sessionCts.Token);

        var inputTask = Task.Run(async () =>
        {
            try
            {
                while (!sessionCts.Token.IsCancellationRequested)
                {
                    var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                    if (frame is null)
                        break;
                    switch (frame.Value.Kind)
                    {
                        case FabricFrameKind.Data when frame.Value.Channel == 0:
                            await pty.WriteAsync(frame.Value.Data, sessionCts.Token).ConfigureAwait(false);
                            break;
                        case FabricFrameKind.Control:
                            if (frame.Value.DecodeCbor() is JsonArray { Count: 2 } ctrl
                                && ctrl[0]?.GetValue<ulong>() == 0
                                && ctrl[1] is JsonArray { Count: 2 } size)
                            {
                                var newCols = checked((ushort)FabricProtocolConstants.ReadUInt64(size[0]));
                                var newRows = checked((ushort)FabricProtocolConstants.ReadUInt64(size[1]));
                                pty.Resize(newRows, newCols);
                            }
                            break;
                        case FabricFrameKind.Cancel:
                            cancelledByClient = true;
                            sessionCts.Cancel();
                            await pty.StopAsync().ConfigureAwait(false);
                            return;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }, sessionCts.Token);

        try
        {
            await pty.WaitForExitAsync(sessionCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await pty.StopAsync().ConfigureAwait(false);
        }

        sessionCts.Cancel();
        await Task.WhenAll(outputTask, inputTask).ConfigureAwait(false);

        var reason = lease.RevokedByAuthorization ? 3UL : cancelledByClient ? 2UL : 0UL;
        var exitCodeNode = pty.ExitCode is { } code ? JsonValue.Create(code) : null;
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(exitCodeNode, reason)), CancellationToken.None).ConfigureAwait(false);
    }

    private static Task SendOutcomeErrorAsync(Stream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
