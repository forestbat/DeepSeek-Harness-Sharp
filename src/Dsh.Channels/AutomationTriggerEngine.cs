using System.Threading.Channels;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Channels;

internal sealed class AutomationTriggerEngine : IDisposable
{
    private const int MaxSeenEvents = 4096;
    private const int MaxQueuedEvents = 512;
    private const int DropWarningInterval = 64;

    private readonly Context _ctx;
    private readonly ExternalChannelRouter _router;
    private readonly Lock _gate = new();
    private readonly List<IDisposable> _busSubscriptions = [];
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Channel<AgentRuntimeEvent> _eventQueue;
    private readonly CancellationTokenSource _workerCts = new();
    private readonly Task _workerTask;
    private long _droppedEventCount;
    private IAgentMessageBus? _subscribedBus;
    private bool _disposed;

    internal long DroppedEventCount => Volatile.Read(ref _droppedEventCount);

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
        _workerTask = ProcessEventsAsync(_workerCts.Token);

        if (ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false) is { } bus)
            AttachBus(bus);
    }

    public void EnsureSubscribed(AgentId _, IAgentMessageBus? resolvedBus = null)
    {
        if (_disposed)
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
        if (string.Equals(actualSourceKind, "agent", StringComparison.OrdinalIgnoreCase)
            && ruleSourceKind is "agent.runtime" or "runtime")
            return true;
        return false;
    }

    public static bool MatchesEventPattern(string pattern, string eventName)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;
        if (pattern == "*")
            return true;
        if (MatchesWildcard(pattern, eventName))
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
                starIndex = p;
                matchIndex = s;
                p++;
            }
            else if (starIndex != -1)
            {
                p = starIndex + 1;
                matchIndex++;
                s = matchIndex;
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

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _eventQueue.Writer.TryComplete();
        _workerCts.Cancel();
        List<IDisposable> handles;
        lock (_gate)
        {
            handles = [.. _busSubscriptions];
            _busSubscriptions.Clear();
            _subscribedBus = null;
        }
        foreach (var handle in handles)
            handle.Dispose();
        try
        {
            _workerTask.Wait(TimeSpan.FromSeconds(5));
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
        var wildcardHandle = bus.Subscribe(wildcard, OnRuntimeEventAsync);
        lock (_gate)
            _busSubscriptions.Add(wildcardHandle);
    }

    private ValueTask OnRuntimeEventAsync(AgentRuntimeEvent runtimeEvent)
    {
        if (_disposed || !MarkSeen(runtimeEvent.EventId))
            return ValueTask.CompletedTask;

        if (runtimeEvent.Kind == AgentRuntimeEventKind.TurnFailed)
            _router.ClearPendingReply(runtimeEvent.CorrelationId);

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

    private async Task ProcessEventsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var runtimeEvent in _eventQueue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_disposed)
                    break;
                await HandleQueuedEventAsync(runtimeEvent, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    private async Task HandleQueuedEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
    {
        if (runtimeEvent.Kind == AgentRuntimeEventKind.TurnCompleted)
        {
            try
            {
                await _router.TryForwardAgentReplyAsync(runtimeEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn($"Outbound channel reply failed: {error.Message}");
            }
        }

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
        catch (Exception error) when (error is not OperationCanceledException)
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
}
