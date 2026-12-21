using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Fleet;

/// <summary>Shared machine lookup, bounded connection leasing, model forwarding, and session control for Fleet callers.</summary>
internal static class FleetSessionDriver
{
    public static IWorkspaceMachine FindMachine(IWorkspaceClient client, string machine, string? hint = null)
    {
        var name = string.Equals(machine, "self", StringComparison.OrdinalIgnoreCase)
            || string.Equals(machine, MachineSpec.LocalName, StringComparison.OrdinalIgnoreCase)
            ? MachineSpec.LocalName
            : machine;
        return client.Find(name)
            ?? throw new InvalidOperationException(
                hint is null ? $"没有这台机器: {machine}" : $"没有这台机器: {machine}; {hint}");
    }

    public static async Task<WorkspaceHostLease?> TryLeaseAsync(
        IWorkspaceMachine target,
        TimeSpan connectWait,
        CancellationToken cancellationToken)
    {
        if (target.State == MachineConnectionState.Offline)
            return null;
        if (connectWait == Timeout.InfiniteTimeSpan)
            return await target.WaitConnectedAsync(cancellationToken).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(connectWait);
        try
        {
            return await target.WaitConnectedAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public static async Task<WorkspaceHostLease> RequireLeaseAsync(
        IWorkspaceMachine target,
        TimeSpan connectWait,
        CancellationToken cancellationToken)
    {
        if (target.State == MachineConnectionState.Offline)
            throw new InvalidOperationException($"Fleet machine \"{target.Machine.Name}\" is offline: {DescribeStatus(target)}");
        return await TryLeaseAsync(target, connectWait, cancellationToken).ConfigureAwait(false)
            ?? throw new TimeoutException(
                $"Timed out after {connectWait} connecting to Fleet machine \"{target.Machine.Name}\" ({DescribeStatus(target)}).");
    }

    public static string DescribeStatus(IWorkspaceMachine target)
    {
        var state = target.State switch
        {
            MachineConnectionState.Offline => "离线",
            MachineConnectionState.Connecting => "连接中",
            MachineConnectionState.Reconnecting => "重连中",
            MachineConnectionState.Deploying => "部署中",
            _ => target.State.ToString(),
        };
        return target.Detail is { Length: > 0 } detail
            ? $"{state} · {string.Join(' ', detail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))}"
            : state;
    }

    public static Func<string, string?, string?>? AccountTokenOf(IInferenceCredentials? credentials)
        => credentials is null
            ? null
            : (_, baseUrl) => Uri.TryCreate(baseUrl, UriKind.Absolute, out var destination)
                ? credentials.TryGetToken(destination)
                : null;

    public static (RemoteModelRoute? Route, RemoteProviderSpec? Provider) ResolveModelSpecs(
        HarnessHome? home,
        AgentOptions? options,
        IInferenceCredentials? credentials = null)
    {
        if (!AgentTargetResolver.HasExplicitModelOptions(options))
            return (null, null);

        var provider = options?.Provider ?? "";
        var model = options?.Model ?? "";
        var effort = options?.ReasoningEffort?.Value;
        var authToken = AccountTokenOf(credentials);
        if (home is not null && provider.Length > 0 && model.Length > 0)
        {
            var profile = LocalModelProfile.For(home, $"{provider}/{model}", effort, authToken: authToken);
            if (profile.Route is not null || profile.Provider is not null)
                return (profile.Route, profile.Provider);
        }

        return (new RemoteModelRoute(provider, model, effort), null);
    }

    public static async Task<RemoteSessionSummary> ResumeOrThrowAsync(
        IWorkspaceHost host,
        string sessionId,
        RemoteModelRoute? route,
        RemoteProviderSpec? provider,
        CancellationToken cancellationToken)
    {
        if (route is not null || provider is not null)
            return await host.ResumeSessionAsync(sessionId, cancellationToken, route, provider).ConfigureAwait(false);
        return await host.ResumeSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<RemoteSessionSummary> CreateSessionAsync(
        IWorkspaceHost host,
        string cwd,
        RemoteModelRoute? route,
        RemoteProviderSpec? provider,
        int? delegationDepth,
        CancellationToken cancellationToken)
    {
        if (host.Supports(HostProtocol.SessionOptionsCapability))
        {
            return await host.CreateSessionAsync(
                new RemoteSessionCreateRequest(
                    cwd,
                    Route: route,
                    Provider: provider,
                    DelegationDepth: delegationDepth),
                cancellationToken).ConfigureAwait(false);
        }
        return await host.CreateSessionAsync(cwd, cancellationToken, route, provider).ConfigureAwait(false);
    }

    public static async Task<long> ReadIncrementalEventsAsync(
        IWorkspaceHost host,
        string sessionId,
        long fromSeq,
        Func<SessionEvent, bool> onEvent,
        CancellationToken cancellationToken)
    {
        var cursor = fromSeq;
        while (true)
        {
            var previous = cursor;
            var snapshot = await host.GetSessionSnapshotFromAsync(sessionId, previous, cancellationToken).ConfigureAwait(false);
            foreach (var sessionEvent in snapshot.Events)
            {
                if (sessionEvent.Seq < cursor)
                    continue;
                cursor = Math.Max(cursor, sessionEvent.Seq + 1);
                if (!onEvent(sessionEvent))
                    return cursor;
            }
            if (cursor == previous || cursor >= snapshot.TotalEventCount)
                return cursor;
        }
    }
}
