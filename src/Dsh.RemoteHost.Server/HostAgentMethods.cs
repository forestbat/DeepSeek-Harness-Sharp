using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

/** host.agent.* requests, forwarded to the backend that owns the agent processes. */
internal sealed class HostAgentMethods(
    IRemoteAgentBackend backend,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize,
    Func<string, string?> sessionCwdLookup,
    Func<string, HostAction, CancellationToken, Task>? authorizeSessionAction = null,
    Func<string, CancellationToken, Task<MessageAttribution?>>? buildScopedAttribution = null,
    Func<string?>? clientNameLookup = null) : IAgentRpc
{
    public async Task<IReadOnlyList<RemoteAgentCatalogEntry>> CatalogAsync(CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Agent, Action: HostAction.Read));
        return await backend.AgentCatalogAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSessionSummary> StartAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.Agent, Path: request.ProjectPath, Intent: "write", Action: HostAction.MutateSession));
        var target = grant.ResolvedPath is { } path ? request with { ProjectPath = path } : request;
        return await backend.StartAgentForClientAsync(target, clientNameLookup?.Invoke(), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> PromptAsync(RemoteAgentPrompt request, CancellationToken cancellationToken)
    {
        MessageAttribution? attribution = null;
        if (authorizeSessionAction is not null)
        {
            await authorizeSessionAction(request.SessionId, HostAction.SendMessage, cancellationToken).ConfigureAwait(false);
            if (buildScopedAttribution is not null)
                attribution = await buildScopedAttribution(request.SessionId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: RequireCwd(request.SessionId), Action: HostAction.SendMessage));
        }
        await backend.PromptAgentForClientAsync(request.SessionId, request.Text, attribution, clientNameLookup?.Invoke(), request.MessageId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> CancelAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: RequireCwd(request.SessionId), Action: HostAction.MutateSession));
        await backend.CancelAgentAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> StopAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: RequireCwd(request.SessionId), Action: HostAction.MutateSession));
        await backend.StopAgentAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<RemoteSessionSummary> ResumeAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: RequireCwd(request.SessionId), Action: HostAction.MutateSession));
        return await backend.ResumeAgentForClientAsync(request.SessionId, clientNameLookup?.Invoke(), cancellationToken).ConfigureAwait(false);
    }

    private string? RequireCwd(string sessionId) => sessionCwdLookup(sessionId) ?? "";
}
