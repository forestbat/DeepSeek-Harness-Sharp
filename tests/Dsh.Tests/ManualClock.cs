namespace Dsh.Tests;

/**
 * Test clock: wall time and timestamps move only when the test advances it.
 * Timers created through it (e.g. Task.Delay(duration, clock)) fire on Advance,
 * so time-dependent code can be driven deterministically without real waiting.
 */
internal sealed class ManualClock(DateTimeOffset? initial = null) : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow = initial ?? DateTimeOffset.UnixEpoch;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _utcNow;
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public void Advance(TimeSpan duration)
    {
        List<ManualTimer> due = [];
        lock (_gate)
        {
            _utcNow += duration;
            foreach (var timer in _timers)
            {
                if (timer.DueAt is { } dueAt && dueAt <= _utcNow)
                    due.Add(timer);
            }
            foreach (var timer in due)
                timer.RescheduleLocked(_utcNow);
        }
        foreach (var timer in due)
            timer.Fire();
    }

    /** Waits until some code under test is parked on a timer, then advances past it. */
    public async Task AdvanceWhenWaitingAsync(TimeSpan duration, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_timers.Any(timer => timer.DueAt is not null))
                    break;
            }
            await Task.Yield();
        }
        Advance(duration);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            timer.ChangeLocked(_utcNow, dueTime, period);
        }
        return timer;
    }

    private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public DateTimeOffset? DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
                ChangeLocked(owner._utcNow, dueTime, period);
            return true;
        }

        public void ChangeLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
        {
            _period = period;
            DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : now + dueTime;
        }

        public void RescheduleLocked(DateTimeOffset now)
            => DueAt = _period == Timeout.InfiniteTimeSpan ? null : now + _period;

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._gate)
            {
                DueAt = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
