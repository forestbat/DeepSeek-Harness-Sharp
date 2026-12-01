using System.Diagnostics;
using System.Text.Json.Nodes;
using Dsh.Ma2a.Runtime.Iroh;
using Dsh.Ma2a.Services;

namespace Dsh.Ma2a.Runtime.Services;

/** Executes remote non-interactive `exec` commands with bounded stdio streaming and cancellation. */
internal static class Ma2aExecService
{
    private const int ChunkBytes = 16_384;

    public static async Task HandleAsync(IrohBiStream stream, JsonNode body, Ma2aSessionLease lease)
    {
        if (body is not JsonArray req || req.Count < 3 || req[0] is not JsonArray prog || prog.Count < 1)
        {
            await SendOutcomeErrorAsync(stream, Ma2aProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var program = prog[0]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(program))
        {
            await SendOutcomeErrorAsync(stream, Ma2aProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var args = prog.Count > 1 && prog[1] is JsonArray argsArr ? argsArr.Select(a => a?.GetValue<string>() ?? string.Empty).ToList() : [];
        var cwd = prog.Count > 2 ? prog[2]?.GetValue<string>() : null;
        var enableStdin = req[1]?.GetValue<bool>() ?? false;
        var timeoutMs = req[2]?.GetValue<ulong>() ?? 60_000;

        var startInfo = new ProcessStartInfo(program)
        {
            RedirectStandardInput = enableStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : cwd,
        };
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            await SendOutcomeErrorAsync(stream, Ma2aProtocolConstants.UnavailableStatus).ConfigureAwait(false);
            return;
        }

        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);

        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        execCts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(timeoutMs, 3_600_000)));
        var writeGate = new SemaphoreSlim(1, 1);
        var cancelledByClient = false;

        var stdoutTask = PumpOutputAsync(process.StandardOutput.BaseStream, 1, stream, writeGate, execCts.Token);
        var stderrTask = PumpOutputAsync(process.StandardError.BaseStream, 2, stream, writeGate, execCts.Token);
        var inputTask = Task.Run(async () =>
        {
            while (!execCts.Token.IsCancellationRequested)
            {
                var frame = await Ma2aLengthPrefixedFrame.TryReadServiceFrameAsync(stream, execCts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    cancelledByClient = true;
                    execCts.Cancel();
                    break;
                }
                if (frame.Value.Kind == Ma2aFrameKind.Cancel)
                {
                    cancelledByClient = true;
                    execCts.Cancel();
                    break;
                }
                if (enableStdin && frame.Value.Kind == Ma2aFrameKind.Data && frame.Value.Channel == 0)
                {
                    await process.StandardInput.BaseStream.WriteAsync(frame.Value.Data, execCts.Token).ConfigureAwait(false);
                    await process.StandardInput.BaseStream.FlushAsync(execCts.Token).ConfigureAwait(false);
                }
                if (enableStdin && frame.Value.Kind == Ma2aFrameKind.End && frame.Value.Channel == 0)
                {
                    process.StandardInput.Close();
                    break;
                }
            }
        }, execCts.Token);

        try
        {
            await process.WaitForExitAsync(execCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        execCts.Cancel();
        try { await inputTask.ConfigureAwait(false); } catch { }

        ulong reason = lease.RevokedByAuthorization ? 3UL : cancelledByClient ? 2UL : 0UL;
        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            Ma2aProtocolConstants.OutcomeOkFrame(new JsonArray(process.ExitCode, reason)), CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task PumpOutputAsync(Stream source, byte channel, IrohBiStream target, SemaphoreSlim gate, CancellationToken ct)
    {
        var buffer = new byte[ChunkBytes];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(target,
                        Ma2aProtocolConstants.DataFrame(channel, buffer.AsSpan(0, read)), ct).ConfigureAwait(false);
                }
                finally { gate.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private static Task SendOutcomeErrorAsync(IrohBiStream stream, byte status)
        => Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
