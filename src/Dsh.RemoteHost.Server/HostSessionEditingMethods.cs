using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

internal sealed class HostSessionEditingMethods(
    IRemoteSessionEditingBackend backend,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize,
    Func<string, string?> sessionCwdLookup) : ISessionEditingRpc
{
    public async Task<RemoteCommandResult> ExecuteCommandAsync(RemoteCommandRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.ExecuteSessionCommandAsync(request.SessionId, request.Line, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteCommandDescriptor>> ListCommandsAsync(RemoteCommandRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.ListSessionCommandsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RenameAsync(RemoteSessionRenameRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        await backend.RenameSessionAsync(request.SessionId, request.Title, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DeleteAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        await backend.DeleteSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetApprovalPolicyAsync(RemoteSessionPolicyRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        await backend.SetSessionApprovalPolicyAsync(request.SessionId, request.Policy, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.ListSessionTimelineAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.ListSubagentsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
    }

    private void AuthorizeSession(string sessionId)
        => _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: sessionCwdLookup(sessionId) ?? ""));
}
