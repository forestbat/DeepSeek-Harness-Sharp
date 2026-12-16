using System.Threading.Channels;
using Dsh.Core;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Channels;

internal sealed class AutomationTriggerEngine : IAsyncDisposable, IDisposable
{
    private const int MaxSeenEvents = 4096;
    private const int MaxQueuedEvents = 512;
    private const int DropWarningInterval = 64;
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly record struct PendingReplyWork(AgentRuntimeEvent RuntimeEvent, string? CapturedReplyText);

    private readonly Context _ctx;
    private readonly ExternalChannelRouter _router;
    private readonly Lock _gate = new();
    private readonly List<IDisposable> _busSubscriptions = [];
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Channel<AgentRuntimeEvent> _eventQueue;
    private readonly Channel<PendingReplyWork> _replyQueue;
    private readonly CancellationTokenSource _workerCts = new();
    private readonly Task _workerTask;
    private readonly Task _replyWorkerTask;
    private long _droppedEventCount;
    private long _droppedReplyCount;
    private IAgentMessageBus? _subscribedBus;
    private int _disposed;

    internal long DroppedEventCount => Volatile.Read(ref _droppedEventCount);
    internal long DroppedReplyCount => Volatile.Read(ref _droppedReplyCount);

    public AutomationTriggerEngine(Context ctx, ExternalChannelRouter router)
    {
        _ctx = ctx;
        _router = router;
        _eventQueue = Channel.CreateBounded<AgentRuntimeEvent>(
            new BoundedChannelOptions(MaxQueuedEvents)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            OnEventDropped);
        _replyQueue = Channel.CreateBounded<PendingReplyWork>(
            new BoundedChannelOptions(MaxQueuedEvents)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            OnReplyDropped);
        _workerTask = ProcessEventsAsync(_workerCts.Token);
        _replyWorkerTask = ProcessRepliesAsync(_workerCts.Token);

        if (ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) is { } bus)
            AttachBus(bus);
    }

    public void EnsureSubscribed(IAgentMessageBus? resolvedBus = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        var bus = resolvedBus ?? _ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is not null)
            AttachBus(bus);
    }

    public static bool MatchesSourceKind(string ruleSourceKind, string actualSourceKind, string eventName)
    {
        if (ruleSourceKind == "*")
            return true;
        if (string.Equals(ruleSourceKind, actualSourceKind, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(actualSourceKind, "github", StringComparison.OrdinalIgnoreCase)
            && string.Equals(ruleSourceKind, "github.ci", StringComparison.OrdinalIgnoreCase))
        {
            return eventName is "workflow_run" or "check_run" or "check_suite" or "status" or "ci"
                || eventName.StartsWith("ci.", StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(actualSourceKind, "agent", StringComparison.OrdinalIgnoreCase)
            && ruleSourceKind is "agent.runtime" or "runtime";
    }

    public static bool MatchesEventPattern(string pattern, string eventName)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;
        if (pattern == "*" || MatchesWildcard(pattern, eventName))
            return true;

        var normalizedEvent = eventName.Replace(".", "_", StringComparison.Ordinal);
        if (MatchesWildcard(pattern, normalizedEvent))
            return true;

        var pascal = eventName switch
        {
            "turn.completed" => nameof(AgentRuntimeEventKind.TurnCompleted),
            "turn.failed" => nameof(AgentRuntimeEventKind.TurnFailed),
            "approval.requested" => nameof(AgentRuntimeEventKind.ApprovalRequested),
            _ => null,
        };
        return pascal is not null && MatchesWildcard(pattern, pascal);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _eventQueue.Writer.TryComplete();
        _replyQueue.Writer.TryComplete();
        await _workerCts.CancelAsync().ConfigureAwait(false);
        DetachSubscriptions();
        try
        {
            await Task.WhenAll(_workerTask, _replyWorkerTask).WaitAsync(ShutdownTimeout).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            // Expected on cancellation or bounded shutdown.
        }
        _workerCts.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _eventQueue.Writer.TryComplete();
        _replyQueue.Writer.TryComplete();
        _workerCts.Cancel();
        DetachSubscriptions();
        try
        {
            Task.WhenAll(_workerTask, _replyWorkerTask).Wait(ShutdownTimeout);
        }
        catch (Exception)
        {
            // Expected on cancellation or shutdown.
        }
        _workerCts.Dispose();
    }

    private void AttachBus(IAgentMessageBus bus)
    {
        var subscribeWildcard = false;
        List<IDisposable>? stale = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_subscribedBus, bus))
            {
                stale = [.. _busSubscriptions];
                _busSubscriptions.Clear();
                _subscribedBus = bus;
                subscribeWildcard = true;
            }
        }
        if (stale is not null)
        {
            foreach (var handle in stale)
                handle.Dispose();
        }
        if (!subscribeWildcard)
            return;

        var wildcardHandle = SubscribeWildcard(bus);
        lock (_gate)
            _busSubscriptions.Add(wildcardHandle);
    }

    private IDisposable SubscribeWildcard(IAgentMessageBus bus)
    {
        var wildcard = new AgentEventSubscription(
            $"channels-wildcard-{Guid.NewGuid():N}",
            default,
            null,
            [
                AgentRuntimeEventKind.TurnCompleted,
                AgentRuntimeEventKind.TurnFailed,
                AgentRuntimeEventKind.ApprovalRequested,
            ],
            WakeSubscriber: false);
        return bus.Subscribe(wildcard, OnRuntimeEventAsync);
    }

    private void DetachSubscriptions()
    {
        List<IDisposable> handles;
        lock (_gate)
        {
            handles = [.. _busSubscriptions];
            _busSubscriptions.Clear();
            _subscribedBus = null;
        }
        foreach (var handle in handles)
            handle.Dispose();
    }

    private ValueTask OnRuntimeEventAsync(AgentRuntimeEvent runtimeEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || !MarkSeen(runtimeEvent.EventId))
            return ValueTask.CompletedTask;

        if (runtimeEvent.Kind == AgentRuntimeEventKind.TurnFailed)
        {
            _router.ClearPendingReply(runtimeEvent.CorrelationId);
        }
        else if (runtimeEvent.Kind == AgentRuntimeEventKind.TurnCompleted
            && _router.HasPendingReply(runtimeEvent.CorrelationId))
        {
            // Capture reply text immediately before later turns can advance the session tail.
            var capturedReply = _router.ExtractReplyText(runtimeEvent);
            _replyQueue.Writer.TryWrite(new PendingReplyWork(runtimeEvent, capturedReply));
        }

        _eventQueue.Writer.TryWrite(runtimeEvent);
        return ValueTask.CompletedTask;
    }

    private void OnEventDropped(AgentRuntimeEvent dropped)
    {
        var totalDropped = Interlocked.Increment(ref _droppedEventCount);
        if (totalDropped == 1 || totalDropped % DropWarningInterval == 0)
        {
            _ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn(
                $"Automation trigger event queue overflow: capacity={MaxQueuedEvents}, dropped={totalDropped}, droppedEventId={dropped.EventId}");
        }
    }

    private void OnReplyDropped(PendingReplyWork dropped)
    {
        var totalDropped = Interlocked.Increment(ref _droppedReplyCount);
        if (totalDropped == 1 || totalDropped % DropWarningInterval == 0)
        {
            _ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn(
                $"Outbound channel reply queue overflow: capacity={MaxQueuedEvents}, dropped={totalDropped}, droppedEventId={dropped.RuntimeEvent.EventId}");
        }
    }

    private async Task ProcessEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var runtimeEvent in _eventQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _disposed) != 0)
                    break;
                await HandleQueuedEventAsync(runtimeEvent, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private async Task ProcessRepliesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var work in _replyQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _disposed) != 0)
                    break;
                await ForwardReplySafeAsync(work, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private async Task ForwardReplySafeAsync(PendingReplyWork work, CancellationToken cancellationToken)
    {
        try
        {
            await _router.TryForwardAgentReplyAsync(work.RuntimeEvent, work.CapturedReplyText, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn($"Outbound channel reply failed: {error.Message}");
        }
    }

    private async Task HandleQueuedEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
    {
        var eventName = runtimeEvent.Kind switch
        {
            AgentRuntimeEventKind.TurnCompleted => "turn.completed",
            AgentRuntimeEventKind.TurnFailed => "turn.failed",
            AgentRuntimeEventKind.ApprovalRequested => "approval.requested",
            _ => null,
        };
        if (eventName is null)
            return;
        if (!string.IsNullOrWhiteSpace(runtimeEvent.CorrelationId)
            && runtimeEvent.CorrelationId.StartsWith("trigger:", StringComparison.Ordinal))
        {
            return;
        }

        var summary = string.IsNullOrWhiteSpace(runtimeEvent.Detail)
            ? $"{runtimeEvent.AgentId.Value}: {runtimeEvent.Summary}"
            : $"{runtimeEvent.AgentId.Value}: {runtimeEvent.Summary} — {runtimeEvent.Detail}";
        try
        {
            await _router.FireTriggerAsync("agent", eventName, summary, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn($"Automation trigger dispatch failed: {error.Message}");
        }
    }

    private bool MarkSeen(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return true;
        lock (_gate)
        {
            if (!_seenEventIds.Add(eventId))
                return false;
            _seenOrder.Enqueue(eventId);
            while (_seenOrder.Count > MaxSeenEvents)
                _seenEventIds.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    private static bool MatchesWildcard(string pattern, string input)
    {
        var p = 0;
        var s = 0;
        var starIndex = -1;
        var matchIndex = 0;
        while (s < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(input[s])))
            {
                p++;
                s++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starIndex = p++;
                matchIndex = s;
            }
            else if (starIndex != -1)
            {
                p = starIndex + 1;
                s = ++matchIndex;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}
