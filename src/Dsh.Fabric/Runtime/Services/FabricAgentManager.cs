using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime.Iroh;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime.Services;

internal sealed record AgentTaskEventRecord(uint Index, long TimestampMs, string Kind, string? Text, ulong State);

internal sealed class ManagedAgentTask
{
    private readonly object _gate = new();
    private readonly List<AgentTaskEventRecord> _events = [];
    private readonly List<Action> _subscribers = [];
    private readonly List<string> _artifacts = [];
    private readonly TaskCompletionSource _terminalTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public required string TaskIdHex { get; init; }
    public required byte[] TaskIdBytes { get; init; }
    public required string AgentName { get; init; }
    public required string InputText { get; init; }
    public required string ArtifactDirectory { get; init; }
    public required long CreatedAtMs { get; init; }

    public long UpdatedAtMs { get; private set; }
    public ulong State { get; private set; } = 1; // 1=Working, 2=InputRequired, 3=Completed, 4=Failed, 5=Cancelled
    public string ResultText { get; private set; } = string.Empty;
    public Task TerminalTask => _terminalTcs.Task;

    public void RecordEvent(string kind, string? text, ulong? newState = null, string? result = null, string? artifact = null)
    {
        List<Action> subs;
        bool reachedTerminal;
        lock (_gate)
        {
            UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (newState is { } s)
                State = s;
            if (result is not null)
                ResultText = result;
            if (!string.IsNullOrWhiteSpace(artifact) && !_artifacts.Contains(artifact, StringComparer.Ordinal))
                _artifacts.Add(artifact);

            var index = checked((uint)_events.Count);
            _events.Add(new AgentTaskEventRecord(index, UpdatedAtMs, kind, text, State));
            reachedTerminal = State >= 3;
            subs = [.. _subscribers];
        }
        if (reachedTerminal)
            _terminalTcs.TrySetResult();
        foreach (var sub in subs)
            sub();
    }

    public (IReadOnlyList<AgentTaskEventRecord> Events, bool IsTerminal) ReadEventsFrom(uint after)
    {
        lock (_gate)
        {
            var items = _events.Where(e => e.Index >= after).ToList();
            return (items, State >= 3);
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

    public JsonArray ToCborSummary()
    {
        lock (_gate)
        {
            return new JsonArray(
                new JsonObject { ["$bytes"] = TaskIdHex },
                AgentName,
                CreatedAtMs,
                UpdatedAtMs == 0 ? CreatedAtMs : UpdatedAtMs,
                checked((ulong)_events.Count),
                State);
        }
    }

    public JsonArray ToCborDetails()
    {
        lock (_gate)
        {
            return new JsonArray(
                ToCborSummary(),
                new JsonArray("user", new JsonArray(new JsonArray(0, InputText))),
                new JsonArray("agent", new JsonArray(new JsonArray(0, ResultText))),
                new JsonArray([.. _artifacts.Select(a => (JsonNode)JsonValue.Create(a)!)]));
        }
    }

    public JsonObject ToLocalSummaryJson()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["task_id"] = TaskIdHex,
                ["agent"] = AgentName,
                ["state"] = State switch
                {
                    1 => "working",
                    2 => "input_required",
                    3 => "completed",
                    4 => "failed",
                    5 => "cancelled",
                    _ => "unknown",
                },
                ["created_at_ms"] = CreatedAtMs,
                ["updated_at_ms"] = UpdatedAtMs == 0 ? CreatedAtMs : UpdatedAtMs,
                ["event_count"] = _events.Count,
                ["result"] = ResultText,
                ["artifacts"] = new JsonArray([.. _artifacts.Select(a => (JsonNode)JsonValue.Create(a)!)]),
            };
        }
    }
}

internal sealed class RunningAgentInstance
{
    public required string AgentName { get; init; }
    public required ManagedProcessEntry Process { get; init; }
    public TaskCompletionSource ReadyTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Ready => ReadyTcs.Task.IsCompletedSuccessfully;
    public SemaphoreSlim StdinGate { get; } = new(1, 1);

    public async Task SendCommandAsync(JsonObject command, CancellationToken cancellationToken)
    {
        await StdinGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var line = Encoding.UTF8.GetBytes($"{command.ToJsonString()}\n");
            await Process.WriteStdinAsync(line, cancellationToken).ConfigureAwait(false);
        }
        finally { StdinGate.Release(); }
    }

    public JsonObject ToInstanceJson() => new()
    {
        ["ready"] = Ready,
        ["process_id"] = Process.ProcessIdHex,
        ["ended_at_ms"] = Process.EndedAtMs,
    };
}

/** Supervises defined Fabric agent worker processes and serves local `agent_*` APIs and remote `agent` streams. */
internal sealed class FabricAgentManager(FabricStateStore state, FabricProcessManager processManager) : IDisposable
{
    private readonly ConcurrentDictionary<string, RunningAgentInstance> _instances = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ManagedAgentTask> _tasks = new(StringComparer.Ordinal);
    private readonly string _artifactsRoot = Path.Combine(state.StateDirectory, "agent-artifacts");

    public async Task<JsonObject> StartAgentAsync(FabricAgentDefinition definition, CancellationToken cancellationToken)
    {
        definition.Enabled = true;
        state.PersistMutationLocked();

        if (_instances.TryGetValue(definition.Agent, out var existing) && existing.Process.StateCode < 3)
            return existing.ToInstanceJson();

        var proc = processManager.StartManaged(
            definition.Program,
            definition.Args,
            definition.Cwd,
            definition.Env,
            enableStdin: true);

        var instance = new RunningAgentInstance { AgentName = definition.Agent, Process = proc };
        _instances[definition.Agent] = instance;

        _ = Task.Run(() => PumpWorkerEventsAsync(instance), CancellationToken.None);

        await instance.SendCommandAsync(new JsonObject
        {
            ["type"] = "init",
            ["agent"] = definition.Agent,
            ["state_dir"] = state.StateDirectory,
            ["tools"] = new JsonArray([.. definition.Tools.Select(t => (JsonNode)JsonValue.Create(t)!)]),
            ["max_tasks"] = definition.MaxTasks,
            ["artifacts_root"] = _artifactsRoot,
        }, cancellationToken).ConfigureAwait(false);

        return new JsonObject
        {
            ["agent"] = definition.Agent,
            ["process_id"] = proc.ProcessIdHex,
        };
    }

    public async Task<JsonObject> StopAgentAsync(FabricAgentDefinition definition, CancellationToken cancellationToken)
    {
        definition.Enabled = false;
        state.PersistMutationLocked();

        if (_instances.TryGetValue(definition.Agent, out var instance))
            await processManager.TerminateEntryAsync(instance.Process, 1000, cancellationToken).ConfigureAwait(false);

        return new JsonObject { ["agent"] = definition.Agent };
    }

    public JsonObject? GetInstanceJson(string agentName)
        => _instances.TryGetValue(agentName, out var instance) ? instance.ToInstanceJson() : null;

    public async Task<ManagedAgentTask> SubmitTaskAsync(string agentName, string text, CancellationToken cancellationToken)
    {
        if (!_instances.TryGetValue(agentName, out var instance) || instance.Process.StateCode >= 3)
            throw new FabricApiException("unavailable", $"Agent '{agentName}' is not running.");
        await WaitUntilReadyAsync(instance, cancellationToken).ConfigureAwait(false);

        var taskIdBytes = RandomNumberGenerator.GetBytes(16);
        var taskIdHex = Convert.ToHexStringLower(taskIdBytes);
        var artifactDir = Path.Combine(_artifactsRoot, taskIdHex);
        Directory.CreateDirectory(artifactDir);

        var task = new ManagedAgentTask
        {
            TaskIdHex = taskIdHex,
            TaskIdBytes = taskIdBytes,
            AgentName = agentName,
            InputText = text,
            ArtifactDirectory = artifactDir,
            CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        task.RecordEvent("submitted", text, newState: 1);
        _tasks[taskIdHex] = task;

        await instance.SendCommandAsync(new JsonObject
        {
            ["type"] = "submit",
            ["task_id"] = taskIdHex,
            ["message"] = text,
            ["artifact_dir"] = artifactDir,
        }, cancellationToken).ConfigureAwait(false);

        return task;
    }

    public async Task<ManagedAgentTask> SendTaskMessageAsync(string agentName, string taskIdHex, string text, CancellationToken cancellationToken)
    {
        if (!_tasks.TryGetValue(taskIdHex, out var task) || !string.Equals(task.AgentName, agentName, StringComparison.Ordinal))
            throw new FabricApiException("not_found", $"Task '{taskIdHex}' was not found.");
        if (!_instances.TryGetValue(agentName, out var instance) || instance.Process.StateCode >= 3)
            throw new FabricApiException("unavailable", $"Agent '{agentName}' is not running.");
        await WaitUntilReadyAsync(instance, cancellationToken).ConfigureAwait(false);

        task.RecordEvent("message", text, newState: 1);
        await instance.SendCommandAsync(new JsonObject
        {
            ["type"] = "send",
            ["task_id"] = taskIdHex,
            ["message"] = text,
        }, cancellationToken).ConfigureAwait(false);

        return task;
    }

    public async Task<ManagedAgentTask> CancelTaskAsync(string agentName, string taskIdHex, CancellationToken cancellationToken)
    {
        if (!_tasks.TryGetValue(taskIdHex, out var task) || !string.Equals(task.AgentName, agentName, StringComparison.Ordinal))
            throw new FabricApiException("not_found", $"Task '{taskIdHex}' was not found.");

        if (task.State < 3 && _instances.TryGetValue(agentName, out var instance) && instance.Process.StateCode < 3)
        {
            try
            {
                await instance.SendCommandAsync(new JsonObject
                {
                    ["type"] = "cancel",
                    ["task_id"] = taskIdHex,
                }, cancellationToken).ConfigureAwait(false);
            }
            catch { }

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(TimeSpan.FromSeconds(2));
            try { await task.TerminalTask.WaitAsync(waitCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        }

        if (task.State < 3)
            task.RecordEvent("cancelled", "Cancelled by caller.", newState: 5);
        return task;
    }

    public JsonObject ListTasksLocal(string? agentName, string? after)
    {
        var items = _tasks.Values
            .Where(t => agentName is null || string.Equals(t.AgentName, agentName, StringComparison.Ordinal))
            .OrderBy(t => t.TaskIdHex, StringComparer.Ordinal)
            .ToList();
        if (after is not null)
            items = [.. items.SkipWhile(t => string.CompareOrdinal(t.TaskIdHex, after) <= 0)];
        return new JsonObject
        {
            ["tasks"] = new JsonArray([.. items.Select(t => (JsonNode)t.ToLocalSummaryJson())]),
            ["next"] = null,
        };
    }

    public JsonObject InspectTaskLocal(string taskId)
        => _tasks.TryGetValue(taskId, out var task)
            ? new JsonObject { ["task"] = task.ToLocalSummaryJson() }
            : throw new FabricApiException("not_found", $"Task '{taskId}' was not found.");

    public JsonObject TaskEventsLocal(string taskId, uint after)
    {
        if (!_tasks.TryGetValue(taskId, out var task))
            throw new FabricApiException("not_found", $"Task '{taskId}' was not found.");
        var (events, _) = task.ReadEventsFrom(after);
        return new JsonObject
        {
            ["events"] = new JsonArray([.. events.Select(e => (JsonNode)new JsonObject
            {
                ["index"] = e.Index,
                ["timestamp_ms"] = e.TimestampMs,
                ["kind"] = e.Kind,
                ["text"] = e.Text,
                ["state"] = e.State,
            })]),
        };
    }

    public async Task<JsonObject> ReadArtifactLocalAsync(string taskId, string name, ulong offset, CancellationToken cancellationToken)
    {
        if (!_tasks.TryGetValue(taskId, out var task))
            throw new FabricApiException("not_found", $"Task '{taskId}' was not found.");
        var artifactPath = ResolveArtifactPath(task, name);
        if (!File.Exists(artifactPath))
            throw new FabricApiException("not_found", $"Artifact '{name}' was not found.");
        await using var file = new FileStream(artifactPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16_384, FileOptions.Asynchronous);
        if (offset < (ulong)file.Length)
            file.Seek(checked((long)offset), SeekOrigin.Begin);
        else
            return new JsonObject { ["data_hex"] = string.Empty, ["eof"] = true, ["size"] = (ulong)file.Length };

        var buf = new byte[Math.Min(16_384, checked((int)((ulong)file.Length - offset)))];
        var read = await file.ReadAsync(buf, cancellationToken).ConfigureAwait(false);
        return new JsonObject
        {
            ["data_hex"] = Convert.ToHexStringLower(buf.AsSpan(0, read)),
            ["eof"] = offset + (ulong)read >= (ulong)file.Length,
            ["size"] = (ulong)file.Length,
        };
    }

    public async Task HandleRemoteAsync(
        string peerEndpointId,
        IrohBiStream stream,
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
            case 0: // Discover: [0, after?]
                await HandleDiscoverRemoteAsync(peerEndpointId, stream, lease.Token).ConfigureAwait(false);
                break;
            case 1: // Submit: [1, [agent, message, fromAgent?]]
                await HandleSubmitRemoteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 2: // Send: [2, agent, taskIdBytes, message]
                await HandleSendRemoteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 3: // Get: [3, agent, taskIdBytes]
                await HandleGetRemoteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 4: // Tasks: [4, agent, after?]
                await HandleTasksRemoteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 5: // Watch: [5, agent, taskIdBytes, after]
                await HandleWatchRemoteAsync(peerEndpointId, stream, req, lease).ConfigureAwait(false);
                break;
            case 6: // Cancel: [6, agent, taskIdBytes]
                await HandleCancelRemoteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false);
                break;
            case 7: // Artifact: [7, agent, taskIdBytes, name, offset, identity?]
                await HandleArtifactRemoteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false);
                break;
            default:
                await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleDiscoverRemoteAsync(string peerEndpointId, IrohBiStream stream, CancellationToken ct)
    {
        var exposures = await state.GetAuthorizedExposuresAsync(peerEndpointId, "agent", "agent", ct).ConfigureAwait(false);
        if (exposures.Count == 0)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var exposedNames = exposures.Select(e => e.Agent).Where(n => n is not null).ToHashSet(StringComparer.Ordinal);
        var (_, defs) = await state.ReadAsync(() => state.ListAgentsLocked(), ct).ConfigureAwait(false);

        var cards = new JsonArray();
        foreach (var def in defs)
        {
            if (!exposedNames.Contains(def.Agent))
                continue;
            var ready = def.Enabled && _instances.TryGetValue(def.Agent, out var inst) && inst.Ready && inst.Process.StateCode < 3;
            cards.Add(new JsonArray(
                def.Agent,
                def.Description,
                ready,
                new JsonArray([.. def.Tools.Select(t => (JsonNode)JsonValue.Create(t)!)]),
                def.MaxTasks));
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(0, cards)), ct).ConfigureAwait(false);
    }

    private async Task HandleSubmitRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, CancellationToken ct)
    {
        if (req.Count < 2 || req[1] is not JsonArray spec || spec.Count < 2)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var agent = spec[0]?.GetValue<string>() ?? string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, ct).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var text = ExtractMessageText(spec[1]);
        var task = await SubmitTaskAsync(agent, text, ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(1, task.ToCborSummary())), ct).ConfigureAwait(false);
    }

    private async Task HandleSendRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, CancellationToken ct)
    {
        if (req.Count < 4)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var agent = req[1]?.GetValue<string>() ?? string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, ct).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var taskId = req[2]?["$bytes"]?.GetValue<string>() ?? string.Empty;
        var text = ExtractMessageText(req[3]);
        var task = await SendTaskMessageAsync(agent, taskId, text, ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(2, task.ToCborSummary())), ct).ConfigureAwait(false);
    }

    private async Task HandleGetRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, CancellationToken ct)
    {
        if (req.Count < 3)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var agent = req[1]?.GetValue<string>() ?? string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, ct).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var taskId = req[2]?["$bytes"]?.GetValue<string>() ?? string.Empty;
        if (!_tasks.TryGetValue(taskId, out var task) || task.AgentName != agent)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(3, task.ToCborDetails())), ct).ConfigureAwait(false);
    }

    private async Task HandleTasksRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, CancellationToken ct)
    {
        var agent = req.Count > 1 ? req[1]?.GetValue<string>() ?? string.Empty : string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, ct).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var after = req.Count > 2 ? req[2]?["$bytes"]?.GetValue<string>() : null;
        var items = _tasks.Values
            .Where(t => t.AgentName == agent)
            .OrderBy(t => t.TaskIdHex, StringComparer.Ordinal)
            .ToList();
        if (after is not null)
            items = [.. items.SkipWhile(t => string.CompareOrdinal(t.TaskIdHex, after) <= 0)];

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(4, new JsonArray([.. items.Select(t => (JsonNode)t.ToCborSummary())]), null)), ct).ConfigureAwait(false);
    }

    private async Task HandleWatchRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, FabricSessionLease lease)
    {
        if (req.Count < 4)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var agent = req[1]?.GetValue<string>() ?? string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, lease.Token).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), lease.Token).ConfigureAwait(false);
            return;
        }
        var taskId = req[2]?["$bytes"]?.GetValue<string>() ?? string.Empty;
        var after = checked((uint)FabricProtocolConstants.ReadUInt64(req[3]));
        if (!_tasks.TryGetValue(taskId, out var task) || task.AgentName != agent)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);

        var signal = new SemaphoreSlim(1);
        using var unsub = new SubscriptionScope(task.Subscribe(() => signal.Release()));
        var nextIndex = after;

        while (!lease.Token.IsCancellationRequested)
        {
            var (events, terminal) = task.ReadEventsFrom(nextIndex);
            foreach (var ev in events)
            {
                var evArray = new JsonArray(ev.Index, ev.TimestampMs, ev.Kind, ev.Text, ev.State);
                await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                    FabricProtocolConstants.DataFrame(1, FabricCbor.Encode(evArray)), lease.Token).ConfigureAwait(false);
                nextIndex = ev.Index + 1;
            }
            if (terminal)
                break;
            await signal.WaitAsync(lease.Token).ConfigureAwait(false);
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(5, task.ToCborSummary())), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task HandleCancelRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, CancellationToken ct)
    {
        if (req.Count < 3)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var agent = req[1]?.GetValue<string>() ?? string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, ct).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var taskId = req[2]?["$bytes"]?.GetValue<string>() ?? string.Empty;
        var task = await CancelTaskAsync(agent, taskId, ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(6, task.ToCborSummary())), ct).ConfigureAwait(false);
    }

    private async Task HandleArtifactRemoteAsync(string peerEndpointId, IrohBiStream stream, JsonArray req, CancellationToken ct)
    {
        if (req.Count < 5)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var agent = req[1]?.GetValue<string>() ?? string.Empty;
        if (!await IsAgentExposedAsync(peerEndpointId, agent, ct).ConfigureAwait(false))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var taskId = req[2]?["$bytes"]?.GetValue<string>() ?? string.Empty;
        var name = req[3]?.GetValue<string>() ?? string.Empty;
        var offset = req[4]?.GetValue<ulong>() ?? 0;
        var expectedIdentity = req.Count > 5 ? req[5] as JsonArray : null;

        if (!_tasks.TryGetValue(taskId, out var task) || task.AgentName != agent)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        var artifactPath = ResolveArtifactPath(task, name);
        if (!File.Exists(artifactPath))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }

        await FabricFilesService.StreamDownloadFileAsync(stream, artifactPath, offset, expectedIdentity, ct).ConfigureAwait(false);
    }

    private Task<bool> IsAgentExposedAsync(string peerEndpointId, string agentName, CancellationToken ct)
        => state.IsAuthorizedForServiceAsync(peerEndpointId, "agent", "agent", exposure => exposure.Agent == agentName, ct);

    private static string ResolveArtifactPath(ManagedAgentTask task, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name is "." or "..")
            throw new FabricApiException("invalid_request", "Invalid artifact name.");
        return Path.Combine(task.ArtifactDirectory, name);
    }

    private async Task WaitUntilReadyAsync(RunningAgentInstance instance, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        await instance.ReadyTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
    }

    private async Task PumpWorkerEventsAsync(RunningAgentInstance instance)
    {
        var signal = new SemaphoreSlim(1);
        using var unsub = new SubscriptionScope(instance.Process.Subscribe(() => signal.Release()));
        var offset = 0;
        var carry = new List<byte>();

        while (true)
        {
            var (chunk, total, finished) = instance.Process.ReadFrom(offset);
            if (chunk.Length > 0)
            {
                offset = total;
                carry.AddRange(chunk);
                ProcessCompletedLines(instance, carry);
            }
            if (finished)
                break;
            await signal.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        instance.ReadyTcs.TrySetCanceled();
    }

    private void ProcessCompletedLines(RunningAgentInstance instance, List<byte> buffer)
    {
        while (true)
        {
            var nl = buffer.IndexOf((byte)'\n');
            if (nl < 0)
                return;
            var lineBytes = buffer.GetRange(0, nl).ToArray();
            buffer.RemoveRange(0, nl + 1);
            var line = Encoding.UTF8.GetString(lineBytes).Trim();
            if (line.Length == 0)
                continue;
            try
            {
                if (JsonNode.Parse(line) is JsonObject msg)
                    HandleWorkerMessage(instance, msg);
            }
            catch (JsonException) { }
        }
    }

    private void HandleWorkerMessage(RunningAgentInstance instance, JsonObject msg)
    {
        var type = msg["type"]?.GetValue<string>();
        if (type == "ready")
        {
            instance.ReadyTcs.TrySetResult();
            return;
        }
        if (type != "event")
            return;
        var taskId = msg["task_id"]?.GetValue<string>();
        if (taskId is null || !_tasks.TryGetValue(taskId, out var task))
            return;
        var kind = msg["kind"]?.GetValue<string>() ?? "progress";
        var text = msg["text"]?.GetValue<string>();
        ulong? newState = msg["state"]?.GetValue<ulong>();
        var result = msg["result"]?.GetValue<string>();
        var artifact = msg["artifact"]?.GetValue<string>();
        task.RecordEvent(kind, text, newState, result, artifact);
    }

    private static string ExtractMessageText(JsonNode? messageNode)
        => messageNode?[1]?[0]?[1]?.GetValue<string>() ?? string.Empty;

    private static Task SendOutcomeErrorAsync(IrohBiStream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);

    public void Dispose() { }

    private sealed class SubscriptionScope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
