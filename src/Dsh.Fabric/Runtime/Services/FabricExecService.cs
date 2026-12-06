using System.Diagnostics;
using System.Text.Json.Nodes;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime.Services;

/** Executes remote non-interactive `exec` commands with bounded stdio streaming and cancellation. */
internal static class FabricExecService
{
    private const int ChunkBytes = 16_384;

    public static async Task HandleAsync(Stream stream, JsonNode body, FabricSessionLease lease, FabricSecurityGuard? security = null)
    {
        if (body is not JsonArray req || req.Count < 3 || req[0] is not JsonArray prog || prog.Count < 1)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var program = prog[0]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(program))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var args = prog.Count > 1 && prog[1] is JsonArray argsArr ? argsArr.Select(a => a?.GetValue<string>() ?? string.Empty).ToList() : [];
        var cwd = prog.Count > 2 ? prog[2]?.GetValue<string>() : null;
        var enableStdin = req[1]?.GetValue<bool>() ?? false;
        var timeoutMs = req[2]?.GetValue<ulong>() ?? 60_000;
        var commandSummary = args.Count == 0 ? program : $"{program} {string.Join(' ', args)}";

        string workingDirectory;
        try
        {
            workingDirectory = security is not null
                ? security.ResolveValidatedWorkingDirectory(cwd, "fabric_exec", commandSummary)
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

        var startInfo = new ProcessStartInfo(program)
        {
            RedirectStandardInput = enableStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory,
        };
        FabricProcessEnvironment.Scrub(startInfo.Environment);
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.UnavailableStatus).ConfigureAwait(false);
            return;
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);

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
                var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, execCts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    cancelledByClient = true;
                    execCts.Cancel();
                    break;
                }
                if (frame.Value.Kind == FabricFrameKind.Cancel)
                {
                    cancelledByClient = true;
                    execCts.Cancel();
                    break;
                }
                if (enableStdin && frame.Value.Kind == FabricFrameKind.Data && frame.Value.Channel == 0)
                {
                    await process.StandardInput.BaseStream.WriteAsync(frame.Value.Data, execCts.Token).ConfigureAwait(false);
                    await process.StandardInput.BaseStream.FlushAsync(execCts.Token).ConfigureAwait(false);
                }
                if (enableStdin && frame.Value.Kind == FabricFrameKind.End && frame.Value.Channel == 0)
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
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(process.ExitCode, reason)), CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task PumpOutputAsync(Stream source, byte channel, Stream target, SemaphoreSlim gate, CancellationToken ct)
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
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(target,
                        FabricProtocolConstants.DataFrame(channel, buffer.AsSpan(0, read)), ct).ConfigureAwait(false);
                }
                finally { gate.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private static Task SendOutcomeErrorAsync(Stream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
