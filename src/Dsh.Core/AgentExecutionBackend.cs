using System.Text.Json.Serialization;
using Dsh.Llm;

namespace Dsh.Core;

public sealed record RemoteExecutionTarget(
    string TargetId,
    AgentBackendKind Kind,
    string DisplayName,
    string? MachineName = null,
    string? Endpoint = null,
    bool Available = true,
    IReadOnlyList<string>? Capabilities = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record AgentDispatchRequest(
    string? TargetId = null,
    AgentBackendKind? PreferredBackend = null,
    string? Prompt = null,
    string? Cwd = null,
    string? Name = null,
    AgentId? AgentId = null,
    SessionId? SessionId = null,
    bool WaitForCompletion = true,
    MessagePrincipal? Sender = null,
    string? AgentPreset = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    int? DelegationDepth = null,
    bool EnforceDelegationDepth = false,
    AgentOptions? AgentOptions = null,
    TimeSpan? WaitTimeout = null);

public sealed record AgentExecutionSnapshot(
    AgentId AgentId,
    SessionId? SessionId,
    AgentBackendKind BackendKind,
    string TargetId,
    AgentLifecycleState State,
    string? Summary = null,
    bool Completed = false,
    string? Output = null,
    string? Error = null,
    long UpdatedAt = 0,
    AgentExecutionOutcome? Outcome = null);

public interface IAgentExecutionHandle : IAsyncDisposable
{
    AgentId AgentId { get; }
    SessionId? SessionId { get; }
    AgentBackendKind BackendKind { get; }
    string TargetId { get; }

    Task<AgentExecutionSnapshot> SendAsync(
        string message,
        AgentMessageIntent intent = AgentMessageIntent.Task,
        MessagePrincipal? sender = null,
        CancellationToken cancellationToken = default);

    Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default);
    Task CancelAsync(CancellationToken cancellationToken = default);

    /// <summary>Waits until the execution completes or the default polling timeout expires.</summary>
    /// <exception cref="TimeoutException">Thrown when execution does not complete within <see cref="AgentExecutionHandlePolling.DefaultWaitTimeout"/>.</exception>
    Task<AgentExecutionSnapshot> WaitForCompletionAsync(CancellationToken cancellationToken = default)
        => AgentExecutionHandlePolling.PollUntilCompletedAsync(this, cancellationToken: cancellationToken);
}

public static class AgentExecutionHandlePolling
{
    public const int DefaultPollInitialDelayMs = 100;
    public const int DefaultPollMaxDelayMs = 1000;
    public static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Polls an execution handle until completion or throws <see cref="TimeoutException"/> once the timeout expires.</summary>
    public static async Task<AgentExecutionSnapshot> PollUntilCompletedAsync(
        IAgentExecutionHandle handle,
        TimeSpan? timeout = null,
        int initialDelayMs = DefaultPollInitialDelayMs,
        int maxDelayMs = DefaultPollMaxDelayMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var effectiveTimeout = timeout ?? DefaultWaitTimeout;
        if (effectiveTimeout != Timeout.InfiniteTimeSpan && effectiveTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        var deadline = effectiveTimeout == Timeout.InfiniteTimeSpan
            ? (DateTimeOffset?)null
            : DateTimeOffset.UtcNow.Add(effectiveTimeout);
        var delayMs = Math.Max(1, initialDelayMs);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = await handle.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.Completed)
                return snapshot;
            if (deadline is { } limit)
            {
                var remaining = limit - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException($"Timed out waiting for agent execution {handle.AgentId.Value} (target {handle.TargetId}) after {effectiveTimeout}.");
                var stepDelay = Math.Min(delayMs, Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)));
                await Task.Delay(stepDelay, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            delayMs = Math.Min(delayMs * 2, maxDelayMs);
        }
    }
}

public interface IAgentExecutionBackend
{
    AgentBackendKind Kind { get; }

    Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default);
    bool CanHandle(AgentDispatchRequest request);
    Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default);
    Task<IAgentExecutionHandle?> AttachAsync(AgentId agentId, string? targetId = null, CancellationToken cancellationToken = default);
}

public interface IAgentExecutionRouter
{
    const string ServiceName = "agentExecutionRouter";

    IDisposable RegisterBackend(IAgentExecutionBackend backend);
    Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default);
    Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default);
    Task<IAgentExecutionHandle?> AttachAsync(AgentId agentId, AgentBackendKind? preferredBackend = null, string? targetId = null, CancellationToken cancellationToken = default);
}
