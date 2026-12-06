namespace Dsh.Org;

public sealed record RoutineExecutionOutcome(
    RoutineTriggerStatus Status,
    int RunCount,
    string? LastPayload = null);

/** Coordinates overlapping routine triggers using Coalesce, Skip, or Queue concurrency policies alongside bounded idempotency deduplication. */
public sealed class RoutineCoordinator
{
    private const int MaxSeenKeys = 10_000;

    private sealed class RoutineState
    {
        public bool Running;
        public string? CoalescedPayload;
        public bool HasCoalesced;
        public readonly Queue<string> Queue = new();
        public readonly Queue<string> SeenKeyOrder = new();
        public readonly HashSet<string> SeenKeys = new(StringComparer.Ordinal);
        public int CompletedRuns;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, RoutineState> _states = new(StringComparer.Ordinal);

    public async Task<RoutineExecutionOutcome> TriggerAsync(
        string routineId,
        string payload,
        RoutineConcurrencyPolicy policy,
        Func<string, CancellationToken, Task> handler,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routineId);
        ArgumentNullException.ThrowIfNull(handler);

        lock (_gate)
        {
            if (!_states.TryGetValue(routineId, out var state))
            {
                state = new RoutineState();
                _states[routineId] = state;
            }
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
            {
                if (!state.SeenKeys.Add(idempotencyKey))
                    return new RoutineExecutionOutcome(RoutineTriggerStatus.Deduplicated, state.CompletedRuns);
                state.SeenKeyOrder.Enqueue(idempotencyKey);
                while (state.SeenKeyOrder.Count > MaxSeenKeys)
                    state.SeenKeys.Remove(state.SeenKeyOrder.Dequeue());
            }

            if (state.Running)
            {
                switch (policy)
                {
                    case RoutineConcurrencyPolicy.Skip:
                        return new RoutineExecutionOutcome(RoutineTriggerStatus.Skipped, state.CompletedRuns);
                    case RoutineConcurrencyPolicy.Coalesce:
                        state.CoalescedPayload = payload;
                        state.HasCoalesced = true;
                        return new RoutineExecutionOutcome(RoutineTriggerStatus.Coalesced, state.CompletedRuns);
                    case RoutineConcurrencyPolicy.Queue:
                        state.Queue.Enqueue(payload);
                        return new RoutineExecutionOutcome(RoutineTriggerStatus.Queued, state.CompletedRuns);
                    default:
                        throw new ArgumentOutOfRangeException(nameof(policy), policy, "Unsupported routine concurrency policy.");
                }
            }
            state.Running = true;
        }

        var currentPayload = payload;
        string? lastExecuted = null;
        try
        {
            while (true)
            {
                await handler(currentPayload, cancellationToken).ConfigureAwait(false);
                lastExecuted = currentPayload;

                lock (_gate)
                {
                    var state = _states[routineId];
                    state.CompletedRuns++;
                    if (state.HasCoalesced)
                    {
                        currentPayload = state.CoalescedPayload!;
                        state.CoalescedPayload = null;
                        state.HasCoalesced = false;
                        continue;
                    }
                    if (state.Queue.Count > 0)
                    {
                        currentPayload = state.Queue.Dequeue();
                        continue;
                    }
                    state.Running = false;
                    return new RoutineExecutionOutcome(RoutineTriggerStatus.Executed, state.CompletedRuns, lastExecuted);
                }
            }
        }
        catch
        {
            lock (_gate)
            {
                if (_states.TryGetValue(routineId, out var state))
                {
                    state.Running = false;
                    state.HasCoalesced = false;
                    state.CoalescedPayload = null;
                    state.Queue.Clear();
                }
            }
            throw;
        }
    }

    public int GetCompletedRunCount(string routineId)
    {
        lock (_gate)
            return _states.TryGetValue(routineId, out var state) ? state.CompletedRuns : 0;
    }
}
