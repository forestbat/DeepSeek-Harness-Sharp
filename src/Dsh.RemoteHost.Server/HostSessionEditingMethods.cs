using Dsh.Core;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace Dsh.RemoteHost;

internal sealed class HostSessionEditingMethods(
    IRemoteSessionEditingBackend backend,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize,
    Func<string, string?> sessionCwdLookup,
    Func<string, HostAction, CancellationToken, Task>? authorizeSessionAction = null) : ISessionEditingRpc
{
    public async Task<RemoteCommandResult> ExecuteCommandAsync(RemoteCommandRequest request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, cancellationToken).ConfigureAwait(false);
        return await backend.ExecuteSessionCommandAsync(request.SessionId, request.Line, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteCommandDescriptor>> ListCommandsAsync(RemoteCommandRequest request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.Read, cancellationToken).ConfigureAwait(false);
        return await backend.ListSessionCommandsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RenameAsync(RemoteSessionRenameRequest request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, cancellationToken).ConfigureAwait(false);
        await backend.RenameSessionAsync(request.SessionId, request.Title, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DeleteAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, cancellationToken).ConfigureAwait(false);
        await backend.DeleteSessionAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> SetApprovalPolicyAsync(RemoteSessionPolicyRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        await backend.SetSessionApprovalPolicyAsync(request.SessionId, request.Policy, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.Read, cancellationToken).ConfigureAwait(false);
        return await backend.ListSessionTimelineAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(RemoteSessionRef request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.Read, cancellationToken).ConfigureAwait(false);
        return await backend.ListSubagentsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
    }

    /** Whole-database session search is restricted to the host owner. */
    public async Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(RemoteSessionSearchRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(HostShareAccessRequest.OwnerRequired);
        return await backend.SearchSessionsAsync(request.Query, request.Limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteInboxMutationResult> EditQueuedMessageAsync(RemoteInboxEditRequest request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, cancellationToken).ConfigureAwait(false);
        if (backend is not IRemoteSessionInboxBackend inbox)
            throw new LocalRpcException("session.inbox is not supported by this host") { ErrorCode = (int)JsonRpcErrorCode.MethodNotFound };
        return await inbox.EditQueuedMessageAsync(request.SessionId, request.MessageId, request.Text, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(RemoteInboxCancelRequest request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, cancellationToken).ConfigureAwait(false);
        if (backend is not IRemoteSessionInboxBackend inbox)
            throw new LocalRpcException("session.inbox is not supported by this host") { ErrorCode = (int)JsonRpcErrorCode.MethodNotFound };
        return await inbox.CancelQueuedMessageAsync(request.SessionId, request.MessageId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteSessionSummary> SetSessionReadStateAsync(RemoteSessionReadStateRequest request, CancellationToken cancellationToken)
    {
        await AuthorizeSessionAsync(request.SessionId, HostAction.MutateSession, cancellationToken).ConfigureAwait(false);
        if (backend is not IRemoteSessionReadStateBackend readState)
            throw new LocalRpcException("session.readState is not supported by this host") { ErrorCode = (int)JsonRpcErrorCode.MethodNotFound };
        return await readState.SetSessionReadStateAsync(request.SessionId, request.AcknowledgeThroughTurn, request.ManualUnread, cancellationToken).ConfigureAwait(false);
    }

    private Task AuthorizeSessionAsync(string sessionId, HostAction action, CancellationToken cancellationToken)
    {
        if (authorizeSessionAction is not null)
            return authorizeSessionAction(sessionId, action, cancellationToken);
        _ = authorize(new(HostShareCapabilities.Agent, SessionCwd: sessionCwdLookup(sessionId) ?? "", Action: action));
        return Task.CompletedTask;
    }
}

