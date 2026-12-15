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

    /** 会话检索查的是整库: 没有单会话的 cwd 可判, 按 Agent 能力授权即可。 */
    public async Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(RemoteSessionSearchRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Agent));
        return await backend.SearchSessionsAsync(request.Query, request.Limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteInboxMutationResult> EditQueuedMessageAsync(RemoteInboxEditRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.EditQueuedMessageAsync(request.SessionId, request.MessageId, request.Text, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(RemoteInboxCancelRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.CancelQueuedMessageAsync(request.SessionId, request.MessageId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSessionSummary> SetSessionReadStateAsync(RemoteSessionReadStateRequest request, CancellationToken cancellationToken)
    {
        AuthorizeSession(request.SessionId);
        return await backend.SetSessionReadStateAsync(request.SessionId, request.AcknowledgeThroughTurn, request.ManualUnread, cancellationToken).ConfigureAwait(false);
    }

    private void AuthorizeSession(string sessionId)
        => _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: sessionCwdLookup(sessionId) ?? ""));
}

