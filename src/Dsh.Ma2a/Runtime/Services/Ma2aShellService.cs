using System.Text.Json.Nodes;
using Dsh.Ma2a.Runtime.Iroh;
using Dsh.Ma2a.Services;
using Dsh.Pty;

namespace Dsh.Ma2a.Runtime.Services;

/** Interactive remote `shell` service powered by `Dsh.Pty.PtySession` with resize and revocation handling. */
internal static class Ma2aShellService
{
    public static async Task HandleAsync(IrohBiStream stream, JsonNode body, Ma2aSessionLease lease)
    {
        if (body is not JsonArray req || req.Count < 4 || req[0] is not JsonArray prog)
        {
            await SendOutcomeErrorAsync(stream, Ma2aProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var program = prog[0]?.GetValue<string>()
            ?? (OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh");
        var args = prog.Count > 1 && prog[1] is JsonArray argsArr
            ? argsArr.Select(a => a?.GetValue<string>() ?? string.Empty).ToList()
            : [];
        var cwd = prog.Count > 2 ? prog[2]?.GetValue<string>() : null;
        var dims = req[2] as JsonArray;
        var cols = dims is { Count: 2 } ? checked((ushort)Ma2aProtocolConstants.ReadUInt64(dims[0])) : (ushort)80;
        var rows = dims is { Count: 2 } ? checked((ushort)Ma2aProtocolConstants.ReadUInt64(dims[1])) : (ushort)24;
        var lifetimeMs = Ma2aProtocolConstants.ReadUInt64(req[3]);

        using var pty = await PtyHost.Default.StartAsync(new PtyStartInfo
        {
            FileName = program,
            Arguments = args,
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : cwd,
            Columns = cols,
            Rows = rows,
        }, cancellationToken: lease.Token).ConfigureAwait(false);

        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);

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
                    await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        Ma2aProtocolConstants.DataFrame(1, buf.AsSpan(0, n)), sessionCts.Token).ConfigureAwait(false);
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
                    var frame = await Ma2aLengthPrefixedFrame.TryReadServiceFrameAsync(stream, sessionCts.Token).ConfigureAwait(false);
                    if (frame is null)
                        break;
                    switch (frame.Value.Kind)
                    {
                        case Ma2aFrameKind.Data when frame.Value.Channel == 0:
                            await pty.WriteAsync(frame.Value.Data, sessionCts.Token).ConfigureAwait(false);
                            break;
                        case Ma2aFrameKind.Control:
                            if (frame.Value.DecodeCbor() is JsonArray { Count: 2 } ctrl
                                && ctrl[0]?.GetValue<ulong>() == 0
                                && ctrl[1] is JsonArray { Count: 2 } size)
                            {
                                var newCols = checked((ushort)Ma2aProtocolConstants.ReadUInt64(size[0]));
                                var newRows = checked((ushort)Ma2aProtocolConstants.ReadUInt64(size[1]));
                                pty.Resize(newRows, newCols);
                            }
                            break;
                        case Ma2aFrameKind.Cancel:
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
        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            Ma2aProtocolConstants.OutcomeOkFrame(new JsonArray(exitCodeNode, reason)), CancellationToken.None).ConfigureAwait(false);
    }

    private static Task SendOutcomeErrorAsync(IrohBiStream stream, byte status)
        => Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
