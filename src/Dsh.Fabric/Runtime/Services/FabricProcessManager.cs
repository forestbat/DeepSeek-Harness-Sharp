using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime.Services;

internal sealed class ManagedProcessEntry
{
    private const int MaxRetainedBytes = 2 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly List<byte> _output = [];
    private readonly List<Action> _subscribers = [];
    private readonly TaskCompletionSource _runningTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _exitedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public required string ProcessIdHex { get; init; }
    public required byte[] ProcessIdBytes { get; init; }
    public required string Program { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public required bool EnableStdin { get; init; }
    public required long StartedAtMs { get; init; }

    public Process? Process { get; set; }
    public ulong StateCode { get; private set; } = 1; // 1=Starting, 2=Running, 3=Exited, 4=Terminated
    public int? ExitCode { get; private set; }
    public ulong? EndReason { get; private set; }
    public long? EndedAtMs { get; private set; }
    public bool Terminated { get; private set; }
    public bool StdinClosed { get; private set; }

    public Task RunningTask => _runningTcs.Task;
    public Task ExitedTask => _exitedTcs.Task;

    public string StateName => StateCode switch
    {
        0 => "pending",
        1 => "starting",
        2 => "running",
        3 => "exited",
        4 => "terminated",
        _ => "unknown",
    };

    public void MarkRunning()
    {
        lock (_gate)
        {
            if (StateCode < 2)
                StateCode = 2;
        }
        _runningTcs.TrySetResult();
    }

    public void MarkExited(int exitCode, bool terminated)
    {
        List<Action> subs;
        lock (_gate)
        {
            Terminated |= terminated;
            ExitCode = exitCode;
            EndReason = Terminated ? 1UL : 0UL;
            EndedAtMs ??= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            StateCode = Terminated ? 4UL : 3UL;
            subs = [.. _subscribers];
        }
        _runningTcs.TrySetResult();
        _exitedTcs.TrySetResult();
        foreach (var sub in subs)
            sub();
    }

    public void AppendOutput(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
            return;
        List<Action> subs;
        lock (_gate)
        {
            if (_output.Count + chunk.Length > MaxRetainedBytes)
            {
                var overflow = _output.Count + chunk.Length - MaxRetainedBytes;
                if (overflow >= _output.Count) _output.Clear();
                else _output.RemoveRange(0, overflow);
            }
            _output.AddRange(chunk);
            subs = [.. _subscribers];
        }
        foreach (var sub in subs)
            sub();
    }

    public (byte[] Data, int TotalLength, bool Finished) ReadFrom(int offset)
    {
        lock (_gate)
        {
            var finished = StateCode >= 3;
            if (offset >= _output.Count)
                return ([], _output.Count, finished);
            var slice = _output.GetRange(offset, _output.Count - offset).ToArray();
            return (slice, _output.Count, finished);
        }
    }

    public Action Subscribe(Action callback)
    {
        lock (_gate)
        {
            _subscribers.Add(callback);
            return () =>
            {
                lock (_gate)
                    _subscribers.Remove(callback);
            };
        }
    }

    public async Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (!EnableStdin || Process is null || StdinClosed)
            throw new InvalidOperationException("Process stdin is unavailable.");
        await Process.StandardInput.BaseStream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await Process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void CloseStdin()
    {
        lock (_gate)
        {
            if (StdinClosed)
                return;
            StdinClosed = true;
        }
        try { Process?.StandardInput.Close(); }
        catch { }
    }

    public JsonObject ToLocalJson()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["process_id"] = ProcessIdHex,
                ["program"] = Program,
                ["state"] = StateName,
                ["exit_code"] = ExitCode,
                ["started_at_ms"] = StartedAtMs,
                ["ended_at_ms"] = EndedAtMs,
            };
        }
    }

    public JsonArray ToCborSummary()
    {
        lock (_gate)
        {
            return new JsonArray(
                new JsonObject { ["$bytes"] = ProcessIdHex },
                Program,
                StateCode,
                EndReason is { } reason ? JsonValue.Create(reason) : null,
                ExitCode is { } code ? JsonValue.Create(code) : null,
                StartedAtMs);
        }
    }
}

/** Supervises durable background processes and serves both local `process_*` APIs and remote `process` streams. */
internal sealed class FabricProcessManager(FabricSecurityGuard? security = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, ManagedProcessEntry> _processes = new(StringComparer.Ordinal);

    public ManagedProcessEntry StartManaged(
        string program,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        IReadOnlyList<FabricEnvPair>? environment,
        bool enableStdin)
    {
        var idBytes = RandomNumberGenerator.GetBytes(16);
        var idHex = Convert.ToHexStringLower(idBytes);
        var useCmdWrapper = OperatingSystem.IsWindows()
            && (program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var startInfo = new ProcessStartInfo(useCmdWrapper ? "cmd.exe" : program)
        {
            RedirectStandardInput = enableStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
        };
        FabricProcessEnvironment.Scrub(startInfo.Environment);
        if (useCmdWrapper)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(program);
        }
        foreach (var arg in arguments)
            startInfo.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var env in environment)
                startInfo.Environment[env.Name] = env.Value;

        var entry = new ManagedProcessEntry
        {
            ProcessIdHex = idHex,
            ProcessIdBytes = idBytes,
            Program = program,
            Arguments = [.. arguments],
            EnableStdin = enableStdin,
            StartedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{program}'.");
        entry.Process = process;
        _processes[idHex] = entry;
        entry.MarkRunning();

        _ = Task.Run(async () =>
        {
            var stdoutPump = DrainStreamAsync(process.StandardOutput.BaseStream, entry);
            var stderrPump = DrainStreamAsync(process.StandardError.BaseStream, entry);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
            entry.MarkExited(process.ExitCode, terminated: false);
        });

        return entry;
    }

    public JsonObject ListLocal(string? after)
    {
        var ordered = _processes.Values
            .OrderBy(p => p.ProcessIdHex, StringComparer.Ordinal)
            .ToList();
        var items = after is null
            ? ordered
            : [.. ordered.SkipWhile(p => string.CompareOrdinal(p.ProcessIdHex, after) <= 0)];
        return new JsonObject
        {
            ["processes"] = new JsonArray([.. items.Select(p => (JsonNode)p.ToLocalJson())]),
            ["next"] = null,
        };
    }

    public JsonObject InspectLocal(string processId)
    {
        if (!_processes.TryGetValue(processId, out var entry))
            throw new FabricApiException("not_found", $"Process '{processId}' was not found.");
        return new JsonObject { ["process"] = entry.ToLocalJson() };
    }

    public async Task<JsonObject> TerminateLocalAsync(string processId, uint graceMs, CancellationToken cancellationToken)
    {
        if (!_processes.TryGetValue(processId, out var entry))
            throw new FabricApiException("not_found", $"Process '{processId}' was not found.");
        await TerminateEntryAsync(entry, graceMs, cancellationToken).ConfigureAwait(false);
        return entry.ToLocalJson();
    }

    public JsonObject DeleteLocal(string processId)
    {
        if (!_processes.TryGetValue(processId, out var entry))
            throw new FabricApiException("not_found", $"Process '{processId}' was not found.");
        if (entry.StateCode < 3)
            throw new FabricApiException("conflict", "Cannot delete a running process before termination.");
        _processes.TryRemove(processId, out _);
        return new JsonObject { ["process_id"] = processId };
    }

    public async Task TerminateEntryAsync(ManagedProcessEntry entry, uint graceMs, CancellationToken cancellationToken)
    {
        if (entry.Process is { HasExited: false } process)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
            using var timeoutCts = graceMs > 0
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (timeoutCts is not null)
                timeoutCts.CancelAfter((int)Math.Min(graceMs, 60_000));
            try { await entry.ExitedTask.WaitAsync(timeoutCts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            entry.MarkExited(process.HasExited ? process.ExitCode : -1, terminated: true);
        }
        else if (entry.StateCode < 3)
        {
            entry.MarkExited(-1, terminated: true);
        }
    }

    public async Task HandleRemoteAsync(
        Stream stream,
        JsonNode body,
        FabricSessionLease lease)
    {
        if (body is not JsonArray req || req.Count == 0)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var op = req[0]!.GetValue<ulong>();
        switch (op)
        {
            case 0: // Start: [0, program, args, cwd?, env?, stdin]
                await HandleStartRemoteAsync(stream, req).ConfigureAwait(false);
                break;
            case 1: // List
                await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                    FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);
                var list = new JsonArray([.. _processes.Values.OrderBy(p => p.ProcessIdHex, StringComparer.Ordinal).Select(p => (JsonNode)p.ToCborSummary())]);
                await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                    FabricProtocolConstants.OutcomeOkFrame(new JsonArray(1, list, null)), lease.Token).ConfigureAwait(false);
                break;
            case 2: // Inspect: [2, processIdBytes]
                await HandleInspectRemoteAsync(stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 3: // Logs: [3, processIdBytes, offset?]
                await HandleLogsRemoteAsync(stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 4: // Attach: [4, processIdBytes, stdinBool]
                await HandleAttachRemoteAsync(stream, req, lease).ConfigureAwait(false);
                break;
            case 5: // Stdin: [5, processIdBytes, closeBool]
                await HandleStdinRemoteAsync(stream, req, lease).ConfigureAwait(false);
                break;
            case 6: // Signal
            case 7: // Terminate: [7, processIdBytes, graceMs?]
                await HandleTerminateRemoteAsync(stream, req, op, lease.Token).ConfigureAwait(false);
                break;
            case 8: // Delete: [8, processIdBytes]
                await HandleDeleteRemoteAsync(stream, req, op, lease.Token).ConfigureAwait(false);
                break;
            default:
                await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleStartRemoteAsync(Stream stream, JsonArray req)
    {
        if (req.Count < 2 || req[1] is not JsonArray spec || spec.Count < 2 || spec[0] is not JsonArray prog)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var program = prog[0]?.GetValue<string>() ?? string.Empty;
        var args = prog.Count > 1 && prog[1] is JsonArray argsArr ? argsArr.Select(a => a?.GetValue<string>() ?? string.Empty).ToList() : [];
        var cwd = prog.Count > 2 ? prog[2]?.GetValue<string>() : null;
        var enableStdin = spec[1]?.GetValue<bool>() ?? false;
        var commandSummary = args.Count == 0 ? program : $"{program} {string.Join(' ', args)}";

        string? workingDirectory;
        try
        {
            workingDirectory = security is not null
                ? security.ResolveValidatedWorkingDirectory(cwd, "fabric_process", commandSummary)
                : cwd;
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

        var entry = StartManaged(program, args, workingDirectory, null, enableStdin);
        await entry.RunningTask.ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.AcceptFrame(), CancellationToken.None).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(0, entry.ToCborSummary())), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task HandleInspectRemoteAsync(Stream stream, JsonArray req, CancellationToken ct)
    {
        var id = ExtractProcessIdHex(req.Count > 1 ? req[1] : null);
        if (id is null || !_processes.TryGetValue(id, out var entry))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(2, new JsonArray(entry.ToCborSummary()))), ct).ConfigureAwait(false);
    }

    private async Task HandleLogsRemoteAsync(Stream stream, JsonArray req, CancellationToken ct)
    {
        var id = ExtractProcessIdHex(req.Count > 1 ? req[1] : null);
        if (id is null || !_processes.TryGetValue(id, out var entry))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        var (data, _, _) = entry.ReadFrom(0);
        await SendChunkedDataAsync(stream, 1, data, ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(3, entry.ToCborSummary())), ct).ConfigureAwait(false);
    }

    private async Task HandleAttachRemoteAsync(Stream stream, JsonArray req, FabricSessionLease lease)
    {
        var id = ExtractProcessIdHex(req.Count > 1 ? req[1] : null);
        if (id is null || !_processes.TryGetValue(id, out var entry))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        var withStdin = req.Count > 3 && (req[3]?.GetValue<bool>() ?? false);
        var startFromNow = req.Count > 2 && req[2] is JsonArray pos && pos.Count > 0 && pos[0]?.GetValue<ulong>() == 1;
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);

        var signal = new SemaphoreSlim(1);
        using var unsub = new SubscriptionScope(entry.Subscribe(() => signal.Release()));
        var offset = startFromNow ? entry.ReadFrom(0).TotalLength : 0;

        var stdinTask = withStdin
            ? Task.Run(async () =>
            {
                while (!lease.Token.IsCancellationRequested)
                {
                    var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, lease.Token).ConfigureAwait(false);
                    if (frame is null)
                        break;
                    if (frame.Value.Kind == FabricFrameKind.Cancel)
                    {
                        await TerminateEntryAsync(entry, 0, CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                    if (frame.Value.Kind == FabricFrameKind.Data && frame.Value.Channel == 0)
                        await entry.WriteStdinAsync(frame.Value.Data, lease.Token).ConfigureAwait(false);
                    if (frame.Value.Kind == FabricFrameKind.End && frame.Value.Channel == 0)
                    {
                        entry.CloseStdin();
                        break;
                    }
                }
            }, lease.Token)
            : Task.CompletedTask;

        while (!lease.Token.IsCancellationRequested)
        {
            var (data, total, finished) = entry.ReadFrom(offset);
            if (data.Length > 0)
            {
                await SendChunkedDataAsync(stream, 1, data, lease.Token).ConfigureAwait(false);
                offset = total;
            }
            if (finished)
                break;
            await signal.WaitAsync(lease.Token).ConfigureAwait(false);
        }

        if (withStdin)
            await stdinTask.ConfigureAwait(false);

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(4, entry.ToCborSummary())), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task HandleStdinRemoteAsync(Stream stream, JsonArray req, FabricSessionLease lease)
    {
        var id = ExtractProcessIdHex(req.Count > 1 ? req[1] : null);
        if (id is null || !_processes.TryGetValue(id, out var entry))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        var closeStdin = req.Count > 2 && (req[2]?.GetValue<bool>() ?? false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);
        while (!lease.Token.IsCancellationRequested)
        {
            var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, lease.Token).ConfigureAwait(false);
            if (frame is null)
                break;
            if (frame.Value.Kind == FabricFrameKind.Data && frame.Value.Channel == 0)
                await entry.WriteStdinAsync(frame.Value.Data, lease.Token).ConfigureAwait(false);
            if (frame.Value.Kind == FabricFrameKind.End && frame.Value.Channel == 0)
            {
                closeStdin = true;
                break;
            }
        }
        if (closeStdin)
            entry.CloseStdin();
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(5, entry.ToCborSummary())), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task HandleTerminateRemoteAsync(Stream stream, JsonArray req, ulong op, CancellationToken ct)
    {
        var id = ExtractProcessIdHex(req.Count > 1 ? req[1] : null);
        if (id is null || !_processes.TryGetValue(id, out var entry))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        await TerminateEntryAsync(entry, 0, ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(op, entry.ToCborSummary())), ct).ConfigureAwait(false);
    }

    private async Task HandleDeleteRemoteAsync(Stream stream, JsonArray req, ulong op, CancellationToken ct)
    {
        var id = ExtractProcessIdHex(req.Count > 1 ? req[1] : null);
        if (id is null || !_processes.TryGetValue(id, out var entry))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        DeleteLocal(id);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(op, entry.ToCborSummary())), ct).ConfigureAwait(false);
    }

    private static string? ExtractProcessIdHex(JsonNode? node)
        => node?["$bytes"]?.GetValue<string>() is { Length: 32 } hex ? hex.ToLowerInvariant() : null;

    private static async Task SendChunkedDataAsync(Stream stream, byte channel, byte[] data, CancellationToken ct)
    {
        for (var offset = 0; offset < data.Length; offset += FabricServiceSession.MaximumDataLength)
        {
            var chunkLen = Math.Min(FabricServiceSession.MaximumDataLength, data.Length - offset);
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.DataFrame(channel, data.AsSpan(offset, chunkLen)), ct).ConfigureAwait(false);
        }
    }

    private static async Task DrainStreamAsync(Stream source, ManagedProcessEntry entry)
    {
        var buffer = new byte[16_384];
        try
        {
            while (true)
            {
                var count = await source.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (count == 0)
                    break;
                entry.AppendOutput(buffer.AsSpan(0, count));
            }
        }
        catch { }
    }

    private static Task SendOutcomeErrorAsync(Stream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);

    public void Dispose()
    {
        foreach (var entry in _processes.Values)
            TerminateEntryAsync(entry, 0, CancellationToken.None).GetAwaiter().GetResult();
    }

    private sealed class SubscriptionScope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
